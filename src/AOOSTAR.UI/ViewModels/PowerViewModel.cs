using System.Globalization;
using System.Windows.Input;
using AOOSTAR.Application.Power;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain.Power;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Infrastructure.Capability;
using AOOSTAR.Infrastructure.Ipc;
using AOOSTAR.UI.Services;
using AOOSTAR.UI.Services.Diagnostics;
using AOOSTAR.UI.Services.Ipc;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.ViewModels;

/// <summary>
/// 功耗页视图模型：三档卡 + 自定义上限 + 自动恢复开关（M10-4，SDS v1.2 §8.8/§8.9）。
/// </summary>
/// <remarks>
/// <para>
/// <b>写命令必须经 <see cref="IPowerControlSource"/></b>：视图模型不直发 IPC、不碰租约、
/// 不自己猜 stateVersion。这条约束由 A 类断言钉死。
/// </para>
/// <para>
/// <b>没有确认框</b>（用户 2026-11-05 真机裁决）：点档位即发 <c>userConfirmed=true</c>。
/// 服务端的确认闸仍在（防误触发上浮），只是由界面直接满足，不再向用户二次询问——
/// 用户点的就是"要这个档位"，再问一遍只是摩擦。
/// </para>
/// <para>
/// <b>反馈是乐观的</b>：写入要等 60 s 稳定性窗口，界面不能空转一分钟。点击即回一句
/// "已应用 性能（65 W）"，真实结果由下一拍 <c>power.read</c> 对账（命中高亮跟着硬件走）。
/// 静默重试在数据源层（<see cref="IPowerControlSource"/>）：重新初始化连接后再发一次。
/// </para>
/// <para>
/// <b>失败必须可见，且不许清空成空白</b>（UX 第一批 B2）：曾经的"失败就撤回提示"在真机上表现为
/// "点了没反应"——提示一空，用户无法区分"没点上"和"点上了但被拒"。现在失败写一句可读结论
/// （失败类常驻到下一次动作），成功类 5 s 自消；两者的存活时间由 VM 决定，见 <see cref="NoticeKind"/>。
/// 排障细节（设备忙 / 读回不一致 / 内部 reason）仍只进诊断报告：用户看不懂也做不了什么。
/// </para>
/// <para>
/// <b>5 s 撤销而不是"恢复默认"</b>（B5）：协议没有 <c>power.reset</c>，<c>power.apply</c> 只能写
/// 三档或自定义瓦数，拿一个"平衡档"冒充固件默认会误导用户；本轮只给"回到上一次可识别档位"，
/// 且只在上一次能<b>唯一</b>识别时才给——宁可不给，也不猜一个用户没选过的值。
/// 档位推断尚未校准（<see cref="PowerTier.IsCalibrated"/> = false）时撤销整条不出现，
/// 见 <see cref="TierInferenceTrusted"/>。
/// </para>
/// <para>
/// <b>连点防护</b>：请求进行中禁点（跨命令共享的 <see cref="IsApplying"/>）。
/// 进行中同时驱动档位卡下方的 Indeterminate 进度条（E3a）：写入占线可达一分钟，
/// 屏幕上必须有一个"正在写入"的事实，否则用户会以为没点上。
/// </para>
/// <para>
/// <b>自动恢复开关是"乐观置位 + 下拍 read 对账"</b>（计划 D5）：开关即置位并立即回显，
/// settings-only 请求在后台发送；发送期间挡住新切换（防快连点交错），完成后的下一拍
/// <c>power.read</c> 用服务端真相对账，失败则回跳。
/// </para>
/// <para>
/// <b>M10-4 精简</b>（用户裁决：只保留档位选项与当前选中）：三元组读数、采样时间、状态行、
/// 档位文本、"待校准"徽标与写入状态卡全部移除；<c>power.read</c> 只留 isSealed（封印提示）
/// 与 autoApplyOnBoot（开关初值）。三档卡的命中高亮仍由 <see cref="PowerTier.Infer"/> 给出；
/// 自定义值不属于三档，推断为"无法判定"时三张卡全不亮（正确形态）。
/// </para>
/// <para>
/// <b>可写区间来自探针，不写死</b>（B3a / U-43）：合法域在 <see cref="PowerProbeDto"/> 里
/// （随 BIOS / 驱动变化，端口契约要求"不得缓存"），因此进页、连接恢复、每次写成功后各探一次
/// （<see cref="ProbeRangeAsync"/>）。探针拿不到区间时<b>不画滑块、不显示区间、禁用文本输入</b>，
/// 绝不回退到某个常量——写死 30–70 在另一台机器上就是"能拖但写不进去"。
/// </para>
/// <para>
/// <b>单状态槽</b>（B3a / U-49）：连接说明与动作结果合成 <see cref="StatusSlotText"/>，
/// 取词规则见 <see cref="StatusSlotKind"/>（断连遮蔽一切，否则最新结论胜出）；断连时顺带收起撤销条（撤销写的是硬件，服务不在时
/// 它一定失败，留着按钮只会让用户以为还能退回去）。最近一次动作的结论仍单独留在
/// <see cref="LastActionResultText"/>，诊断报告用它——槽里显示什么会随连接态变化，
/// 排障要看的是"上一次动作到底怎么了"。
/// </para>
/// <para>
/// <b>滑块与数字框是同一个值的两个通道</b>（U-44）：拖动只预填输入框、不写硬件，
/// 提交仍走「应用」（<c>power.apply</c>）。拖动过程持续发请求会让 60 s 稳定性窗口
/// 一个接一个地排队，最终落在哪个值取决于响应到达顺序。
/// </para>
/// </remarks>
public sealed class PowerViewModel : ObservableObject
{
    internal bool IsGt37 { get; init; }
    /// <summary>
    /// 自定义输入越界时的提示（B3a：区间来自探针，<b>不写死</b>）。
    /// </summary>
    /// <param name="minW">本机可写下界（W）。</param>
    /// <param name="maxW">本机可写上界（W）。</param>
    /// <returns>待渲染文案；由调用方按当前语言渲染。</returns>
    /// <remarks>
    /// 提示里必须给出<b>这台机器</b>的真实区间：写死 30–70 时，90 W 的机器会拒绝合法输入、
    /// 40 W 的机器会放过注定被服务端拒的值，两种都是"照着一句假话操作"。
    /// </remarks>
    public static L10n DescribeOutOfRange(int minW, int maxW) =>
        L10n.Of("S.Power.Input.OutOfRange", ("min", minW), ("max", maxW));

    /// <summary>成功提示的存活时间（B2：回执看一眼就够，不需要常驻）。</summary>
    public static readonly TimeSpan NoticeLifetime = TimeSpan.FromSeconds(5);

    private readonly IPowerReadSource _source;
    private readonly IPowerControlSource _control;
    private readonly ICapabilitySource? _capabilities;

    /// <summary>提示条 / 撤销条的过期等待器（默认真实 5 s；用例注入可控实现，不必真的等）。</summary>
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    /// <summary>文案来源（见构造参数说明）。</summary>
    private readonly ILocalizer? _localizer;

    private bool _inFlight;
    private bool _isApplying;

    // 保持字段而不是升级为通知属性：开关请求的两侧（置位与 finally 复位）已经各自
    // OnPropertyChanged(IsAutoApplyEnabled) + RaiseCommands()，按钮禁用态在 UI 上是生效的；
    // 它没有像 IsApplying 那样要绑到页面的可见性元素，通知化只会添一层间接。
    private bool _toggleInFlight;
    private bool _isConnected = true;
    private PowerReadDto? _lastRead;

    // 动作结果（曾经就是"提示条"）：状态槽显示什么由它和连接态一起决定，见 StatusSlotText。
    /// <summary>状态槽里那条结论的待渲染文案（<c>null</c> = 没有结论，整行收起）。</summary>
    private L10n? _actionResultMessage;
    private NoticeKind _actionResultKind;

    // 这条结论是不是"传输层失败"打出来的（ShowTransportFailure 是唯一置位点）。
    // 它只用来在重连时作废那句话——不能用文案匹配：文案会改，而"来自传输层"是结构事实。
    private bool _actionResultFromTransport;
    private CancellationTokenSource? _resultCts;
    private Task _resultExpiry = Task.CompletedTask;

    // 探针：_probing 防止进页与恢复两条路径同时探；_probePending 是"这一次要重探"的开关
    // （初值 true = 进页第一次读到之后探一次）；_probeOutcome 记住"为什么没有区间"——
    // 不可写 / 探测失败 / 未连接是三句不同的话，见 IsRangeNotWritable / IsRangeProbeFailed。
    private bool _probing;
    private bool _probePending = true;
    private ProbeOutcome _probeOutcome;
    private int? _rangeMinW;
    private int? _rangeMaxW;
    private double _sliderWatts;

    private PowerTierKind _undoTier = PowerTierKind.Unknown;
    private bool _undoVisible;
    /// <summary>撤销条的待渲染文案（<c>null</c> = 不显示）。</summary>
    /// <remarks>
    /// 存键而不是字符串：档名（"安静/平衡/性能"）是要翻译的，而它来自 <see cref="ShowUndoAfterSuccess"/>
    /// 的**局部入参** <c>appliedKind</c>——切语言时已不可得。存成 <see cref="L10n"/> 就不需要重跑那个方法
    /// （重跑会重置 <c>_undoCts</c>，等于把 5 s 自消重新计时）。
    /// </remarks>
    private L10n? _undoMessage;
    private CancellationTokenSource? _undoCts;
    private Task _undoExpiry = Task.CompletedTask;

    private bool _isQuietActive;
    private bool _isBalancedActive;
    private bool _isPerformanceActive;
    /// <summary>当前功耗行的待渲染文案（**缓存语义不变**：它存的仍是"最后一次成功读到的值"）。</summary>
    /// <remarks>
    /// 原先是渲染好的字符串，作用是<b>防闪</b>：偶发超时那一拍不能把"当前：54 W · 平衡档"抹成"当前：—"，
    /// 否则状态行会在两者之间跳（见 <see cref="Apply"/> 的注释）。改成存键之后防闪语义原样保留，
    /// 只是切语言时能按新语言重渲染——**不是**把它降级成"用 <c>_lastRead</c> 现算"，
    /// 因为 <c>_lastRead</c> 在每一拍非 Ok 时都被置 null，而 <c>_hasCurrentPower</c> 还在。
    /// </remarks>
    private L10n _currentPowerMessage = L10n.Of("S.Power.Current.Unknown");

    // 是否成功读到过一拍。它区分"还没有任何数据"与"有数据但这一拍没读到"：
    // 前者才该显示破折号，后者必须保留上一拍的结论（见 Apply）。
    private bool _hasCurrentPower;
    private double? _sustainedMaxW;
    private Guid? _watchId;
    private long _appliedGeneration;
    internal event Action<string>? VerificationWarning;
    private string _customWatts = string.Empty;
    private bool _lastSealed;
    private bool _autoApplyOnBoot;
    private bool _isAutoApplyKnown;
    private bool _capabilityChecked;
    private bool _capabilitySupported = true;

    /// <summary>创建视图模型。</summary>
    /// <param name="source">只读数据源（<c>power.read</c> 的 UI 侧三态形状）。</param>
    /// <param name="control">
    /// 功耗控制数据源（<c>power.preset</c> / <c>power.apply</c>）。<c>null</c> = 未接入实现
    /// （既有只读用例与无服务环境沿用单参构造，写入口一律"未接入"）。
    /// </param>
    /// <param name="capabilities">能力清单；<c>null</c> = 不做能力门控（单测可用）。</param>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> 为 null。</exception>
    public PowerViewModel(IPowerReadSource source, IPowerControlSource? control = null, ICapabilitySource? capabilities = null)
        : this(source, control, capabilities, delay: null)
    {
    }

    /// <summary>创建视图模型（可注入过期等待器；只给用例用，生产走上面的公开构造）。</summary>
    /// <param name="source">只读数据源。</param>
    /// <param name="control">控制数据源；<c>null</c> = 未接入。</param>
    /// <param name="capabilities">能力清单；<c>null</c> = 不做能力门控。</param>
    /// <param name="delay">
    /// 等待器（时长 + 取消 → 任务）。<c>null</c> = <see cref="Task.Delay(TimeSpan, CancellationToken)"/>。
    /// 之所以做成可注入：5 s 自消与 5 s 撤销必须能被用例验证，而"真的等 5 秒"的用例在 CI 上等于随机失败。
    /// </param>
    /// <param name="localizer">
    /// 文案来源；<c>null</c> = 按宿主解析（有 <c>Application</c> 取字典，否则返回**键名**）。
    /// </param>
    internal PowerViewModel(
        IPowerReadSource source,
        IPowerControlSource? control,
        ICapabilitySource? capabilities,
        Func<TimeSpan, CancellationToken, Task>? delay,
        ILocalizer? localizer = null)
    {
        _localizer = localizer;
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _control = control ?? NotConnectedPowerControlSource.Instance;
        _capabilities = capabilities;
        _delay = delay ?? ((duration, ct) => Task.Delay(duration, ct));

        ApplyQuietCommand = new DelegateCommand(() => ApplyTierAsync(PresetKeys.Quiet), () => CanApply);
        ApplyBalancedCommand = new DelegateCommand(() => ApplyTierAsync(PresetKeys.Balanced), () => CanApply);
        ApplyPerformanceCommand = new DelegateCommand(() => ApplyTierAsync(PresetKeys.Performance), () => CanApply);

        // 自定义入口比三档多一道闸：本机区间未知时没有任何值可以被判为合法，
        // 按钮就不该亮着让用户把数字敲进去再被拒。
        ApplyCustomCommand = new DelegateCommand(ApplyCustomAsync, () => CanApplyCustom);
        UndoCommand = new DelegateCommand(UndoAsync, () => CanApply && _undoVisible);
    }

    /// <summary>服务端 reason 原文 → 字典键（未知 → 通用兜底键）。</summary>
    private static string FanReasonKey(string? reason) =>
        reason is not null && FanReasonText.Keys.TryGetValue(reason, out var key)
            ? key
            : "S.Fan.Reason.Unknown";

    /// <summary>把待渲染文案折成当前语言的字符串。</summary>
    private string Render(L10n message) => LocalizedText.Format(_localizer, message.Key, message.Args);

    /// <summary>语言已切换：把本页"存键 + 现渲染"的属性逐个重发通知。</summary>
    /// <remarks>
    /// <b>不重跑 <c>RefreshAsync</c></b>：那会发一次 <c>power.read</c> 请求，而切语言不是"读数据"的理由。
    /// 也不重跑 <see cref="ShowUndoAfterSuccess"/>：它会重置撤销条的 5 s 计时。
    /// </remarks>
    public void OnLanguageChanged()
    {
        OnPropertyChanged(nameof(CurrentPowerText));
        OnPropertyChanged(nameof(UndoText));
        OnPropertyChanged(nameof(StatusSlotText));
        OnPropertyChanged(nameof(AutoApplyStateText));

        // 区间行是现渲染的（"可设 30–90 W"）：不发通知，绑定不会重取，屏幕上停在旧语言的
        // 连接词上。它不存字段，所以也不必重算区间——只是重新读一遍文案。
        OnPropertyChanged(nameof(RangeText));
    }

    /// <summary>协议词表的三个档位名（与服务端 <c>power.preset.args.preset</c> 同源）。</summary>
    private static class PresetKeys
    {
        public const string Quiet = "quiet";
        public const string Balanced = "balanced";
        public const string Performance = "performance";
    }

    /// <summary>
    /// 最近一次探针的结论（只用于<b>选哪一句说明</b>；区间本身在 <see cref="_rangeMinW"/> 一族）。
    /// </summary>
    /// <remarks>
    /// 三态来自 <see cref="IPowerControlSource.ProbeAsync"/> 的契约，不能合并成布尔值：
    /// "本机不支持"是确定性事实（换台机器才有用），"这一拍探测失败"是暂时状态（等一会儿再试），
    /// "未连接"根本不是机器的问题——三句话对应三种下一步动作。
    /// </remarks>
    private enum ProbeOutcome
    {
        /// <summary>还没探过（进页那一瞬）：什么都不说，别先报一句会被推翻的结论。</summary>
        NotProbed = 0,

        /// <summary>探到了可写区间（<see cref="HasRange"/> 为真）。</summary>
        Writable = 1,

        /// <summary>探到了，但本机不可写（<c>IsWritable=false</c>）。</summary>
        NotWritable = 2,

        /// <summary>这一拍探测失败（超时 / 服务端拒绝 / 报文无法解析）。</summary>
        Unavailable = 3,

        /// <summary>服务不在：交给状态槽说，区间说明行不重复。</summary>
        NotConnected = 4,
    }

    /// <summary>应用安静档（<c>power.preset quiet</c>）。</summary>
    public DelegateCommand ApplyQuietCommand { get; }

    /// <summary>应用平衡档。</summary>
    public DelegateCommand ApplyBalancedCommand { get; }

    /// <summary>应用性能档。</summary>
    public DelegateCommand ApplyPerformanceCommand { get; }

    /// <summary>应用自定义上限（<c>power.apply</c>，stapm = slow = fast = 瓦数）。</summary>
    public DelegateCommand ApplyCustomCommand { get; }

    /// <summary>撤销上一次档位切换（回到切换前那个能被唯一识别的档位；执行后立刻隐藏）。</summary>
    public DelegateCommand UndoCommand { get; }

    /// <summary>
    /// 写命令是否可点：请求进行中或服务未连接时禁点（连点防护 + 断连禁用，档位与自定义共享）。
    /// </summary>
    /// <remarks>
    /// 断连也算进可执行判定，而不是只在页面上贴一句话：入口可点但请求必然失败，
    /// 用户会以为是"这个功能坏了"，而不是"服务没起来"。
    /// </remarks>
    public bool CanApply => !App.ReadOnly && _isConnected && !IsApplying && !_toggleInFlight
        && _capabilitySupported && !_lastSealed;
    internal bool CanApplyFromDesktop => CanApply && _lastRead is not null && Environment.TickCount64 - _tierReadAt <= 5000 &&
        (_capabilities is null || _capabilityChecked);

    /// <summary>
    /// 自定义入口是否可点：在 <see cref="CanApply"/> 之上再要求"本机区间已知"。
    /// </summary>
    /// <remarks>
    /// 区间未知时文本输入是禁用的、滑块是收起的，这时还让「应用」亮着只会产生一次
    /// "点了但什么都没发生"（数字框里是空的）。三档在同样的区间未知下照旧可用：
    /// 档位是服务端常量，不需要区间。
    /// </remarks>
    public bool CanApplyCustom => CanApply && HasRange;

    /// <summary>
    /// 是否有一条功耗写请求在飞（进度条可见性与按钮禁用态的共同来源，E3a）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么是通知属性</b>：写入可能占线约 60 s（服务端稳定性窗口），页面上必须有
    /// "正在写入"的反馈，否则用户会以为没点上而反复点。旧的 <c>_applyInFlight</c> 字段
    /// 只进了 CanApply，页面上什么都看不见。
    /// </para>
    /// <para>
    /// <b>为什么 setter 里顺带 RaiseCommands</b>：<see cref="CanApply"/> 依赖本属性，
    /// 置位/复位与"按钮变灰/恢复"必须同拍——置位侧与 finally 复位侧不再各自手写一遍，
    /// 漏写一侧的缺陷形态（"进行中还能点第二条"）由编译期收敛到一处。
    /// </para>
    /// </remarks>
    public bool IsApplying
    {
        get => _isApplying;
        private set
        {
            if (SetProperty(ref _isApplying, value))
            {
                OnPropertyChanged(nameof(CanApply));
                RaiseCommands();
            }
        }
    }

    /// <summary>
    /// 服务是否连通（初值 <c>true</c>：还没读到结论时不能先把入口禁掉）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么只认明确结论</b>：<c>NotConnected</c> 是装配期或管道级的确定性结论；
    /// 一拍 <c>Unavailable</c>（超时 / 驱动忙）不该把入口永久锁死——下一拍读回来就恢复。
    /// </para>
    /// <para>
    /// <b>为什么成功读取就恢复</b>：服务重启后第一条 <c>power.read</c> 成功，就说明通道回来了；
    /// 若只由"写成功"恢复，用户会卡在"按钮灰着、能读到数"的自相矛盾状态里。
    /// </para>
    /// <para>
    /// <b>为什么恢复时要重探区间</b>（B3a）：断连期间 BIOS / 驱动可能已经换过，而端口契约要求
    /// 探针结果不得缓存——沿用断连前的区间等于拿旧地图导航。
    /// </para>
    /// <para>
    /// <b>为什么恢复时要作废"传输失败"那条结论</b>（B3a-2 审核 P2-1）：它的原文是
    /// "服务未连接，设置未生效"，唯一的证据就是刚才那条断开的管道。连接回来之后这句话仍然
    /// 挂在槽里，用户读到的是"现在服务没连接"——一句已经被现实推翻的话。这里只作废
    /// <b>来自传输层</b>的结论（<see cref="ShowTransportFailure"/> 打的标记）；服务端明确拒绝
    /// 的失败、封印/温度闸的事实都不受连接态影响，继续留着。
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

            if (value)
            {
                _probePending = true;

                if (_actionResultFromTransport)
                {
                    ClearActionResult();
                }
            }
            else
            {
                _capabilityChecked = false;
                // 断连时撤销条必须一起收：撤销要写硬件，服务不在时那条写注定失败，
                // 留着按钮等于承诺一件做不到的事（U-49 的附带项）。
                HideUndo();
            }

            OnPropertyChanged(nameof(CanApply));
            OnPropertyChanged(nameof(CanApplyCustom));
            RaiseRangeHint();
            RaiseStatusSlot();
            RaiseCommands();
        }
    }

    // ------------------------------------------------------------------ 可写区间（探针）

    /// <summary>本机可写下界（W）；探针未成功时为 <c>null</c>。</summary>
    public int? RangeMinW => _rangeMinW;

    /// <summary>本机可写上界（W）；探针未成功时为 <c>null</c>。</summary>
    public int? RangeMaxW => _rangeMaxW;

    /// <summary>区间是否已知（滑块可见、文本输入可用、自定义「应用」可点的唯一判据）。</summary>
    /// <remarks>
    /// 不提供"回退常量"：30–70 是 370 的实测窗口，不是产品契约。回退之后界面在别的机器上
    /// 会画出可以拖、可以敲、一提交就被拒的入口，比"暂时不可自定义"糟糕得多。
    /// </remarks>
    public bool HasRange => _rangeMinW.HasValue && _rangeMaxW.HasValue;

    /// <summary>滑块的左端（区间未知时为 0，此时滑块本来就收起）。</summary>
    public double SliderMinimum => _rangeMinW ?? 0;

    /// <summary>滑块的右端（同上）。</summary>
    public double SliderMaximum => _rangeMaxW ?? 0;

    /// <summary>区间说明行（"可设 30–90 W"；未知时为空串，行随空串收起）。</summary>
    /// <remarks>
    /// <para>
    /// 区间必须<b>显示</b>而不只是约束：用户看不到边界时，越界提示就是"系统在挑刺"；
    /// 看见了边界，越界提示只是把已知规则再说一遍。
    /// </para>
    /// <para>
    /// <b>M11-C1 补漏</b>：这一行原文是代码里拼的中文（<c>$"可设 {min}–{max} W"</c>），
    /// SDS v1.1 的字段清单漏了它——但它绑在 <c>PowerPage.xaml</c> 上，是实打实的上屏文案。
    /// 数字走 <see cref="LocalizedText.Format"/> 的命名占位（按当前区域格式化），语序由文案决定。
    /// </para>
    /// </remarks>
    public string RangeText => HasRange
        ? _sustainedMaxW is { } cap
            ? Render(L10n.Of("S.Power.Range.Burst", ("min", _rangeMinW!.Value), ("max", _rangeMaxW!.Value), ("cap", cap)))
            : Render(L10n.Of("S.Power.Range.Value", ("min", _rangeMinW!.Value), ("max", _rangeMaxW!.Value)))
        : string.Empty;

    /// <summary>
    /// 区间取不到、且原因是"本机不可写"时，是否该出现那句说明。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>三态三句话</b>（与 <see cref="IPowerControlSource.ProbeAsync"/> 的契约一致）：
    /// 不可写 = 这台机器<b>不支持</b>（"本机暂不支持功率区间"，说清了就不要再试）；
    /// 探针这一拍失败 = <b>暂时</b>取不到（"探测失败，暂不可自定义"，下一拍可能就好）；
    /// 未连接 = 服务不在（由状态槽统一说，这一行退场，否则同一件事两句话）。
    /// 合并成一句会把"换台机器也没用"和"等一会儿再试"混为一谈。
    /// </para>
    /// <para>
    /// <b>探针还没跑过时也不出现</b>：进页那一瞬区间必然是空的，先说"取不到"再改口，
    /// 用户读到的是两次结论、一次误报。
    /// </para>
    /// </remarks>
    public bool IsRangeNotWritable =>
        _isConnected && _probeOutcome == ProbeOutcome.NotWritable && !HasRange;

    /// <summary>区间取不到、且原因是这一拍探测失败时，是否该出现那句说明（理由同上）。</summary>
    public bool IsRangeProbeFailed =>
        _isConnected && _probeOutcome == ProbeOutcome.Unavailable && !HasRange;

    /// <summary>
    /// 滑块的当前值（整数 W）。与 <see cref="CustomWatts"/> 是<b>同一个值</b>的两个通道。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不直接绑 <see cref="CustomWatts"/></b>：滑块只认 <c>double</c>，而输入框要能
    /// 呈现"用户正在敲的半截字符串"。让二者各自持有自己的形态、在能解释时互相同步，
    /// 才不会出现"敲到 8 就被滑块改成 30"的抢输入。
    /// </para>
    /// <para>
    /// <b>拖动只预填，不写硬件</b>（用户裁决 D2）：本 setter 只同步输入框文本。
    /// 提交仍由「应用」触发，一次 <c>power.apply</c> 占线可达 60 s，拖动过程连发会让
    /// 最终值取决于响应到达顺序。
    /// </para>
    /// </remarks>
    public double SliderWatts
    {
        get => _sliderWatts;
        set
        {
            // NaN/∞ 必须先挡：Math.Clamp(NaN) 仍是 NaN，Math.Round 也不改它，
            // 于是 (int)NaN 变成 int.MinValue 写进输入框——用户看到一个 -2147483648 W。
            if (!double.IsFinite(value))
            {
                return;
            }

            if (_rangeMinW is not { } min || _rangeMaxW is not { } max)
            {
                // 区间未知时滑块不可见（也不可交互）：不接收程序化写入，避免留下一个越界值。
                return;
            }

            // 吸附在 XAML 侧（IsSnapToTickEnabled + TickFrequency=1）已经做过一次，
            // 这里再夹一次是因为绑定链上还可能来别处的写入（键盘焦点、自动化）。
            var snapped = Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), min, max);
            if (!SetProperty(ref _sliderWatts, snapped))
            {
                return;
            }

            SetProperty(
                ref _customWatts,
                ((int)snapped).ToString(CultureInfo.InvariantCulture),
                nameof(CustomWatts));
        }
    }

    // ------------------------------------------------------------------ 状态槽（U-49）

    /// <summary>
    /// 页内<b>唯一</b>的状态槽：连接说明与动作结果共用一行（U-49）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>取词规则只有两条</b>：①<b>断连遮蔽一切</b>——服务不在时它解释了下游所有失败，
    /// 再叠一句"设置未生效"只会让用户以为出了两个问题；②服务在时<b>最新结论胜出</b>
    /// （失败/事实常驻到下一次动作，成功 5 s 自愈，其余为空）。
    /// </para>
    /// <para>
    /// 之所以不写成"四级优先级表"：那会让人以为槽里可能并存多条结论再挑一条。实际只有
    /// 一个结论槽 + 一个连接态闸门，类别（<see cref="StatusSlotKind"/>）只决定取色与图标。
    /// </para>
    /// <para>
    /// 空串时页面用 <c>Text.Notice</c> 的空串触发器整行收起（不占高度）。
    /// </para>
    /// </remarks>
    public string StatusSlotText
    {
        get
        {
            if (!_isConnected)
            {
                return Render(L10n.Of("S.Power.Hint.NotConnected"));
            }

            return _actionResultKind == NoticeKind.None || _actionResultMessage is not { } message
                ? string.Empty
                : Render(message);
        }
    }

    /// <summary>状态槽的语义类别（决定取色与"✓"图标）。</summary>
    public StatusSlotKind StatusSlotKind => !_isConnected
        ? StatusSlotKind.Disconnected
        : _actionResultKind switch
        {
            NoticeKind.Success => StatusSlotKind.Success,
            NoticeKind.Failure => StatusSlotKind.Failure,
            NoticeKind.Info => StatusSlotKind.Info,
            _ => StatusSlotKind.None,
        };

    /// <summary>是否正在显示成功回执（页面据此显示"✓"图标；失败/事实类不带图标）。</summary>
    public bool IsStatusSlotSuccess => StatusSlotKind == StatusSlotKind.Success;

    /// <summary>状态槽是否该用警示色（失败、事实与断连共用 Warn 橙）。</summary>
    /// <remarks>
    /// 页面用这两个布尔量而不是直接比较 <see cref="StatusSlotKind"/>：布尔触发器是本仓库既有写法
    /// （见 MainWindow 的 IsDebugVisible），不依赖 XAML 把字符串转换成枚举这条隐式规则。
    /// </remarks>
    public bool IsStatusSlotWarning =>
        StatusSlotKind is StatusSlotKind.Failure or StatusSlotKind.Info or StatusSlotKind.Disconnected;

    /// <summary>
    /// 最近一次动作的结论（诊断报告专用；槽里显示什么会随连接态变化，这里不会）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 状态槽在断连时会改说"服务未连接"，排障时需要的却是"上一次动作到底怎么失败的"。
    /// 两个问题两个字段，别让诊断键的含义跟着屏幕上那一行变。
    /// </para>
    /// <para>
    /// 唯一的例外是<b>传输层失败</b>那条结论（B3a-2 审核 P2-1）：它的证据只有断开的管道，
    /// 重连后连诊断里也不该留着——否则报告会把"当时没连上"写成"用户的动作失败了"。
    /// 设备明确拒绝的结论不受影响。
    /// </para>
    /// </remarks>
    public string LastActionResultText => _actionResultMessage is { } message ? Render(message) : string.Empty;

    /// <summary>撤销条是否可见（5 s 内为真）。</summary>
    public bool UndoVisible
    {
        get => _undoVisible;
        private set
        {
            if (SetProperty(ref _undoVisible, value))
            {
                // 撤销按钮的可执行判定跟着它走：条子一收起，命令也必须立刻变灰。
                UndoCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>撤销条文案（"已切到性能档 · 撤销"；隐藏时为空串）。</summary>
    public string UndoText => _undoMessage is { } message ? Render(message) : string.Empty;

    /// <summary>当前这条动作结果的过期任务（用例据此"等提示自消"，不必真的 sleep 5 s）。</summary>
    internal Task ActionResultExpiry => _resultExpiry;

    /// <summary>当前撤销条的过期任务（同上）。</summary>
    internal Task UndoExpiry => _undoExpiry;

    /// <summary>
    /// 档位推断是否可信（默认 = <see cref="PowerTier.IsCalibrated"/>，生产恒为 <c>false</c>）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么未校准就不给撤销</b>：档位带（28–42 / 38–56 / 43–70）是产品约定而不是实测边界，
    /// 370 出厂基线 54/54/65 会被判成"性能"——撤销据此写回，可能把功率设成用户从未选过的那一档。
    /// 撤销的收益只是"少点两下"，代价却是"功率被改成别的值"，不划算：宁可不给。
    /// </para>
    /// <para>
    /// 校准落地（采齐 BIOS 三档指纹）后把 <see cref="PowerTier.IsCalibrated"/> 置 true，撤销条随之出现，
    /// 本类无需再改。用例需要覆盖"校准完成后"的分支，所以它是 <c>internal</c> 而不是常量判断。
    /// </para>
    /// </remarks>
    internal bool TierInferenceTrusted { get; init; } = PowerTier.IsCalibrated;

    /// <summary>自定义上限输入（整数 W；解析与范围校验在应用命令里做）。</summary>
    /// <remarks>
    /// 输入框 → 滑块的同步是<b>有条件的</b>：只有解析得出、且落在这台机器的区间内才移动滑块。
    /// 敲到一半的"8"（下一个字符是 0）或越界的"200"都不该把拇指甩到端点——那会让
    /// "我正在输入"变成"我已经选好了"。
    /// </remarks>
    public string CustomWatts
    {
        get => _customWatts;
        set
        {
            if (!SetProperty(ref _customWatts, value))
            {
                return;
            }

            if (TryResolveCustomWatts(out var watts, out var problem))
            {
                SetProperty(ref _sliderWatts, watts, nameof(SliderWatts));
                if (_lastSealed || !_capabilitySupported) EnsureWritable();
            }
            else if ((_lastSealed || !_capabilitySupported) && problem is { } validation)
            {
                // Disabled actions never execute, but invalid input still needs local feedback.
                ShowActionResult(validation, NoticeKind.Info);
            }
        }
    }

    /// <summary>当前读数命中安静档（高亮三档卡用；"无法判定/读不到"时三张都不高亮）。</summary>
    public bool IsQuietActive => _isQuietActive;

    /// <summary>当前读数命中平衡档。</summary>
    public bool IsBalancedActive => _isBalancedActive;

    /// <summary>当前读数命中性能档。</summary>
    public bool IsPerformanceActive => _isPerformanceActive;

    private long _tierReadAt;
    internal string PanelTier => Environment.TickCount64 - _tierReadAt > 5000 ? "" :
        IsQuietActive ? "silent" : IsBalancedActive ? "balanced" : IsPerformanceActive ? "performance" : "";

    /// <summary>
    /// 档位卡下方的常驻状态行：<c>当前：42 W · 平衡档</c>（D1，审计 #12）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>取 <c>PptFastW</c> 而不是三元组的和</b>：fast 是上限语义，与写入回执/读回同一口径；
    /// 三个数相加既没有物理含义，也会让"42 W"和卡片上的档名对不上。
    /// </para>
    /// <para>
    /// <b>档名与三档卡的高亮同源</b>（<see cref="PowerTier.Infer"/>）：状态行说"平衡档"而
    /// 高亮在性能卡上，是这一屏最伤信任的一种自相矛盾。推断不出唯一档时写"自定义"——
    /// 那是真的（用户设的值不属于任何一档），而不是猜一个。
    /// </para>
    /// <para>
    /// <b>只读不回填</b>：读到值不写回 <see cref="CustomWatts"/>。用户可能正在输入框里改数字，
    /// 刚敲到一半被拍回来的值覆盖，等于把输入吞掉。
    /// </para>
    /// </remarks>
    public string CurrentPowerText => Render(_currentPowerMessage);

    /// <summary>自动恢复开关的当前值（乐观置位；绑定 TwoWay）。</summary>
    /// <remarks>
    /// 拒绝变更时不抛异常，而是重发一次变更通知把 UI 拉回现值——TwoWay 绑定下
    /// UI 已先把勾画上了，必须显式回写才能让"被拒绝的点击"在屏幕上回跳。
    /// </remarks>
    public bool AutoApplyOnBoot
    {
        get => _autoApplyOnBoot;
        set
        {
            if (App.ReadOnly || _toggleInFlight || value == _autoApplyOnBoot)
            {
                // 请求进行中 / 值未变：不接受，回写现值。
                OnPropertyChanged(nameof(AutoApplyOnBoot));
                return;
            }

            SetProperty(ref _autoApplyOnBoot, value);
            _ = ToggleAutoApplyAsync(value);
        }
    }

    /// <summary>偏好是否已知（初值来自 <c>power.read.autoApplyOnBoot</c>；null = 未知）。</summary>
    public bool IsAutoApplyKnown
    {
        get => _isAutoApplyKnown;
        private set
        {
            if (SetProperty(ref _isAutoApplyKnown, value))
            {
                OnPropertyChanged(nameof(AutoApplyStateText));
                OnPropertyChanged(nameof(IsAutoApplyEnabled));
            }
        }
    }

    /// <summary>开关是否可用（只挡"请求进行中"，防快连点交错）。</summary>
    /// <remarks>
    /// <b>为什么未知态也允许操作</b>（2026-11-26 真机）：偏好记录只由这个开关自己写入，
    /// 而"没有记录"就等于"未知"——按旧规则禁用后，用户第一次装机就再也点不动它，
    /// 控件永久死灰（截图即此状态）。未知时勾选 = 用户明确表达"要开"，请求会落库并转为已知。
    /// </remarks>
    public bool IsAutoApplyEnabled => !App.ReadOnly && !_toggleInFlight;

    /// <summary>未知态的说明行（已知时为空串，样式收起）。勾选即可建立偏好记录。</summary>
    public string AutoApplyStateText => IsAutoApplyKnown
        ? string.Empty
        : Render(L10n.Of("S.Power.Auto.Unknown"));

    /// <summary>
    /// 拉取一拍并刷新高亮与偏好。
    /// </summary>
    /// <param name="ct">取消（切页 / 关窗）。</param>
    /// <remarks>
    /// <para>
    /// 上一拍还在飞时直接返回：这不是"丢帧"，而是刻意的背压——把旧值多留一秒，
    /// 好过让慢读在队列里堆积到十几秒之后。
    /// </para>
    /// <para>
    /// <b>读失败静默保留上一帧</b>：M10-4 起页面没有状态行可显示，读不到就保持上一拍的
    /// 高亮与开关（<c>power.read</c> 下一拍自然重试）。
    /// </para>
    /// <para>
    /// <b>写请求进行中不取对账拍</b>：乐观置位期间服务端偏好可能还没落盘，
    /// 这一拍读回的偏好是旧值，拿它对账会把用户刚点的开关弹回去。
    /// </para>
    /// <para>
    /// <b>探针与读拍解耦</b>：区间只在 <see cref="_probePending"/> 时探（进页首拍 / 连接恢复 /
    /// 写成功之后），不跟着 1 Hz 的读拍每秒探一次——端口契约要求探针不得缓存，
    /// 每秒探一次既违背契约，也把写门评估拖进采样节拍。
    /// </para>
    /// </remarks>
    public Task RefreshAsync(CancellationToken ct = default) => RefreshCoreAsync(ct, probeRange: true);
    internal Task ReadForTrayAsync(CancellationToken ct) => RefreshCoreAsync(ct, probeRange: false);

    private async Task RefreshCoreAsync(CancellationToken ct, bool probeRange)
    {
        if (_inFlight || _toggleInFlight || IsApplying)
        {
            return;
        }

        _inFlight = true;
        try
        {
            var generation = _appliedGeneration;
            await EnsureCapabilityAsync(ct).ConfigureAwait(true);

            var result = await _source.ReadAsync(ct).ConfigureAwait(true);
            if (IsApplying || generation != _appliedGeneration) return;
            Apply(result);
            if (_watchId is { } watch) Observe(watch, result.Dto?.Verification);

            if (probeRange && _probePending && result.State == PowerReadState.Ok)
            {
                // 读挂了也要探：区间是写入口的前提，不依赖这一拍读到什么。
                await ProbeRangeAsync(ct).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            // 切页 / 关窗的正常路径：保留上一帧。
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：管道断开 / 服务未启动对用户只有一个含义——这一拍没读到。
            // 页面必须继续可用，不能因为一次读失败把整个 UI 抛进未处理异常。
            Apply(PowerReadResult.Unavailable);
        }
        finally
        {
            _inFlight = false;
        }
    }

    /// <summary>
    /// 登记"区间需要重探"（进页时由壳层调用）；真正探的时机是下一次 <see cref="RefreshAsync"/>。
    /// </summary>
    /// <remarks>
    /// <b>为什么进页不直接探</b>（B3a-2 审核 P3-①）：进页那条路径同时还有一次读拍，两条都在
    /// 同一次 <see cref="RefreshAsync"/> 里按序执行才不会连探两次。壳层只表达"这一页刚进来"，
    /// 何时发请求由读拍的节奏决定——探针要过写门评估，白跑一次是真实的设备开销。
    /// </remarks>
    public void RequestRangeProbe() => _probePending = true;

    /// <summary>
    /// 探一次本机可写区间（<c>power.probe</c>，只读；B3a-1）。
    /// </summary>
    /// <param name="ct">取消（切页 / 关窗）。</param>
    /// <remarks>
    /// <para>
    /// <b>三种失败是三个结论、三句话</b>（B3a-2 审核 P2-2）：未连接 → 状态槽说"服务未连接"，
    /// 区间说明退场；<c>IsWritable=false</c> → "本机暂不支持功率区间"（换台机器才有用）；
    /// 探测这一拍失败 → "探测失败，暂不可自定义"（等下再试）。三种情形下<b>三档都照旧可用</b>
    /// ——档位是服务端常量，与区间无关。
    /// </para>
    /// <para>
    /// <b>不写死回退区间</b>：端口契约明确探针结果不得缓存，随 BIOS / 驱动 / 安全启动变化；
    /// 回退 30–70 会让另一台机器上的滑块"能拖但写不进去"。
    /// </para>
    /// <para>
    /// <b>重入保护 + 待探位早退</b>：没有待探理由时直接返回（进页与连接恢复都会置位，
    /// 不该因此连探两次）；探针在飞时也不叠发。
    /// </para>
    /// </remarks>
    public async Task ProbeRangeAsync(CancellationToken ct = default)
    {
        if (_probing || !_probePending)
        {
            return;
        }

        _probing = true;

        // 待探位在开始时清，而不是在 finally 清：探针在飞时若又有一次写成功把它置了位，
        // 那次置位必须留给下一拍。放在 finally 会把"飞行期间发生的新理由"一起抹掉。
        _probePending = false;
        try
        {
            var result = await _control.ProbeAsync(ct).ConfigureAwait(true);
            ApplyProbe(result);
        }
        catch (OperationCanceledException)
        {
            // 切页 / 关窗：保持上一次的区间结论（下一次进页会重探）。
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 探针炸了 = 这一拍拿不到区间：按"这一拍探测失败"处理，绝不用猜的区间画滑块。
            UiLog.Error("power.probe", "探针异常：" + ex.GetType().Name + " " + ex.Message, ex); // i18n:ignore 仅诊断日志
            SetProbeOutcome(ProbeOutcome.Unavailable, null, null);
        }
        finally
        {
            _probing = false;

            // 结论落地后才允许说话（见 IsRangeNotWritable / IsRangeProbeFailed）。
            RaiseRangeHint();
        }
    }

    /// <summary>把一次探针结论折成区间状态（不可写 / 失败一律清空区间）。</summary>
    private void ApplyProbe(UiReadResult<PowerProbeDto> result)
    {
        if (!result.IsOk)
        {
            // 未连接与"这一拍失败"必须分开：前者是服务不在（交给状态槽），
            // 后者是机器答不上来（区间说明行说"探测失败"）。
            var outcome = result.Status == UiReadStatus.NotConnected
                ? ProbeOutcome.NotConnected
                : ProbeOutcome.Unavailable;

            UiLog.Write("power.probe", "区间不可得：" + result.Status + " " + result.Failure.LogText); // i18n:ignore 仅诊断日志
            SetProbeOutcome(outcome, null, null);
            return;
        }

        var probe = result.Value!;
        if (!probe.IsWritable)
        {
            UiLog.Write("power.probe", "本机不可写，ch=" + probe.ChannelKind); // i18n:ignore 仅诊断日志
            SetProbeOutcome(ProbeOutcome.NotWritable, null, null);
            return;
        }

        // 区间必须是"两个有限数且下小于上"：否则滑块会得到一个退化或反向的域，
        // 拖动时的夹取逻辑会静默把值钉在端点上。
        if (probe.MinW is not { } min || probe.MaxW is not { } max
            || !double.IsFinite(min) || !double.IsFinite(max) || min >= max)
        {
            UiLog.Write("power.probe", "区间非法：min=" + probe.MinW + " max=" + probe.MaxW); // i18n:ignore 仅诊断日志
            SetProbeOutcome(ProbeOutcome.Unavailable, null, null);
            return;
        }

        // 取整后再比一次：30.2–30.8 在 double 上合法，取整后是 31–30——反向的滑块域
        // 会让 WPF 把拇指钉在端点上，看起来像"滑块坏了"。
        var roundedMin = (int)Math.Ceiling(min);
        var roundedMax = (int)Math.Floor(max);
        if (roundedMin >= roundedMax)
        {
            UiLog.Write("power.probe", "区间取整后退化：min=" + roundedMin + " max=" + roundedMax); // i18n:ignore 仅诊断日志
            SetProbeOutcome(ProbeOutcome.Unavailable, null, null);
            return;
        }

        _sustainedMaxW = probe.SustainedMaxW;
        SetProbeOutcome(ProbeOutcome.Writable, roundedMin, roundedMax);
    }

    /// <summary>写入探针结论（区间 + 说明选择），并把派生量一次通知完。</summary>
    private void SetProbeOutcome(ProbeOutcome outcome, int? minW, int? maxW)
    {
        _probeOutcome = outcome;
        SetRange(minW, maxW);
        RaiseRangeHint();
    }

    /// <summary>区间说明行的两个可见性都由"结论 + 区间"决定，改一处就要两处一起重算。</summary>
    private void RaiseRangeHint()
    {
        OnPropertyChanged(nameof(IsRangeNotWritable));
        OnPropertyChanged(nameof(IsRangeProbeFailed));
    }

    /// <summary>写入区间并同步所有派生量（滑块域、区间说明、预填值、命令可用性）。</summary>
    private void SetRange(int? minW, int? maxW)
    {
        if (_rangeMinW == minW && _rangeMaxW == maxW)
        {
            return;
        }

        _rangeMinW = minW;
        _rangeMaxW = maxW;

        OnPropertyChanged(nameof(RangeMinW));
        OnPropertyChanged(nameof(RangeMaxW));
        OnPropertyChanged(nameof(HasRange));
        OnPropertyChanged(nameof(SliderMinimum));
        OnPropertyChanged(nameof(SliderMaximum));
        OnPropertyChanged(nameof(RangeText));
        OnPropertyChanged(nameof(CanApplyCustom));

        // 区间一到就把输入框预填成当前功耗（U-44：不再要求"从零输入"）；
        // 预填之后再把越界的旧值夹回新区间——顺序反了会把预填值当成用户输入。
        PrefillCustomIfEmpty();
        ClampSliderToRange();
        RaiseCommands();
    }

    /// <summary>区间变了（如 30–70 → 40–60）时，把滑块的旧值夹回新区间并与文本保持一致。</summary>
    /// <remarks>
    /// <para>
    /// 滑块与数字框是同一个值的两个通道：只夹一个会让二者当场说谎（拇指在 65、框里写着 65，
    /// 而新上界是 60）。输入框为空时只夹滑块、不写数字——空框是"还没选"，不是"选了 60"。
    /// </para>
    /// <para>
    /// <b>为什么先判 <c>IsFinite</c></b>：区间来自探针读数，NaN/∞ 会顺着
    /// <see cref="Math.Clamp(double, double, double)"/> 原样穿过去（比较全为 false），
    /// 再由 <c>(int)</c> 转成 0 写进数字框——用户看到的"0 W"完全是编出来的。
    /// 宁可不夹：等下一次有效区间再说。
    /// </para>
    /// </remarks>
    private void ClampSliderToRange()
    {
        if (_rangeMinW is not { } min || _rangeMaxW is not { } max)
        {
            return;
        }

        if (!double.IsFinite(min) || !double.IsFinite(max) || !double.IsFinite(_sliderWatts))
        {
            return;
        }

        var clamped = Math.Clamp(_sliderWatts, min, max);
        if (!SetProperty(ref _sliderWatts, clamped, nameof(SliderWatts)))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(_customWatts))
        {
            SetProperty(
                ref _customWatts,
                ((int)clamped).ToString(CultureInfo.InvariantCulture),
                nameof(CustomWatts));
        }
    }

    /// <summary>区间已知且用户还没输入过时，用当前功耗预填（没有读数时滑块先停在区间左端）。</summary>
    /// <remarks>
    /// <para>
    /// 只在输入框为空时填：用户敲了一半的数字不能被读拍或重探吞掉。
    /// </para>
    /// <para>
    /// <b>没有读数就不填数字</b>：滑块停在左端是"还没选"，而把下界写进输入框会让用户以为
    /// 当前就是那个值（探针通常比读拍先回来，这个窗口真实存在）。
    /// </para>
    /// </remarks>
    private void PrefillCustomIfEmpty()
    {
        if (_rangeMinW is not { } min || _rangeMaxW is not { } max || !string.IsNullOrWhiteSpace(_customWatts))
        {
            return;
        }

        if (_lastRead?.PptFastW is not { } fast || !double.IsFinite(fast))
        {
            SetProperty(ref _sliderWatts, min, nameof(SliderWatts));
            return;
        }

        var watts = Math.Clamp((int)Math.Round(fast), min, max);
        SetProperty(ref _customWatts, watts.ToString(CultureInfo.InvariantCulture), nameof(CustomWatts));
        SetProperty(ref _sliderWatts, watts, nameof(SliderWatts));
    }

    private void Apply(PowerReadResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.State == PowerReadState.NotConnected)
        {
            // 明确"本版本未接服务 / 管道没建立"：入口必须灰掉并说明原因（B3）。
            IsConnected = false;
        }

        if (result.State != PowerReadState.Ok || result.Dto is not { } dto)
        {
            // 未接入 / 没读到：清掉命中高亮（它是"这一拍命中哪一档"的结论，不能留）；
            // "当前值"只在<b>明确未接服务</b>时才清成"—"。
            // 偶发超时/设备忙并不等于"功耗值不存在"：每几拍抹一次，状态行就会在
            // "当前：54 W · 平衡档"和"当前：—"之间闪，用户会以为功耗在跳。
            _lastRead = null;
            SetTierHighlight(PowerTierKind.Unknown);
            if (result.State == PowerReadState.NotConnected)
            {
                // 服务没了：旧值不再属于任何一次可验证的读回，留着比清掉更糟。
                _hasCurrentPower = false;
            }

            if (!_hasCurrentPower)
            {
                _currentPowerMessage = L10n.Of("S.Power.Current.Unknown");
                OnPropertyChanged(nameof(CurrentPowerText));
            }

            return;
        }

        // 读到即恢复：服务重启后第一拍读成功就是通道回来了（见 IsConnected 的 remarks）。
        IsConnected = true;
        _lastRead = dto;
        SetTierHighlight(PowerTier.Infer(dto, IsGt37).Kind);
        _currentPowerMessage = DescribeCurrentPower(dto);
        OnPropertyChanged(nameof(CurrentPowerText));
        _hasCurrentPower = true;
        // 区间已知而输入框还空着时，用这一拍的上限预填（U-44：不让用户从零敲）。
        PrefillCustomIfEmpty();

        // 封印位从 power.read.isSealed 取（响应 DTO 没有封印字段，计划 D2/P1）。
        if (_lastSealed != dto.IsSealed)
        {
            _lastSealed = dto.IsSealed;
            if (_lastSealed) ShowActionResult(L10n.Of("S.Power.Hint.Sealed"), NoticeKind.Info);
            else if (_actionResultMessage?.Key == "S.Power.Hint.Sealed") ClearActionResult();
            NotifyWriteAccess();
        }

        // 自动恢复偏好对账（D5）：只在"没有开关请求在飞"时采纳服务端值——
        // 乐观置位期间读回的是旧偏好，采纳它会把用户刚点的开关弹回去。
        if (!_toggleInFlight && dto.AutoApplyOnBoot is { } preference)
        {
            IsAutoApplyKnown = true;
            if (SetProperty(ref _autoApplyOnBoot, preference, nameof(AutoApplyOnBoot)))
            {
                OnPropertyChanged(nameof(IsAutoApplyEnabled));
            }
        }
    }

    /// <summary>三张档位卡的命中高亮："无法判定/读不到"时三张都不高亮（计划 D1）。</summary>
    private void SetTierHighlight(PowerTierKind kind)
    {
        _tierReadAt = Environment.TickCount64;
        SetProperty(ref _isQuietActive, kind == PowerTierKind.Silent, nameof(IsQuietActive));
        SetProperty(ref _isBalancedActive, kind == PowerTierKind.Balanced, nameof(IsBalancedActive));
        SetProperty(ref _isPerformanceActive, kind == PowerTierKind.Performance, nameof(IsPerformanceActive));
    }

    /// <summary>
    /// 点档位：直接下发（界面自动满足服务端确认闸），并立即回一句结果。
    /// </summary>
    /// <remarks>
    /// <b>为什么先写提示再发请求</b>：一次功耗写入要等 60 s 稳定性窗口才回结果，
    /// 等结果再显示等于让界面空转一分钟（用户会以为没点上而反复点）。
    /// 提示是乐观的（Success 类，5 s 自消）；失败时由 <see cref="HandleApplyResult"/> 换一句
    /// 常驻的失败文案，屏幕上的命中高亮由下一拍 <c>power.read</c> 按硬件真相对账。
    /// </remarks>
    private async Task ApplyTierAsync(string kind)
    {
        if (!CanApply || !EnsureWritable())
        {
            return;
        }

        // 撤销点取"这一次动作之前"的读数：成功之后的读拍已经是新档位，那时再记就没有回退目标了。
        var previous = PreviousDeterminedTier();

        // 新动作覆盖旧撤销点：先收起上一条，成功后再挂本次的（失败就没有撤销可言）。
        HideUndo();

        ShowActionResult(L10n.Of("S.Power.Applying"), NoticeKind.Info);
        await SendApplyAsync(kind, previous).ConfigureAwait(true);
    }

    /// <summary>
    /// 应用自定义上限：先做输入本身的校验（解析 + 本机区间），再谈"能不能写"。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>顺序为什么必须是"先校验、后判 CanApply/EnsureWritable"</b>（B3a 审核 P2）：反过来的话，
    /// 在<b>封印</b>或<b>能力不支持</b>这两种"入口还能点、但写不出去"的状态下，用户敲了越界数字
    /// 点「应用」只会得到一句"功率设置暂不可用"，不知道该把数字改成多少——而输入是对是错是
    /// <b>本地结论</b>，与能不能写无关，任何时候都该先给出来。
    /// </para>
    /// <para>
    /// 断连与请求在飞时命令本身就不可执行（<see cref="CanApply"/> 含连接与进行中判定），
    /// 轮不到这里；那两种状态的反馈由状态槽和入口置灰承担。
    /// </para>
    /// <para>
    /// <b>区间未知时直接返回</b>：这种情况下文本输入是禁用的、命令也是不可执行的
    /// （<see cref="CanApplyCustom"/>），走到这里只会是程序化调用；页面上已有一行
    /// 区间说明（不可写 / 探测失败 / 未连接三选一），不重复刷状态槽。
    /// </para>
    /// </remarks>
    private async Task ApplyCustomAsync()
    {
        if (!TryResolveCustomWatts(out var watts, out var outOfRange))
        {
            if (outOfRange is not null)
            {
                // 越界是本地校验结论：不发请求，状态槽说明本机的合法范围。
                ShowActionResult(outOfRange.Value, NoticeKind.Info);
            }

            return;
        }

        if (!CanApply)
        {
            return;
        }

        if (!EnsureWritable())
        {
            return;
        }

        // 自定义瓦数不属于任何一档，"撤销到某一档"没有目标值：这次动作只收掉旧撤销点。
        HideUndo();

        // 发请求前只说"正在做什么"（Info）。成功结论必须等 HandleApplyResult 拿到回执再说：
        // 这里先报"已应用"的话，请求失败时用户会先看到一句假成功（设计 §6.3）。
        ShowActionResult(DescribeCustomApplying(watts), NoticeKind.Info);
        await SendCustomApplyAsync(watts).ConfigureAwait(true);
    }

    /// <summary>解析并校验自定义输入；<paramref name="problem"/> 非空时是给用户看的那句话。</summary>
    private bool TryResolveCustomWatts(out double watts, out L10n? problem)
    {
        watts = 0;
        problem = null;

        if (_rangeMinW is not { } min || _rangeMaxW is not { } max)
        {
            return false;
        }

        if (!int.TryParse(_customWatts.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            || parsed < min || parsed > max)
        {
            problem = DescribeOutOfRange(min, max);
            return false;
        }

        watts = parsed;
        return true;
    }

    /// <summary>发请求前的本地闸门（能力 / 封印）；不放行时顺手写清原因。</summary>
    /// <remarks>
    /// 能力不支持与封印都是"这台机器现在做不到"的事实，用 Info 而不是 Failure：
    /// 用户没有点错什么，只是此刻不行。失败类留给"动作真的发出去了但没生效"。
    /// </remarks>
    private bool EnsureWritable()
    {
        if (!_capabilitySupported)
        {
            ShowActionResult(L10n.Of("S.Power.Hint.CapabilityBlocked"), NoticeKind.Info);
            return false;
        }

        if (_lastSealed)
        {
            // 已知封印就不发——那条请求注定被拒。
            ShowActionResult(L10n.Of("S.Power.Hint.Sealed"), NoticeKind.Info);
            return false;
        }

        return true;
    }

    /// <summary>发送一次档位请求（界面自动带确认）。</summary>
    /// <param name="kind">档位词（<c>quiet</c> / <c>balanced</c> / <c>performance</c>）。</param>
    /// <param name="previousTier">
    /// 本次动作之前的可识别档位（<c>null</c> = 未知/自定义）；成功后据此给 5 s 撤销。
    /// </param>
    private async Task SendApplyAsync(string kind, PowerTierKind? previousTier)
    {
        IsApplying = true;
        try
        {
            // userConfirmed 恒为 true：确认由界面代用户完成（用户点档位就是要这个档位）。
            var result = await _control.ApplyPresetAsync(kind, userConfirmed: true, AutoApplyOnBootParam(), CancellationToken.None)
                .ConfigureAwait(true);

            HandleApplyResult(result, kind, customWatts: null, previousTier);
        }
        catch (OperationCanceledException)
        {
            // 传输层取消 = 没写成：与断连同一句话，用户能做的只有"稍后再试"。
            ShowTransportFailure();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UiLog.Error("power.apply", "preset 异常：" + ex.GetType().Name + " " + ex.Message, ex); // i18n:ignore 仅诊断日志
            ShowTransportFailure();
        }
        finally
        {
            IsApplying = false;
        }
    }

    /// <summary>发送一次自定义上限请求（<c>power.apply</c>），结论处理与档位共用。</summary>
    private async Task SendCustomApplyAsync(double watts)
    {
        IsApplying = true;
        try
        {
            var result = await _control.ApplyCustomWattsAsync(watts, userConfirmed: true, CancellationToken.None)
                .ConfigureAwait(true);

            HandleApplyResult(result, kind: null, watts, previousTier: null);
        }
        catch (OperationCanceledException)
        {
            ShowTransportFailure();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UiLog.Error("power.apply", "custom 异常：" + ex.GetType().Name + " " + ex.Message, ex); // i18n:ignore 仅诊断日志
            ShowTransportFailure();
        }
        finally
        {
            IsApplying = false;
        }
    }

    /// <summary>把一次写结论折成"界面该说什么"：成功给回执（+ 撤销），失败给一句常驻的实话。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么失败不再"撤回提示"</b>（B2）：撤回之后提示条是空的，用户无法区分"没点上"和
    /// "点上了但被拒"——真机上这就是"点了没反应"。现在失败一律留一句：断连/传输失败说
    /// "服务未连接，设置未生效"（用户该去看服务），其余拒绝说"设置未生效，请稍后重试"
    /// （重试已在数据源层静默做过，用户能做的只有稍后再试）。
    /// </para>
    /// <para>
    /// <b>为什么温度两类单独说</b>：它们是需要用户改变行为的事实（等机器降温 / 换个时间再试），
    /// 不是排障噪音；用 Info 是因为"机器在自我保护"不是用户点错了。
    /// </para>
    /// <para>
    /// <b>为什么不给"恢复默认"</b>：协议没有 <c>power.reset</c>，<c>power.apply</c> 只能写三档或
    /// 自定义瓦数；用"平衡档"冒充固件默认会让用户以为回到了出厂状态。因此本轮只提供
    /// "撤销到上一次可识别档位"（B5），页面上也不出现"恢复默认"四个字。
    /// </para>
    /// </remarks>
    private void HandleApplyResult(
        UiReadResult<PowerPresetResult> result,
        string? kind,
        double? customWatts,
        PowerTierKind? previousTier)
    {
        if (!result.IsOk)
        {
            UiLog.Write("power.apply", "传输失败：" + result.Failure.LogText); // i18n:ignore 仅诊断日志

            // 明确的 NotConnected 也要把连接态标灰：同一条管道上的读与写不会一个新一个旧。
            if (result.Status == UiReadStatus.NotConnected) ShowTransportFailure(disconnected: true);
            else
            {
                // A lease denial is a server reply, not evidence of a disconnected pipe.
                var error = result.Failure;
                var message = error.Kind == UiFailureKind.Key && error.Value == "S.Error.LeaseRequestFailed"
                    ? L10n.Of(error.Value, error.Arguments)
                    : L10n.Of("S.Power.Notice.Unconfirmed", ("reason", error.AsArgument()));
                ShowActionResult(message, NoticeKind.Failure);
                HideUndo();
            }
            return;
        }

        var outcome = result.Value!;

        if (outcome.Succeeded)
        {
            ++_appliedGeneration;
            _watchId = outcome.VerificationId;
            if (_watchId is { } id)
            {
                ShowActionResult(L10n.Of("S.Power.Written"), NoticeKind.Success);
                if (kind is not null) ShowUndoAfterSuccess(kind, previousTier);
                _ = WatchVerificationAsync(id);
            }
            else if (customWatts is { } watts)
            {
                // 峰值判定跟着<b>探针给出的上界</b>走（B3a）：70 W 是 370 的窗口上限，不是常量。
                // 峰值也必然高于出厂设定，恢复说明换成"需手动确认"，不再追加开/关的状态句（审核 P2-2）。
                var atPeak = _rangeMaxW is { } max && Math.Abs(watts - max) < 0.5;
                ShowActionResult(
                    atPeak
                        ? DescribeCustomAppliedAtPeak(watts)
                        : DescribeCustomApplied(watts),
                    NoticeKind.Success);
            }
            else
            {
                ShowActionResult(DescribeApplied(kind!, outcome.Readback1s), NoticeKind.Success);
                ShowUndoAfterSuccess(kind!, previousTier);
            }

            // 写成功是"通道真的动过"的时刻：区间可能已经变了（BIOS 切换 / 驱动重载），重探一次。
            _probePending = true;

            UiLog.Write(
                "power.apply",
                $"成功 preset={kind ?? "custom"} readback={outcome.Readback1s?.ToString(CultureInfo.InvariantCulture) ?? "-"}"); // i18n:ignore 仅诊断日志
            _ = RefreshAfterWriteAsync();
            return;
        }

        UiLog.Write("power.apply", $"失败 preset={kind ?? "custom"} reason={outcome.Reason}"); // i18n:ignore 仅诊断日志

        switch (outcome.Reason)
        {
            case PowerLimitService.ReasonTemperatureGate:
                ShowActionResult(L10n.Of("S.Power.Hint.TemperatureGate"), NoticeKind.Info);
                break;

            case PowerLimitService.ReasonTemperatureGateUnavailable:
                ShowActionResult(L10n.Of("S.Power.Hint.TemperatureGateUnavailable"), NoticeKind.Info);
                break;

            default:
                // 其余（confirmation-required / readback-mismatch / device-busy / sealed …）只说结论。
                ShowActionResult(L10n.Of("S.Power.Notice.Rejected"), NoticeKind.Failure);
                break;
        }
    }

    /// <summary>传输层失败 / 断连的统一出口（B2：这两件事对用户是同一句话）。</summary>
    /// <param name="disconnected">是否接到了明确的"未连接"结论（是则连入口一起灰掉）。</param>
    /// <remarks>
    /// 打上 <see cref="_actionResultFromTransport"/> 标记：这条结论的<b>唯一证据</b>是断开的管道，
    /// 连接一回来它就自动作废（见 <see cref="IsConnected"/>）。服务端拒绝的失败不打这个标记——
    /// 那是设备给的结论，与连接态无关，重连后仍然成立。
    /// </remarks>
    private void ShowTransportFailure(bool disconnected = false)
    {
        if (disconnected && _isConnected)
        {
            IsConnected = false;
        }

        ShowActionResult(disconnected ? L10n.Of("S.Power.Notice.NotConnected")
            : L10n.Of("S.Power.Notice.Unconfirmed", ("reason", L10n.Of("S.Error.ControlUnavailable"))),
            NoticeKind.Failure, fromTransport: disconnected);
        HideUndo();
    }

    /// <summary>
    /// 记下一次动作的结论，并按类别决定它活多久（成功 5 s 自消；失败/事实常驻）。
    /// </summary>
    /// <param name="text">给人看的一句结论。</param>
    /// <param name="kind">语义类别（决定取色与存活时间）。</param>
    /// <param name="fromTransport">
    /// 这条结论是否只由"传输层不通"支撑（重连后要作废）。默认 <c>false</c>。
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>为什么在 VM 里计时而不是在视图里</b>：切页再回来、窗口重绘都不该重置或延续这条结论，
    /// 只有"下一次动作"能替换它。视图计时器会被这两件事打断，VM 的 CTS 不会。
    /// </para>
    /// <para>
    /// <b>为什么这里不直接写 <c>StatusSlotText</c></b>：状态槽显示什么还要过连接态这一层
    /// （断连遮蔽一切，见 <see cref="StatusSlotKind"/>）。这里只维护"动作结果"这一半事实，
    /// 断连期间它照样被记下来，供诊断报告的"最近动作"使用。
    /// </para>
    /// </remarks>
    private void ShowActionResult(L10n message, NoticeKind kind, bool fromTransport = false)
    {
        // 上新结论先掐掉上一条的计时：否则旧的过期回调会把新的成功回执一起抹掉。
        _resultCts?.Cancel();
        _resultCts?.Dispose();
        _resultCts = null;
        _resultExpiry = Task.CompletedTask;

        _actionResultMessage = message;
        _actionResultFromTransport = fromTransport;
        SetActionResultKind(kind);
        RaiseStatusSlot();
        OnPropertyChanged(nameof(LastActionResultText));

        if (kind != NoticeKind.Success)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _resultCts = cts;
        _resultExpiry = ExpireActionResultAsync(cts);
    }

    /// <summary>作废当前结论（目前只有一个来源：重连后清掉"传输失败"那句话）。</summary>
    /// <remarks>
    /// 与"成功 5 s 自愈"走同一条清理路径（掐计时 + 清文本 + 清类别 + 通知），
    /// 区别只是触发条件：一个是时间到了，一个是前提消失了。
    /// </remarks>
    private void ClearActionResult()
    {
        _resultCts?.Cancel();
        _resultCts?.Dispose();
        _resultCts = null;
        _resultExpiry = Task.CompletedTask;

        _actionResultMessage = null;
        _actionResultFromTransport = false;
        SetActionResultKind(NoticeKind.None);
        RaiseStatusSlot();
        OnPropertyChanged(nameof(LastActionResultText));
    }

    private async Task ExpireActionResultAsync(CancellationTokenSource cts)
    {
        try
        {
            await _delay(NoticeLifetime, cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 已被下一次动作替换：这条结论的使命结束了，不是错误。
            return;
        }

        if (cts.IsCancellationRequested)
        {
            // 等待器可能不理会取消令牌，所以再确认一次"我还是当前这条"。
            return;
        }

        _actionResultMessage = null;
        SetActionResultKind(NoticeKind.None);
        RaiseStatusSlot();
        OnPropertyChanged(nameof(LastActionResultText));
        _resultCts = null;
        _resultExpiry = Task.CompletedTask;
        cts.Dispose();
    }

    private void SetActionResultKind(NoticeKind kind)
    {
        if (_actionResultKind == kind)
        {
            return;
        }

        _actionResultKind = kind;
    }

    /// <summary>状态槽是计算属性：任一依赖项（连接态 / 动作结果）变了就整体重算。</summary>
    private void RaiseStatusSlot()
    {
        OnPropertyChanged(nameof(StatusSlotText));
        OnPropertyChanged(nameof(StatusSlotKind));
        OnPropertyChanged(nameof(IsStatusSlotSuccess));
        OnPropertyChanged(nameof(IsStatusSlotWarning));
    }

    /// <summary>上一次读到的、能<b>唯一</b>识别的档位；未知/无法判定返回 <c>null</c>。</summary>
    /// <remarks>
    /// 只认 Silent/Balanced/Performance：<see cref="PowerTierKind.Unknown"/>（分量缺读）与
    /// <see cref="PowerTierKind.Indeterminate"/>（带交叠收敛不出）都不足以下结论。
    /// 撤销要写的是"用户刚才所在的那一档"，猜错一档的代价是功率被设成另一个值——宁可不给撤销。
    /// </remarks>
    private PowerTierKind? PreviousDeterminedTier()
    {
        if (_lastRead is not { } read)
        {
            return null;
        }

        var tier = PowerTier.Infer(read, IsGt37);
        return tier.IsDetermined ? tier.Kind : null;
    }

    /// <summary>成功后挂出 5 s 撤销条（不可信 / 上一档不可识别 / 与目标档相同时一律不给）。</summary>
    /// <remarks>
    /// 两道闸各自拦一类"假撤销"：未校准拦"猜错档"（见 <see cref="TierInferenceTrusted"/>）；
    /// 上一档 == 本次目标档拦"空撤销"——重复点同一张卡时撤销等于把同一个值再写一遍，
    /// 按钮亮着却什么也没回退，比没有撤销更让人困惑。
    /// </remarks>
    private void ShowUndoAfterSuccess(string appliedKind, PowerTierKind? previous)
    {
        if (!TierInferenceTrusted
            || previous is not { } tier
            || string.Equals(PresetKeyOf(tier), appliedKind, StringComparison.Ordinal))
        {
            HideUndo();
            return;
        }

        _undoTier = tier;
        _undoMessage = L10n.Of("S.Power.Undo.Switched", ("tier", L10n.Of(TierKey(appliedKind))));
        OnPropertyChanged(nameof(UndoText));
        UndoVisible = true;
        StartUndoExpiry();
    }

    private void StartUndoExpiry()
    {
        _undoCts?.Cancel();
        _undoCts?.Dispose();

        var cts = new CancellationTokenSource();
        _undoCts = cts;
        _undoExpiry = ExpireUndoAsync(cts);
    }

    private async Task ExpireUndoAsync(CancellationTokenSource cts)
    {
        try
        {
            await _delay(NoticeLifetime, cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 已被新动作覆盖或被撤销执行：本条计时作废。
            return;
        }

        if (cts.IsCancellationRequested)
        {
            return;
        }

        HideUndo();
    }

    /// <summary>收起撤销条（同时作废它的计时）。</summary>
    private void HideUndo()
    {
        _undoCts?.Cancel();
        _undoCts?.Dispose();
        _undoCts = null;
        _undoExpiry = Task.CompletedTask;
        _undoTier = PowerTierKind.Unknown;

        UndoVisible = false;
        _undoMessage = null;
        OnPropertyChanged(nameof(UndoText));
    }

    /// <summary>撤销：把上一次那个档位重新写下去。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么先隐藏再写</b>：撤销条是"5 s 内可用一次"的时间窗，不是一条历史链——
    /// 允许链式撤销就得保存整段历史，而用户心智里"撤销"只是"我刚才点错了，退回去"。
    /// </para>
    /// <para>
    /// <b>为什么这次写不产生新撤销点</b>：调用 <see cref="SendApplyAsync"/> 时传
    /// <c>previousTier: null</c>，成功也不会再挂一条——否则点一次撤销会变出"撤销撤销"。
    /// </para>
    /// </remarks>
    private async Task UndoAsync()
    {
        if (!CanApply || !_undoVisible)
        {
            HideUndo();
            return;
        }

        var tier = _undoTier;
        HideUndo();

        if (PresetKeyOf(tier) is not { } kind || !EnsureWritable())
        {
            return;
        }

        ShowActionResult(L10n.Of("S.Power.Applying"), NoticeKind.Info);
        await SendApplyAsync(kind, previousTier: null).ConfigureAwait(true);
    }

    /// <summary>可识别档位 → 协议档位词（<c>null</c> = 不是三档之一）。</summary>
    private static string? PresetKeyOf(PowerTierKind tier) => tier switch
    {
        PowerTierKind.Silent => PresetKeys.Quiet,
        PowerTierKind.Balanced => PresetKeys.Balanced,
        PowerTierKind.Performance => PresetKeys.Performance,
        _ => null,
    };

    /// <summary>档位键 → **字典键**（复用既有的 <c>S.Power.Tier.*</c>，值就是"安静/平衡/性能"）。</summary>
    /// <remarks>
    /// 返回键而不是名字：这条路既服务"已切到{X}档 · 撤销"，也服务状态行的档名后缀。
    /// 原实现返回中文字面量，切英文后两处都会留中文。
    /// </remarks>
    private static string TierKey(string kind) => kind switch
    {
        PresetKeys.Quiet => "S.Power.Tier.Quiet",
        PresetKeys.Balanced => "S.Power.Tier.Balanced",
        PresetKeys.Performance => "S.Power.Tier.Performance",
        _ => "S.Power.Tier.Custom",
    };

    /// <summary>同上的枚举重载（<see cref="PowerTierKind"/> 与 <see cref="PresetKeys"/> 是两套词）。</summary>
    private static string TierKey(PowerTierKind kind) => kind switch
    {
        PowerTierKind.Silent => "S.Power.Tier.Quiet",
        PowerTierKind.Balanced => "S.Power.Tier.Balanced",
        PowerTierKind.Performance => "S.Power.Tier.Performance",
        _ => "S.Power.Tier.Custom",
    };

    /// <summary>写请求随带的 autoApplyOnBoot：开关已知时随写提交（一次请求同时落档位与偏好）。</summary>
    /// <remarks>未知态（还没读到偏好）传 <c>null</c> = 不改，由服务端保持现值。</remarks>
    private bool? AutoApplyOnBootParam() => IsAutoApplyKnown ? _autoApplyOnBoot : null;

    /// <summary>写成功后取一拍刷新高亮与封印位；对账拍被开关请求占用时让位（下个节拍自然补上）。</summary>
    /// <remarks>
    /// 不会抛异常：<see cref="RefreshAsync"/> 内部把一切失败折成静默保留上一帧，
    /// 延迟本身用 <see cref="CancellationToken.None"/>，没有可取消点。
    /// </remarks>
    private async Task RefreshAfterWriteAsync()
    {
        await Task.Delay(50, CancellationToken.None).ConfigureAwait(true);
        await RefreshAsync(CancellationToken.None).ConfigureAwait(true);
    }

    // The power page may be closed or the desktop parked. Poll after each service
    // checkpoint and allow a short grace period for slow systems and a reconnect.
    private async Task WatchVerificationAsync(Guid id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        try
        {
            foreach (int seconds in new[] { 2, 10, 50, 3, 4 })
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds), timeout.Token).ConfigureAwait(true);
                if (_watchId != id) return;
                if (IsApplying) continue;
                var result = await _source.ReadAsync(timeout.Token).ConfigureAwait(true);
                Observe(id, result.Dto?.Verification);
                if (_watchId != id) return;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UiLog.Write("power.verify", ex.GetType().Name);
        }
        Observe(id, new PowerVerification(id, PowerVerification.Unavailable));
    }

    internal void StopVerification() => _watchId = null;

    private void Observe(Guid id, PowerVerification? state)
    {
        if (IsApplying || id != _watchId || state is null) return;
        if (state.Id != id || state.Status == PowerVerification.Matched)
        {
            _watchId = null;
            return;
        }
        if (state.Status == PowerVerification.Pending) return;
        _watchId = null;
        var message = state.Status switch
        {
            PowerVerification.Mismatch when state.ExpectedW is { } expected && state.ActualW is { } actual =>
                L10n.Of("S.Power.Drift", ("field", state.Component switch
                    { "Stapm" => "STAPM", "Slow" => "PPT Slow", _ => "PPT Fast" }),
                    ("expected", Math.Round(expected, 1)), ("actual", Math.Round(actual, 1))),
            PowerVerification.Mismatch => L10n.Of("S.Power.InvalidLimits"),
            _ => L10n.Of("S.Power.Unverified"),
        };
        ShowActionResult(message, NoticeKind.Failure);
        VerificationWarning?.Invoke(Render(message));
    }

    /// <summary>状态行文案：`当前：42 W · 平衡档`（D1）。</summary>
    /// <remarks>
    /// 三个分量缺任一（<see cref="PowerTierKind.Unknown"/>）时 <c>PptFastW</c> 也可能还在——
    /// 但档位说不清就不该编一个档名，此时仍显示瓦数 + "自定义"？<b>不</b>：分量缺读说明这一拍
    /// 没读全，"自定义"是我们没读到档位、不是用户设了自定义，两者对用户的意义相反。
    /// 因此缺分量直接落到"当前：—"，与三张卡全不亮保持一致。
    /// </remarks>
    private L10n DescribeCurrentPower(PowerReadDto read)
    {
        var tier = PowerTier.Infer(read, IsGt37);
        if (read.PptFastW is not { } fast || !double.IsFinite(fast) || tier.Kind == PowerTierKind.Unknown)
        {
            return L10n.Of("S.Power.Current.Unknown");
        }

        // "档"字进模板：英文说 "Current: 54 W · Balanced"，中文说 "当前：54 W · 平衡档"。
        // 拼在代码里就只能拼出一种语言（B2 的教训）。
        // 自定义换成不带"档"的模板：原实现的自定义后缀是"自定义"，加了"档"就变成"自定义档"。
        return tier.Kind == PowerTierKind.Indeterminate
            ? L10n.Of(
                "S.Power.Current.CustomValue",
                ("watts", Math.Round(fast, 2, MidpointRounding.AwayFromZero)),
                ("tier", L10n.Of(TierKey(tier.Kind))))
            : L10n.Of(
                "S.Power.Current.Value",
                ("watts", Math.Round(fast, 2, MidpointRounding.AwayFromZero)),
                ("tier", L10n.Of(TierKey(tier.Kind))));
    }

    /// <summary>
    /// 成功文案：只说"哪个档位、上限多少"，不带读回值。
    /// </summary>
    /// <remarks>
    /// 读回是排障证据（ASCII "读回" 与一位小数对用户没有决策价值），进诊断报告。
    /// 上限值取自服务端读回的 <b>PPT-fast</b>（V0.05 起，见 SmuPowerLimitProvider 的注释）；
    /// 乐观提示阶段还没有读回，用出厂常量补齐——两者同源，不会出现"65 变 54"。
    /// </remarks>
    private static L10n DescribeApplied(string kind, double? readback)
    {
        var watts = readback;
        var tier = L10n.Of(TierKey(kind));
        return watts is { } value
            ? L10n.Of("S.Power.Applied.Value", ("tier", tier), ("watts", value))
            : L10n.Of("S.Power.Applied.NoValue", ("tier", tier));
    }

    /// <summary>发请求前的中性提示：只描述"正在做什么"，成败由回执句给出（设计 §6.3）。</summary>
    /// <remarks>
    /// 用省略号而不是句号：句号读起来像结论，而这一刻硬件还没开始写。
    /// </remarks>
    private static L10n DescribeCustomApplying(double watts) =>
        L10n.Of("S.Power.Custom.Applying", ("watts", watts));

    /// <summary>
    /// 自定义应用成功的回执（设计 §6.1）：数值后附一句"恢复开关现在是什么状态"。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么是条件式说明而不是"将自动恢复"</b>：高于出厂设定的值下次开机会被确认闸跳过，
    /// 按开关状态断言结果就是空头承诺；"不高于出厂设定时会自动恢复"是唯一永远成立的说法。
    /// </para>
    /// <para>
    /// <b>开关未知（还没读到偏好）时不猜</b>：只回"已应用 X W"。把未知渲染成"已关闭"
    /// 或"已开启"都是在替服务端撒谎，而用户没有任何办法从这一屏看出它是猜的。
    /// </para>
    /// </remarks>
    private L10n DescribeCustomApplied(double watts)
    {
        // 未知偏好时不加后缀（D5：null ≠ false，不许把"未知"渲染成"已关闭"）。
        // 后缀整句成键：中文用括号接在后面，英文的语序与括号规则不同，拼不出来。
        var applied = L10n.Of("S.Power.Custom.Applied", ("watts", watts));
        if (!IsAutoApplyKnown)
        {
            return applied;
        }

        return L10n.Of(
            _autoApplyOnBoot ? "S.Power.Custom.AppliedAutoOn" : "S.Power.Custom.AppliedAutoOff",
            ("base", applied));
    }

    /// <summary>
    /// 自定义 70 W（峰值）的成功回执（审核 P2-2）：一句事实 + 一句峰值警示。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不复用 <see cref="DescribeCustomApplied"/></b>：那一条会按开关拼"开机恢复已开启：
    /// 不高于出厂设定时会自动恢复"，与紧随其后的"70 W 是瞬时峰值上限"落在同一行里互相打脸——
    /// 70 W 必然高于出厂设定，这句恢复承诺在这次动作上不成立。此处只陈述确定事实。
    /// </para>
    /// <para>
    /// <b>两句话由一条模板拼</b>（<c>S.Power.Custom.AppliedAtPeakWithNotice</c>）：中文用「。」、
    /// 英文用「. 」，标点与语序都随语言走；原实现是"回执 + 中文句号 + 峰值常量"在代码里拼，
    /// 那等于把中文标点写死在代码里，英文界面会拼出「。」。
    /// </para>
    /// </remarks>
    private static L10n DescribeCustomAppliedAtPeak(double watts) =>
        L10n.Of(
            "S.Power.Custom.AppliedAtPeakWithNotice",
            ("applied", L10n.Of(
                "S.Power.Custom.AppliedAtPeak",
                ("base", L10n.Of("S.Power.Custom.Applied", ("watts", watts))))),
            ("notice", L10n.Of("S.Power.Custom.PeakNotice")));

    /// <summary>
    /// 自动恢复开关的后台发送（D5）：settings-only，零硬件写。
    /// </summary>
    /// <remarks>
    /// 失败回跳到发送前的值并提示；成功保持乐观值，等下一拍 read 对账。
    /// <c>_toggleInFlight</c> 在整个请求期间挡住新的切换与写命令——快连点的每一次点击
    /// 都会与上一次请求交错，谁也说不清最终落在哪个值上。
    /// </remarks>
    private async Task ToggleAutoApplyAsync(bool enabled)
    {
        // 先置位再发请求：挡住并发切换与写命令。
        _toggleInFlight = true;
        OnPropertyChanged(nameof(IsAutoApplyEnabled));
        RaiseCommands();
        try
        {
            var result = await _control.SetAutoApplyOnBootAsync(enabled, CancellationToken.None).ConfigureAwait(true);

            if (!result.IsOk || result.Value is not { } outcome || !outcome.Succeeded)
            {
                // 服务端没接受：回跳 + 提示。_toggleInFlight 保护下不会有并发切换，
                // 回跳目标就是"发送前的现值"取反。
                SetProperty(ref _autoApplyOnBoot, !enabled, nameof(AutoApplyOnBoot));
                // reason 走词表键（嵌套 L10n）：先渲染成字符串再拼，切语言就只剩中文。
                var reason = result.IsOk ? result.Value?.Reason : result.Failure.Value;
                ShowActionResult(
                    L10n.Of("S.Power.Auto.NotSaved", ("reason", L10n.Of(FanReasonKey(reason)))),
                    NoticeKind.Failure);
            }
            else
            {
                IsAutoApplyKnown = true;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SetProperty(ref _autoApplyOnBoot, !enabled, nameof(AutoApplyOnBoot));
            ShowActionResult(
                L10n.Of("S.Power.Auto.NotSaved", ("reason", UiText.Sanitize(ex.Message))),
                NoticeKind.Failure);
        }
        finally
        {
            _toggleInFlight = false;
            OnPropertyChanged(nameof(IsAutoApplyEnabled));
            RaiseCommands();
        }
    }

    /// <summary>
    /// 能力门控（复用 fan 的 <c>ICapabilitySource</c> 形态，判定 <c>FR-05.power.limit</c>）。
    /// </summary>
    /// <remarks>
    /// 能力未知 ≠ 不支持：这一拍取不到就下拍再取，不能据此禁用写入入口；
    /// 能力清单未接入（本版本没有客户端）时同样不禁用——控制源自己会给"未接入"的结论。
    /// </remarks>
    private async Task EnsureCapabilityAsync(CancellationToken ct)
    {
        if (_capabilityChecked || _capabilities is null)
        {
            return;
        }

        var capability = await _capabilities.ReadAsync(ct).ConfigureAwait(true);
        if (capability.Status == UiReadStatus.NotConnected)
        {
            _capabilityChecked = true;
            return;
        }

        if (!capability.IsOk)
        {
            return;
        }

        _capabilityChecked = true;
        _capabilitySupported = capability.Value!.IsSupported(CapabilityFeatureIds.PowerFeatureId);
        if (_capabilitySupported && _actionResultMessage?.Key == "S.Power.Hint.CapabilityBlocked") ClearActionResult();
        NotifyWriteAccess();
        if (!_capabilitySupported)
        {
            // 首次判定即说明"这台机器不支持"，用户不用点了才知道。
            ShowActionResult(L10n.Of("S.Power.Hint.CapabilityBlocked"), NoticeKind.Info);
        }
    }

    private void NotifyWriteAccess()
    {
        OnPropertyChanged(nameof(CanApply));
        OnPropertyChanged(nameof(CanApplyCustom));
        RaiseCommands();
    }

    private void RaiseCommands()
    {
        ApplyQuietCommand.RaiseCanExecuteChanged();
        ApplyBalancedCommand.RaiseCanExecuteChanged();
        ApplyPerformanceCommand.RaiseCanExecuteChanged();
        ApplyCustomCommand.RaiseCanExecuteChanged();
        UndoCommand.RaiseCanExecuteChanged();
    }
}
