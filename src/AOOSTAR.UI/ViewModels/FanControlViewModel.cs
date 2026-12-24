using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Capability;
using AOOSTAR.Infrastructure.Ipc;
using AOOSTAR.UI.Services;
using AOOSTAR.UI.Services.Diagnostics;
using AOOSTAR.UI.Services.Fan;
using AOOSTAR.UI.Services.Ipc;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.ViewModels;

/// <summary>
/// 风扇控制（风扇页）：接管 / 曲线编辑 / 三档快捷模板 / 交还固件。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么"接管"必须是独立一步</b>：服务端的 <c>fan.curve</c> 只接受它<b>当前受手动控制</b>的那一路，
/// 而进手动要过状态机的准入（温度有效 / 用户确认 / 持租约 / 能力支持）。把"点一下曲线就写"
/// 做成唯一入口，第一次写必然被拒，用户看到的是"点了没反应"。
/// </para>
/// <para>
/// <b>为什么不再是转速滑条</b>：单点占空比与"随温度变化"是两种控制语义，而固件在温度升高时
/// 会夺回单次写入（SDS #106）——滑条给出的恒定转速既不稳定也不符合散热直觉。曲线是产品语义，
/// 滑条只是它的一个退化特例（= 全温度段同一占空比），而后者无法通过末点 100 ℃=100 % 的保护条款。
/// </para>
/// <para>
/// <b>为什么夹紧/吸附在视图模型而不是只靠服务端</b>：服务端对非法曲线是 fail-closed 拒绝
/// （<c>Malformed</c>），若拖拽期间放任点越界，用户会每隔几秒看到一次"应用失败"。
/// 前端把点夹到合法域是<b>输入辅助</b>，服务端的校验仍是唯一裁决——两者不是二选一。
/// </para>
/// </remarks>
public sealed class FanControlViewModel : ObservableObject, IDisposable
{
    /// <summary>曲线点可拖动的最小温度间隔（℃）：小于它两点会落在同一像素上，无法用手指分开。</summary>
    /// <remarks>
    /// 与插点规则共用同一个常量。若拖点按 0.5 ℃ 判、插点按 1 ℃ 各判一套，两条路径就会给出
    /// 两套"最近能靠多近"的答案，用户会看到"拖得动但插不进去"——所以两者写死成同一个值。
    /// </remarks>
    public const double MinPointGapC = FanCurveInsertion.MinGapC;

    /// <summary>策略行的三个固定结论（文案在字典 `S.Fan.Strategy.*`）。</summary>
    /// <remarks>
    /// 原先是 <c>public const string</c>：常量在编译期代入，<b>永远等于中文</b>，与界面语言无关。
    /// 现在改成 <see cref="L10n"/> 由 <see cref="StrategyText"/> 现渲染。
    /// </remarks>
    private static readonly L10n FirmwareStrategy = L10n.Of("S.Fan.Strategy.Firmware");

    /// <summary>已接管但这一轮还没成功下发过曲线。</summary>
    private static readonly L10n ManualNoCurveStrategy = L10n.Of("S.Fan.Strategy.ManualNoCurve");

    /// <summary>
    /// 服务端仍处手动、但重启后的曲线恢复没成功：硬件在跑旧曲线，界面不能假装它归了固件。
    /// </summary>
    private static readonly L10n ManualReplayFailedStrategy = L10n.Of("S.Fan.Strategy.ManualReplayFailed");

    /// <summary>策略未知（断连 / 只读 / 锁定：这一拍问不到服务端的真实状态）。</summary>
    public const string UnknownStrategyText = "—";

    // 连接行 / 控制权行 / 空态文案的常量已删除（M11-B1 核查）：
    // 这三行早已不从视图模型取文案——`FanPage.xaml:248` 与 `:270` 的注释写明"连接值不取视图模型的
    // 中文常量（旧版绑 ConnectionStateText）"，页面改由 `IsConnected` / `IsManual` 切换固定块 +
    // 字典键渲染。属性没人消费、常量只剩测试在断言，等于**测试在守一条产品不存在的路径**。

    /// <summary>
    /// 编辑中被迫退出的提示（交还固件 / 外部接管 / 租约丢失）。
    /// </summary>
    /// <remarks>
    /// 必须说明两点：为什么退出（控制权不在本应用了）与改动怎么了（未保存）。
    /// 只说"已退出"会让用户以为改动还在；只说"改动未保存"又解释不了为什么突然退出去。
    /// </remarks>
    /// <summary>
    /// 被迫退出编辑器时追加到退出原因后面的半句（单句合成，不再并列第二句）。
    /// </summary>
    /// <remarks>
    /// <b>为什么合成一句而不是追加整句</b>（用户 2026-11-12："底部还是有多重说明，只留一个"）：
    /// 旧实现追加"已退出曲线编辑：控制权已不在本应用，改动未保存"——它的原因部分与前半句
    /// （"控制权已丢失…"/"已交还固件控制"）重复，底部反馈条只有一行，读起来是同一件事说两遍。
    /// 现在只保留"改动怎么了"这个新信息，接在退出原因后面成一句。
    /// </remarks>
    // 旧的 `UnsavedChangesSuffix` 常量已删除（M11-B1 核查）：产品改成整句键
    // `S.Fan.Feedback.ExitWithUnsaved`（中英语序不同，后缀常量拼不出英文），于是它只剩测试在引用——
    // 一个"只有测试在用"的公共 API 会让人以为产品还在这条路径上。

    /// <summary>CPU 风扇的通道号（370 实机 <c>fan.rpm.2</c>，与总览页同一语义）。</summary>
    /// <remarks>
    /// 通道号<b>不是</b>固件契约（见 <see cref="FanReadings.ResolveChannels"/>），但主页只做"有没有这一路"
    /// 的判断：取这个通道号拿不到读数就不渲染那张卡，<b>不</b>按出现顺序猜——把系统风扇的转速
    /// 顶到"CPU 风扇"那一格上，两格都长得像正常读数，没有任何东西会报错。
    /// </remarks>
    public const int CpuFanChannel = FanReadings.CpuChannel;

    /// <summary>系统（底部 SSD 散热）风扇的通道号（370 实机 <c>fan.rpm.3</c>）。</summary>
    public const int SystemFanChannel = FanReadings.SsdChannel;

    /// <summary>
    /// 「已设置」与「实际生效」相差超过多少个百分点才算"没跟上"。
    /// </summary>
    /// <remarks>
    /// 5 个点是风扇读回的正常波动量级（转速取整、采样时刻差、PWM 地板造成的恒定偏差都在此范围内）；
    /// 低于它就说"没跟上"，用户会去改一条其实已经生效的曲线。
    /// </remarks>
    private const double AppliedDriftThresholdPercent = 5.0;

    /// <summary>连续几拍读不到才承认"策略未知"（见 <see cref="DegradeStrategyOnTransientFailure"/>）。</summary>
    /// <remarks>
    /// 2 拍 = 1 s 节拍下的 2 s：短于常见的外设采样间隔（6–10 s），所以真断连仍会被看见；
    /// 又大于单次管道超时的概率窗口，偶发失败不会在屏幕上闪出一个破折号。
    /// </remarks>
    private const int TransientFailureDebounceTicks = 2;

    private readonly IFanControlSource _fan;
    private readonly IControlStateSource _states;
    private readonly ISensorSnapshotSource _sensors;
    private readonly ICapabilitySource? _capabilities;
    private readonly IFanCurveStore _curveStore;
    private readonly IFanCurveProfileStore _profileStore;

    // 页脚反馈端口（可空：单测与无壳层场景不注入）。所有写入都从 BusyText/FeedbackText
    // 的 setter 走这里，页面不必逐处记得"这句也要上页脚"。
    private readonly IPageFooter? _footer;
    /// <summary>待处理的租约丢失文案（<b>boxed <see cref="L10n"/></b>）。</summary>
    /// <remarks>
    /// 装箱不是随手：这条通道跨线程（续租循环 → UI 节拍），要用 <c>Interlocked</c>/<c>Volatile</c>
    /// 才能保证可见性，而它们的泛型重载约束是 <c>class</c>——<c>L10n</c> 是 <c>readonly record struct</c>，
    /// 不装箱就用不了这两个原语。每次租约丢失只发生一次装箱，代价可以忽略。
    /// </remarks>
    private object? _pendingLeaseLost;

    /// <summary>是否已释放（N35：关窗后不再响应租约事件）。</summary>
    private bool _disposed;

    // 上次成功应用（并已落盘）的点集；重启后用于重放。null = 用户从未应用过自定义曲线。
    private IReadOnlyList<FanCurvePoint>? _savedCurve;
    private bool _replayPending;

    private FanCurveProfileEntry? _selectedProfile;
    private string _profileName = string.Empty;
    /// <summary>配置库状态行的待渲染文案（<c>null</c> = 空行）。</summary>
    /// <remarks>
    /// 原初始值是一句"最多 N 份"的容量提示。现在留空、由构造在 <c>LoadProfiles</c> 之后写入
    /// <c>S.Fan.Profile.CapacityHint</c>——字符串常量在编译期代入，<b>永远等于中文</b>，与界面语言无关。
    /// </remarks>
    private L10n? _profileMessage;
    private bool _isProfileDirty;

    // 保存/删除后由视图模型自己改选中项：那不是"用户切配置"，不该被脏保护拦下。
    private bool _suppressProfileGuard;

    private L10n? _statusMessage;
    private L10n? _modeMessage;
    /// <summary>策略行的待渲染文案（<c>null</c> = 未知态「—」）。</summary>
    private L10n? _strategyMessage = FirmwareStrategy;

    // 最近一次"已知"的策略（"—" 不算）。断连/不可用把它降级成「—」之后，通道恢复时
    // 只能凭这一格把话补回去——不记的话恢复逻辑只能猜"固件控制"，手动接管的人会被说成没接管。
    /// <remarks>
    /// <b>缓存也必须存键</b>（审核 B-5）：这一格的值会在断连恢复时被"补回来"。若缓存里是中文，
    /// 补回来就是把中文写回策略行——切过语言之后界面闪一下英文又变中文，而任何单点快照都拍不到。
    /// </remarks>
    private L10n? _lastKnownStrategyMessage = FirmwareStrategy;

    /// <summary>最近一次退出用的原因文案（供"被迫退出编辑器"时合成单句）。</summary>
    /// <remarks>
    /// 存 <see cref="L10n"/> 而不是渲染结果：它要在 <see cref="OnLeftManual"/> 里与"改动未保存"
    /// 拼成一句，而拼接本身是要翻译的语序（见 <c>S.Fan.Feedback.ExitWithUnsaved</c>）。
    /// </remarks>
    private L10n? _lastExitFeedback;

    /// <summary>最近一次退出是否为"用户主动动作"（交还）：是则退出文案按回执处理（5 s 自消）。</summary>
    private bool _lastExitReceipt;

    /// <summary>
    /// 成功回执的存活时间（秒）。
    /// </summary>
    /// <remarks>
    /// 与功耗页 <see cref="NoticeKind.Success"/> 的 5 s 同档：成功是"刚才那一下生效了"的回执，
    /// 停留到用户下次操作会把底部反馈条变成一条永不消失的旧话（2026-11-12 用户报
    /// 「已应用自定义曲线为什么不会自动去除」）。失败/事实类不清——那是用户要改变行为的结论。
    /// </remarks>
    internal const double ReceiptTtlSeconds = 5;

    /// <summary>回执计时起点；<c>null</c> = 当前文案不是回执，不参与过期。</summary>
    private DateTimeOffset? _receiptAt;

    // 连续读失败的拍数（见 DegradeStrategyOnTransientFailure）：单拍抖动不该让策略行闪烁。
    private int _transientFailureStreak;
    /// <summary>转速行的三态（没读到 / 读到但没有通道 / 有数据）。</summary>
    /// <remarks>
    /// 三态是必须的：<c>Pending</c> 显示"读取中…"、<c>Missing</c> 显示 <c>--</c>，
    /// 两者对用户是不同的事实（"还没读到" vs "这台机器没有风扇通道"）。
    /// </remarks>
    private enum RpmAvailability
    {
        /// <summary>这一拍没读到（断连 / 读失败）：保持"读取中…"。</summary>
        Pending,

        /// <summary>读到了，但一个转速通道都没有：显示 <c>--</c>。</summary>
        Missing,

        /// <summary>有通道数据：按当前语言合成。</summary>
        Ready,
    }

    /// <summary>本拍转速通道数据（切语言时按它重算，而不是留一个渲染好的串）。</summary>
    /// <remarks>
    /// <b>断连必须清空</b>：只保留"有没有这一路"而不清数据，切语言重算时会把上一拍的值
    /// 当成"现在读到 1980 RPM"——映射行从「转速读不到」跳成「→ 实测 1980 RPM」。
    /// </remarks>
    private (int Index, double? Rpm)[] _rpmChannels = [];

    /// <summary>转速行的三态：没读到 / 读到但没有通道 / 有数据。</summary>
    private RpmAvailability _rpmAvailability = RpmAvailability.Pending;
    private string _rangeText = string.Empty;
    private string _appliedText = SensorValueText.Missing;
    private string _readbackText = SensorValueText.Missing;
    private string _appliedSummaryText = string.Empty;
    private double? _appliedPercent;
    private double? _readbackPercent;
    private bool _showAppliedRow;
    /// <summary>忙碌提示的待渲染文案（<c>null</c> = 空闲）。</summary>
    /// <remarks>
    /// 与 <see cref="BusyText"/> 的"存键"关系同 <see cref="FeedbackText"/>：忙碌提示在接管/应用曲线
    /// 期间会挂在页脚上几秒，那几秒里切语言必须跟着变——否则用户会看到"操作还在跑，但提示是旧语言"。
    /// </remarks>
    private L10n? _busyMessage;
    private string _feedbackText = string.Empty;

    /// <summary>当前回执的"待渲染文案"；<c>null</c> = 直接赋值的渲染结果（尚未迁到键）。</summary>
    /// <remarks>
    /// 与 <see cref="_feedbackText"/> 并存不是重复：前者是"切语言后能重算的那个东西"，
    /// 后者是"页脚现在显示的那一行"。只留前者，页脚要每次现渲染；只留后者，切语言就停在旧语言。
    /// </remarks>
    private L10n? _feedbackMessage;
    private string _currentTempText = UiValueText.Pending;
    private string _mappedDutyText = SensorValueText.Missing;
    private FanCurveEditorPoint? _selectedPoint;
    private bool _isManual;
    private bool _isAvailable;
    private bool _busy;
    private bool _capabilityChecked;
    private bool _capabilitySupported = true;
    private bool _writable = true;
    private bool _refreshing;
    private int? _channel;
    private double _minPercent;
    private double _maxPercent = 100;
    private double? _currentTempC;

    // ---------------------------------------------------------------- B2 两级视图

    // 初值 false：在第一次 state.get 成功之前，"连上了"是一个我们还没有的证据。
    private bool _isConnected;

    private bool _isEditorOpen;
    private bool _isBackConfirmOpen;

    // 选中下标与 SelectedPoint 是同一件事的两种表示（下标给命令/数值输入，对象给画布）。
    // -1 = 没选中；它必须始终等于 SelectedPoint 在集合里的位置，不能各说各话。
    private int _selectedPointIndex = -1;

    // 未保存判定的基线：进入编辑器、保存成功、载入配置、还原成功时各拍一次。
    // 未选中配置时没有库可比，"返回/放弃改动"只能以它为参照（脏标记对空选中恒为 false）。
    private List<FanCurvePoint>? _editorBaselinePoints;
    private string _editorBaselineProfileName = string.Empty;

    // 本会话是否真的成功下发过一条曲线：它是"有没有映射"的事实来源。
    // 不用 AppliedText 当判据——服务端可以接受曲线却回传 null 百分比，那时映射行仍应
    // 用"曲线在当前温度的映射"说话，而不是退回"尚未下发"（见 RefreshMapSummary）。
    private bool _hasAppliedCurve;

    private bool _isProfilesOpen;
    private bool _isRenamingProfile;
    private string _renameDraft = string.Empty;

    /// <summary>文案来源；<c>null</c> = 由 <see cref="LocalizedText.Format(string, (string, object?)[])"/> 决定（无宿主时返回键名）。</summary>
    private readonly ILocalizer? _localizer;

    /// <summary>回执计时用的时钟（默认真实时钟；用例注入可控时钟）。</summary>
    private readonly Func<DateTimeOffset> _clock;

    // 映射行存 (key, args) 而不是渲染好的中文串：切语言时要能按当前语言重渲染。
    // 这一行曾经是"存中文 + 中文 fallback 字面量"，那份 fallback 就是第二份文案（改字典不会同步）。
    private (string Key, (string Name, object? Value)[] Args) _mapSummary =
        ("S.Fan.Map.Idle", Array.Empty<(string Name, object? Value)>());

    // 双路转速：文本与"有没有这一路"分开存，视图靠后者决定渲染几张卡。
    private string _cpuFanRpmText = SensorValueText.Missing;
    private string _systemFanRpmText = SensorValueText.Missing;
    private bool _hasCpuFan;
    private bool _hasSystemFan;

    /// <summary>构造。</summary>
    /// <param name="localizer">
    /// 文案来源。不传 = 由 <see cref="LocalizedText.Format(string, (string, object?)[])"/> 决定：
    /// 有 WPF 宿主时取字典、无宿主时返回键名。<b>纯 VM 用例应注入内存字典</b>——否则断言会依赖
    /// "进程里有没有 <c>Application</c>"，那正是 M11-P0b 里 6 条不稳定用例的成因。
    /// </param>
    /// <param name="fan">风扇控制数据源（已封装租约）。</param>
    /// <param name="states"><c>state.get</c>（显示 Auto/Manual 与安全模式）。</param>
    /// <param name="sensors"><c>sense.read</c>（显示实时转速与当前 CPU 温度）。</param>
    /// <param name="capabilities">能力清单；<c>null</c> = 不做能力门控（单测可用）。</param>
    /// <param name="curveStore">曲线持久化；<c>null</c> = 本机 JSON 文件（见 <see cref="JsonFileFanCurveStore"/>）。</param>
    /// <param name="profileStore">配置库持久化；<c>null</c> = 本机 JSON 文件（见 <see cref="JsonFileFanCurveProfileStore"/>）。</param>
    /// <param name="footer">
    /// 页脚反馈端口（UI 2.0 §4）；<c>null</c> = 不推送（单测与无壳层场景）。
    /// 放在参数表最后而不是必填：现有四十几处调用点一个字都不用改，前端也能拿它当"有没有壳层"的开关。
    /// </param>
    public FanControlViewModel(
        IFanControlSource fan,
        IControlStateSource states,
        ISensorSnapshotSource sensors,
        ICapabilitySource? capabilities = null,
        IFanCurveStore? curveStore = null,
        IFanCurveProfileStore? profileStore = null,
        IPageFooter? footer = null,
        ILocalizer? localizer = null,
        Func<DateTimeOffset>? clock = null)
    {
        _fan = fan ?? throw new ArgumentNullException(nameof(fan));
        _localizer = localizer;

        // 回执的 5 s 自消必须有可注入的时钟：用 DateTimeOffset.UtcNow 时，用例无法制造
        // "时间已经过去"，于是"重渲染是否重置计时"这条纪律根本判不出来（实测：变异后仍绿）。
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _states = states ?? throw new ArgumentNullException(nameof(states));
        _sensors = sensors ?? throw new ArgumentNullException(nameof(sensors));
        _capabilities = capabilities;
        _curveStore = curveStore ?? new JsonFileFanCurveStore();
        _profileStore = profileStore ?? new JsonFileFanCurveProfileStore();
        _footer = footer;

        TakeoverCommand = new DelegateCommand(() => TakeoverAsync(), () => CanTakeover);
        ReturnCommand = new DelegateCommand(() => ReturnToFirmwareAsync(), () => CanAdjust);
        ApplyCurveCommand = new DelegateCommand(() => ApplyCurveAsync(), () => CanAdjust);
        AddPointCommand = new DelegateCommand(() => { AddPoint(); return Task.CompletedTask; }, () => CanAddPoint);
        RemovePointCommand = new DelegateCommand(() => { RemovePoint(); return Task.CompletedTask; }, () => CanRemovePoint);
        // 快捷档位是"入口"而不是"接管之后的内部操作"：未接管时点它，先接管再应用该档。
        // 用 CanAdjust 会让固件控制态下这三颗按钮永久灰掉（2026-11-26 用户截图），
        // 而这恰恰是用户最想点"性能"的时刻。
        SilentCommand = new DelegateCommand(() => SetPresetOrTakeoverAsync("silent"), () => CanPickPreset);
        StandardCommand = new DelegateCommand(() => SetPresetOrTakeoverAsync("balanced"), () => CanPickPreset);
        StrongCommand = new DelegateCommand(() => SetPresetOrTakeoverAsync("performance"), () => CanPickPreset);
        SaveProfileCommand = new DelegateCommand(() => { SaveProfile(); return Task.CompletedTask; }, () => CanAdjust);
        SaveAsProfileCommand = new DelegateCommand(() => { SaveProfileAs(); return Task.CompletedTask; }, () => CanAdjust);
        DeleteProfileCommand = new DelegateCommand(() => { DeleteProfile(); return Task.CompletedTask; }, () => CanDeleteProfile);
        RevertProfileCommand = new DelegateCommand(() => { RevertProfile(); return Task.CompletedTask; }, () => CanRevertProfile);

        // 两级视图（§2.1）：进入只切状态，退出要过"未保存"守卫。
        OpenEditorCommand = new DelegateCommand(() => { OpenEditor(); return Task.CompletedTask; }, () => CanOpenEditor);
        RequestBackCommand = new DelegateCommand(() => { RequestBack(); return Task.CompletedTask; });
        ConfirmSaveAndBackCommand = new DelegateCommand(() => { ConfirmSaveAndBack(); return Task.CompletedTask; });
        ConfirmDiscardAndBackCommand = new DelegateCommand(() => { ConfirmDiscardAndBack(); return Task.CompletedTask; });
        CancelBackCommand = new DelegateCommand(() => { CancelBack(); return Task.CompletedTask; });

        // ± 微调（§2.2）：1 % 一步、15–100 钳制。两个方向各一条命令，
        // 因为 DelegateCommand 不吃 CommandParameter（视图里两个按钮要各自有一条可绑定的命令）。
        NudgeSelectedPointCommand = new DelegateCommand(
            () => { NudgeSelectedPoint(1); return Task.CompletedTask; },
            () => CanNudgeSelectedPoint);
        NudgeSelectedPointDownCommand = new DelegateCommand(
            () => { NudgeSelectedPoint(-1); return Task.CompletedTask; },
            () => CanNudgeSelectedPoint);

        // 配置抽屉（§3）。
        OpenProfilesCommand = new DelegateCommand(() => { OpenProfiles(); return Task.CompletedTask; });
        CloseProfilesCommand = new DelegateCommand(() => { CloseProfiles(); return Task.CompletedTask; });
        BeginRenameCommand = new DelegateCommand(() => { BeginRename(); return Task.CompletedTask; }, () => CanBeginRename);
        CommitRenameCommand = new DelegateCommand(() => { CommitRename(); return Task.CompletedTask; }, () => IsRenamingProfile);
        CancelRenameCommand = new DelegateCommand(() => { CancelRename(); return Task.CompletedTask; }, () => IsRenamingProfile);
        NewProfileCommand = new DelegateCommand(() => { NewProfile(); return Task.CompletedTask; }, () => CanAdjust);

        _fan.LeaseLost += OnLeaseLost;

        // 配置库在构造时读一次：条目是"可选菜单"，不需要像曲线那样重试，读不到就是空库。
        LoadProfiles();

        // 正常态的状态行是容量提示（与改造前一致：原实现把它当字段初值）。
        // LoadProfiles 若报"跳过了 N 条"会覆盖这句——那是更该被看见的事实。
        if (_profileMessage is null)
        {
            SetProfileStatus(L10n.Of("S.Fan.Profile.CapacityHint", ("max", FanCurveProfileLibrary.MaxProfiles)));
        }

        // 起点：上次应用的曲线（重启后编辑器与原配置一致），否则出厂平衡模板。
        // 读盘失败/文件被改写为非法点集时回模板——"启动即显示一条非法曲线"比丢失偏好更糟。
        var saved = ReadSavedCurve();
        if (saved is not null)
        {
            _savedCurve = saved;
            _replayPending = true;
            ApplyPointsToEditor(saved);
        }
        else
        {
            ApplyPointsToEditor(FanCurvePresets.Standard.Points);
        }

        // 起点即基线：还没进过编辑器时 HasUnsavedEdits 也必须有意义（视图会绑它）。
        CaptureEditorBaseline();
    }

    /// <summary>接管按钮。</summary>
    public DelegateCommand TakeoverCommand { get; }

    /// <summary>交还固件。</summary>
    public DelegateCommand ReturnCommand { get; }

    /// <summary>把当前曲线下发（<c>fan.curve</c>）。</summary>
    public DelegateCommand ApplyCurveCommand { get; }

    /// <summary>加一个曲线点（在最大温度间隙的中点插入）。</summary>
    public DelegateCommand AddPointCommand { get; }

    /// <summary>删掉当前选中的曲线点（端点不可删）。</summary>
    public DelegateCommand RemovePointCommand { get; }

    /// <summary>安静档快捷模板（<c>fan.preset silent</c>）。</summary>
    public DelegateCommand SilentCommand { get; }

    /// <summary>平衡档快捷模板（<c>fan.preset balanced</c>）。</summary>
    public DelegateCommand StandardCommand { get; }

    /// <summary>性能档快捷模板（<c>fan.preset performance</c>）。</summary>
    public DelegateCommand StrongCommand { get; }

    /// <summary>保存到配置库：覆盖当前选中项；未选中时等同另存为。</summary>
    public DelegateCommand SaveProfileCommand { get; }

    /// <summary>用名称输入框另存一份新配置（重名会被拒绝）。</summary>
    public DelegateCommand SaveAsProfileCommand { get; }

    /// <summary>删除当前选中配置（二次确认在视图层做，视图模型只执行删除）。</summary>
    public DelegateCommand DeleteProfileCommand { get; }

    /// <summary>把选中配置的点集与名称重新套回编辑器，放弃未保存的改动。</summary>
    public DelegateCommand RevertProfileCommand { get; }

    /// <summary>进入曲线编辑器（第二级）；只有"可用 + 已接管"时能点。</summary>
    public DelegateCommand OpenEditorCommand { get; }

    /// <summary>编辑器页头「返回」：干净就直接退，脏了先弹就地三选一确认条。</summary>
    public DelegateCommand RequestBackCommand { get; }

    /// <summary>未保存确认条：保存并返回（保存失败则停在编辑器）。</summary>
    public DelegateCommand ConfirmSaveAndBackCommand { get; }

    /// <summary>未保存确认条：放弃改动并返回。</summary>
    public DelegateCommand ConfirmDiscardAndBackCommand { get; }

    /// <summary>未保存确认条：继续编辑（只关确认条）。</summary>
    public DelegateCommand CancelBackCommand { get; }

    /// <summary>选中点占空比 +1 %（长按不加速：长按误触的风险大于收益）。</summary>
    public DelegateCommand NudgeSelectedPointCommand { get; }

    /// <summary>选中点占空比 −1 %。</summary>
    public DelegateCommand NudgeSelectedPointDownCommand { get; }

    /// <summary>打开配置抽屉（只开面板，不动点集与草稿）。</summary>
    public DelegateCommand OpenProfilesCommand { get; }

    /// <summary>关闭配置抽屉（不丢草稿、不改点集）。</summary>
    public DelegateCommand CloseProfilesCommand { get; }

    /// <summary>行内重命名：把选中项的名称带进输入框并进入编辑态。</summary>
    public DelegateCommand BeginRenameCommand { get; }

    /// <summary>提交重命名（校验失败保持编辑态，让人接着改）。</summary>
    public DelegateCommand CommitRenameCommand { get; }

    /// <summary>取消重命名（退出编辑态，名称不变）。</summary>
    public DelegateCommand CancelRenameCommand { get; }

    /// <summary>把当前点集存成新配置（默认名「配置 N」，成功后直接进入重命名态）。</summary>
    public DelegateCommand NewProfileCommand { get; }

    /// <summary>配置库条目（写入顺序 = 展示顺序）。</summary>
    public ObservableCollection<FanCurveProfileEntry> Profiles { get; } = [];

    /// <summary>
    /// 当前选中的配置；设置即把它的点集载入编辑器（<b>不</b>下发硬件）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么选中不自动下发</b>：写硬件要过租约与状态机准入，把"点一下列表"做成写操作，
    /// 用户会以为自己在浏览，风扇却已经在变。下发保持显式一步（「应用曲线」）。
    /// </para>
    /// <para>
    /// <b>为什么取消选中不清空编辑器</b>：删除当前配置后曲线还要留在编辑器里（用户可继续改、
    /// 直接应用），清空等于替他丢弃了一条还没保存的曲线。
    /// </para>
    /// <para>
    /// <b>为什么脏的时候拒绝切换</b>：下拉框一换就把旧点集覆盖掉，未保存的改动没有任何撤销路径
    /// （"还原"只能回到库里的那一版）。这里选择"拒绝并回弹"，把选择权交回用户：
    /// 先保存、另存为，或显式点「还原」放弃。
    /// </para>
    /// </remarks>
    public FanCurveProfileEntry? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            // 用引用比较而不是 SetProperty：record 是值相等，覆盖保存后"值相同的新实例"
            // 会被判成"没变"，下拉框就会停在一个已不在集合里的旧对象上。
            if (ReferenceEquals(_selectedProfile, value))
            {
                return;
            }

            if (!_suppressProfileGuard && value is not null && IsProfileDirty)
            {
                SetProfileStatus(L10n.Of("S.Fan.Profile.UnsavedGuard"));

                // 选中项没有变（getter 仍返回旧值），必须显式通知一次，下拉框才会回弹。
                OnPropertyChanged();
                return;
            }

            _selectedProfile = value;
            OnPropertyChanged();
            RefreshCommands();

            if (value is null)
            {
                RefreshProfileDirty();
                return;
            }

            // 先写名称再载入点集：脏标记同时比较名称，顺序反了会出现一次"刚载入就变脏"的闪动。
            ProfileName = value.Name;
            ApplyPointsToEditor(value.Points);
            CaptureEditorBaseline();
            SetProfileStatus(L10n.Of("S.Fan.Profile.Loaded", ("name", value.Name)));
        }
    }

    /// <summary>名称输入框（保存/另存为的名称来源）。</summary>
    public string ProfileName
    {
        get => _profileName;
        set
        {
            // 改名也是一种未保存的改动，必须计入脏标记（否则"只改名字"会在切换时被静默丢掉）。
            if (SetProperty(ref _profileName, value ?? string.Empty))
            {
                RefreshProfileDirty();
            }
        }
    }

    /// <summary>配置库状态行（保存/载入/删除的结果；正常态是容量提示）。</summary>
    /// <remarks>
    /// 存键 + 现渲染（M11-B1）：这一行有 XAML 绑定（<c>FanProfilesDrawer.xaml:301</c>），
    /// 切语言后靠 <see cref="OnLanguageChanged"/> 发的通知让绑定重取。
    /// </remarks>
    public string ProfileStatusText => _profileMessage is { } message ? Render(message) : string.Empty;

    /// <summary>写配置库状态行（唯一写入口）。</summary>
    /// <param name="message">待渲染文案；<c>null</c> = 清空。</param>
    private void SetProfileStatus(L10n? message)
    {
        _profileMessage = message;
        OnPropertyChanged(nameof(ProfileStatusText));
    }

    /// <summary>编辑器点集或名称是否已偏离当前选中配置（偏离 = 界面上标 <c>*</c>）。</summary>
    /// <remarks>
    /// 判据是"与选中配置不同"，不是"与已应用曲线不同"：切换配置本来就不下发，
    /// 若按已应用判定，刚载入一条配置就恒为脏，<c>*</c> 就失去了指示"有改动没存"的意义。
    /// 名称也算：只改名字同样是一次未保存的编辑，漏掉它会让改名在切换配置时被静默丢弃。
    /// </remarks>
    public bool IsProfileDirty
    {
        get => _isProfileDirty;
        private set
        {
            if (SetProperty(ref _isProfileDirty, value))
            {
                    OnPropertyChanged(nameof(HasUnsavedEdits));
            }
        }
    }

    /// <summary>
    /// 编辑器里是否有<b>会丢的</b>改动：与选中配置不同（<see cref="IsProfileDirty"/>），
    /// 或与基线快照不同（进入编辑器 / 上次保存成功 / 载入配置 / 还原成功时的那一版）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不能只看 <see cref="IsProfileDirty"/></b>：那个标记判的是"与<b>选中配置</b>不同"，
    /// 没选中配置时它恒为 false。于是"没选配置、直接改了曲线、点返回"会静默退出，
    /// 改动一句话都没有就没了——而这恰恰是「新建配置」之前最常走的路径。
    /// </para>
    /// <para>
    /// 两个来源缺一不可：基线捕捉"没库可比的临时曲线"，脏标记捕捉"库里有版本但我改偏了"
    /// （例如只改了名称、点集与基线一致）。
    /// </para>
    /// </remarks>
    public bool HasUnsavedEdits => IsProfileDirty
        || (_editorBaselinePoints is { } baseline && !PointsEqual(baseline, CurrentCurvePoints()));

    // `ProfileDirtyText`（"* 当前曲线或名称与「X」不同，尚未保存"）已删除（M11-B2）：
    // 全仓零消费者——抽屉里的脏标记是 `S.Fan.Dirty` 徽章，由 `IsProfileDirty` 驱动
    // （`FanProfilesDrawer.xaml:194`）。那个属性保留，它是真正的业务状态。

    /// <summary>删除按钮是否可点（没选中就没有可删的东西）。</summary>
    public bool CanDeleteProfile => CanAdjust && _selectedProfile is not null;

    /// <summary>还原按钮是否可点。</summary>
    public bool CanRevertProfile => CanAdjust && _selectedProfile is not null;

    /// <summary>曲线点（按温度升序；首点恒 30 ℃、末点恒 100 ℃/100 %）。</summary>
    public ObservableCollection<FanCurveEditorPoint> CurvePoints { get; } = [];

    /// <summary>当前选中的曲线点（<c>null</c> = 没选中）。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么选中状态放在点对象上而不是只存下标</b>：增删一个点会让后面所有下标平移，
    /// 只存下标的话"选中第 3 个"在删掉第 2 个之后会悄悄指向另一个点；点对象是引用稳定的，
    /// 集合里的身份不会因为别人的增删而改变。
    /// </para>
    /// <para>
    /// <b>为什么用方法而不是公开 setter</b>：选中必须同时把旧点的 <see cref="FanCurveEditorPoint.IsSelected"/>
    /// 置回 <c>false</c>。留一个能直接赋值的 setter，调用方很容易只改一半，画布上就会出现两个高亮环。
    /// </para>
    /// </remarks>
    public FanCurveEditorPoint? SelectedPoint => _selectedPoint;

    /// <summary>
    /// 当前选中点的下标（-1 = 没选中）；与 <see cref="SelectedPoint"/> 是同一件事的两种表示。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么两个都要有</b>：画布按对象工作（点对象引用稳定，增删别人不会让它指错点），
    /// 而 NumericPad / ± 微调按<b>位置</b>工作（<see cref="MovePoint"/> 收的就是下标）。
    /// 只留一个就得在调用点做一次"对象 ↔ 下标"换算，那种换算散在视图里必然有人漏。
    /// </para>
    /// <para>
    /// <b>为什么不新增字段来做真相来源</b>：下标由 <see cref="SelectedPoint"/> 推导后同步，
    /// 反方向赋值也走 <see cref="SelectPoint"/>，两边的合法性与高亮标记只有一处判断。
    /// 直接写 setter 支持"下标进、高亮出"（数值输入与键盘路径），非法下标一律折成 -1。
    /// </para>
    /// </remarks>
    public int SelectedPointIndex
    {
        get => _selectedPointIndex;
        set
        {
            if (value < 0 || value >= CurvePoints.Count)
            {
                SelectPoint(null);
                return;
            }

            if (ReferenceEquals(_selectedPoint, CurvePoints[value]))
            {
                return;
            }

            // 走 SelectPoint 才拿得到"旧点取消高亮 + 新点高亮 + 命令重算"这一整套；
            // 自动态下它自己会拒绝（服务端会拒一切写，选中只会制造假响应）。
            SelectPoint(CurvePoints[value]);
        }
    }

    /// <summary>曲线的折线（画布坐标，随点集实时更新）。</summary>
    /// <remarks>
    /// <b>为什么是可替换属性而不是只读集合</b>：<c>PointCollection</c> 是 Freezable，
    /// 原地 <c>Clear/Add</c> 之后 <c>Polyline.Points</c> 的绑定不保证重新求值（真机上表现为
    /// "应用了新曲线，图还是旧的那条"）。换一个实例并通知属性变化，绑定一定重算。
    /// </remarks>
    public PointCollection CurvePolyline { get; private set; } = [];

    /// <summary>当前 CPU 温度在曲线上的映射点横坐标（DIP）。</summary>
    public double CurrentMarkerX { get; private set; }

    /// <summary>当前 CPU 温度在曲线上的映射点纵坐标（DIP）。</summary>
    public double CurrentMarkerY { get; private set; }

    /// <summary>是否显示当前温度映射点（温度读不到时不画，避免画一个 0 ℃ 的假点）。</summary>
    public bool HasCurrentTemp => _currentTempC is not null;

    /// <summary>画布尺寸（DIP；XAML 用它钉死 Canvas，几何换算唯一来源在 <see cref="FanCurveGeometry"/>）。</summary>
    public double CanvasWidth => FanCurveGeometry.CanvasWidth;

    /// <summary>画布高度（DIP）。</summary>
    public double CanvasHeight => FanCurveGeometry.CanvasHeight;

    /// <summary>整区状态行（未接入 / 不可用原因）；正常态为空串。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么只剩存键一条通道</b>：旧的 <c>_statusRaw</c> 是给尚未迁键的来源（DescribeBlock）留的
    /// 原文通道——它把渲染结果钉死在写入那一刻的语言上，切语言后不重算（A2b 已收编）。
    /// 现在所有写入方都走 <see cref="SetStatus"/>，<see cref="OnLanguageChanged"/> 重发一次
    /// <c>PropertyChanged</c> 即可完成整行切语言。
    /// </para>
    /// </remarks>
    public string StatusText => _statusMessage is { } message
        ? Render(message)
        : string.Empty;

    /// <summary>写状态行（存键+参数，切语言后能重算）。</summary>
    /// <param name="message"><c>null</c> = 清空整行。</param>
    private void SetStatus(L10n? message)
    {
        _statusMessage = message;
        OnPropertyChanged(nameof(StatusText));
    }

    /// <summary>是否连上了服务（<c>state.get</c> 读到过就为真，断连后回到假）。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么与"可用"分开</b>：主页要回答两个<b>互不替代</b>的问题——"谁在控制"和"连接在不在"。
    /// 旧版把两者揉进一句 <see cref="StatusText"/>，于是"未连接"会被读成"固件自管"：
    /// 用户看到风扇在转、界面说固件在管，就不会去查服务为什么掉了。
    /// </para>
    /// <para>
    /// <b>为什么 <see cref="UiReadStatus.Unavailable"/> 不改它</b>：那表示"连接在、这一次请求出错"
    /// （管道忙、服务正在起）。把它算成断连会让状态行在 1 s 节拍上闪红，而此刻连接其实好着。
    /// </para>
    /// </remarks>
    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (!SetProperty(ref _isConnected, value))
            {
                return;
            }

            // 上色标记、控制权行、接管按钮都由它推导，必须一起通知。
            // IsOwnershipKnown / ShowFanUnavailable 是同一件事的另外两种问法（视图要据此出三态），
            // 它们没有自己的字段，漏通知就会停在上一帧的"固件自管/未检测到风扇"。
            OnPropertyChanged(nameof(ConnectionOk));
            OnPropertyChanged(nameof(IsOwnershipKnown));
            OnPropertyChanged(nameof(ShowFanUnavailable));
            OnPropertyChanged(nameof(ShowTakeoverButton));
        }
    }

    /// <summary>连接是否正常（视图据此给连接行上色：正常=主色，异常=危险色）。</summary>
    public bool ConnectionOk => IsConnected;

    /// <summary>
    /// 控制权是否<b>已知</b>（三态的判据：已知才敢把"谁在管"印在屏幕上）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么单独给一个布尔</b>：<see cref="OwnerText"/> 是字符串，视图只能"显示/不显示"，
    /// 分不出"值恰好是破折号"和"这个结论根本不存在"。给一个显式的已知位，视图才能做
    /// 未连接 → 「—」、已连接 → 接管/固件 的三态，而不是拿 <see cref="IsManual"/> 二元切换
    /// （那样断连时会掉进"固件自管"，正是 <see cref="OwnerUnknownText"/> 要避免的错话）。
    /// </para>
    /// <para>
    /// 管道在线也可能处于锁定或只读保护，不能从 IsManual=false 推断为固件自管。
    /// </para>
    /// </remarks>
    public bool IsOwnershipKnown => IsConnected && !IsProtected;

    private bool _isProtected;
    public bool IsProtected
    {
        get => _isProtected;
        private set
        {
            if (SetProperty(ref _isProtected, value))
                OnPropertyChanged(nameof(IsOwnershipKnown));
        }
    }

    /// <summary>是否显示「接管风扇」主按钮（只在固件自管且整区可用时）。</summary>
    public bool ShowTakeoverButton => IsAvailable && !IsManual;

    /// <summary>控制状态：自动（固件控制）/ 手动（本应用控制）/ 已锁定。</summary>
    public string ModeText => _modeMessage is { } message ? Render(message) : SensorValueText.Missing;

    /// <summary>写模式列（存键；未知态用 <c>null</c> → 显示 <c>--</c>）。</summary>
    private void SetMode(L10n? message)
    {
        _modeMessage = message;
        OnPropertyChanged(nameof(ModeText));
    }

    /// <summary>
    /// 当前策略来源（固件控制 / 手动（未应用曲线）/ 安静预设 / 平衡预设 / 性能预设 / 自定义曲线（N 点））。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不能从 <see cref="ModeText"/> 推出来</b>：<c>state.get</c> 只回答"服务端在不在手动态"，
    /// 不回答"这条曲线是谁给的"。同样是 Manual，可能是刚接管、可能是某个预设、也可能是用户自己拖的，
    /// 而三者对"我该不该继续调"的判断完全不同。
    /// </para>
    /// <para>
    /// <b>为什么只在成功下发后改</b>：失败时硬件仍是上一次成功的那条策略，写上新文案等于替用户
    /// 记错账——他会去调一条已经不在生效的曲线。
    /// </para>
    /// </remarks>
    public string StrategyText => _strategyMessage is { } message
        ? Render(message)
        : UnknownStrategyText;

    /// <summary>写策略行，并记下"最近一次已知策略"。</summary>
    /// <param name="message">待渲染文案；<c>null</c> = 未知态（「—」）。</param>
    /// <remarks>
    /// <b>只在写入"已知"策略时记一笔</b>：降级用的「—」本身不是策略，记下来会让恢复逻辑
    /// 把"不知道"当成一个可以还原的结论，永远停在破折号上。
    /// <b>通知无条件发</b>：属性由 <c>(key,args)</c> 现渲染，只改字段不通知，绑定就停在旧值——
    /// 而直接读属性的用例照样绿（M11-E1 实测过的同一类盲区）。
    /// </remarks>
    private void SetStrategy(L10n? message)
    {
        _strategyMessage = message;
        if (message is { } known)
        {
            _lastKnownStrategyMessage = known;
        }

        OnPropertyChanged(nameof(StrategyText));
    }

    /// <summary>是否渲染策略行（风扇区可见时才有意义：未接入 / 无写通道时整页都在说"不可用"）。</summary>
    public bool ShowStrategyRow => IsAvailable || IsManual;

    /// <summary>当前转速（各通道）。</summary>
    public string RpmText => _rpmAvailability switch
    {
        // V0.07：没读到时不写 `--`（它会被读成"传感器坏了"），保持"读取中…"。
        RpmAvailability.Pending => UiValueText.Pending,
        RpmAvailability.Missing => SensorValueText.Missing,
        _ => FanReadings.Compose(_rpmChannels, _localizer),
    };

    /// <summary>有没有任何一路**读到值**（不是"有没有通道"）。</summary>
    /// <remarks>
    /// 判据必须是"值存在"：通道在但值为 <c>null</c> 时 <see cref="FanReadings.Compose"/> 会渲染
    /// <c>"CPU 风扇 --"</c>，那串既不等于 <c>--</c> 也不等于"读取中…"，按整串比较会把它当"有读数"，
    /// 映射行于是显示「实测 CPU 风扇 --」（M11-B2 审核实测的既有缺陷）。
    /// </remarks>
    private bool HasRpmReading => _rpmChannels.Any(channel => channel.Rpm.HasValue);

    /// <summary>CPU 风扇转速（<c>fan.rpm.2</c>，带单位）；这一路没有读数时为 <c>--</c>。</summary>
    public string CpuFanRpmText
    {
        get => _cpuFanRpmText;
        private set => SetProperty(ref _cpuFanRpmText, value);
    }

    /// <summary>系统（底部 SSD 散热）风扇转速（<c>fan.rpm.3</c>，带单位）。</summary>
    public string SystemFanRpmText
    {
        get => _systemFanRpmText;
        private set => SetProperty(ref _systemFanRpmText, value);
    }

    /// <summary>本帧是否<b>出现过</b>第一路风扇通道（否则视图不渲染那张卡）。</summary>
    /// <remarks>
    /// <b>为什么判"出现过"而不是"有数值"</b>：判数值时，断连、单拍读取失败、以及非 370 机型
    /// （通道是 0/1）三种情况都会被读成"未检测到风扇"——而它们说的是三件不同的事，
    /// 后两种尤其不能当成"这台机器没装风扇"：用户会去查硬件，实际问题是没有读数。
    /// "出现过"是硬件事实（这一帧报了 <c>fan.rpm.N</c>），"有没有值"由
    /// <see cref="CpuFanRpmText"/> 与 <see cref="ShowFanUnavailable"/> 分别表达。
    /// </remarks>
    public bool HasCpuFan
    {
        get => _hasCpuFan;
        private set
        {
            if (SetProperty(ref _hasCpuFan, value))
            {
                OnPropertyChanged(nameof(HasAnyFan));
            }
        }
    }

    /// <summary>本帧是否出现过第二路风扇通道。</summary>
    public bool HasSystemFan
    {
        get => _hasSystemFan;
        private set
        {
            if (SetProperty(ref _hasSystemFan, value))
            {
                OnPropertyChanged(nameof(HasAnyFan));
            }
        }
    }

    /// <summary>至少有一路转速通道（都无 → 主页显示空态，而不是两张 <c>--</c> 空壳）。</summary>
    public bool HasAnyFan => HasCpuFan || HasSystemFan;

    /// <summary>读数不可用（服务未连接时显示这句话，而不是「未检测到风扇」）。</summary>
    /// <remarks>
    /// <b>只看连接，不看可写性</b>：<c>IsAvailable=false</c> 的常见原因是「本机型没有可写的
    /// 风扇通道」，此时转速读数是**好的**，把卡片换成「读数不可用」等于用一个不知道的结论
    /// 覆盖已知的事实（与"控制权已知才敢下结论"同一条理由）。单拍 Unavailable 也不该让这一行闪烁——
    /// 连接还在，下一拍大概率就有值。
    /// </remarks>
    public bool ShowFanUnavailable => !IsConnected;

    /// <summary>可写范围说明（"可写范围 20–100 %"；未知时为空串）。</summary>
    public string RangeText
    {
        get => _rangeText;
        private set => SetProperty(ref _rangeText, value);
    }

    /// <summary>已下发的占空比（<c>--</c> 表示还没有写过）。</summary>
    public string AppliedText
    {
        get => _appliedText;
        private set
        {
            if (SetProperty(ref _appliedText, value))
            {
                RefreshMapSummary();
            }
        }
    }

    /// <summary>写后读回（硬件不报值时为 <c>--</c>）。</summary>
    public string ReadbackText
    {
        get => _readbackText;
        private set => SetProperty(ref _readbackText, value);
    }

    /// <summary>
    /// 「已设置 / 实际生效」合并后的单行说明；两者都缺失时为空串。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不再并排显示两行</b>：两个百分比并列时，用户要先做一次减法才知道该信哪个；
    /// 而绝大多数时候两者一致，"已设置"这一行只是噪音。
    /// </para>
    /// <para>
    /// <b>为什么阈值是 <see cref="AppliedDriftThresholdPercent"/> 而不是"只要不等就提示"</b>：
    /// 读回本身有取整与采样时刻抖动，把 1–2 个点的差异说成"没跟上"会变成常态性告警。
    /// </para>
    /// </remarks>
    public string AppliedSummaryText
    {
        get => _appliedSummaryText;
        private set => SetProperty(ref _appliedSummaryText, value);
    }

    /// <summary>是否渲染双百分比行（两个值都没有 = 还没有任何一次下发，整行不占位）。</summary>
    public bool ShowAppliedRow
    {
        get => _showAppliedRow;
        private set => SetProperty(ref _showAppliedRow, value);
    }

    /// <summary>进行中提示（空串 = 空闲）。</summary>
    /// <remarks>
    /// <b>为什么推送写在 setter 里</b>：忙碌/结果文案有 20 多处写入点（接管、应用、预设、交还…）。
    /// 逐处在写入后补一句 <c>footer.Show(...)</c>，漏一处就是"某条操作没有反馈"——而那正是 U-39
    /// 要修的东西。setter 是唯一的写入口，改在这里等于一次覆盖全部路径。
    /// </remarks>
    public string BusyText => _busyMessage is { } message ? Render(message) : string.Empty;

    /// <summary>上一动作的结果/失败反馈（空串 = 无）。</summary>
    public string FeedbackText
    {
        get => _feedbackText;
        private set
        {
            // 新文案一律撤销回执计时：旧回执的过期时刻不该作用在新文案上。
            _receiptAt = null;

            // 直接写渲染结果 = 这条文案还没有键，切语言时无法重算。
            // 用它的是 M11-B1 尚未迁移的那些分支（失败类消息），迁完一条就少一处。
            _feedbackMessage = null;

            if (SetProperty(ref _feedbackText, value))
            {
                PushFooter();
            }
        }
    }

    /// <summary>写一条"成功回执"：文案 + 5 s 后自动清除（失败类不用这个入口）。</summary>
    /// <param name="message">待渲染文案（存键+参数，切语言后能重算）。</param>
    /// <remarks>
    /// <b>不走 <see cref="FeedbackText"/> 的 setter</b>：那个 setter 会清 <c>_feedbackMessage</c>，
    /// 于是刚存下的键立刻被丢掉，切语言后回执就停在旧语言（M11-B1 审核实测的第一条坑）。
    /// </remarks>
    private void ShowReceipt(L10n message) => SetFeedback(message, armReceipt: true);

    /// <summary>写反馈条（<b>唯一写入口</b>）。</summary>
    /// <param name="message">待渲染文案。</param>
    /// <param name="armReceipt"><c>true</c> = 按成功回执处理（5 s 自消）；<c>false</c> = 常驻。</param>
    /// <remarks>
    /// <b>为什么计时由参数决定而不是由调用方事后赋值</b>：<c>FeedbackText</c> 的 setter 语义是
    /// "新文案一律撤销计时"，事后补 <c>_receiptAt = …</c> 就变成"先清再设"的两步操作——
    /// 顺序写反（真实发生过一次）的后果是回执永不自消或立刻自消，而两种都不会编译报错。
    /// 把它收进一个方法后，"武装与否"变成必填参数，漏写编译不过。
    /// </remarks>
    /// <summary>清空反馈条（<b>唯一清空入口</b>）。</summary>
    /// <remarks>
    /// 不能只 <c>FeedbackText = string.Empty</c>：那样会留下 <c>_feedbackMessage</c>，
    /// 下一次切语言时它又被渲染回屏幕（"已消失的旧回执复活"）。
    /// </remarks>
    private void ClearFeedback()
    {
        _feedbackMessage = null;
        _feedbackText = string.Empty;
        _receiptAt = null;

        OnPropertyChanged(nameof(FeedbackText));
        PushFooter();
    }

    private void SetFeedback(L10n message, bool armReceipt)
    {
        _feedbackMessage = message;
        _feedbackText = Render(message);
        _receiptAt = armReceipt ? _clock() : null;

        OnPropertyChanged(nameof(FeedbackText));
        PushFooter();
    }

    /// <summary>把待渲染文案按当前语言渲染出来（回执/状态行/模式列共用）。</summary>
    private string Render(L10n message) => LocalizedText.Format(_localizer, message.Key, message.Args);

    /// <summary>
    /// 到点清掉过期回执（由 1 s 节拍调用；独立成方法是为了让用例能直接喂未来时刻）。
    /// </summary>
    internal void ExpireReceiptFeedback(DateTimeOffset now)
    {
        if (_receiptAt is not { } at)
        {
            return;
        }

        if (now - at < TimeSpan.FromSeconds(ReceiptTtlSeconds))
        {
            return;
        }

        _receiptAt = null;
        ClearFeedback();
    }

    /// <summary>
    /// 页脚该显示什么：忙碌优先，其次是结果（中性色），两者都空才清空。
    /// </summary>
    /// <remarks>
    /// <b>为什么结果用 Info 而不是 Error</b>：这一层的文案既有"已接管"也有"应用失败"，
    /// VM 不区分语气；把"已接管"涂成红色和把失败涂成绿色一样是在撒谎。
    /// 失败的可辨识性由状态条的错误码与页面内的具体原因承担；等 M11 把文案迁到键值表后
    /// 再按 key 分档（那时才有可靠的严重度来源）。
    /// </remarks>
    private void PushFooter()
    {
        if (_footer is null)
        {
            return;
        }

        // 读现渲染的 BusyText 而不是字段：忙碌提示也要随语言变（见 _busyMessage 注释）。
        if (!string.IsNullOrEmpty(BusyText))
        {
            _footer.Show(BusyText, PageFeedbackKind.Busy);
            return;
        }

        if (!string.IsNullOrEmpty(_feedbackText))
        {
            _footer.Show(_feedbackText, PageFeedbackKind.Info);
            return;
        }

        _footer.Clear();
    }

    /// <summary>当前 CPU 温度（读不到时 <c>--</c>）。</summary>
    public string CurrentTempText
    {
        get => _currentTempText;
        private set => SetProperty(ref _currentTempText, value);
    }

    /// <summary>当前温度在曲线上的目标占空比（读不到温度时 <c>--</c>）。</summary>
    public string MappedDutyText
    {
        get => _mappedDutyText;
        private set
        {
            if (SetProperty(ref _mappedDutyText, value))
            {
                RefreshMapSummary();
            }
        }
    }

    /// <summary>
    /// 编辑器说明行（§2.4）：把"这条曲线现在对风扇意味着什么"用一句随数据变化的话说清。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 三态：有映射有实测 / 有映射无实测 / 尚未下发。数据只取
    /// <see cref="MappedDutyText"/>、<see cref="AppliedText"/>、<see cref="RpmText"/>——
    /// <b>不得</b>再写死任何温度-转速对照（U-36：硬编码串与当前曲线矛盾，用户照着调错了档）。
    /// </para>
    /// <para>
    /// 判定"有没有下发过"用 <see cref="AppliedText"/> 而不是内部百分比字段：屏幕上显示的就是它，
    /// 让文本自己当判据，就不会出现"行里说尚未下发、旁边却写着 45 %"这种自相矛盾。
    /// </para>
    /// </remarks>
    /// <remarks>
    /// <b>只读计算属性</b>：文案由 <c>(key, args)</c> 现渲染。判据是"渲染出来的就是用户看到的"，
    /// 所以不缓存字符串——缓存会让切语言后这一行停在旧语言上，而那是最难被截图验收抓到的一类缺陷。
    /// <b>不在这里取 <see cref="LocalizerHost.Current"/></b>：无 <c>Application</c> 的纯 VM 用例
    /// 一取就会装载 pack 字典并抛 <c>NotSupportedException</c>（GpuViewModel 踩过同一个坑），
    /// 因此没有注入时走 <see cref="LocalizedText.Format(string, (string, object?)[])"/> 的"返回键名"分支。
    /// </remarks>
    public string MapSummaryText => _localizer is { } localizer
        ? LocalizedText.Format(localizer, _mapSummary.Key, _mapSummary.Args)
        : LocalizedText.Format(_mapSummary.Key, _mapSummary.Args);

    /// <summary>是否处于手动控制（决定曲线区是否可见）。</summary>
    public bool IsManual
    {
        get => _isManual;
        private set
        {
            if (!SetProperty(ref _isManual, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsAutoVisible));
            OnPropertyChanged(nameof(ShowStrategyRow));
            OnPropertyChanged(nameof(ShowTakeoverButton));
            OnPropertyChanged(nameof(CanOpenEditor));

            if (!value)
            {
                // 控制权离开本应用（交还/外部接管/租约丢失）：编辑器里已经写不进任何东西，
                // 停在第二级只会让用户对着一条按不动的「应用曲线」发呆。
                OnLeftManual();
            }

            RefreshCommands();
        }
    }

    /// <summary>是否显示"接管"按钮（未接管时）。</summary>
    public bool IsAutoVisible => !_isManual;

    /// <summary>整区是否可用（数据源已接入 + 能力支持 + 非安全模式）。</summary>
    public bool IsAvailable
    {
        get => _isAvailable;
        private set
        {
            if (SetProperty(ref _isAvailable, value))
            {
                OnPropertyChanged(nameof(ShowStrategyRow));
                OnPropertyChanged(nameof(ShowTakeoverButton));
                OnPropertyChanged(nameof(ShowFanUnavailable));
                OnPropertyChanged(nameof(CanOpenEditor));
                RefreshCommands();
            }
        }
    }

    /// <summary>接管是否可点。</summary>
    public bool CanTakeover => !App.ReadOnly && IsAvailable && !IsManual && !_busy;

    /// <summary>调档/应用/交还是否可点。</summary>
    public bool CanAdjust => !App.ReadOnly && IsAvailable && IsManual && !_busy;

    // 当前生效的快捷档位（"silent"/"balanced"/"performance"；空 = 固件控制或自定义曲线）。
    // 它只驱动档位芯片的高亮：哪颗是"现在正在跑的"一眼可读，不用三颗按钮长得一模一样还得猜。
    private string _activePreset = string.Empty;

    /// <summary>当前生效的快捷档位词（空串 = 无）。</summary>
    public string ActivePreset
    {
        get => _activePreset;
        private set
        {
            if (SetProperty(ref _activePreset, value))
            {
                OnPropertyChanged(nameof(IsSilentPresetActive));
                OnPropertyChanged(nameof(IsBalancedPresetActive));
                OnPropertyChanged(nameof(IsPerformancePresetActive));
            }
        }
    }

    /// <summary>「安静」芯片是否高亮。</summary>
    public bool IsSilentPresetActive => ActivePreset == "silent";

    /// <summary>「平衡」芯片是否高亮。</summary>
    public bool IsBalancedPresetActive => ActivePreset == "balanced";

    /// <summary>「性能」芯片是否高亮。</summary>
    public bool IsPerformancePresetActive => ActivePreset == "performance";

    /// <summary>快捷档位是否可点：只要风扇可写、没有正在跑的操作。</summary>
    /// <remarks>不要求已接管——未接管时点档位会先接管（见 <see cref="SetPresetOrTakeoverAsync"/>）。</remarks>
    public bool CanPickPreset => !App.ReadOnly && IsAvailable && !_busy;

    /// <summary>曲线点是否可编辑（只在手动态：自动态下服务端会拒绝一切写）。</summary>
    public bool CanEditPoints => CanAdjust;

    /// <summary>加点是否可点：手动态且未到点数上限。</summary>
    /// <remarks>
    /// 点数上限是协议约束（<see cref="FanCurve.MaxPoints"/>），不是界面偏好：
    /// 第 9 个点发出去必然被服务端判 <c>curve:point-count</c>，所以按钮先禁用。
    /// </remarks>
    public bool CanAddPoint => CanEditPoints && CurvePoints.Count < FanCurve.MaxPoints;

    /// <summary>删点是否可点：手动态、删完仍不少于下限、且选中了一个可删的中间点。</summary>
    /// <remarks>
    /// 端点承载首末约束（首点 = 低负载锚点、末点 = 100 ℃/100 % 保护），删掉它们等于改产品规则，
    /// 所以它们即使被选中也不给删。
    /// </remarks>
    public bool CanRemovePoint => CanEditPoints
        && CurvePoints.Count > FanCurve.MinPoints
        && _selectedPoint is { IsFirst: false, IsLast: false };

    /// <summary>「编辑曲线」是否可点：可用 + 已接管。</summary>
    /// <remarks>
    /// 按钮<b>可见但灰</b>而不是消失（§1.3）：入口忽隐忽现会让用户以为功能没了，
    /// 而"灰着"是在说"现在还不能用"，两者对用户是不同的问题。
    /// </remarks>
    public bool CanOpenEditor => IsAvailable && IsManual;

    /// <summary>± 微调是否可点：手动态且真的选中了一个点。</summary>
    public bool CanNudgeSelectedPoint => CanEditPoints
        && _selectedPoint is not null
        && _selectedPointIndex >= 0
        && _selectedPointIndex < CurvePoints.Count;

    /// <summary>1 s 节拍：刷新状态、能力、探测窗口、转速与当前温度。</summary>
    /// <param name="ct">取消。</param>
    public Task RefreshAsync(CancellationToken ct = default) => RefreshCoreAsync(ct, allowReplay: true);

    internal Task ReadForTrayAsync(CancellationToken ct) => RefreshCoreAsync(ct, allowReplay: false);
    internal ControlState? ReportedOwner { get; private set; }
    internal bool TrayReady => !_refreshing && _freshWritable && ReportedOwner.HasValue &&
        (ReportedOwner == ControlState.Auto || IsManual && _fan.IsLeaseHeld);
    private bool _freshWritable;

    private async Task RefreshCoreAsync(CancellationToken ct, bool allowReplay)
    {
        if (_refreshing)
        {
            return;
        }

        _refreshing = true;
        ReportedOwner = null;
        _freshWritable = false;
        try
        {
            // 回执自消（成功回执 5 s，见 ReceiptTtlSeconds）：放在节拍最前面，
            // 让"过期"与"新消息"在同一拍里按先后顺序落地。
            ExpireReceiptFeedback(_clock());

            // 先消费租约丢失：它可能来自后台续租循环，必须在读状态之前落到界面上，
            // 否则一次"控制权已丢"会被后面（可能失败的）状态读取吞掉。
            var pendingLeaseLost = Interlocked.Exchange(ref _pendingLeaseLost, null);
            if (pendingLeaseLost is L10n leaseLostMessage)
            {
                // 租约被收走 ≠ 服务端回到 Auto：它可能被另一个实例接手。策略只能说"不知道"。
                ExitManualUnknownStrategy(leaseLostMessage);
            }

            var state = await _states.ReadAsync(ct).ConfigureAwait(true);
            if (state.Status == UiReadStatus.NotConnected)
            {
                ApplyNotConnected();
                return;
            }

            if (!state.IsOk)
            {
                ApplyUnavailable(state.Failure);
                return;
            }

            var dto = state.Value!;

            // 读到状态 = 连接在（后续任何一个分支都不再改这一格，只有 NotConnected 会把它置假）。
            IsConnected = true;
            ReportedOwner = dto.ControlState;
            IsProtected = dto.SafeMode || dto.ControlState == ControlState.Locked;
            if (IsProtected)
            {
                var reason = L10n.Of(dto.SafeMode ? "S.Fan.Status.SafeMode" : "S.Fan.Status.Locked");
                IsAvailable = false;
                _transientFailureStreak = 0;
                _capabilityChecked = false;
                if (IsEditorOpen) CloseEditor();
                if (IsManual || _channel is not null)
                    ExitManualUnknownStrategy(reason);
                ActivePreset = string.Empty;
                SetStrategy(null);
                SetMode(L10n.Of(dto.SafeMode ? "S.Error.SafeMode" : "S.Fan.Mode.Locked"));
                SetStatus(reason);
                // 锁定只禁止控制。温度和转速仍来自只读采样，不保留保护前的旧值。
                await RefreshRpmAsync(ct).ConfigureAwait(true);
                return;
            }

            SetMode(ModeMessage(dto.ControlState));
            await EnsureCapabilityAsync(ct).ConfigureAwait(true);
            if (!_capabilitySupported)
            {
                IsAvailable = false;
                _transientFailureStreak = 0;

                // 能力不支持 = 本机型根本写不了风扇：策略名同样无从谈起（不能留着上一台的结论）。
                SetStrategy(null);
                return;
            }

            // 先探测再决定可用性：无写通道是"这台机器没有可写的风扇"，不是短暂失败。
            await RefreshProbeAsync(ct).ConfigureAwait(true);

            if (_writable)
            {
                SetStatus(null);
                IsAvailable = true;
            }
            else
            {
                // 不在这里写策略：无写通道时风扇确实由固件控制，恢复块会按 IsManual 得出
                // "固件控制"；在这里先写「—」只会被同一拍的恢复块覆盖，是死写。
                SetStatus(L10n.Of("S.Fan.Status.NoWritableChannel"));
                IsAvailable = false;
                _transientFailureStreak = 0;
            }

            // 服务端已 Manual 且租约在本连接手上：认领为手动态。
            // 这条专门服务"重启后重放"——重放的前提是"服务端确实还在软件控制下"，
            // 只凭界面自己的 IsManual 会把"别人在手动控制"也当成自己的状态。
            if (!IsManual && dto.ControlState == ControlState.Manual && _fan.IsLeaseHeld)
            {
                IsManual = true;

                // 认领回来只是"控制权还在我们手上"，这一轮还没下发过任何东西：服务端跑的是
                // 重启前那一份策略。若紧接着的重放成功，ApplyCurveCoreAsync 会改成"自定义曲线（N 点）"；
                // 不写这一句则文本停在"固件控制"，与 ModeText 的"手动"自相矛盾。
                SetStrategy(ManualNoCurveStrategy);
                ShowReceipt(L10n.Of("S.Fan.Feedback.TakenOver"));
            }

            // 状态机已经不在 Manual（温度保护 / 看门狗回退）：界面必须跟着退出手动，
            // 否则用户会对着一条"显示手动、实际固件在管"的曲线继续拖。
            if (IsManual && dto.ControlState != ControlState.Manual)
            {
                ExitManual(L10n.Of("S.Fan.Feedback.ExitAutoByServer"));
            }
            else if (IsManual && !_fan.IsLeaseHeld)
            {
                // 租约丢了但服务端可能仍停在 Manual（另一个实例接手了它）："固件控制"是一个
                // 我们没有证据的结论，只能承认不知道。反馈也照此说，不能一边说"已回到固件"、
                // 一边把策略行写成破折号。
                ExitManualUnknownStrategy(L10n.Of("S.Fan.Feedback.LeaseLost"));

                // ExitManual 默认把控制状态写成"自动（固件控制）"，但这一拍读到的 dto 明说还在
                // Manual：那一行会被读成"已交还固件"，恰好与本拍的"控制权已丢失"相反。
                // 按本拍的真实状态回填（Manual → "手动"），策略行那边才由「—」表达"谁在跑不知道"。
                SetMode(ModeMessage(dto.ControlState));
            }

            // 这一拍读到了服务端状态 = 瞬态失败链断了：计数清零，并把上一拍可能降级的「—」补回来。
            // 放在状态协调之后：只有这一拍最终的"谁在管"已经确定，才知道该补成哪句话。
            _transientFailureStreak = 0;
            if (_strategyMessage is null)
            {
                SetStrategy(ResolveStrategyAfterSuccessfulRead(dto.ControlState));
            }

            await RefreshRpmAsync(ct).ConfigureAwait(true);

            // 重启后重放：只在 Manual 时做（Auto 下服务端必拒，重放只会制造一条假失败）。
            if (allowReplay && IsManual && _replayPending && _savedCurve is { } saved)
            {
                _replayPending = false;
                await ApplyCurveCoreAsync(saved, fromReplay: true, ct).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            // 切页 / 关窗的正常路径。
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 已接入的实现里抛异常 = 这一拍没取到，不能折成"未接入"。
            ApplyUnavailable(UiFailure.Raw(ex.Message));
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>接管风扇：申请租约 → 服务端进入手动 → 取回可写范围。</summary>
    /// <param name="ct">取消。</param>
    public async Task TakeoverAsync(CancellationToken ct = default)
    {
        if (!CanTakeover)
        {
            return;
        }

        SetBusy(L10n.Of("S.Fan.Busy.TakingOver"));
        try
        {
            var probe = await _fan.ProbeAsync(ct).ConfigureAwait(true);
            if (probe.Status == UiReadStatus.NotConnected)
            {
                // 顺序与 SetPreset 一致：ApplyNotConnected 会清空反馈（它描述的是"整页没接线"），
                // 先写文案再调它等于刚说一句就自己擦掉——"接管失败"必须留在屏幕上。
                ApplyNotConnected();
                SetFeedback(L10n.Of("S.Fan.Feedback.TakeoverFailedNoConnection"), armReceipt: false);
                return;
            }

            if (!probe.IsOk)
            {
                SetFeedback(ReasonFailed("S.Fan.Feedback.TakeoverFailed", probe.Failure), armReceipt: false);
                return;
            }

            var info = probe.Value!;
            ApplyRange(info.MinPercent, info.MaxPercent);

            _writable = info.IsWritable;
            if (!info.IsWritable)
            {
                IsAvailable = false;
                SetStatus(L10n.Of("S.Fan.Status.NoWritableChannel"));
                return;
            }

            var takeover = await _fan.TakeoverAsync(channel: null, ct).ConfigureAwait(true);
            if (takeover.Status == UiReadStatus.NotConnected)
            {
                ApplyNotConnected();
                SetFeedback(L10n.Of("S.Fan.Feedback.TakeoverFailedNoConnection"), armReceipt: false);
                return;
            }

            if (!takeover.IsOk)
            {
                // S2：服务端回传准入词表（missing:temps 等），映射成用户能行动的人话。
                SetFeedback(ReasonFailed("S.Fan.Feedback.TakeoverFailed", takeover.Failure), armReceipt: false);
                return;
            }

            var result = takeover.Value!;
            _channel = result.Channel;
            ApplyRange(result.MinPercent, result.MaxPercent);

            IsManual = true;
            ActivePreset = "balanced"; // 服务端 takeover 固定落平衡档（U8），芯片高亮如实跟随
            SetMode(L10n.Of("S.Fan.Mode.Manual"));

            // 接过控制权但还没下发过任何曲线：这时服务端仍按上一份策略在跑，
            // 说"手动（未应用曲线）"才让用户知道下一步该点「应用曲线」。
            SetStrategy(ManualNoCurveStrategy);
            ShowReceipt(L10n.Of("S.Fan.Feedback.TakenOver"));
        }
        catch (OperationCanceledException)
        {
            // 用户切页：保持现状。
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SetFeedback(RawReasonFailed("S.Fan.Feedback.TakeoverFailed", ex.Message), armReceipt: false);
        }
        finally
        {
            ClearBusy();
        }
    }

    /// <summary>把当前曲线下发（<c>fan.curve</c>）；成功后落盘，供下次启动重放。</summary>
    /// <param name="ct">取消。</param>
    public async Task ApplyCurveAsync(CancellationToken ct = default)
    {
        if (!CanAdjust)
        {
            return;
        }

        await ApplyCurveCoreAsync(CurrentCurvePoints(), fromReplay: false, ct).ConfigureAwait(true);
    }

    /// <summary>下发三档快捷模板（<c>fan.preset</c>）：先把模板点集套进编辑器，再交给服务端。</summary>
    /// <remarks>
    /// <para>
    /// 先套点集是为了"模板只是起点"——用户点完模板可以继续拖改，再按"应用曲线"变成自定义曲线。
    /// 服务端那一步仍走 <c>fan.preset</c>（出厂六点表在服务端，避免两套点集口径）。
    /// </para>
    /// <para>
    /// <b>失败要把编辑器还回原样</b>（B4）：点模板是一次"先改界面、再写硬件"的两段动作，
    /// 请求被拒时如果编辑器停留在模板上，屏幕会显示一条服务端从未接受的曲线——用户以为已经切过去了。
    /// 因此套模板之前先快照点集，失败就套回并重画（只回滚点集，名称与库选中项不属于这次动作）。
    /// </para>
    /// </remarks>
    /// <param name="level">档位（<c>silent</c> / <c>balanced</c> / <c>performance</c>）。</param>
    /// <param name="ct">取消。</param>
    /// <summary>快捷档位入口：未接管时先接管，再应用该档。</summary>
    /// <param name="level">协议档位词（<c>silent</c> / <c>balanced</c> / <c>performance</c>）。</param>
    /// <remarks>
    /// <b>为什么合成一个入口</b>：用户点"性能"的意图是"现在就给我性能"，不是"先去别处接管"。
    /// 旧实现把这两步拆成两颗按钮，固件态下档位灰掉，用户只能先按「接管风扇」——而它固定落平衡档，
    /// 于是想用性能档的人要多点一次并看到中间态。这里把"接管 + 应用"连成一次动作。
    /// </remarks>
    public async Task SetPresetOrTakeoverAsync(string level, CancellationToken ct = default)
    {
        if (!CanPickPreset)
        {
            return;
        }

        var newlyAcquired = !IsManual;
        if (!IsManual)
        {
            await TakeoverAsync(ct).ConfigureAwait(true);

            // 接管失败（无连接/不可写/准入拒绝）已在 TakeoverAsync 里给过反馈，这里不再补一句。
            if (!IsManual)
            {
                return;
            }
        }

        await ApplyPresetCoreAsync(level, rollbackOnFailure: newlyAcquired, ct).ConfigureAwait(true);
    }

    public Task SetPresetAsync(string level, CancellationToken ct = default) =>
        ApplyPresetCoreAsync(level, false, ct);

    private async Task ApplyPresetCoreAsync(string level, bool rollbackOnFailure, CancellationToken ct)
    {
        if (!CanAdjust)
        {
            return;
        }

        // 快照必须早于 ApplyPointsToEditor：晚一行就拍到模板自己了，回滚等于没回滚。
        var snapshot = SnapshotPoints();

        if (TemplateFor(level) is { } template)
        {
            ApplyPointsToEditor(template.Points);
        }

        SetBusy(L10n.Of("S.Fan.Busy.SwitchingPreset", ("preset", PresetNameL10n(level))));
        try
        {
            var result = await _fan.SetPresetAsync(level, ct).ConfigureAwait(true);
            if (result.Status == UiReadStatus.NotConnected)
            {
                RestoreEditorPoints(snapshot);

                // 顺序不能反：ApplyNotConnected 会把状态行清空（它描述的是"整页没接线"），
                // 先写文案再调它等于刚说一句就自己擦掉——"曲线未改动"这句必须留在屏幕上。
                ApplyNotConnected();
                SetFeedback(L10n.Of("S.Fan.Feedback.PresetFailedNoConnection"), armReceipt: false);
                return;
            }

            if (!result.IsOk)
            {
                RestoreEditorPoints(snapshot);
                SetFeedback(
                    L10n.Of("S.Fan.Feedback.PresetFailedUnsaved", ("reason", PresetFailureMessage(result.Failure))),
                    armReceipt: false);
                return;
            }

            rollbackOnFailure = false;
            var preset = result.Value!;
            ApplyPercentPair(preset.Applied, preset.Effective);

            // 预设也是一条"已下发"的曲线：映射行不能因为用户按的是档位而不是「应用曲线」
            // 就退回"曲线尚未下发"——硬件此刻确实在跑这条预设。
            _hasAppliedCurve = true;

            // 策略认"用户点的这一档"而不是回传的档位词：服务端可能把档位规范化成别的词表，
            // 一旦对不上，界面上就会出现一句谁也没点过的策略名。
            // 认不出档位时退到"手动（未应用曲线）"而不是留着旧名字：请求确实成功了，
            // 硬件已经换了策略，旧名字（可能是"安静预设"）现在是假的。
            SetStrategy(StrategyForPreset(level) ?? ManualNoCurveStrategy);

            // M9.1 P2-9：预设已经接管硬件，之前那条自定义曲线就不再代表用户的选择。
            // 不清掉的话：先存自定义 → 再选预设 → 重启时重放旧自定义曲线，把用户刚选的预设盖回去。
            // 预设的权威在服务端（不需要重放），所以这里只做"清除"，不写一条等价的曲线进存储。
            _savedCurve = null;
            _replayPending = false;
            _curveStore.Clear();
            ActivePreset = level;

            ShowReceipt(L10n.Of(
                "S.Fan.Feedback.PresetSwitched",
                ("preset", PresetNameL10n(preset.Level)),
                ("duty", SensorValueText.Number(preset.Applied, Units.Percent, 0))));
        }
        catch (OperationCanceledException)
        {
            // 切页中断 = 请求没写完：编辑器同样不能停在一条"看起来已生效"的模板上。
            RestoreEditorPoints(snapshot);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RestoreEditorPoints(snapshot);
            SetFeedback(
                L10n.Of("S.Fan.Feedback.PresetFailedUnsaved", ("reason", UiText.Sanitize(ex.Message))),
                armReceipt: false);
        }
        finally
        {
            if (rollbackOnFailure && IsManual)
            {
                try
                {
                    var undo = await _fan.ReturnToFirmwareAsync(_channel, CancellationToken.None).ConfigureAwait(true);
                    if (undo.IsOk && undo.Value!.Changed)
                    {
                        IsManual = false;
                        ActivePreset = string.Empty;
                        _channel = null;
                        SetMode(L10n.Of("S.Fan.Mode.AutoFirmware"));
                        SetStrategy(FirmwareStrategy);
                    }
                    else
                    {
                        await _fan.ReleaseLeaseAsync(CancellationToken.None).ConfigureAwait(true);
                        ApplyNotConnected();
                        SetFeedback(L10n.Of("S.Fan.Feedback.ReturnFailedNoConnection"), false);
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    ApplyNotConnected();
                    SetFeedback(RawReasonFailed("S.Fan.Feedback.ReturnFailed", ex.Message), false);
                }
            }
            ClearBusy();
        }
    }

    // `DragPoint(point, deltaXDips, deltaYDips)`（按 DIP 增量拖动）已删除（M11-B2）：
    // 产品零调用——拖拽在控件侧把 DIP 换算成绝对温度/占空比后调 `MovePoint(index, tempC, dutyPercent)`
    // （`FanPage.xaml.cs:263`），选中也由控件完成（`DutyCurveEditor.xaml.cs:488`）。
    // 留着它等于留一条"只有用例在调"的通路（B1 核查删过同类）。


    /// <summary>
    /// 移动第 <paramref name="index"/> 个点：温度按相邻点夹紧、占空比按单调性与斜率吸附。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>端点为什么不可自由移动</b>：首点温度恒 30 ℃（低负载段的最低档锚点），末点恒 100 ℃/100 %
    /// （SDS §7.4 散热保护）。允许拖动它们等于允许用户把"100 ℃ 满速"改掉。
    /// </para>
    /// <para>
    /// <b>为什么最后再整体校验一次</b>：上面的夹紧是逐条规则的局部计算，规则叠加时仍可能落到
    /// 非法组合（例如相邻点被挤到同一温度）。校验失败就<b>保持原点集不动</b>——拖动过程中
    /// 出现"点跳到远处"比"拖不动"更难理解。
    /// </para>
    /// </remarks>
    /// <param name="index">点下标。</param>
    /// <param name="tempC">目标温度（℃）。</param>
    /// <param name="dutyPercent">目标占空比（%）。</param>
    public bool MovePoint(int index, double tempC, double dutyPercent)
    {
        // 控制权不在时一律拒绝（宿主会按返回值判断"被拒"并重灌）：这是"拖动被静默打回"
        // 的最后一道门——2026-11-12 真机丢权后整条曲线手感是"完全拖不动"。
        if (index < 0 || index >= CurvePoints.Count || !CanEditPoints)
        {
            return false;
        }

        var last = CurvePoints.Count - 1;
        var previous = index > 0 ? CurvePoints[index - 1] : null;
        var next = index < last ? CurvePoints[index + 1] : null;
        var current = CurvePoints[index];

        // ① 温度：端点钉死；中间点留在两邻之间并保证至少 MinPointGapC 的间隔。
        double temp;
        if (index == 0)
        {
            temp = FanCurveGeometry.MinTempC;
        }
        else if (index == last)
        {
            temp = FanCurveGeometry.MaxTempC;
        }
        else if (Math.Abs(tempC - current.TempC) < 0.25)
        {
            // 纯竖向拖动：温度没动就必须放行。密集/贴点的温度窗口可能塌陷（lower > upper），
            // 但那只说明"横向无处可去"，与"用户想上下拖这个点"无关。窗口塌陷先于占空比判定
            // 返回 false，会被宿主当成"被拒绝"而每帧 PushPoints 打回——整个点（连带整条曲线）
            // 变成拖不动的死点（2026-11-12 真机"完全拖不动"的形态）。
            temp = current.TempC;
        }
        else
        {
            var lower = previous!.TempC + MinPointGapC;
            var upper = next!.TempC - MinPointGapC;
            if (lower > upper)
            {
                return false;
            }

            // 取整到 0.5 ℃：手指移动的精度不需要更细，整数化的温度也更容易读。
            temp = Math.Clamp(Math.Round(tempC * 2, MidpointRounding.AwayFromZero) / 2, lower, upper);
        }

        // ② 占空比可行窗口：硬件窗口 ∧ 产品地板/上限 ∧ 单调不减 ∧ 与两侧点的斜率上限。
        // 为什么必须叠硬件窗口（_minPercent/_maxPercent，来自 cap 的 30–90 这类真实范围）：
        // 只用产品常量 15/100 时，用户能在这台只支持 30–90 的机器上把点拖到 15 或 100，
        // 写下去不是被固件夹回去就是直接失败——前端允许 + 后端拒绝是最难解释的组合。
        var low = Math.Max(FanCurveGeometry.MinDuty, _minPercent);
        var high = Math.Min(FanCurveGeometry.MaxDuty, _maxPercent);
        if (previous is not null)
        {
            low = Math.Max(low, previous.DutyPercent);
            high = Math.Min(high, previous.DutyPercent + (FanCurvePresets.MaxSlopePerDegree * (temp - previous.TempC)));
        }

        if (next is not null)
        {
            high = Math.Min(high, next.DutyPercent);
            low = Math.Max(low, next.DutyPercent - (FanCurvePresets.MaxSlopePerDegree * (next.TempC - temp)));
        }

        if (low > high)
        {
            // 窗口为空：说明邻点在当前温度下无法同时满足斜率（通常因为两点被挤得太近）。
            return false;
        }

        var duty = index == last
            ? FanCurveGeometry.MaxDuty
            : Math.Clamp(Math.Round(dutyPercent), low, high);

        if (Math.Abs(temp - current.TempC) < 0.25 && Math.Abs(duty - current.DutyPercent) < 0.25)
        {
            return false;
        }

        var snapshot = SnapshotPoints();
        current.Update(index, temp, duty, last);
        NormalizeIndices();

        // ③ 整体裁决：任何一条规则被违反就回滚到拖动前（见 remarks 第 2 段）。
        if (!FanCurve.TryCreate(
                FanCurvePresets.ProductionLimits,
                FanCurvePresets.MaxSlopePerDegree,
                CurrentCurvePoints(),
                out _,
                out _))
        {
            for (var i = 0; i < CurvePoints.Count; i++)
            {
                CurvePoints[i].Update(i, snapshot[i].TempC, snapshot[i].DutyPercent, last);
            }

            return false;
        }

        RefreshCurveVisuals();
        return true;
    }

    /// <summary>在最大的温度间隙中点插入一个点（温度取中点，占空比线性插值）。</summary>
    /// <returns>是否插入成功。</returns>
    /// <remarks>
    /// 规则本身在 <see cref="FanCurveInsertion"/> 里，这里只负责"改集合 + 校验 + 重画"：
    /// 插入失败时集合必须逐点还原，界面上不能出现一条服务端没收下的曲线。
    /// </remarks>
    public bool AddPoint()
    {
        if (!CanAddPoint)
        {
            return false;
        }

        var points = CurrentCurvePoints();
        if (!FanCurveInsertion.TryFind(points, out var index, out var tempC, out var dutyPercent))
        {
            // 可见部分不足 2 ℃（插进去两侧会贴在一起），或整条曲线都挤在 30 ℃ 以下。
            // 按钮是亮的却点不动时必须说一句，否则就是"点了没反应"。
            SetFeedback(L10n.Of("S.Fan.Feedback.InsertPointNoGap"), armReceipt: false);
            return false;
        }

        var inserted = new FanCurveEditorPoint(tempC, dutyPercent);
        CurvePoints.Insert(index, inserted);

        if (!FanCurve.TryCreate(
                FanCurvePresets.ProductionLimits,
                FanCurvePresets.MaxSlopePerDegree,
                CurrentCurvePoints(),
                out _,
                out _))
        {
            CurvePoints.RemoveAt(index);
            SetFeedback(L10n.Of("S.Fan.Feedback.InsertPointNoRoom"), armReceipt: false);
            return false;
        }

        NormalizeIndices();

        // 上一次"加点失败…"必须在这里收掉：它描述的是上一次动作，挂在屏幕上会被当成这次的结果。
        ClearFeedback();

        // 插入后选中新点：加点的下一步几乎总是"把它调到想要的位置"，
        // 清空选中会让每个新点都多一次点击（2026-11-11 裁决，恢复 2026-11-06 的交互）。
        // 误触风险由 8 DIP 拖动阈值与 NumericPad 的二次确认承担，不靠"清空选中"。
        SelectPoint(inserted);
        RefreshCurveVisuals();
        RefreshCommands();
        return true;
    }

    /// <summary>删掉当前<b>选中的</b>中间点（端点承载首/末约束，不可删）。</summary>
    /// <returns>是否删除成功。</returns>
    public bool RemovePoint()
    {
        if (!CanRemovePoint || _selectedPoint is not { } target)
        {
            return false;
        }

        var index = CurvePoints.IndexOf(target);
        if (index <= 0 || index >= CurvePoints.Count - 1)
        {
            return false;
        }

        CurvePoints.RemoveAt(index);
        if (!FanCurve.TryCreate(
                FanCurvePresets.ProductionLimits,
                FanCurvePresets.MaxSlopePerDegree,
                CurrentCurvePoints(),
                out _,
                out _))
        {
            // 删点后不再合法（跨过去的那一段斜率变大）——撤销删除而不是留下一份非法曲线。
            // 不提示：曲线没变，"删不掉"本身就是答案；多说一句反而像出了故障。
            CurvePoints.Insert(index, target);
            NormalizeIndices();
            RefreshCurveVisuals();
            return false;
        }

        // 选中的那个对象已经不在集合里了：不清会把 SelectedPoint 留成一个孤儿，
        // 界面上既看不到高亮，删点按钮又可能因为 IsFirst/IsLast 还停在旧值而误判。
        SelectPoint(null);
        NormalizeIndices();
        RefreshCurveVisuals();
        RefreshCommands();
        return true;
    }

    /// <summary>选中（或取消选中）一个曲线点：同步高亮标记与按钮可用性。</summary>
    /// <param name="point">要选中的点；<c>null</c> = 清空选中。</param>
    public void SelectPoint(FanCurveEditorPoint? point)
    {
        if (ReferenceEquals(_selectedPoint, point))
        {
            return;
        }

        // 自动态下服务端会拒绝一切写：允许选中只会让高亮环跟着手指走、而曲线一动不动，
        // 用户会以为"拖不动是坏了"。清空选中（null）不受限——退出编辑时视图必须能收掉旧高亮。
        if (point is not null && !CanEditPoints)
        {
            return;
        }

        // 不在集合里的点不认：载入配置/复原点集之后，视图可能还握着旧对象的引用，
        // 收下它会让"删除点"去找一个已经不在画布上的点。
        if (point is not null && CurvePoints.IndexOf(point) < 0)
        {
            return;
        }

        if (_selectedPoint is { } previous)
        {
            previous.SetSelected(false);
        }

        _selectedPoint = point;
        point?.SetSelected(true);
        OnPropertyChanged(nameof(SelectedPoint));

        // 下标跟着对象走（含 null → -1）。同步必须成对发生：只通知 SelectedPoint 的话，
        // NumericPad 会继续指着"上一个第 3 点"，而画布上高亮的已经是另一个。
        SyncSelectedPointIndex();
        RefreshCommands();
    }

    // ------------------------------------------------------------ 两级视图（§2.1）

    /// <summary>是否停在第二级（曲线编辑器）；默认停在主页。</summary>
    /// <remarks>
    /// <b>为什么"哪一级"是视图模型的状态而不是视图里两个 <c>Grid</c> 的可见性</b>：
    /// 交还固件 / 租约丢失会<b>强制</b>回到主页，而那个判定发生在 1 s 节拍的刷新里
    /// （视图根本收不到通知）。状态在这里，视图只负责照着画。
    /// </remarks>
    public bool IsEditorOpen
    {
        get => _isEditorOpen;
        private set => SetProperty(ref _isEditorOpen, value);
    }

    /// <summary>未保存守卫的三选一确认条是否展开（L2，就地，不弹窗）。</summary>
    public bool IsBackConfirmOpen
    {
        get => _isBackConfirmOpen;
        private set => SetProperty(ref _isBackConfirmOpen, value);
    }

    /// <summary>进入编辑器：记下进入时的点集，清空选中。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么进入时快照点集</b>：未选中任何配置时，"放弃改动"没有库里的那一版可比
    /// （<see cref="RevertProfile"/> 会直接返回）。没有快照就只能把用户的改动留在屏幕上，
    /// 而确认条上的「放弃改动」会变成一句空话。
    /// </para>
    /// <para>
    /// <b>为什么默认清空选中</b>：§2.1「默认 SelectedPointIndex = -1」——刚进来就有一个高亮点，
    /// 会让「删除点」一上来就是可点的，而用户在这一轮里还没选过任何东西。
    /// </para>
    /// </remarks>
    public void OpenEditor()
    {
        if (!CanOpenEditor)
        {
            return;
        }

        CaptureEditorBaseline();
        SelectPoint(null);
        IsBackConfirmOpen = false;
        IsEditorOpen = true;
    }

    /// <summary>页头「返回」：没有会丢的改动就直接退，有就先展开确认条（不改变点集）。</summary>
    /// <remarks>
    /// 判据是 <see cref="HasUnsavedEdits"/> 而不是 <see cref="IsProfileDirty"/>：没选中配置时
    /// 后者恒为 false，确认条永远不会弹，用户改完曲线点「返回」就等于默默丢掉改动。
    /// </remarks>
    public void RequestBack()
    {
        if (!IsEditorOpen)
        {
            return;
        }

        if (!HasUnsavedEdits)
        {
            CloseEditor();
            return;
        }

        IsBackConfirmOpen = true;
    }

    /// <summary>确认条：保存并返回（<b>真的写盘成功</b>才返回）。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么用 <see cref="SaveProfileCore"/> 的返回值而不是回头再看一次脏标记</b>：
    /// 脏标记判的是"与选中配置不同"，未选中配置时它<b>恒为 false</b>——于是保存被拒
    /// （名称非法 / 重名 / 库满 / 写盘失败）也会照样关掉编辑器，用户的改动直接消失。
    /// 返回值只认"存储层确实收下了这一条"，四个失败分支一个都绕不过去。
    /// </para>
    /// <para>
    /// 失败时停在编辑器并保留确认条：点集与脏标记一个字不动，用户接着改或换名字都行。
    /// </para>
    /// </remarks>
    public void ConfirmSaveAndBack()
    {
        if (!SaveProfileCore(forceNew: false))
        {
            return;
        }

        CloseEditor();
    }

    /// <summary>确认条：放弃改动并返回（有选中配置时走「还原」，否则回基线快照）。</summary>
    public void ConfirmDiscardAndBack()
    {
        if (_selectedProfile is not null)
        {
            RevertProfile();
        }
        else
        {
            RestoreEditorBaseline();
        }

        CloseEditor();
    }

    /// <summary>确认条：继续编辑（只关确认条，点集与脏标记都不动）。</summary>
    public void CancelBack() => IsBackConfirmOpen = false;

    /// <summary>退出第二级：收掉确认条、重命名态与选中点。</summary>
    /// <remarks>
    /// 抽屉一起关：它挂在编辑器上，编辑器没了还留一个浮层等于把用户留在一个已不存在的语境里。
    /// 关闭动作本身<b>不碰</b>点集与名称草稿（§3：关闭不丢草稿）。
    /// </remarks>
    private void CloseEditor()
    {
        IsBackConfirmOpen = false;
        CancelRename();
        IsProfilesOpen = false;
        SelectPoint(null);
        IsEditorOpen = false;
    }

    /// <summary>控制权离开本应用时的收尾：强制回主页 + 只说一次原因。</summary>
    private void OnLeftManual()
    {
        var wasEditing = IsEditorOpen;
        CloseEditor();

        // 只在"确实是从编辑器里被踢出来"时提示：平时（没进编辑器）退出由 ExitManual 自己的
        // 一句话说明，再追加一句"已退出曲线编辑"会变成用户没做过的动作。
        // 也天然只触发一次：IsManual 的 setter 只在 true→false 那一下进这里。
        if (wasEditing)
        {
            // 单句说全（用户 2026-11-12："底部还是有多重说明，只留一个"）：
            // 退出原因 + 改动去向，接成一句；不再并列"已退出曲线编辑：控制权已不在本应用…"
            // 那种与前半句原因重复的第二句。
            // 语序交给字典：中文"{reason}，曲线改动未保存"、英文"{reason}; curve changes are not saved"。
            // 用后缀常量只能拼出中文语序——英文得把"改动未保存"放前面或改写，拼不出来。
            SetFeedback(
                _lastExitFeedback is { } reason
                    ? L10n.Of("S.Fan.Feedback.ExitWithUnsaved", ("reason", reason))
                    : L10n.Of("S.Fan.Feedback.UnsavedChanges"),
                // 主动交还仍按回执处理（5 s 自消），被迫丢权保持常驻。
                armReceipt: _lastExitReceipt);
        }
    }

    /// <summary>拍一份"当前编辑器状态"作为未保存判定的基线。</summary>
    /// <remarks>
    /// 四个调用点各对应一条"现在起算没改动"的事实：刚进编辑器、刚保存成功、刚载入配置、
    /// 刚还原。少任何一处，用户都会在其实没有改动的时候被拦住一次（或者相反——真有改动却不拦）。
    /// </remarks>
    private void CaptureEditorBaseline()
    {
        _editorBaselinePoints = SnapshotPoints();
        _editorBaselineProfileName = ProfileName;
        OnPropertyChanged(nameof(HasUnsavedEdits));
    }

    /// <summary>回到基线快照的点集与名称（未选中配置时的"放弃改动"）。</summary>
    private void RestoreEditorBaseline()
    {
        if (_editorBaselinePoints is { } points)
        {
            ApplyPointsToEditor(points);
        }

        ProfileName = _editorBaselineProfileName;
        RefreshProfileDirty();
    }

    // ------------------------------------------------------------ 选中点的精确输入（§2.2 / §2.3）

    /// <summary>把选中点的占空比挪 <paramref name="deltaPercent"/> 个百分点（1 % 一步）。</summary>
    /// <param name="deltaPercent">增量（+1 / −1）。</param>
    /// <returns>点是否真的动了（到边界时不动，返回 false）。</returns>
    /// <remarks>
    /// <para>
    /// <b>为什么不直接改点、而要绕 <see cref="MovePoint"/></b>：单调不减、斜率上限、硬件可写窗口
    /// 三条约束都在那里。绕过去就会出现"界面上能拖到 12 %、发出去必被拒"的第二套合法域。
    /// </para>
    /// <para>
    /// <b>为什么先按 15–100 钳一次</b>：步进到边界时应当停住而不是"整段跳回窗口内"。
    /// 这一步只是把目标值收到产品域，真正的裁决仍由 <see cref="MovePoint"/> 做（可能更紧）。
    /// </para>
    /// </remarks>
    public bool NudgeSelectedPoint(int deltaPercent)
    {
        if (!CanNudgeSelectedPoint)
        {
            return false;
        }

        var point = CurvePoints[_selectedPointIndex];
        var target = Math.Clamp(
            point.DutyPercent + deltaPercent,
            FanCurveGeometry.MinDuty,
            FanCurveGeometry.MaxDuty);
        return MovePoint(_selectedPointIndex, point.TempC, target);
    }

    /// <summary>把选中点的占空比设为精确值（NumericPad 提交用）。</summary>
    /// <param name="duty">目标占空比（%）。</param>
    /// <returns>是否真的改了；无选中 / 非有限值 / 被约束挡住都返回 false 且<b>不改点集</b>。</returns>
    /// <remarks>
    /// <b>为什么非法值返回 false 而不是抛</b>：调用方是数字键盘的确认键，它要做的是"没改成，
    /// 就保持原值并让焦点留在标签上"。抛异常会把一次输入错误变成一次崩溃。
    /// </remarks>
    public bool SetSelectedPointDuty(double duty)
    {
        if (!CanNudgeSelectedPoint || !double.IsFinite(duty))
        {
            return false;
        }

        var point = CurvePoints[_selectedPointIndex];
        var target = Math.Clamp(duty, FanCurveGeometry.MinDuty, FanCurveGeometry.MaxDuty);
        return MovePoint(_selectedPointIndex, point.TempC, target);
    }

    // ------------------------------------------------------------ 配置抽屉（§3）

    /// <summary>配置抽屉是否展开。</summary>
    /// <remarks>
    /// <b>为什么是 private set</b>：抽屉在壳层，开关由 <c>MainWindow.OnFanPropertyChanged</c> 单向推送。
    /// 不用 XAML 双向绑定：只读属性上的 TwoWay 会在附加时抛，而 OneWay 会被
    /// <see cref="Views.Controls.Drawer"/> 关闭时的那次 <c>SetValue</c> 摘掉（关一次就再也打不开）；
    /// 实测把 setter 放开、改 TwoWay 后绑定在该控件上仍不生效（用例 <c>配置抽屉…</c> 当场变红）。
    /// </remarks>
    public bool IsProfilesOpen
    {
        get => _isProfilesOpen;
        private set => SetProperty(ref _isProfilesOpen, value);
    }

    /// <summary>是否处于行内重命名态（输入框 + 确定/取消）。</summary>
    public bool IsRenamingProfile
    {
        get => _isRenamingProfile;
        private set
        {
            if (SetProperty(ref _isRenamingProfile, value))
            {
                RefreshCommands();
            }
        }
    }

    /// <summary>重命名输入框的草稿（不参与 <see cref="ProfileName"/> 的脏判定）。</summary>
    /// <remarks>
    /// <b>为什么不直接改 <see cref="ProfileName"/></b>：那只框是"保存/另存为"的名称来源，
    /// 边打字边改会立刻把编辑器标成脏；重命名是另一件事——它改的是库里已有条目，
    /// 未提交前不该影响曲线草稿的状态。
    /// </remarks>
    public string RenameDraft
    {
        get => _renameDraft;
        set => SetProperty(ref _renameDraft, value ?? string.Empty);
    }

    /// <summary>重命名按钮是否可点（有选中项才谈得上改名）。</summary>
    public bool CanBeginRename => CanAdjust && _selectedProfile is not null;

    /// <summary>打开抽屉：只开面板，不动点集与脏标记。</summary>
    public void OpenProfiles() => IsProfilesOpen = true;

    /// <summary>关闭抽屉：不丢草稿、不改点集，只收掉重命名态。</summary>
    public void CloseProfiles()
    {
        IsProfilesOpen = false;
        CancelRename();
    }

    /// <summary>进入重命名态，草稿取当前名称。</summary>
    public void BeginRename()
    {
        if (!CanBeginRename || _selectedProfile is not { } target)
        {
            return;
        }

        RenameDraft = target.Name;
        IsRenamingProfile = true;
    }

    /// <summary>
    /// 提交重命名：校验 → 存储层 <c>Save(entry with new name)</c> → 换列表项。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>失败为什么保持重命名态</b>：重名 / 超长 / 非法字符都是"改一下就能成功"的输入问题。
    /// 退出编辑态等于让用户重新点一次「重命名」，还得重新输一遍名字——把成本加在错误路径上。
    /// </para>
    /// <para>
    /// <b>为什么不走 <see cref="SelectedProfile"/> 的 setter</b>：那个 setter 会把库里的点集
    /// <b>塞回</b>编辑器。改名时若编辑器里有未保存的改动，那一步会静默吞掉它们——
    /// 而用户只是改了个名字。这里只换选中实例，点集与脏标记原地不动。
    /// </para>
    /// </remarks>
    public void CommitRename()
    {
        if (!IsRenamingProfile)
        {
            return;
        }

        if (_selectedProfile is not { } target)
        {
            IsRenamingProfile = false;
            return;
        }

        if (!FanCurveProfileRules.TryNormalizeName(RenameDraft, out var name, out var nameIssue))
        {
            SetProfileStatus((nameIssue ?? ProfileIssue.Of("S.Fan.Profile.NameInvalid")).ToL10n());
            return;
        }

        if (string.Equals(name, target.Name, StringComparison.Ordinal))
        {
            // 名字没变 = 用户其实是想取消：不写盘，也不报错（凭空一条"已重命名"是假消息）。
            CancelRename();
            return;
        }

        var draft = target with { Name = name, UpdatedAt = DateTimeOffset.Now };
        FanCurveProfileWriteResult result;
        try
        {
            // 重名/超长的最终裁决在存储层：它读的是磁盘上的真实条目，界面里的列表可能落后于
            // 别的进程（或同一进程里刚被删掉的条目）。先信存储，再把结果搬回界面。
            result = _profileStore.Save(draft);
        }
        catch (FanCurveProfileRejectedException ex)
        {
            // 校验结论是"键 + 参数"，按当前语言渲染——直接把 ex.Message（键名）上屏是最糟的结果。
            SetProfileStatus(ex.Issue.ToL10n());
            return;
        }
        catch (ArgumentException ex)
        {
            // 其它 ArgumentException（不该出现）：宁可显示原文，也不吞成一句"失败了"。
            SetProfileStatus(L10n.Of("S.Fan.Profile.RejectedRaw", ("detail", ex.Message)));
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UiLog.Write("fan.profiles", "重命名失败：" + ex.GetType().Name); // i18n:ignore 仅诊断日志，不进界面文案账
            SetProfileStatus(L10n.Of("S.Fan.Profile.RenameFailed"));
            return;
        }

        if (!result.IsSaved)
        {
            // 写盘没成功时列表项与选中项都没换名（下面几行根本走不到），所以只能说"未改名"：
            // 旧文案"本次仅本页有效"是在断言界面已经改了名，与事实相反。
            var notRenamed = result.Status == FanCurveProfileWriteStatus.LibraryUnreadable
                ? L10n.Of("S.Fan.Profile.LibraryUnreadableRename")
                : L10n.Of("S.Fan.Profile.WriteFailedRename");

            // 页脚与抽屉说同一件事：编辑器页看不到抽屉。
            SetProfileStatus(notRenamed);
            SetFeedback(notRenamed, armReceipt: false);
            return;
        }

        var saved = result.Entry ?? draft;
        var index = IndexOfProfile(saved.Id);
        if (index >= 0)
        {
            Profiles[index] = saved;
        }

        ReplaceSelectedProfile(saved);
        ProfileName = saved.Name;
        RenameDraft = saved.Name;
        IsRenamingProfile = false;
        SetProfileStatus(L10n.Of("S.Fan.Profile.Renamed", ("name", saved.Name)));
    }

    /// <summary>取消重命名：退出编辑态，名称不变。</summary>
    public void CancelRename()
    {
        RenameDraft = _selectedProfile?.Name ?? string.Empty;
        IsRenamingProfile = false;
    }

    /// <summary>把当前点集存成新配置（名称默认「配置 N」），成功后选中并进入重命名态。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么存完立刻进重命名态</b>：默认名只是"占个位"。用户点「新建配置」几乎总是为了
    /// 马上给它起个有意义的名字；让他再去抽屉里找一次「重命名」，是两次点击换零个信息。
    /// </para>
    /// <para>
    /// <b>为什么先校验点集</b>：存储层同样会拒，但它抛的是 <see cref="ArgumentException"/>；
    /// 先判一次能把"这条曲线本身不合法"和"库满了/重名了"分开说，用户才知道该改曲线还是删配置。
    /// </para>
    /// </remarks>
    public void NewProfile()
    {
        if (!CanAdjust)
        {
            return;
        }

        if (Profiles.Count >= FanCurveProfileLibrary.MaxProfiles)
        {
            SetProfileStatus(L10n.Of("S.Fan.Profile.LibraryFull", ("max", FanCurveProfileLibrary.MaxProfiles)));
            return;
        }

        var points = CurrentCurvePoints();
        if (!FanCurveProfileRules.TryValidatePoints(points, out var pointIssue))
        {
            SetProfileStatus((pointIssue ?? ProfileIssue.Of("S.Fan.Profile.CurveInvalidGeneric")).ToL10n());
            return;
        }

        var now = DateTimeOffset.Now;
        var draft = new FanCurveProfileEntry(Guid.NewGuid().ToString("D"), NextProfileName(), points, now, now);

        FanCurveProfileWriteResult result;
        try
        {
            result = _profileStore.Save(draft);
        }
        catch (FanCurveProfileRejectedException ex)
        {
            SetProfileStatus(ex.Issue.ToL10n());
            return;
        }
        catch (ArgumentException ex)
        {
            SetProfileStatus(L10n.Of("S.Fan.Profile.RejectedRaw", ("detail", ex.Message)));
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UiLog.Write("fan.profiles", "新建配置失败：" + ex.GetType().Name); // i18n:ignore 仅诊断日志，不进界面文案账
            SetProfileStatus(L10n.Of("S.Fan.Profile.SaveFailed"));
            return;
        }

        if (!result.IsSaved && result.Status == FanCurveProfileWriteStatus.LibraryUnreadable)
        {
            SetProfileStatus(L10n.Of("S.Fan.Profile.LibraryUnreadableSave"));
            return;
        }

        var saved = result.Entry ?? draft;
        Profiles.Add(saved);

        // 点集刚落库、与编辑器一致：走 setter 载入一次不会丢任何东西（也不用绕过脏保护）。
        _suppressProfileGuard = true;
        try
        {
            SelectedProfile = saved;
        }
        finally
        {
            _suppressProfileGuard = false;
        }

        IsProfilesOpen = true;
        RenameDraft = saved.Name;
        IsRenamingProfile = true;
        SetProfileStatus(result.IsSaved
            ? L10n.Of("S.Fan.Profile.Created", ("name", saved.Name))
            : L10n.Of("S.Fan.Profile.WriteFailedPageOnly"));
        RefreshCommands();
    }

    /// <summary>下一个默认名「配置 N」（N = 现有数 + 1，重名则往后顺延）。</summary>
    /// <remarks>
    /// 顺延是因为删掉中间某条之后"现有数 + 1"可能撞上仍在库里的名字（删了「配置 2」还剩
    /// 「配置 3」时，数量仍是 2 → 又生成「配置 3」）。撞名会被存储层拒，那是一次用户无法理解
    /// 的失败——"我明明只是点了新建"。
    /// </remarks>
    private string NextProfileName()
    {
        var start = Profiles.Count + 1;
        for (var n = start; n <= start + FanCurveProfileLibrary.MaxProfiles; n++)
        {
            // 默认名会落库（成为用户数据），但生成这一刻应当用界面语言：中文界面给「配置 3」、
            // 英文界面给「Profile 3」。落库后即固定（用户可以改名，切语言不会追溯修改已存名字）。
            var candidate = Render(L10n.Of("S.Fan.Profile.DefaultName", ("index", n)));
            if (!Profiles.Any(entry => string.Equals(entry.Name, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                return candidate;
            }
        }

        // 理论上到不了（库最多 20 条，而上面扫了 21 个候选名）：兜底给一个必然可用的名字，
        // 不在这里抛——"新建配置"失败成异常比名字难看严重得多。
        return LocalizedText.Format("S.Fan.ProfileFallbackName", ("index", Guid.NewGuid().ToString("N")));
    }

    /// <summary>只替换选中实例（不把库里的点集塞回编辑器）。</summary>
    private void ReplaceSelectedProfile(FanCurveProfileEntry entry)
    {
        _selectedProfile = entry;
        OnPropertyChanged(nameof(SelectedProfile));

        // 脏标记的说明文字里嵌着配置名：即使脏/不脏的结论没变，名字也可能变了。
        RefreshProfileDirty();
        RefreshCommands();
    }

    // ------------------------------------------------------------ 派生文本（映射行 / 双路转速）

    /// <summary>
    /// 映射行取词：有 WPF 宿主时走字典键，没有（纯逻辑用例）时回落到中文常量。
    /// </summary>
    /// <remarks>
    /// <b>为什么用 <c>Application.Current</c> 判据而不是 try/catch</b>：字典是 pack 资源，
    /// 装载依赖 WPF 宿主与 STA；纯 VM 用例没有宿主，强行取会把"文案"变成"环境依赖"。
    /// 有宿主时取键（英文界面才对得上），没宿主时用同一句话的中文回落（断言仍然可读）。
    /// </remarks>
    /// <summary>按 §2.4 的三态重算说明行。</summary>
    /// <remarks>
    /// <para>
    /// 三态：有映射有实测 / 有映射无实测 / 尚未下发。数据只取
    /// <see cref="MappedDutyText"/>、<see cref="AppliedText"/>、<see cref="RpmText"/>——
    /// <b>不得</b>再写死任何温度-转速对照（U-36：硬编码串与当前曲线矛盾，用户照着调错了档）。
    /// </para>
    /// <para>
    /// <b>百分比优先取"已下发"的占空比</b>：这一行说的是"硬件现在跑多少"，不是"编辑器里画的那条
    /// 曲线在该温度会给出多少"。两者只在刚拖完点、还没点「应用曲线」时不同，而那时用户正需要
    /// 知道"屏幕上的曲线还没生效"。只有服务端连百分比都没回传时，才退回曲线在当前温度的映射。
    /// </para>
    /// <para>
    /// <b>为什么不能再拼"当前 读取中… → 实测"</b>（P2-1）：占空比没有值的时候说"当前"是自相矛盾的。
    /// 占空比缺失就直说"曲线尚未下发"；温度缺失但有实测时只报实测转速——那半句话我们确实知道。
    /// </para>
    /// </remarks>
    private void RefreshMapSummary()
    {
        // ① 本轮会话从未成功下发过曲线：这一行只说明"还没有曲线在生效"。
        if (!_hasAppliedCurve)
        {
            SetMapSummary("S.Fan.Map.Idle");
            return;
        }

        // ② 百分比：已下发值优先（"硬件现在跑的"），没有再用曲线在当前温度的映射。
        // 读回也是"现在跑的"，且它与「实际生效 40 %」那一行同源：只认下发值的话，
        // 服务端只回读回值时这里会显示曲线映射的 30 %，与旁边那行自相矛盾。
        var dutyText = _appliedPercent is not null ? _appliedText
            : _readbackPercent is not null ? _readbackText
            : _currentTempC is not null ? _mappedDutyText
            : null;

        // 转速"读不到"有两种形态：通道根本没报（`--`）与本拍还没读到（读取中…）。
        // 两者对用户都是"现在没有实测值"，落进同一句。
        // 判据是"有没有一路读到值"，不是"整串像不像 --"：
        // 通道在但值为 null 时 Compose 渲染 "CPU 风扇 --"，按整串比会被当成有读数。
        var hasRpm = HasRpmReading;

        if (dutyText is null)
        {
            // 温度与下发值都缺：说不出"当前多少 %"，但转速仍然是可读的事实，只说它。
            if (hasRpm)
            {
                SetMapSummary("S.Fan.Map.MeasuredOnly", ("measured", RpmText));
            }
            else
            {
                SetMapSummary("S.Fan.Map.Idle");
            }

            return;
        }

        if (hasRpm)
        {
            SetMapSummary("S.Fan.Map.WithRpm", ("current", dutyText), ("measured", RpmText));
        }
        else
        {
            SetMapSummary("S.Fan.Map.NoRpm", ("current", dutyText));
        }
    }

    /// <summary>记下映射行的键与参数，并通知界面重取文案。</summary>
    /// <param name="key">字典键。</param>
    /// <param name="args">命名占位参数。</param>
    /// <remarks>
    /// <b>通知是无条件的</b>：文案由 <see cref="MapSummaryText"/> 现渲染，只改 <c>(key,args)</c>
    /// 而不发通知，绑定就停在旧文案上——而"直读属性"的用例照样绿。所以通知放在这里，不在属性里。
    /// </remarks>
    private void SetMapSummary(string key, params (string Name, object? Value)[] args)
    {
        _mapSummary = (key, args);
        OnPropertyChanged(nameof(MapSummaryText));
    }

    /// <summary>语言已切换：重发本页 push 文案的通知（由壳层在切语言后调用）。</summary>
    /// <remarks>
    /// <b>为什么由壳层调用而不是在 VM 里订阅 <c>LanguageChanged</c></b>：VM 的生存期由壳层管，
    /// 用例里大量 VM 不 Dispose；订阅进程级单例会让它们永远挂在事件上（跨用例串味 + 泄漏）。
    /// 壳层调用是显式的单向依赖，也便于 B 批按同一入口扩展其余 push 字段。
    /// </remarks>
    public void OnLanguageChanged()
    {
        // 这几个属性都是"存键 + 现渲染"的只读计算属性：字典换了它们自己就变了，
        // **但绑定不会自己去问**，必须逐个重发通知。
        // 上一版把这四条加到了 SetMapSummary 里（那里只该管映射行）：刷新拍会顺带发，
        // 所以映射行看起来正常，而切语言那一刻根本没通知——状态行、模式列、策略行全部停在旧语言。
        // 抓到它的是绑定级用例（直读属性的用例对此永远绿）。
        // 顺序有讲究：RpmText 是"通道数据 + 当前语言"的计算属性，映射行的 measured 参数取自它。
        // 先通知 RpmText（值已随语言变），再重跑映射行，否则映射行拿到的是上一轮拼好的串。
        OnPropertyChanged(nameof(RpmText));
        RefreshMapSummary();
        OnPropertyChanged(nameof(MapSummaryText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(ModeText));
        OnPropertyChanged(nameof(StrategyText));
        // 配置库状态行（FanProfilesDrawer 里的绑定）：校验结论是键，切语言要重取。
        OnPropertyChanged(nameof(ProfileStatusText));

        // 页脚两个槽位（忙碌优先、其次回执）此刻都可能正显示旧语言，统一按当前语言重算一次。
        // 三条纪律（M11-B1 审核）：① 不碰 _receiptAt（否则 5 s 自消被重置成常驻）；
        // ② 不走 FeedbackText 的 setter（会清掉 _feedbackMessage）；③ 必须 PushFooter——
        // 页脚读的是字段/现渲染属性，不重推的话 vm 上的文本变了、用户看到的那一行不变。
        if (_feedbackMessage is { } message)
        {
            _feedbackText = Render(message);
            OnPropertyChanged(nameof(FeedbackText));
        }

        if (_busyMessage is not null)
        {
            OnPropertyChanged(nameof(BusyText));
        }

        // 无条件重推：PushFooter 自己按"忙碌 → 回执 → 清空"的优先级决定显示什么。
        // 写成"只有回执非空才重推"会让忙碌期间的英文提示一直等到操作结束才生效。
        PushFooter();
    }

    /// <summary>把本拍快照里的两路转速落到界面上（"有没有这一路"与"有没有读数"分开）。</summary>
    /// <param name="snapshot">本拍快照；<c>null</c> = 这一拍没读到（只收回读数，不改 presence）。</param>
    /// <remarks>
    /// <para>
    /// <b>为什么 <c>null</c> 时不动 presence</b>：断连 / 单拍失败时这一帧根本没问到硬件，
    /// 把卡片一起收掉等于把"没读到"说成"没装风扇"——用户会去查硬件，而该查的是连接。
    /// 读数由 <see cref="ShowFanUnavailable"/> 与 <c>--</c> 表达。
    /// </para>
    /// <para>
    /// <b>为什么非 370 通道（0/1）也算"有风扇"</b>：通道号不是固件契约
    /// （见 <see cref="FanReadings.ResolveChannels"/>），只认 2/3 会让换机型的机器永远显示
    /// "未检测到风扇"，而它明明报了转速。兜底按出现顺序取前两路，与总览页同一口径；
    /// 它只回答"有没有这一路"，不编造第三路。
    /// </para>
    /// </remarks>
    private void ApplyFanChannels(SensorSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            CpuFanRpmText = SensorValueText.Missing;
            SystemFanRpmText = SensorValueText.Missing;
            return;
        }

        // 出现过的通道（与有没有数值无关）：它才是"这台机器有没有这一路风扇"的证据。
        var present = snapshot.Indexed(SensorIds.FanRpmPrefix);

        int? cpuChannel = present.Any(channel => channel.Index == CpuFanChannel) ? CpuFanChannel : null;
        int? systemChannel = present.Any(channel => channel.Index == SystemFanChannel) ? SystemFanChannel : null;

        if (cpuChannel is null && systemChannel is null && present.Count > 0)
        {
            cpuChannel = present[0].Index;
            systemChannel = present.Count > 1 ? present[1].Index : null;
        }

        HasCpuFan = cpuChannel is not null;
        HasSystemFan = systemChannel is not null;
        CpuFanRpmText = SensorValueText.Number(RpmOf(snapshot, cpuChannel), Units.Rpm, 0);
        SystemFanRpmText = SensorValueText.Number(RpmOf(snapshot, systemChannel), Units.Rpm, 0);
    }

    /// <summary>某个通道的转速（通道没解析出来 = 没有这一路，不是 0 RPM）。</summary>
    private static double? RpmOf(SensorSnapshot snapshot, int? channel) => channel is { } value
        ? FanReadings.ChannelRpm(snapshot, value)
        : null;

    /// <summary>把选中下标重新对齐到选中对象（增删点后集合平移，下标必须跟着走）。</summary>
    private void SyncSelectedPointIndex()
    {
        var index = _selectedPoint is null ? -1 : CurvePoints.IndexOf(_selectedPoint);
        if (index == _selectedPointIndex)
        {
            return;
        }

        _selectedPointIndex = index;
        OnPropertyChanged(nameof(SelectedPointIndex));
        RefreshCommands();
    }

    /// <summary>构造时把配置库装进列表（失败就空库，不挡页面）。</summary>
    private void LoadProfiles()
    {
        try
        {
            var library = _profileStore.Read();
            foreach (var entry in library.Entries)
            {
                Profiles.Add(entry);
            }

            if (library.SkippedEntries > 0)
            {
                // 明确说出"少了几条"，否则用户只会觉得"我存的东西不见了"。
                SetProfileStatus(L10n.Of("S.Fan.Profile.SkippedEntries", ("count", library.SkippedEntries)));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 库读不出来是"少了一个可选菜单"，风扇页本身仍然可用；
            // 让构造抛出去会把整页变成"风扇控制坏了"，代价与收益不成比例。
            UiLog.Write("fan.profiles", "配置库加载失败：" + ex.GetType().Name); // i18n:ignore 仅诊断日志，不进界面文案账
        }
    }

    /// <summary>保存当前曲线到配置库（覆盖选中项；未选中时等同另存为）。</summary>
    /// <remarks>
    /// <b>为什么在视图模型里先校验再交给存储</b>：存储是持久化边界，它必须自带校验（文件可被手改）；
    /// 但用户更需要"改哪一条曲线"级别的解释，所以先用与下发同一道判据拦一次，
    /// 失败原因直接进状态行，不必先写一遍文件再被拒。
    /// </remarks>
    public void SaveProfile() => SaveProfileCore(forceNew: false);

    /// <summary>用名称输入框另存一份新配置（不覆盖选中项）。</summary>
    public void SaveProfileAs() => SaveProfileCore(forceNew: true);

    /// <summary>
    /// 保存的实现：<b>真的写盘且校验通过</b>才返回 <c>true</c>。
    /// </summary>
    /// <returns>存储层确实收下了这一条（<see cref="FanCurveProfileWriteResult.IsSaved"/>）。</returns>
    /// <remarks>
    /// <para>
    /// <b>返回值为什么必须来自存储结果</b>：调用方「保存并返回」要在失败时停在编辑器。
    /// 若拿"编辑器是否还脏"当判据，未选中配置的场景恒为不脏 → 保存被拒照样关掉编辑器，
    /// 用户改的东西一句话没留下。只有 <c>IsSaved</c> 同时覆盖了名称非法、重名、库满、
    /// 库读不出与写盘失败这五条路径。
    /// </para>
    /// <para>
    /// <b>失败文案为什么要同时进页脚</b>：<see cref="ProfileStatusText"/> 只在配置抽屉里显示，
    /// 而用户此刻在第二级编辑器里（抽屉通常关着）——只在抽屉里说话等于没说。
    /// </para>
    /// </remarks>
    private bool SaveProfileCore(bool forceNew)
    {
        if (!FanCurveProfileRules.TryNormalizeName(ProfileName, out var name, out var nameIssue))
        {
            SetSaveFailure((nameIssue ?? ProfileIssue.Of("S.Fan.Profile.NameInvalid")).ToL10n());
            return false;
        }

        var points = CurrentCurvePoints();
        if (!FanCurveProfileRules.TryValidatePoints(points, out var pointIssue))
        {
            SetSaveFailure((pointIssue ?? ProfileIssue.Of("S.Fan.Profile.CurveInvalidGeneric")).ToL10n());
            return false;
        }

        var target = forceNew ? null : _selectedProfile;
        var now = DateTimeOffset.Now;
        var draft = target is null
            ? new FanCurveProfileEntry(Guid.NewGuid().ToString("D"), name, points, now, now)
            : target with { Name = name, Points = points, UpdatedAt = now };

        FanCurveProfileWriteResult result;
        try
        {
            result = _profileStore.Save(draft);
        }
        catch (FanCurveProfileRejectedException ex)
        {
            // 重名 / 库已满 / 名称非法：都是"用户改一下就能成功"的输入问题，不该抛到界面外。
            // 结论是"键 + 参数"，按当前语言渲染。
            SetSaveFailure(ex.Issue.ToL10n());
            return false;
        }
        catch (ArgumentException ex)
        {
            SetSaveFailure(L10n.Of("S.Fan.Profile.RejectedRaw", ("detail", ex.Message)));
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 存储层对磁盘故障已经静默，走到这里说明是环境/路径级别的意外：
            // 界面上说一句"没保存"即可，不能让一次另存把窗口带走。
            UiLog.Write("fan.profiles", "保存配置失败：" + ex.GetType().Name); // i18n:ignore 仅诊断日志，不进界面文案账
            SetSaveFailure(L10n.Of("S.Fan.Profile.SaveFailed"));
            return false;
        }

        if (!result.IsSaved && result.Status == FanCurveProfileWriteStatus.LibraryUnreadable)
        {
            // 库读不懂：这次保存没有发生，列表也不该多出一条"看起来存好了"的配置。
            SetSaveFailure(L10n.Of("S.Fan.Profile.LibraryUnreadableSave"));
            return false;
        }

        // 写盘失败时库里这条只存在于本页：仍然挂进列表让用户能接着用，但状态行必须说实话。
        var saved = result.Entry ?? draft;
        var index = IndexOfProfile(saved.Id);
        if (index >= 0)
        {
            Profiles[index] = saved;
        }
        else
        {
            Profiles.Add(saved);
        }

        // 挂新实例：这不是"用户切配置"，跳过脏保护；setter 会把状态改成"已载入"，随后覆盖成结论。
        // （setter 自己会拍基线，这里不重复。）
        _suppressProfileGuard = true;
        try
        {
            SelectedProfile = saved;
        }
        finally
        {
            _suppressProfileGuard = false;
        }

        // 落盘失败：库里这条只存在于本页，界面留着让用户能接着用，但不能说"已保存"。
        if (!result.IsSaved)
        {
            SetSaveFailure(L10n.Of("S.Fan.Profile.WriteFailedPageOnly"));
            return false;
        }

        SetProfileStatus(L10n.Of(
            "S.Fan.Profile.Saved",
            ("name", saved.Name),
            ("max", FanCurveProfileLibrary.MaxProfiles)));

        // 保存成功 = 从这一刻起编辑器内容就是"没有未保存改动"，基线要跟着走，
        // 否则点了「保存」再点「返回」还会被问一次。
        CaptureEditorBaseline();
        return true;
    }

    /// <summary>保存失败的统一出口：抽屉里的状态行 + 页脚（编辑器页只看得到后者）。</summary>
    /// <param name="message">失败原因（待渲染文案）。</param>
    private void SetSaveFailure(L10n message)
    {
        SetProfileStatus(message);
        SetFeedback(message, armReceipt: false);
    }

    /// <summary>删除当前选中配置：编辑器保留点集，只是不再有名字。</summary>
    /// <remarks>
    /// 二次确认由视图层两段式按钮承担：这里只执行删除，避免"确认"逻辑散在两层里各判一半。
    /// </remarks>
    public void DeleteProfile()
    {
        if (_selectedProfile is not { } target)
        {
            return;
        }

        FanCurveProfileWriteResult result;
        try
        {
            result = _profileStore.Delete(target.Id);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 删不掉就保留列表项：先把它从界面抹掉、重启后又冒出来，比"这次没删掉"更难解释。
            UiLog.Write("fan.profiles", "删除配置失败：" + ex.GetType().Name); // i18n:ignore 仅诊断日志，不进界面文案账
            SetProfileStatus(L10n.Of("S.Fan.Profile.DeleteFailed"));
            return;
        }

        if (!result.IsSaved && result.Status == FanCurveProfileWriteStatus.LibraryUnreadable)
        {
            // 库读不懂时整库重写会顺手抹掉其余条目：宁可这次不删。
            SetProfileStatus(L10n.Of("S.Fan.Profile.LibraryUnreadableDelete"));
            return;
        }

        var index = IndexOfProfile(target.Id);
        if (index >= 0)
        {
            Profiles.RemoveAt(index);
        }

        // 取消选中不受脏保护约束：它不加载任何点集，编辑器里的曲线原样保留。
        SelectedProfile = null;
        ProfileName = string.Empty;
        IsProfileDirty = false;

        // 写盘失败时界面仍然删掉（"仅本页有效"），但不能说"已删除"——重启后会回来。
        SetProfileStatus(result.IsSaved
            ? L10n.Of("S.Fan.Profile.Deleted")
            : L10n.Of("S.Fan.Profile.WriteFailedPageOnly"));
    }

    /// <summary>
    /// 放弃未保存的改动：把选中配置的点集与名称重新套回编辑器。
    /// </summary>
    /// <remarks>
    /// 切换配置被脏保护拦下后，用户需要一个"我确实不要这些改动"的出口；
    /// 否则只能先保存一份垃圾再删掉，或者重启丢改动——两条路都比点一下「还原」难解释。
    /// </remarks>
    public void RevertProfile()
    {
        if (_selectedProfile is not { } target)
        {
            return;
        }

        ProfileName = target.Name;
        ApplyPointsToEditor(target.Points);

        // 还原 = 库里的那一版重新成为"当前状态"：基线跟着走，否则刚还原完点「返回」还会被拦一次。
        CaptureEditorBaseline();
        RefreshProfileDirty();
        SetProfileStatus(L10n.Of("S.Fan.Profile.Reverted", ("name", target.Name)));
    }

    private int IndexOfProfile(string id)
    {
        for (var i = 0; i < Profiles.Count; i++)
        {
            if (string.Equals(Profiles[i].Id, id, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>重算脏标记（编辑器点集 + 名称 vs 选中配置）。</summary>
    /// <remarks>
    /// 末尾无条件通知 <see cref="HasUnsavedEdits"/>：它的另一半判据是"与基线不同"，
    /// 而基线在未选中配置时是唯一来源——脏标记的结论没变（恒 false）但它可能刚变了。
    /// </remarks>
    private void RefreshProfileDirty()
    {
        IsProfileDirty = _selectedProfile is { } target
            && (!PointsEqual(target.Points, CurrentCurvePoints())
                || !string.Equals(target.Name, ProfileName, StringComparison.Ordinal));

        OnPropertyChanged(nameof(HasUnsavedEdits));
    }

    private static bool PointsEqual(IReadOnlyList<FanCurvePoint> left, IReadOnlyList<FanCurvePoint> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            // 全部点都来自同一份 JSON/编辑器，值可以精确比较：用容差会把"改了一点点"
            // 判成"没改"，而配置库要的正是"改没改"。
            if (left[i].TempC != right[i].TempC || left[i].DutyPercent != right[i].DutyPercent)
            {
                return false;
            }
        }

        return true;
    }

    private async Task ApplyCurveCoreAsync(IReadOnlyList<FanCurvePoint> points, bool fromReplay, CancellationToken ct)
    {
        // 前端也过一遍服务端同一入口的校验：不合法的曲线不必发出去（省一次必然被拒的往返）。
        if (!FanCurve.TryCreate(
                FanCurvePresets.ProductionLimits,
                FanCurvePresets.MaxSlopePerDegree,
                points,
                out var curve,
                out _)
            || curve is null)
        {
            SetFeedback(L10n.Of("S.Fan.Feedback.CurveInvalid"), armReceipt: false);
            return;
        }

        if (!fromReplay)
        {
            SetBusy(L10n.Of("S.Fan.Busy.ApplyingCurve"));
        }

        try
        {
            var result = await _fan.SetCurveAsync(curve.Points, ct).ConfigureAwait(true);
            if (result.Status == UiReadStatus.NotConnected)
            {
                // 断连时"没下发"必须说出来：曲线还在编辑器里、硬件跑的是上一份，
                // 而 ApplyNotConnected 只描述"整页没接线"，不会提这次应用有没有成功。
                ApplyNotConnected();
                SetFeedback(
                    L10n.Of(fromReplay
                        ? "S.Fan.Feedback.RestoreFailedNoConnection"
                        : "S.Fan.Feedback.ApplyFailedNoConnection"),
                    armReceipt: false);
                return;
            }

            if (!result.IsOk)
            {
                // 失败原因进诊断报告（reason 是服务端门禁词表，用户读不出可执行信息）；
                // 界面只留一句"没成功"。
                UiLog.Write("fan.curve", "失败：" + result.Failure.LogText); // i18n:ignore 仅诊断日志，不进界面文案账

                // 重放失败不是"回到固件"：服务端仍在 Manual、硬件跑着上一次的曲线。
                // 这时若保留"固件控制"，用户会以为风扇已经交回固件，实际上还在跑旧曲线。
                if (fromReplay)
                {
                    SetStrategy(ManualReplayFailedStrategy);
                }

                SetFeedback(
                    L10n.Of("S.Fan.Feedback.CurveFailed", ("reason", CurveFailureMessage(result.Failure))),
                    armReceipt: false);
                return;
            }

            var applied = result.Value!;
            ApplyPercentPair(applied.Applied, applied.Effective);
            SetStrategy(CustomCurveStrategy(curve.Points.Count));

            // 服务端接受了这条曲线 = 从现在起"有映射"（哪怕它没回传百分比，见 RefreshMapSummary）。
            _hasAppliedCurve = true;

            // 只有真正被服务端接受的点集才落盘：存下一份"未生效"的曲线会让下次启动
            // 自动重放一条服务端从未接受过的配置。
            _savedCurve = curve.Points;
            if (!fromReplay && !PointsEqual(CurrentCurvePoints(), curve.Points))
                ApplyPointsToEditor(curve.Points);
            _curveStore.Write(curve.Points);
            _replayPending = false;

            // 应用只写 fan-curve.json（重放链路），**不**碰配置库：
            // 库是"用户显式存下的候选"，应用是"这条现在生效"，两者混在一起会让
            // "试一条曲线看看"顺手改掉用户存好的配置。想留下这条，点「保存」。

            UiLog.Write(
                "fan.curve",
                "成功 count=" + (applied.Applied?.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) ?? "-")
                + "% readback=" + (applied.Effective?.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) ?? "-"));

            // 用户可见文案只回答"成没成"；百分比与读回是排障数据，进诊断报告。
            ShowReceipt(L10n.Of(fromReplay
                ? "S.Fan.Feedback.CurveRestored"
                : "S.Fan.Feedback.CurveApplied"));

            // 应用成功必须以服务端接受的这条曲线为准重画：重放路径（fromReplay）也走这里，
            // 否则"重启后曲线已生效、图上还是别的形状"。失败分支不刷新——把没被接受的曲线
            // 画上去会让用户以为它已经生效。
            RefreshCurveVisuals();
        }
        catch (OperationCanceledException)
        {
            // 切页：保留上一状态。
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SetFeedback(
                L10n.Of("S.Fan.Feedback.CurveFailed", ("reason", UiText.Sanitize(ex.Message))),
                armReceipt: false);
        }
        finally
        {
            if (!fromReplay)
            {
                ClearBusy();
            }
        }
    }

    /// <summary>协议词的档位 → 出厂预设（点集来源只有 <see cref="FanCurvePresets"/> 一处）。</summary>
    private static FanCurvePreset? TemplateFor(string level) => level switch
    {
        "silent" => FanCurvePresets.Quiet,
        "balanced" => FanCurvePresets.Standard,
        "performance" => FanCurvePresets.Aggressive,
        _ => null,
    };

    /// <summary>档位词表 → 策略说明；未知档位返回 <c>null</c>（不编一个用户没点过的名字）。</summary>
    private static L10n? StrategyForPreset(string level) => level switch
    {
        "silent" => L10n.Of("S.Fan.Strategy.PresetSilent"),
        "balanced" => L10n.Of("S.Fan.Strategy.PresetBalanced"),
        "performance" => L10n.Of("S.Fan.Strategy.PresetPerformance"),
        _ => null,
    };

    /// <summary>档位词表 → 待渲染档名（未知档位用"S.Fan.Preset.Unknown"，不编名字）。</summary>
    /// <remarks>
    /// 风扇侧**唯一**的一张档名表（M11-B2 之后 <c>PresetShortName</c>/<c>DescribePreset</c> 已删）：
    /// 档名只有一处，同一条 <c>balanced</c> 不会在进度提示与结果提示里得到两个名字。
    /// 词表与域模型一致（<see cref="FanCurvePresets"/> 的 SDS #106）：显示名在 2026-11-12 由用户
    /// 裁决 D1 统一为功率页用语 安静/平衡/性能，原「静音/标准/强冷」作废（见 <c>docs/versions.md</c> V0.3.0）。
    /// </remarks>
    private static L10n PresetNameL10n(string? level) => L10n.Of(level switch
    {
        // 复用既有的三个档名键（`Strings.*.xaml` 里已有"安静/平衡/性能"），不另建一套：
        // 同一个 `balanced` 在两处得到两个名字，正是本项目历史上"均衡/标准/性能"三名并用的成因。
        "silent" => "S.Fan.Preset.Silent",
        "balanced" => "S.Fan.Preset.Standard",
        "performance" => "S.Fan.Preset.Strong",
        _ => "S.Fan.Preset.Unknown",
    });

    // `PresetShortName` / `DescribePreset`（返回"安静档/平衡档/性能档/该档位"）已删除（M11-B2）：
    // B1 引入 `PresetNameL10n` 之后它们只剩注释引用——留着就是第二条中文通路。


    /// <summary>自定义曲线的策略说明（点数来自服务端接受的那条曲线，不是编辑器）。</summary>
    private static L10n CustomCurveStrategy(int pointCount) =>
        L10n.Of("S.Fan.Strategy.CustomCurve", ("count", pointCount));

    /// <summary>
    /// 记下一次成功下发的两个百分比，并重算合并行。
    /// </summary>
    /// <remarks>
    /// 数值与文本一起更新：合并行要做 |差值| 判断，只留字符串就得反过来解析，
    /// 而 <c>"--"</c> 与"0 %"的区分会立刻变成解析分支。
    /// </remarks>
    private void ApplyPercentPair(double? applied, double? effective)
    {
        _appliedPercent = applied is { } appliedValue && double.IsFinite(appliedValue) ? appliedValue : null;
        _readbackPercent = effective is { } effectiveValue && double.IsFinite(effectiveValue) ? effectiveValue : null;

        AppliedText = SensorValueText.Number(_appliedPercent, Units.Percent, 0);
        ReadbackText = SensorValueText.Number(_readbackPercent, Units.Percent, 0);
        RefreshAppliedSummary();
    }

    /// <summary>按"默认只报实际生效、差距大才补目标值"的规则重算合并行。</summary>
    private void RefreshAppliedSummary()
    {
        if (_appliedPercent is null && _readbackPercent is null)
        {
            // 两个值都没有 = 还没有任何一次下发：整行不渲染，而不是显示一行"-- · --"。
            ShowAppliedRow = false;
            AppliedSummaryText = string.Empty;
            return;
        }

        ShowAppliedRow = true;

        if (_readbackPercent is { } readback)
        {
            // 文案直接复用 AppliedText/ReadbackText：格式化只有一处，合并行与诊断用的属性不会各说各话。
            // 一句一模板：拼接会让"实际生效/目标"在别的语言里语序错位。
            var text = _appliedPercent is { } applied
                && Math.Abs(applied - readback) > AppliedDriftThresholdPercent
                ? LocalizedText.Format("S.Fan.ReadbackLaggingCombined",
                    ("actual", ReadbackText), ("target", AppliedText))
                : LocalizedText.Format("S.Fan.ReadbackEffective", ("value", ReadbackText));

            AppliedSummaryText = text;
            return;
        }

        // 读回缺失（硬件不报值）：只知下发值。不写"未跟上"——没有读回就没有它没跟上的证据。
        AppliedSummaryText = LocalizedText.Format("S.Fan.ReadbackMissing", ("value", AppliedText));
    }

    /// <summary>
    /// 预设切换失败的原因（非曲线类拒绝，走通用词表）。
    /// </summary>
    /// <remarks>
    /// 兜底句不是多余：<c>reason</c> 为空时 <see cref="FanReasonText.Describe"/> 返回空串，
    /// 直接拼进"切换失败：{原因}（曲线未改动）"会变成"切换失败：（曲线未改动）"——一句话读不通。
    /// </remarks>
    /// <summary>预设切换失败的原因 → 待渲染文案（词表外给一句兜底，不把内部标识印给用户）。</summary>
    private static L10n PresetFailureMessage(UiFailure failure) =>
        failure.Kind == UiFailureKind.Token && FanReasonText.Keys.ContainsKey(failure.Value)
            ? L10n.Of(FanReasonTextKey(failure.Value))
            : L10n.Of("S.Fan.Feedback.PresetRejected");

    /// <summary>把服务端的曲线拒绝词翻译成人话；非曲线类原因回落到通用词表（E2：不把内部标识印给用户）。</summary>
    /// <remarks>
    /// <b>为什么不能"一条兜底句走天下"</b>：<c>fan.curve</c> 的失败<b>不只</b>有 <c>curve:*</c>——
    /// 租约被抢（<c>missing:lease</c>）、超时（<c>timeout</c>）、队列满（<c>queue-full</c>）、
    /// 审计不可用（<c>AuditUnavailable</c>）都走到同一个分支。把它们一律说成"曲线被拒"，
    /// 用户会去改曲线，而真正该做的是重新接管或稍后重试。
    /// </remarks>
    private static L10n CurveFailureMessage(UiFailure failure)
    {
        // Raw 也走映射：词表串经测试夹具与历史调用方以原文形态到达（生产侧 Raw 是异常原文，
        // 不会撞上 curve: / 词表前缀，落兜底句——语义不变）。
        var reason = failure.Kind == UiFailureKind.Raw || failure.Kind == UiFailureKind.Token
            ? failure.Value
            : null;
        if (reason is null)
        {
            return L10n.Of("S.Fan.Feedback.ApplyFailedGeneric");
        }

        if (reason.StartsWith("curve:", StringComparison.Ordinal))
        {
            return L10n.Of(reason switch
            {
                CurveReasons.PointCount => "S.Fan.CurveReject.PointCount",
                CurveReasons.NotFinite => "S.Fan.CurveReject.NotFinite",
                CurveReasons.TempOrder => "S.Fan.CurveReject.TempOrder",
                CurveReasons.DutyRange => "S.Fan.CurveReject.DutyRange",
                CurveReasons.DutyFloor => "S.Fan.CurveReject.DutyFloor",
                CurveReasons.DutyDecreasing => "S.Fan.CurveReject.DutyDecreasing",
                CurveReasons.Slope => "S.Fan.CurveReject.Slope",
                CurveReasons.FirstTemp => "S.Fan.CurveReject.FirstTemp",
                CurveReasons.LastPoint => "S.Fan.CurveReject.LastPoint",
                CurveReasons.Args => "S.Fan.CurveReject.Args",

                // 新增了 curve:* 词但界面还没跟：仍按"曲线被拒"说，用户至少知道该改曲线。
                _ => "S.Fan.CurveReject.Unknown",
            });
        }

        // 非 curve:*：租约/超时/限流/审计等共用词表；未知 ASCII 由词表兜底。
        return reason is not null && FanReasonText.Keys.ContainsKey(reason)
            ? L10n.Of(FanReasonTextKey(reason))
            : L10n.Of("S.Fan.Feedback.ApplyFailedGeneric");
    }

    /// <summary>
    /// 自动接管编排的状态回调（U8：启动后后台 <c>lease.acquire → fan.takeover → fan.preset(balanced)</c>）。
    /// </summary>
    /// <remarks>
    /// 成功时不发反馈文案——1 s 节拍的 <see cref="RefreshAsync"/> 会看到 Manual 态并显示曲线区，
    /// 重复的话术反而让用户以为又发生了一次接管。
    /// </remarks>
    /// <param name="started">编排开始（页面显示进行中提示）。</param>
    /// <param name="failureReason">最终失败原因（已映射为人话；成功为 <c>null</c>）。</param>
    public void OnAutoTakeover(bool started, string? failureReason = null)
    {
        if (started)
        {
            // 档名走同一张表：提示语与结果文案说同一件事，用户不必在两个名字之间换算。
            // 显示名与功率页同词（2026-11-12 D1 裁决）：这里写「平衡」不是借用功耗档的词，
            // 两页说的都是同一台机器的同一种取舍。
            SetFeedback(
                L10n.Of("S.Fan.Feedback.AutoTakeoverRunning", ("preset", PresetNameL10n(FanAutoTakeover.PresetLevel))),
                armReceipt: false);
            return;
        }

        if (failureReason is not null)
        {
            // 「未完成」而不是「失败」：最终失败路径已把租约还回去，服务端会因 LeaseLost
            // 自动回固件，但回到 Auto 有先后——文案不承诺时点，只说结果没达成。
            // reason 为空时 `FanReasonText.Describe(null)` 给空串，直接嵌进去会渲染成
            // "自动接管未完成：（可在上方手动接管）"——括号前什么都没有。用既有的兜底键补一句话。
            SetFeedback(
                L10n.Of("S.Fan.Feedback.AutoTakeoverFailed",
                    ("reason", string.IsNullOrEmpty(failureReason)
                        ? L10n.Of("S.Fan.Reason.Unknown")
                        : failureReason)),
                armReceipt: false);
            return;
        }

        // 编排成功 = 服务端已 Manual 且下发过 fan.preset(balanced)（见 FanAutoTakeover）：
        // 此刻真正在跑的就是那一档，写"固件控制"是在说反话。
        // 名字走档位映射而不是硬写中文：同一条 balanced 只能有一个名字，否则预设按钮与
        // 自动接管会给出两个互不相干的策略名（风扇侧词表是 安静/平衡/性能，见 FanCurvePresets）。
        SetStrategy(StrategyForPreset(FanAutoTakeover.PresetLevel) ?? ManualNoCurveStrategy);

        // 2026-11-30 用户裁决：接管成功不再弹一行提示——它是后台动作，
        // 留在底部只会让总览页多一行与读数无关的字（失败仍然要报，见上面的失败分支）。
        // 进行中的「正在自动接管…」也要收掉，否则成功之后那一行会一直挂在底部。
        ClearFeedback();

        // 控制状态也要一起落地：否则这一个节拍里"控制状态=自动 + 策略=平衡预设"同屏，
        // 读起来像两句互相否认的话。
        SetMode(L10n.Of("S.Fan.Mode.Manual"));

        // 顺手认领手动态：否则下一拍 RefreshAsync 走"认领"分支，把策略改回"手动（未应用曲线）"，
        // 等于把刚刚真的下发过的 balanced 说成"没下发过"。这一格由服务端状态兜底——
        // 服务端实际不在 Manual 时，下一拍会 ExitManual 回到固件。
        IsManual = true;
    }

    /// <summary>交还固件控制。</summary>
    /// <param name="ct">取消。</param>
    public async Task ReturnToFirmwareAsync(CancellationToken ct = default)
    {
        if (!CanAdjust)
        {
            return;
        }

        SetBusy(L10n.Of("S.Fan.Busy.ReturningToFirmware"));
        try
        {
            var result = await _fan.ReturnToFirmwareAsync(_channel, ct).ConfigureAwait(true);
            if (result.Status == UiReadStatus.NotConnected)
            {
                // 交还没有发生：控制权仍在本应用（IsManual 不动），必须说清"没交还成"。
                ApplyNotConnected();
                SetFeedback(L10n.Of("S.Fan.Feedback.ReturnFailedNoConnection"), armReceipt: false);
                return;
            }

            if (!result.IsOk)
            {
                SetFeedback(ReasonFailed("S.Fan.Feedback.ReturnFailed", result.Failure), armReceipt: false);
                return;
            }

            var write = result.Value!;
            if (!write.Changed)
            {
                SetFeedback(ReasonFailed("S.Fan.Feedback.ReturnFailed", write.Reason), armReceipt: false);
                return;
            }

            // 只写这一句原因：ExitManual 内部会把它落到 FeedbackText，并在"当时正在编辑"时
            // 追加一句「已退出曲线编辑…」。这里若再补一句"已交还固件控制"，就会把那两句
            // （尤其是被迫退出的原因）整段盖掉——用户看到交还成功，却不知道改动去哪了。
            ExitManual(L10n.Of("S.Fan.Feedback.ExitToFirmware"), receipt: true);
        }
        catch (OperationCanceledException)
        {
            // 切页。
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SetFeedback(RawReasonFailed("S.Fan.Feedback.ReturnFailed", ex.Message), armReceipt: false);
        }
        finally
        {
            ClearBusy();
        }
    }

    private async Task EnsureCapabilityAsync(CancellationToken ct)
    {
        if (_capabilityChecked || _capabilities is null)
        {
            return;
        }

        var capability = await _capabilities.ReadAsync(ct).ConfigureAwait(true);
        if (capability.Status == UiReadStatus.NotConnected)
        {
            // 能力清单没有 = 本版本没接线；但风扇源可用时不该跟着禁用（两者独立）。
            _capabilityChecked = true;
            return;
        }

        if (!capability.IsOk)
        {
            // 能力未知 ≠ 不支持：这一拍取不到就下拍再取，不能据此禁用整区。
            return;
        }

        _capabilityChecked = true;
        var snapshot = capability.Value!;
        _capabilitySupported = snapshot.IsSupported(CapabilityFeatureIds.ManualFeatureId);
        if (!_capabilitySupported)
        {
            SetStatus(snapshot.DescribeBlock(CapabilityFeatureIds.ManualFeatureId));
        }
    }

    private async Task RefreshProbeAsync(CancellationToken ct)
    {
        var probe = await _fan.ProbeAsync(ct).ConfigureAwait(true);
        if (!probe.IsOk)
        {
            // 探测失败不据此禁用：可能是驱动忙一拍。下一拍再探，期间保持上一帧的结论。
            return;
        }

        var info = probe.Value!;
        _freshWritable = _writable = info.IsWritable;

        if (IsManual)
        {
            return;
        }

        ApplyRange(info.MinPercent, info.MaxPercent);
    }

    /// <summary>写入本拍转速通道（<b>唯一写入口</b>）。</summary>
    /// <param name="snapshot"><c>null</c> = 这一拍没读到（Pending）；空通道 = Missing。</param>
    /// <remarks>
    /// <b>断连必须清空通道数据</b>：只写三态而不清数据，切语言重算时会把上一拍的值当成"现在"。
    /// </remarks>
    private void ApplyRpmChannels(SensorSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            _rpmAvailability = RpmAvailability.Pending;
            _rpmChannels = [];
        }
        else
        {
            _rpmChannels = [.. FanReadings.Read(snapshot)];
            _rpmAvailability = _rpmChannels.Length == 0 ? RpmAvailability.Missing : RpmAvailability.Ready;
        }

        OnPropertyChanged(nameof(RpmText));
    }

    private async Task RefreshRpmAsync(CancellationToken ct)
    {
        var sensors = await _sensors.ReadAsync(ct).ConfigureAwait(true);
        if (!sensors.IsOk)
        {
            // V0.07：读数类字段不再写 `--`（它会被读成"传感器坏了"）。这一拍没读到就保持"读取中…"。
            ApplyRpmChannels(null);
            ApplyFanChannels(null);
            SetCurrentTemp(null);
            return;
        }

        var snapshot = sensors.Value!;
        ApplyRpmChannels(snapshot);
        ApplyFanChannels(snapshot);
        SetCurrentTemp(snapshot.Value(SensorIds.CpuTemperaturePackage));
    }

    private void ApplyRange(double min, double max)
    {
        _minPercent = min;
        _maxPercent = max;
        // 可写范围不再上界面（用户 2026-11-03：这一行对使用者没有决策价值）。
        // 属性保留：ApplyRange 仍是"能力面读回来了"的信号，诊断与测试依赖它。
        RangeText = string.Empty;
    }

    private void ApplyNotConnected()
    {
        // 连接没了，能力结论也随之过期：重连后要重新取一次 cap.get，
        // 否则服务升级过能力、界面却永久停在"本机型不支持"。
        _capabilityChecked = false;
        IsConnected = false;
        IsProtected = false;
        SetStatus(L10n.Of("S.Fan.Status.NotConnected"));
        IsAvailable = false;
        ActivePreset = string.Empty;
        SetMode(null);
        ApplyRpmChannels(null);
        ApplyFanChannels(null);
        DegradeStrategyOnTransientFailure();
        ClearFeedback();
        SetCurrentTemp(null);
    }

    private void ApplyUnavailable(UiFailure failure)
    {
        _capabilityChecked = false;

        // 第一拍不动界面（2026-11-13 审核 P1-2）：外设一帧 6–10 s、管道偶发超时都会让单拍读不到。
        // 旧写法一拍就 IsAvailable=false → CanEditPoints=false，用户抬手时整段拖动被 PushPoints 丢弃，
        // 而他只是遇上了一次 1 s 级抖动。复用既有的去抖计数（TransientFailureDebounceTicks=2），
        // 不再新增第二个计数——两套计数会在不同拍位降级，界面自相矛盾。
        _transientFailureStreak++;
        if (_transientFailureStreak < TransientFailureDebounceTicks)
        {
            return;
        }

        // 注意这里不改变 IsConnected：Unavailable 是"连接在、这一次请求出错"（管道忙/服务在起），
        // 把它算成断连会让连接行在 1 s 节拍上闪红，而此刻连接其实好着（§7.1-1 的四组合）。
        // reason 作为**待渲染**参数嵌进来（事实按当前语言渲染，渲染点必须晚于词表映射点）。
        var human = failure.Render(_localizer);
        SetStatus(string.IsNullOrEmpty(human)
            ? L10n.Of("S.Fan.Status.UnavailableRetrying")
            : L10n.Of("S.Fan.Status.Unavailable", ("reason", failure.AsArgument())));
        IsAvailable = false;
        SetMode(null);
        ApplyRpmChannels(null);
        ApplyFanChannels(null);
        // 降级判据已经由上面的 streak 决定，这里不再二次累加（否则阈值等于变成 1 拍）。
        SetStrategy(null);
        SetCurrentTemp(null);
    }

    /// <summary>
    /// 这一拍没读到服务端状态：连续两拍才把策略降级为「—」。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么要去抖</b>：外设一帧 6–10 s 是常态，管道偶发超时也会让单拍读不到。每拍都降级
    /// 会让"策略：安静预设"与"策略：—"轮流闪，用户读到的结论是"这软件自己也说不清"。
    /// 连续两拍都读不到，才说明通道是真的断了。
    /// </para>
    /// <para>
    /// 恢复在 <see cref="RefreshAsync"/> 的成功路径上（计数清零 + 用最近一次已知策略补回）。
    /// </para>
    /// </remarks>
    private void DegradeStrategyOnTransientFailure()
    {
        _transientFailureStreak++;
        if (_transientFailureStreak < TransientFailureDebounceTicks)
        {
            // 第 1 拍保持现值：那是"上一拍服务端还在跑的那条策略"，比一个破折号更有信息量。
            return;
        }

        SetStrategy(null);
    }

    /// <summary>这一拍读成功时，「—」该被补成哪句话。</summary>
    /// <param name="state">本拍读到的服务端状态。</param>
    /// <remarks>
    /// <para>
    /// 服务端已不在 Manual：固件真的在管，写"固件控制"。
    /// </para>
    /// <para>
    /// 仍在 Manual 且控制权在我们手上：用最近一次已知的策略名（<see cref="_lastKnownStrategyText"/>），
    /// 不能落回"固件控制"——那会把"我还在手动"说成"已经交还"。
    /// </para>
    /// <para>
    /// 仍在 Manual 但租约不在我们手上（租约丢失 / 被别的实例接手）：保持「—」。那条曲线不归
    /// 我们管，补一个我们这边的旧名字只会让用户以为它还在生效。
    /// </para>
    /// </remarks>
    private L10n? ResolveStrategyAfterSuccessfulRead(ControlState state)
    {
        if (state != ControlState.Manual)
        {
            return FirmwareStrategy;
        }

        // 缓存里是键（见字段注释）：这里返回它，渲染交给属性。
        return IsManual ? _lastKnownStrategyMessage : null;
    }

    /// <summary>退出（或失去）手动态：回到自动，并给出这次退出的策略结论。</summary>
    /// <param name="feedback">给用户的一句话（待渲染文案）。</param>
    /// <param name="receipt">是否按成功回执处理（5 s 自消）。</param>
    /// <remarks>
    /// 策略行默认写"固件控制"——用户交还、看门狗回退、服务端自己回 Auto 都等于固件真的接管了。
    /// <b>租约丢失是唯一的例外</b>，走 <see cref="ExitManualUnknownStrategy"/>。
    /// <b>为什么拆成两个方法而不是一个可选参数</b>：<c>L10n?</c> 的 <c>null</c> 已经用来表示
    /// "未知态"，没法再兼作"没传"；而 <c>static readonly</c> 不能当可选参数的默认值。
    /// 拆开之后调用点自己说明意图，比 <c>strategy: null</c> 好读。
    /// </remarks>
    private void ExitManual(L10n feedback, bool receipt = false) =>
        ExitManualCore(feedback, FirmwareStrategy, receipt);

    /// <summary>退出手动态，但策略行降级为「—」（服务端可能仍在 Manual，我们不知道谁在跑）。</summary>
    /// <param name="feedback">给用户的一句话（待渲染文案）。</param>
    private void ExitManualUnknownStrategy(L10n feedback) =>
        ExitManualCore(feedback, strategy: null, receipt: false);

    /// <summary>退出（或失去）手动态的共同实现。</summary>
    /// <param name="feedback">给用户的一句话（待渲染文案）。</param>
    /// <param name="strategy">策略行该写什么；<c>null</c> = 未知态。</param>
    /// <param name="receipt">是否按成功回执处理。</param>
    private void ExitManualCore(L10n feedback, L10n? strategy, bool receipt)
    {
        // 记下退出原因：若此刻正在编辑，OnLeftManual 要在它后面接"改动未保存"合成一句
        // （IsManual 的 setter 在 true→false 时调用 OnLeftManual，拿不到这里的实参）。
        _lastExitFeedback = feedback;

        // 主动交还（用户在页面上点的）= 成功回执，5 s 自消；被动丢权（租约被别人接走 /
        // 服务端回自动 / 温度保护）是用户必须看到并改变行为的结论，常驻。
        _lastExitReceipt = receipt;
        // 退出手动后圆点随曲线区一起隐藏：选中标记若留着，重新接管时「删除点」一上来就是可点的，
        // 而用户在这一轮里从没选过任何点。
        SelectPoint(null);

        _channel = null;
        SetMode(L10n.Of("S.Fan.Mode.AutoFirmware"));
        SetStrategy(strategy);

        // 反馈必须先写、IsManual 后写：IsManual 的 setter 会在 true→false 时补一句"已退出曲线编辑"，
        // 它按"追加而不是覆盖"实现（见 AppendFeedback）。顺序反过来，这句原因会被它盖掉，
        // 用户就只剩一句解释不了"为什么退出"的提示。
        SetFeedback(feedback, receipt);

        IsManual = false;
        ActivePreset = string.Empty;
    }

    /// <summary>把一份点集装进编辑器（模板 / 落盘曲线 / 启动默认）。</summary>
    internal double DraftFloor => Math.Max(FanCurvePresets.MinStartupPercent, _minPercent);
    internal double DraftCeiling => Math.Min(FanCurveGeometry.MaxDuty, _maxPercent);
    internal bool AcceptsDraft(IReadOnlyList<FanCurvePoint> points)
    {
        if (points.Count is < FanCurve.MinPoints or > FanCurve.MaxPoints ||
            !FanCurve.TryCreate(FanCurvePresets.ProductionLimits, FanCurvePresets.MaxSlopePerDegree, points, out _, out _) ||
            !IsAcceptedByServer(points) || points[0].TempC < 0) return false;
        for (int i = 0; i < points.Count; i++)
        {
            if (points[i].DutyPercent < DraftFloor || points[i].DutyPercent > DraftCeiling ||
                (i > 0 && points[i].TempC - points[i - 1].TempC < MinPointGapC)) return false;
        }
        return true;
    }

    internal async Task ApplyDraftAsync(IReadOnlyList<FanCurvePoint> points, CancellationToken ct)
    {
        if (!CanAdjust || !AcceptsDraft(points)) return;
        await ApplyCurveCoreAsync(points, fromReplay: false, ct);
    }

    internal bool SetProfileDraft(IReadOnlyList<FanCurvePoint> points)
    {
        if (!CanAdjust || !AcceptsDraft(points)) return false;
        ApplyPointsToEditor(points);
        return true;
    }

    private void ApplyPointsToEditor(IReadOnlyList<FanCurvePoint> points)
    {
        // 先清选中：接下来旧对象会被整批替换，留着它等于让"删除点"指向一个不在画布上的点。
        SelectPoint(null);

        CurvePoints.Clear();
        for (var i = 0; i < points.Count; i++)
        {
            CurvePoints.Add(new FanCurveEditorPoint(points[i].TempC, points[i].DutyPercent));
        }

        NormalizeIndices();
        RefreshCurveVisuals();
        RefreshCommands();
    }

    /// <summary>把编辑器点集还原到快照（B4：预设请求失败时，屏幕不能停在一条没被接受的曲线上）。</summary>
    /// <remarks>
    /// 重画与脏标记都在 <see cref="ApplyPointsToEditor"/> 末尾的 <see cref="RefreshCurveVisuals"/> 里，
    /// 这里不再单独调一次——两次换 <c>CurvePolyline</c> 实例只会让绑定白算一遍。
    /// </remarks>
    private void RestoreEditorPoints(IReadOnlyList<FanCurvePoint> snapshot) => ApplyPointsToEditor(snapshot);

    /// <summary>编辑器当前点集（交给服务端的唯一形态）。</summary>
    public IReadOnlyList<FanCurvePoint> CurrentCurvePoints() =>
        CurvePoints.Select(point => new FanCurvePoint(point.TempC, point.DutyPercent)).ToArray();

    private List<FanCurvePoint> SnapshotPoints() => CurrentCurvePoints().ToList();

    private void NormalizeIndices()
    {
        var last = CurvePoints.Count - 1;
        for (var i = 0; i < CurvePoints.Count; i++)
        {
            CurvePoints[i].Update(i, CurvePoints[i].TempC, CurvePoints[i].DutyPercent, last);
        }

        // 下标随着集合平移（插入/删除都会挪），而选中对象是引用稳定的：
        // 每次规范化后重新对齐一次，数值输入与 ± 微调才不会作用到"上一个第 N 点"。
        SyncSelectedPointIndex();
    }

    /// <summary>重画折线与当前温度映射点（点集变化后调用一次）。</summary>
    private void RefreshCurveVisuals()
    {
        var polyline = new PointCollection(CurvePoints.Count);
        // 直线连接相邻点（用户 2026-11-03 明确要求：阶梯形态"好难看"，两点之间用斜线）。
        // 斜率限幅（≤2 %/℃）本来就把相邻点的高度差压得很小，斜线读起来与阶梯一致，
        // 但视觉上顺得多；真正决定风速的是 EvaluateDuty 的段内插值，两者同一口径。
        foreach (var point in CurvePoints)
        {
            polyline.Add(new Point(point.X, point.Y));
        }

        // 换实例 + 通知：让 Polyline.Points 的绑定重新求值（见 CurvePolyline 的注释）。
        CurvePolyline = polyline;
        OnPropertyChanged(nameof(CurvePolyline));

        // 点集是脏标记的唯一来源，放在这个"点集变了就必走"的出口上，不必在拖点/增删/载入
        // 各自的成功分支里重复调用（漏一处就会显示"改过但其实没变"）。
        RefreshProfileDirty();

        // 点集变了 = 曲线在当前温度给出的占空比也变了：映射数字与说明行必须跟着重算，
        // 否则"拖了点、说明行还是旧百分比"（P1-6，用户会以为拖动没生效）。
        RefreshCurrentMapping();
    }

    private void SetCurrentTemp(double? tempC)
    {
        _currentTempC = tempC is { } value && double.IsFinite(value) ? value : null;
        CurrentTempText = _currentTempC is { } current
            ? SensorValueText.Number(current, Units.Celsius, 0)
            : UiValueText.Pending;
        OnPropertyChanged(nameof(HasCurrentTemp));
        RefreshCurrentMapping();
    }

    /// <summary>重算"当前温度 × 当前曲线"的映射占空比、画布标记与说明行。</summary>
    /// <remarks>
    /// 温度与点集是两条独立的输入（1 s 节拍改前者、拖点改后者），而映射结果两者都依赖它，
    /// 所以只有一个出口——分开算必然出现"温度变了标记没动"或"点动了说明行没动"。
    /// </remarks>
    private void RefreshCurrentMapping()
    {
        MappedDutyText = _currentTempC is { } temp && CurvePoints.Count > 0
            ? SensorValueText.Number(EvaluateDuty(temp), Units.Percent, 0)
            : UiValueText.Pending;
        UpdateCurrentMarker();
        RefreshMapSummary();
    }

    private void UpdateCurrentMarker()
    {
        if (_currentTempC is not { } temp || CurvePoints.Count == 0)
        {
            return;
        }

        // 曲线外（低于首点/高于末点）按阶梯保持取端值，与求值器同口径。
        CurrentMarkerX = FanCurveGeometry.X(temp);
        CurrentMarkerY = FanCurveGeometry.Y(EvaluateDuty(temp));
        OnPropertyChanged(nameof(CurrentMarkerX));
        OnPropertyChanged(nameof(CurrentMarkerY));
    }

    /// <summary>阶梯保持求值（与 <see cref="FanCurveEvaluator"/> 同口径，不插值）。</summary>
    private double EvaluateDuty(double tempC)
    {
        var duty = CurvePoints[0].DutyPercent;
        foreach (var point in CurvePoints)
        {
            if (tempC < point.TempC)
            {
                break;
            }

            duty = point.DutyPercent;
        }

        return duty;
    }

    private IReadOnlyList<FanCurvePoint>? ReadSavedCurve()
    {
        var stored = _curveStore.Read();
        if (stored is null)
        {
            return null;
        }

        // 落盘文件可能被手工改坏：与服务端同一条 fail-closed 校验，非法就当作"没有偏好"。
        if (!FanCurve.TryCreate(
                FanCurvePresets.ProductionLimits,
                FanCurvePresets.MaxSlopePerDegree,
                stored,
                out var curve,
                out _)
            || curve is null)
        {
            return null;
        }

        // M9.1 P2-8：<c>TryCreate</c> 只判设备事实（限值/斜率），服务端还多判三条产品口径。
        // 少了这一步，一条"设备能接受、产品不认"的曲线会在启动重放时必然被拒——用户看到的是
        // 一条回放失败，而不是"这份偏好已失效，已回到出厂模板"。
        return IsAcceptedByServer(curve.Points) ? curve.Points : null;
    }

    /// <summary>
    /// 服务端的产品口径校验（与 <c>RequestDispatcher.TryValidateCurve</c> 的三条一一对应）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 判据刻意写在这里而不是复用服务端：UI 不引用 Infrastructure（协议实现），而这三条是
    /// <b>产品事实</b>（首点 ≤30 ℃ 才有低负载档、100 ℃ 必须满速、15 % 是实测地板）。
    /// 只用于"启动重放前的自查"，真正的裁决仍在服务端——两边不一致时以服务端为准（失败会显示人话）。
    /// </para>
    /// <para>
    /// 点集来自已过 <see cref="FanCurve.TryCreate"/> 的曲线，故点数/顺序/有限性无需重复判断。
    /// </para>
    /// </remarks>
    private static bool IsAcceptedByServer(IReadOnlyList<FanCurvePoint> points)
    {
        // ① 首点 ≤30 ℃；② 末点 100 ℃ / 100 %；③ 全部点 ≥15 % 且占空比单调不减。
        if (points[0].TempC > FanCurveGeometry.MinTempC)
        {
            return false;
        }

        var last = points[^1];
        if (last.TempC != FanCurveGeometry.MaxTempC || last.DutyPercent != 100.0)
        {
            return false;
        }

        for (var i = 0; i < points.Count; i++)
        {
            if (points[i].DutyPercent < FanCurvePresets.MinStartupPercent)
            {
                return false;
            }

            if (i > 0 && points[i].DutyPercent < points[i - 1].DutyPercent)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 租约丢失（<b>可能来自续租循环的后台线程</b>）。
    /// </summary>
    /// <remarks>
    /// 这里只记下原因，不碰任何绑定属性：改属性会触发 <c>PropertyChanged</c>，而 WPF 要求它发生在
    /// UI 线程。把"记录"与"上屏"分开之后，真正的界面更新统一落在 1 s 节拍的
    /// <see cref="RefreshAsync"/> 里——那里天然在 UI 线程，也不需要在视图模型里持有调度器。
    /// </remarks>
    private void OnLeaseLost(object? sender, LeaseLostEventArgs e) =>
        // reason 仍是服务层给的渲染快照（A2 才把它变成 code+参数），这里只保证**外层**可翻译：
        // 外层留在代码里，切到英文后这一句就永远是中文，而它恰恰是"控制权丢了"的唯一提示。
        Volatile.Write(
            ref _pendingLeaseLost,
            (object?)L10n.Of("S.Fan.Feedback.LeaseLostWithReason", ("reason", e.Reason)));

    /// <summary>
    /// 解除对风扇数据源的全部订阅（N35）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么必须解绑</b>：<see cref="IFanControlSource.LeaseLost"/> 由续租循环持有，
    /// 生命周期比窗口长。不解绑的话，窗口关掉之后后端仍会把事件送到这个视图模型里，
    /// 下一拍（如果还有人在调 <see cref="RefreshAsync"/>）就按"控制权丢了"改一遍属性——
    /// 那些属性背后是已经拆掉的视觉树。
    /// </para>
    /// <para>
    /// <b>为什么只解绑、不改 <see cref="IsManual"/></b>：租约本身由关窗流程交还
    /// （见 <c>MainWindow.ReleaseFanLeaseAsync</c>），这里再改一次状态只会让"关窗时的界面"
    /// 与"服务端的真实归属"各说一套。
    /// </para>
    /// </remarks>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _fan.LeaseLost -= OnLeaseLost;
    }

    /// <summary>进入忙碌态并显示提示（<b>唯一写入口</b>）。</summary>
    /// <param name="message">待渲染文案（存键，切语言后能重算）。</param>
    private void SetBusy(L10n message)
    {
        _busy = true;
        _busyMessage = message;
        OnPropertyChanged(nameof(BusyText));
        RefreshCommands();
        PushFooter();
    }

    private void ClearBusy()
    {
        _busy = false;
        _busyMessage = null;
        OnPropertyChanged(nameof(BusyText));
        RefreshCommands();
        PushFooter();
    }

    private void RefreshCommands()
    {
        TakeoverCommand.RaiseCanExecuteChanged();
        ReturnCommand.RaiseCanExecuteChanged();
        ApplyCurveCommand.RaiseCanExecuteChanged();
        AddPointCommand.RaiseCanExecuteChanged();
        RemovePointCommand.RaiseCanExecuteChanged();
        SilentCommand.RaiseCanExecuteChanged();
        StandardCommand.RaiseCanExecuteChanged();
        StrongCommand.RaiseCanExecuteChanged();
        SaveProfileCommand.RaiseCanExecuteChanged();
        SaveAsProfileCommand.RaiseCanExecuteChanged();
        DeleteProfileCommand.RaiseCanExecuteChanged();
        RevertProfileCommand.RaiseCanExecuteChanged();
        OpenEditorCommand.RaiseCanExecuteChanged();
        NudgeSelectedPointCommand.RaiseCanExecuteChanged();
        NudgeSelectedPointDownCommand.RaiseCanExecuteChanged();
        BeginRenameCommand.RaiseCanExecuteChanged();
        CommitRenameCommand.RaiseCanExecuteChanged();
        CancelRenameCommand.RaiseCanExecuteChanged();
        NewProfileCommand.RaiseCanExecuteChanged();

        // 删除按钮不走 Command（要在视图层做两段式确认），它的可用性只能靠属性通知刷新。
        OnPropertyChanged(nameof(CanDeleteProfile));

        // 增删点的可用性由"点数 + 选中项"共同决定，它们都不是 Command 的字段，
        // 只能显式通知；漏掉时按钮会停在上一帧的灰/亮状态。
        OnPropertyChanged(nameof(CanAddPoint));
        OnPropertyChanged(nameof(CanRemovePoint));

        // 与上面同理：编辑入口、± 微调、接管的可见性都由多个字段推导，没有自己的 setter。
        OnPropertyChanged(nameof(CanOpenEditor));
        OnPropertyChanged(nameof(CanNudgeSelectedPoint));
        OnPropertyChanged(nameof(CanBeginRename));
        OnPropertyChanged(nameof(ShowTakeoverButton));
    }

    /// <summary>服务端 reason 原文 → 字典键（未知 → 风扇兜底键）。</summary>
    private static string FanReasonTextKey(string? reason) =>
        reason is not null && FanReasonText.Keys.TryGetValue(reason, out var key)
            ? key
            : "S.Fan.Reason.Unknown";

    /// <summary>服务端 reason 词表 → "&lt;动作&gt;失败：{reason}" 的待渲染文案。</summary>
    /// <param name="key">失败句模板键（含 <c>{reason}</c> 占位）。</param>
    /// <param name="reason">服务端回传的原因标识。</param>
    private static L10n ReasonFailed(string key, string? reason) =>
        L10n.Of(key, ("reason", L10n.Of(FanReasonTextKey(reason))));

    /// <summary>同上，但原因来自 <see cref="UiReadResult"/> 的事实（M11-A2）。</summary>
    /// <remarks>
    /// <b>这就是信息丢失缺陷的修复点</b>：A1 把错误码在生产点渲染成中文，这里拿中文查词表恒 miss，
    /// 用户永远只看到兜底句。现在事实（词表串/键）经 <see cref="UiFailure.AsArgument"/> 嵌套，
    /// 渲染发生在最后一步。
    /// </remarks>
    private static L10n ReasonFailed(string key, UiFailure failure) =>
        L10n.Of(key, ("reason", failure.AsArgument()));

    /// <summary>托管异常文本 → "&lt;动作&gt;失败：{reason}" 的待渲染文案。</summary>
    /// <param name="key">失败句模板键。</param>
    /// <param name="exceptionMessage">异常原文。</param>
    /// <remarks>
    /// 异常文本是**外部字符串**（运行时/驱动给的，语言由它决定），只能当参数嵌进去：
    /// 外层可翻译，内层随它。仍要过 <see cref="UiText.Sanitize"/>——它把路径、GUID 一类的东西裁掉。
    /// </remarks>
    private static L10n RawReasonFailed(string key, string exceptionMessage) =>
        L10n.Of(key, ("reason", UiText.Sanitize(exceptionMessage)));

    /// <summary>服务端控制态 → 待渲染模式文案（未知态 <c>null</c> → 界面显示 <c>--</c>）。</summary>
    private static L10n? ModeMessage(ControlState state) => state switch
    {
        // 用户 2026-11-03：状态直接说结论，不要括号里的实现解释。
        ControlState.Auto => L10n.Of("S.Fan.Mode.Auto"),
        ControlState.Manual => L10n.Of("S.Fan.Mode.Manual"),
        ControlState.Locked => L10n.Of("S.Fan.Mode.Locked"),
        _ => null,
    };
}

/// <summary>曲线画布的坐标换算（DIP）。</summary>
/// <remarks>
/// <b>为什么换算做成静态纯函数</b>：拖拽的"像素 → 温度/占空比"必须与绘制用的映射是同一份，
/// 两处各写一遍（XAML 里一个公式、视图模型里另一个）会让"看到的位置"与"实际的数值"漂移。
/// </remarks>
public static class FanCurveGeometry
{
    /// <summary>画布宽（DIP）。</summary>
    /// <remarks>
    /// 520 → 900 → 1700（真机 1920x1080 实拍后两轮放大）。用户反馈"表格画大点会死吗"：
    /// 1920 宽的屏幕上 900 只占一半，右侧全是空白。1700 是"页面 1872 可用宽 − 纵轴刻度 ≈ 50"
    /// 之后的安全值，再宽会横向溢出被裁。
    /// </remarks>
    public const double CanvasWidth = 1700;

    /// <summary>画布高（DIP）。</summary>
    public const double CanvasHeight = 390;

    /// <summary>绘图区内边距（DIP）：留出触控目标的半径，端点不会被裁掉一半。</summary>
    public const double Padding = 40;

    /// <summary>横轴最小温度（℃）。</summary>
    public const double MinTempC = 30;

    /// <summary>横轴最大温度（℃）。</summary>
    public const double MaxTempC = 100;

    /// <summary>纵轴最小占空比（%）。</summary>
    public const double MinDuty = 15;

    /// <summary>纵轴最大占空比（%）。</summary>
    public const double MaxDuty = 100;

    /// <summary>触控目标最小边长（DIP，手指可稳定按住的下限）。</summary>
    public const double TouchTarget = 56;

    private static double PlotWidth => CanvasWidth - (Padding * 2);

    private static double PlotHeight => CanvasHeight - (Padding * 2);

    /// <summary>每 DIP 对应的温度（℃）。</summary>
    public static double TempPerDip => (MaxTempC - MinTempC) / PlotWidth;

    /// <summary>每 DIP 对应的占空比（%）。</summary>
    /// <remarks>
    /// 满量程 0-100 换算（用户 2026-11-03：纵坐标从 0 开始，可取值最低仍是 15 %）。
    /// 之前用 (MaxDuty-MinDuty) 作分母，15 % 被画在轴底——看起来像"0 就是 15"，
    /// 与实际占空比读数对不上。
    /// </remarks>
    public static double DutyPerDip => MaxDuty / PlotHeight;

    /// <summary>温度 → 画布 X。</summary>
    public static double X(double tempC) =>
        Padding + (Math.Clamp(tempC, MinTempC, MaxTempC) - MinTempC) / (MaxTempC - MinTempC) * PlotWidth;

    /// <summary>占空比 → 画布 Y（Y 向下增大，0 % 落在轴底）。</summary>
    public static double Y(double dutyPercent) =>
        CanvasHeight - Padding - Math.Clamp(dutyPercent, 0, MaxDuty) / MaxDuty * PlotHeight;
}

/// <summary>
/// 「在最大温度间隔的中点插入一个点」的纯规则（不改集合、不下发）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么抽成纯函数</b>：这条规则的边界（插入后两侧必须各留 ≥1 ℃、只按每段"可见部分"的长度
/// 选段、占空比按线性插值取）只由数值决定。抽出来才能对边界做 A 类用例——预设首点 10 ℃ 落在
/// 画布域外（X 被夹到左边界），"这一段实际多宽"从界面上看不出来，只能对纯规则断言。
/// </para>
/// <para>
/// <b>为什么占空比是线性插值而不是取左邻</b>：温度取了两点的中点，占空比若原地不动等于在
/// 这一段里凭空加了一个"平台"，曲线的形状就被改写了；插值后新点落在原线段的同一条直线上，
/// 斜率不变，因此必然能通过服务端的斜率校验。
/// </para>
/// </remarks>
public static class FanCurveInsertion
{
    /// <summary>插入点与两侧邻居必须保留的最小温度间隔（℃）。</summary>
    public const double MinGapC = 1.0;

    /// <summary>插入温度取整的栅格（℃）：与拖点（<c>MovePoint</c>）同一档。</summary>
    /// <remarks>
    /// 不取整或取更细的栅格时，新点会停在 37.5 与 37.63 这种"拖出来到不了"的刻度上：
    /// 用户下一指拖它，温度立刻跳到 0.5 的整数倍，看起来像点自己动了。
    /// </remarks>
    public const double TempGridC = 0.5;

    /// <summary>找出应插入的位置与数值。</summary>
    /// <param name="points">按温度升序的当前点集。</param>
    /// <param name="index">插入下标（= 左邻下标 + 1）。</param>
    /// <param name="tempC">
    /// 插入点温度（可见部分的中点）：正常落在 0.5 ℃ 栅格上；栅格取整会破坏"两侧各 ≥1 ℃"时
    /// 退回未取整的中点（精度让位于可插性）。
    /// </param>
    /// <param name="dutyPercent">插入点占空比（两点之间线性插值）。</param>
    /// <returns>能否插入（可见部分不足 2 ℃ 时不能：两侧会不足 1 ℃）。</returns>
    public static bool TryFind(
        IReadOnlyList<FanCurvePoint> points,
        out int index,
        out double tempC,
        out double dutyPercent)
    {
        index = -1;
        tempC = 0;
        dutyPercent = 0;

        if (points is null || points.Count < 2)
        {
            return false;
        }

        var widest = 0.0;
        var left = -1;
        var visibleLeft = 0.0;
        for (var i = 0; i < points.Count - 1; i++)
        {
            // 只看"看得见的那部分"：预设首点是 10 ℃，被 X 夹到左边界（30 ℃ 的位置），
            // 10→45 在屏幕上其实是从 30 ℃ 开始的。用整段长度会让中点落到 27.5 ℃——
            // 一个画布域外的点，新点和首点叠在一起，用户看不到自己刚加的点。
            var start = Math.Max(FanCurveGeometry.MinTempC, points[i].TempC);
            var span = points[i + 1].TempC - start;
            if (span > widest)
            {
                widest = span;
                left = i;
                visibleLeft = start;
            }
        }

        // 可见部分本身必须容纳两个间隔：否则新点会贴上邻居，手指在画布上根本分不开这两个点。
        if (left < 0 || widest < MinGapC * 2)
        {
            return false;
        }

        var from = points[left];
        var to = points[left + 1];
        var middle = (visibleLeft + to.TempC) / 2;

        // 与 MovePoint 同一个 0.5 ℃ 栅格：拖点是取整的，插点若不取整，同一个温度
        // 会出现"插得进去但拖不回来"的两套刻度。
        var snapped = Math.Round(middle / TempGridC, MidpointRounding.AwayFromZero) * TempGridC;

        // 取整后必须重新查两侧间隔（恰好 2 ℃ 的段取整可能把一侧压到 <1 ℃）：
        // 不满足就让精度让位于可插性，退回未取整的中点。
        if (snapped >= visibleLeft + MinGapC && snapped <= to.TempC - MinGapC)
        {
            middle = snapped;
        }

        // 落点必须同时满足两侧 ≥1 ℃ 与"在可见域内"（visibleLeft 已 ≥30 ℃，故等价于中点 ≥30）。
        if (middle < visibleLeft + MinGapC || middle > to.TempC - MinGapC)
        {
            return false;
        }

        var ratio = (middle - from.TempC) / (to.TempC - from.TempC);
        index = left + 1;
        tempC = middle;
        dutyPercent = from.DutyPercent + ((to.DutyPercent - from.DutyPercent) * ratio);
        return true;
    }
}

/// <summary>
/// 曲线上的一个可拖点（画布坐标 + 数值）。
/// </summary>
/// <remarks>
/// <b>为什么可变而不是每次重建集合</b>：拖拽期间 WPF 的 <c>Thumb</c> 必须在整个手势里保持同一个实例，
/// 集合重建会让正在被拖的元素消失、手势中断。因此点对象内部改值并发通知，集合本身只在增删时变。
/// </remarks>
public sealed class FanCurveEditorPoint : ObservableObject
{
    private double _tempC;
    private double _dutyPercent;
    private int _index;
    private bool _isFirst;
    private bool _isLast;
    private bool _isSelected;

    /// <summary>构造。</summary>
    /// <param name="tempC">温度（℃）。</param>
    /// <param name="dutyPercent">占空比（%）。</param>
    public FanCurveEditorPoint(double tempC, double dutyPercent)
    {
        _tempC = tempC;
        _dutyPercent = dutyPercent;
    }

    /// <summary>温度（℃）。</summary>
    public double TempC => _tempC;

    /// <summary>占空比（%）。</summary>
    public double DutyPercent => _dutyPercent;

    /// <summary>是否首点（首点温度钉在 30 ℃）。</summary>
    public bool IsFirst => _isFirst;

    /// <summary>是否末点（末点钉在 100 ℃/100 %）。</summary>
    public bool IsLast => _isLast;

    /// <summary>是否为当前选中点（画布上画 2 DIP 高亮环，删除点只作用于它）。</summary>
    public bool IsSelected => _isSelected;

    /// <summary>画布 X（DIP）。</summary>
    public double X => FanCurveGeometry.X(_tempC);

    /// <summary>画布 Y（DIP）。</summary>
    public double Y => FanCurveGeometry.Y(_dutyPercent);

    /// <summary>触控区左上角 X（以点为圆心、边长 <see cref="FanCurveGeometry.TouchTarget"/> 的方块）。</summary>
    public double HitLeft => X - (FanCurveGeometry.TouchTarget / 2);

    /// <summary>触控区左上角 Y。</summary>
    public double HitTop => Y - (FanCurveGeometry.TouchTarget / 2);

    /// <summary>点的读数（"45 ℃ · 25 %"），拖拽时随手指出现在点旁。</summary>
    public string Label => string.Create(
        CultureInfo.InvariantCulture,
        $"{_tempC:0.#} {Units.Celsius} · {_dutyPercent:0} %");

    /// <summary>点旁标注（紧凑形态，画布上直接读，不用悬停）。</summary>
    /// <remarks>
    /// 用户 2026-11-03：「每个点标注出对应的数值」。用"温度/转速"两行信息压成一行，
    /// 是因为 900 DIP 宽的画布上最多 8 个点，写全"45.0 ℃ · 25 %"会互相压住。
    /// </remarks>
    public string ShortLabel => string.Create(
        CultureInfo.InvariantCulture,
        $"{_tempC:0}{Units.Celsius}/{_dutyPercent:0}%");

    /// <summary>标注宽度（DIP）：24 号字下最宽的一条标注（<c>100℃/100%</c>）。</summary>
    /// <remarks>
    /// <para>
    /// 旧值是 42 / 84（半宽 / 全宽），按 15 号字定。字号表把点标注提到 24 号
    /// （<c>Text.Caption</c>）后，同一串文本实测 140 DIP；取 144 = 24 × 6 em，
    /// 留 4 DIP 余量吸收 <c>TextFormattingMode=Display</c> 的取整差（那档模式比实测用的
    /// Ideal 模式宽 1–2 DIP，边缘上就是"最后一个 % 被裁一半"）。
    /// </para>
    /// <para>
    /// 为什么写成常量而不是每帧用 <c>FormattedText</c> 实测：夹紧发生在拖动路径上，
    /// 逐帧排版文字会让"拖一个点"多一次字体测量。代价是这组数必须与 XAML 的标注字号同步——
    /// 由 <c>曲线点标注夹紧后不越出画布</c> 与 <c>标注夹紧宽度覆盖Caption层最宽文本</c> 两条用例守着：
    /// 前者钉夹紧后的坐标，后者拿真字体量一遍最宽标注。
    /// </para>
    /// </remarks>
    internal const double LabelWidth = 144;

    /// <summary>标注左上角 X（居中在点上方，并夹在画布内——首末点贴边时会被裁掉半截）。</summary>
    public double LabelLeft => Math.Clamp(X - (LabelWidth / 2), 0, FanCurveGeometry.CanvasWidth - LabelWidth);

    /// <summary>标注左上角 Y（在点上方留 30 DIP，不压住圆点）。</summary>
    public double LabelTop => Y - 46;

    /// <summary>置选中标记（只由视图模型调用：它是唯一知道"上一个选中是谁"的地方）。</summary>
    /// <param name="selected">是否选中。</param>
    internal void SetSelected(bool selected)
    {
        if (_isSelected == selected)
        {
            return;
        }

        _isSelected = selected;
        OnPropertyChanged(nameof(IsSelected));
    }

    internal void Update(int index, double tempC, double dutyPercent, int lastIndex)
    {
        _index = index;
        _isFirst = index == 0;
        _isLast = index == lastIndex;

        if (Math.Abs(_tempC - tempC) > double.Epsilon || Math.Abs(_dutyPercent - dutyPercent) > double.Epsilon)
        {
            _tempC = tempC;
            _dutyPercent = dutyPercent;
            OnPropertyChanged(nameof(TempC));
            OnPropertyChanged(nameof(DutyPercent));
            OnPropertyChanged(nameof(Label));
            OnPropertyChanged(nameof(ShortLabel));
            OnPropertyChanged(nameof(LabelLeft));
            OnPropertyChanged(nameof(LabelTop));
        }

        OnPropertyChanged(nameof(IsFirst));
        OnPropertyChanged(nameof(IsLast));

        // 位置相关的四个属性一起通知：命中区与圆点必须与数值同步移动。
        OnPropertyChanged(nameof(X));
        OnPropertyChanged(nameof(Y));
        OnPropertyChanged(nameof(HitLeft));
        OnPropertyChanged(nameof(HitTop));
    }
}

/// <summary>
/// 自定义曲线的本机持久化（<b>应用成功后</b>写入，重启后重放）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么单独一个文件</b>：曲线是"会写硬件"的配置，丢了会让风扇在重启后回到出厂曲线，
/// 值得一份独立文件，而不是和界面显示偏好混在一起（显示偏好丢了只是重排一次）。
/// </para>
/// <para>
/// <b>为什么读失败当"没有偏好"</b>：偏好文件损坏不该挡住启动；而重放一条读不懂的曲线
/// 比不重放危险得多。
/// </para>
/// </remarks>
public interface IFanCurveStore
{
    /// <summary>读上次应用成功的点集；从未应用/文件损坏时为 <c>null</c>。</summary>
    IReadOnlyList<FanCurvePoint>? Read();

    /// <summary>写入点集（失败静默：本次会话仍然生效）。</summary>
    void Write(IReadOnlyList<FanCurvePoint> points);

    /// <summary>清除已存点集（失败静默）：选了服务端预设后，旧的自定义曲线不再代表用户选择。</summary>
    void Clear();
}

/// <summary>JSON 文件实现：<c>%LOCALAPPDATA%\AOOSTARController\fan-curve.json</c>。</summary>
public sealed class JsonFileFanCurveStore : IFanCurveStore
{
    private readonly string _path;

    /// <summary>构造（默认路径）。</summary>
    public JsonFileFanCurveStore()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AOOSTARController", "fan-curve.json"))
    {
    }

    /// <summary>构造（显式路径；测试用）。</summary>
    /// <param name="path">文件路径。</param>
    public JsonFileFanCurveStore(string path)
    {
        _path = path;
    }

    /// <inheritdoc />
    public IReadOnlyList<FanCurvePoint>? Read()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return null;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            if (!document.RootElement.TryGetProperty("points", out var array) ||
                array.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var points = new List<FanCurvePoint>();
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("tempC", out var temp) ||
                    !temp.TryGetDouble(out var tempC) ||
                    !item.TryGetProperty("percent", out var duty) ||
                    !duty.TryGetDouble(out var dutyPercent))
                {
                    return null;
                }

                points.Add(new FanCurvePoint(tempC, dutyPercent));
            }

            return points;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public void Write(IReadOnlyList<FanCurvePoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);

        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var payload = JsonSerializer.Serialize(new
            {
                points = points.Select(point => new { tempC = point.TempC, percent = point.DutyPercent }).ToArray(),
            });
            File.WriteAllText(_path, payload);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 写不进去就放弃持久化：本次会话内曲线仍然生效，下次启动回出厂模板。
        }
    }

    /// <inheritdoc />
    public void Clear()
    {
        try
        {
            if (File.Exists(_path))
            {
                File.Delete(_path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 删不掉就留着：最坏结果是下次启动重放一条已被预设取代的曲线，
            // 而重放本身仍要过服务端校验（失败的会显示人话），不会把界面带进非法态。
        }
    }
}
