using System.Collections.ObjectModel;
using System.Reflection;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using AOOSTAR.Application.Display;
using AOOSTAR.Domain;
using AOOSTAR.UI.Services;
using AOOSTAR.UI.Services.Diagnostics;
using AOOSTAR.UI.Services.Localization;
using AOOSTAR.UI.Views;

namespace AOOSTAR.UI.ViewModels;

/// <summary>拓扑变更完成后的事件参数（供壳层启动"迁移 → 覆盖层 → 倒计时"流程，SDS #80.6–#80.8）。</summary>
public sealed class TopologyChangeEventArgs : EventArgs
{
    /// <summary>构造。</summary>
    /// <param name="result">服务的返回（必定 <c>Ok</c>；失败路径已在服务里回滚）。</param>
    /// <param name="builtInActive">切换后自带显示器是否活动。</param>
    /// <param name="pendingKind">
    /// 本次 pending 的类型（B3b-1）：拓扑与分辨率两种变更共用同一个覆盖层，
    /// 但"保持/恢复"落到不同的服务入口、文案也不同。默认拓扑 = 既有调用点不必改动。
    /// </param>
    public TopologyChangeEventArgs(
        DisplayOperationResult result,
        bool builtInActive,
        PendingKind pendingKind = PendingKind.Topology)
    {
        Result = result;
        BuiltInActive = builtInActive;
        PendingKind = pendingKind;
    }

    /// <summary>服务的返回。</summary>
    public DisplayOperationResult Result { get; }

    /// <summary>切换后自带显示器是否活动（决定窗口该迁到哪块屏）。</summary>
    public bool BuiltInActive { get; }

    /// <summary>本次 pending 的类型（决定覆盖层文案与超时后的回滚入口）。</summary>
    public PendingKind PendingKind { get; }
}

/// <summary>
/// 设置页「显示模式」三选一的取值（SDS §5.9；与 <see cref="TopologyKind"/> 一一对应，复制态单列）。
/// </summary>
/// <remarks>
/// <b>为什么不直接用 <see cref="TopologyKind"/></b>：它有一个 <c>Cloned</c> 与 <c>Unknown</c>，
/// 两者都不是用户能选的目标（复制态既不是扩展也不是"仅内置"，读不出来时更不能假装用户选了某个）。
/// 把"可选项"与"读到的形态"分开之后，"回填"这件事必须显式处理 <c>Cloned/Unknown</c>——
/// 那时三选一全部不选中，用户能看出"当前不在我设置的那三种里"。
/// </remarks>
public enum DisplayModeChoice
{
    /// <summary>扩展（两块都亮，控制中心在内置屏）。</summary>
    Extended,

    /// <summary>仅内置（关掉外接屏）。</summary>
    InternalOnly,

    /// <summary>仅外接（关掉自带屏，控制中心在外接屏）。</summary>
    ExternalOnly,
}

/// <summary>
/// 设置页视图模型：三功能区（显示适配 / 触控绑定 / 显示器开关）的状态、命令、禁用原因与证据。
/// </summary>
/// <remarks>
/// <para>
/// <b>本类只表达意图</b>（SDS #72.1）：每个命令体里都只调
/// <see cref="DisplaySessionService"/> 的一个方法，<b>不</b>直接碰 <c>IDisplayPlatform</c>。
/// 顺序、幂等、读回、回滚、快照全在服务里，因此"关屏之前要确认看门狗"这类约束
/// 不会因为 UI 少写了一行而丢失。
/// </para>
/// <para>
/// <b>禁用原因必须可见</b>（X20 / ADR-05 的 <c>ControlUnavailable</c>）：按钮置灰的同时
/// 在下方给一句话说明。<b>界面上只写人话</b>——枚举名（<see cref="DisplayCode"/>）进证据框，
/// 复制出去仍能定位到是哪条判定拦下的；让用户读 <c>NoBuiltIn</c> 这种前缀只是把实现细节当文案。
/// </para>
/// <para>
/// <b>证据区是可复制的只读文本框</b>，不是一堆 <c>TextBlock</c>：
/// 5 寸屏上排查问题靠的是"把这段贴出来"，不可选中的文字等于没有证据。
/// </para>
/// </remarks>
public sealed class SettingsViewModel : ObservableObject
{
    private readonly DisplaySessionService _service;
    private readonly Func<bool> _backupExists;
    private readonly Func<DisplayCode?> _escapeHatchState;
    private readonly Action<DisplayCode?, string> _report;
    private readonly Func<IReadOnlyList<KeyValuePair<string, string>>>? _diagnosticFacts;

    /// <summary>用户勾选过的设备路径集合（刷新后据此恢复勾选状态）。</summary>
    private readonly HashSet<string> _selectedPaths = new(StringComparer.OrdinalIgnoreCase);

    private DisplayTarget? _target;
    private DisplayTarget? _builtIn;
    private DisplayState? _state;
    private DisplayOperationResult? _lastResolution;
    private DisplayOperationResult? _lastTouch;
    private DisplayOperationResult? _lastToggle;
    private bool _isRemoteSession;
    private bool _degraded;
    private bool _seededSelection;
    private double _scale = 1.0;
    private double _netScale = 1.0;
    private double _dpiScale = 1.0;

    // ---- 显示模式（SDS §5.9）：选择值与"已生效值"分开，应用按钮只在两者不同时可点 ----
    // 为什么要分开：三选一是待应用的意图，不能每次 5 s 复核都把它重置回当前拓扑，
    // 否则用户点完「仅外接」还没来得及点「应用」就被刷回「扩展」。
    private DisplayModeChoice? _selectedMode = DisplayModeChoice.InternalOnly;
    private TopologyKind _lastTopology = TopologyKind.Unknown;

    // 上一次 <see cref="Refresh"/> 读回的生效拓扑：与 _lastTopology 分开是因为后者同时承担
    // "三选一要不要回填"的职责（UpdateDisplaySelection 里会被改写），混用会让两个判据互相污染。
    private TopologyKind _lastEffectiveTopology = TopologyKind.Unknown;
    private ExtendedLayout _layout = ExtendedLayout.BuiltInRight;
    private bool _isLockedMode;
    private bool _canApplyDisplayMode;
    private bool _canSelectExtended;
    private bool _canSelectInternalOnly;
    private bool _canSelectExternalOnly;
    // 显示区文案全部"存键 + 现渲染"（M11-C2）：切语言时由 OnLanguageChanged 重发通知。
    // 存渲染结果是本项目最贵的一类缺陷——界面停在旧语言，而截图验收看不出来（两种语言都通顺）。
    private readonly TextSlot _displayStatus = new(nameof(DisplayStatusText));
    private readonly TextSlot _displayModeHint = new(nameof(DisplayModeHint));
    private readonly TextSlot _layoutHint = new(nameof(LayoutHint));
    private readonly TextSlot _displayApplyHint = new(nameof(DisplayApplyHint));
    private string _displayEvidence = string.Empty;
    private DisplayOperationResult? _lastDisplay;

    // 禁用原因的"码"：界面上只读中文，码进证据框（复制出去就能定位是哪条判定拦下来的）。
    private string _applyBlocked = "none";
    private string _restoreBlocked = "none";
    private string _bindBlocked = "none";
    private string _toggleBlocked = "none";

    private bool _canApplyResolution;
    private bool _canRestoreBackup;
    private bool _canBindTouch;
    private bool _canToggle;

    private readonly TextSlot _builtInText =
        new(nameof(BuiltInText)) { Message = L10n.Of("S.Settings.Display.BuiltIn.Unknown") };

    private readonly TextSlot _externalText =
        new(nameof(ExternalText)) { Message = L10n.Of("S.Settings.Display.External.None") };
    private readonly TextSlot _toggle =
        new(nameof(ToggleText)) { Message = L10n.Of("S.Settings.Display.Toggle.TurnOff") };

    private readonly TextSlot _applyHint = new(nameof(ApplyHint));
    private readonly TextSlot _restoreHint = new(nameof(RestoreHint));
    private readonly TextSlot _bindHint = new(nameof(BindHint));
    private readonly TextSlot _toggleHint = new(nameof(ToggleHint));
    private string _resolutionEvidence = string.Empty;
    private string _touchEvidence = string.Empty;
    private string _toggleEvidence = string.Empty;
    private bool _isNativeResolution;
    private bool _isDebugVisible;
    private FanControlViewModel? _fan;
    private readonly TextSlot _reportPath = new(nameof(ReportPathText));
    private readonly IUiPreferencesStore _preferences;
    private readonly ILocalizer? _localizer;
    private FanTakeoverPreference _fanTakeover;
    private bool _confirmOnClose;
    private string _languageTag;

    // ---- B3b-2：执行态、级联分区、绑定确认与软件设置（SDS §4.7 / §5.3） ----
    private readonly Func<bool> _autoStartInstalled;
    private bool _autoStartInstalledValue;
    private int _refreshIntervalMs;
    private bool _isBusy;
    private readonly TextSlot _autoStart = new(nameof(AutoStartText));

    /// <summary>开机自启的用户级快捷方式（应用内可改；公共级那一份仍归安装器）。</summary>
    private readonly StartupShortcut _startup;
    private bool _autoStartEnabled;

    private readonly TextSlot _version = new(nameof(VersionText)) { Message = VersionMessage() };

    /// <summary>设置页左侧一级菜单的当前分区。</summary>
    public SettingsSectionKind Section
    {
        get => _section;
        private set
        {
            if (!SetProperty(ref _section, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsDisplaySection));
            OnPropertyChanged(nameof(IsSoftwareSection));
            OnPropertyChanged(nameof(IsLanguageSection));
            OnPropertyChanged(nameof(IsHardwareSection));
            OnPropertyChanged(nameof(IsAboutSection));
        }
    }

    /// <summary>当前是否「显示与触控」。</summary>
    public bool IsDisplaySection => _section == SettingsSectionKind.Display;

    /// <summary>当前是否「软件与行为」。</summary>
    public bool IsSoftwareSection => _section == SettingsSectionKind.Software;

    /// <summary>当前是否「语言」。</summary>
    public bool IsLanguageSection => _section == SettingsSectionKind.Language;

    /// <summary>当前是否「硬件与诊断」。</summary>
    public bool IsHardwareSection => _section == SettingsSectionKind.Hardware;

    /// <summary>当前是否「关于」。</summary>
    public bool IsAboutSection => _section == SettingsSectionKind.About;

    /// <summary>左列菜单切换（参数是分区代码：Display / Software / Hardware / About）。</summary>
    public ParameterDelegateCommand SelectSectionCommand { get; }

    private readonly TextSlot _busy = new(nameof(BusyMessage));

    // 左侧一级菜单的当前选中项（2026-11-30 用户裁决：左侧不变、右侧换内容）。
    private SettingsSectionKind _section = SettingsSectionKind.Display;

    private bool _isAdvancedExpanded;
    private bool _isBindConfirmOpen;

    // ---- 机型档案（M14）：偏好来源三态 + 机型意愿 + CPU token + 安装器值 + 解析结果。
    // 偏好三项构造时读一次（同 _machineModel 的既有理由：只可能被本页改写，跟着 5 s 复核
    // 重读磁盘只会让"用户刚点的那一项"闪回旧值）；_profile 只在构造与选择时重算——
    // 安装器值一次安装内不变，检测串可能变，但只有 Model==Auto 时才影响显示，
    // 那部分由 Refresh 里的 MachineModelText 通知兜住。
    private MachineModelSource _machineModelSource;

    /// <summary>用户在软件内的机型意愿（偏好 machineModel 的原始值，选自动时保持 Auto）。</summary>
    private MachineModel _userModel;
    private string _cpuModel;
    private readonly InstallerMachineProfile _installerMachine;
    private MachineProfile _profile;

    /// <summary>机型卡的"机器型号"单选项（auto + 已注册机型平铺，来自 <see cref="MachineCatalog"/>）。</summary>
    private readonly IReadOnlyList<MachineChoice> _machineChoices;

    /// <summary>
    /// 机型卡的"CPU 型号"单选（首项"自动" + 所选机型的 CPU 清单）。
    /// </summary>
    /// <remarks>
    /// <b>为什么不是 readonly</b>：M14.1 起级联——切换机型时整份重灌（SDS §5），
    /// 列表实例随所选机型重建，ItemsControl 靠 CpuModelChoices 的属性通知换源。
    /// </remarks>
    private IReadOnlyList<MachineChoice> _cpuChoices;

    /// <summary>机型档案的来源行（存键 + 现渲染：键随来源变化，渲染随语言变化）。</summary>
    private readonly TextSlot _machineProfileOrigin = new(nameof(MachineProfileOriginText));

    /// <summary>检测到的硬件名（壳层提供：CPU/GPU 名拼串）。<c>null</c> = 没有检测源。</summary>
    private readonly Func<string?>? _detectedMachineName;

    /// <summary>
    /// 风扇控制区（设置页第四块）。
    /// </summary>
    /// <remarks>
    /// <b>为什么挂在设置视图模型上而不是另起一个页面</b>：风扇控制是"设置"的一部分（与显示/触控同页），
    /// 用户在这里一次调完。做成独立属性而不是构造参数，是为了让既有的设置页用例（只构造显示部分）
    /// 不必承担 IPC 依赖；为 <c>null</c> 时该区只显示占位文案，绑定不会出错。
    /// </remarks>
    public FanControlViewModel? Fan
    {
        get => _fan;
        set => SetProperty(ref _fan, value);
    }

    /// <summary>「风扇接管」= 启动时询问（默认）。</summary>
    public bool IsFanTakeoverAsk
    {
        get => _fanTakeover == FanTakeoverPreference.Ask;
        set => SelectFanTakeover(value, FanTakeoverPreference.Ask);
    }

    /// <summary>「风扇接管」= 总是接管。</summary>
    public bool IsFanTakeoverAlways
    {
        get => _fanTakeover == FanTakeoverPreference.Always;
        set => SelectFanTakeover(value, FanTakeoverPreference.Always);
    }

    /// <summary>「风扇接管」= 从不接管。</summary>
    /// <remarks>
    /// <b>为什么三个 bool 而不是一个枚举属性</b>：<c>RadioButton.IsChecked</c> 是布尔，
    /// 绑枚举得额外写一个 <c>IValueConverter</c>；三个只读-ish 的布尔属性让 XAML 零转换器，
    /// 也让"哪一项被选中"在用例里可以逐项断言。
    /// </remarks>
    public bool IsFanTakeoverNever
    {
        get => _fanTakeover == FanTakeoverPreference.Never;
        set => SelectFanTakeover(value, FanTakeoverPreference.Never);
    }

    /// <summary>
    /// 「关闭窗口时提示确认」（B6）：点 × 之前要不要先问一句。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么设置页必须有这一项</b>：退出确认层上的「以后不再提示」把偏好写成 <c>false</c>
    /// 之后，用户若改变主意，唯一的恢复办法就是手改 <c>ui-prefs.json</c>。一个只能在文件里
    /// 改回来的开关，等于一个不可撤销的开关。
    /// </para>
    /// <para>
    /// <b>改动立即落盘</b>：与风扇三选一同一条理由——"关窗时要不要问"必须在下一次关窗时
    /// 立刻生效，等页面卸载再写会在异常退出时丢掉。
    /// </para>
    /// </remarks>
    public bool ConfirmOnClose
    {
        get => _confirmOnClose;
        set
        {
            if (!SetProperty(ref _confirmOnClose, value))
            {
                return;
            }

            _preferences.SaveConfirmOnClose(value);
        }
    }

    /// <summary>
    /// 界面语言（设置页「语言」一行的选中值，B0-3）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>改选立即生效并落盘</b>：语言不是一个"下次启动才变"的偏好——用户点完就期待界面变了。
    /// 所以这里做三件事：<see cref="ILocalizer.SetLanguage"/>（换槽位 + 触发绑定重算）、
    /// 写盘（下次启动直接是这门语言）、发 <see cref="LanguageChanged"/>（壳层据此重建托盘菜单与
    /// <c>SzTip</c>——原生菜单不吃 WPF 绑定，不重建就一直是旧语言）。
    /// </para>
    /// <para>
    /// <b>为什么 <c>Canonicalize</c> 之后还要再通知一次</b>：<c>ComboBox.SelectedValue</c> 可能写进
    /// 大小写不同/带地区后缀的值（<c>EN</c>、<c>zh-CN</c>）。规范成支持列表里的标记之后回写一次，
    /// 下拉框才会稳定停在正确那项上，而不是"选着但显示空白"。
    /// </para>
    /// </remarks>
    public string LanguageTag
    {
        get => _languageTag;
        set
        {
            var canonical = LocalizationLanguage.Normalize(value);
            if (canonical is null)
            {
                // null/空/认不出（含 ComboBox 初始化时的 null 回写）：保持现状，不写盘。
                return;
            }

            if (string.Equals(canonical, _languageTag, StringComparison.Ordinal))
            {
                if (!string.Equals(canonical, value, StringComparison.Ordinal))
                {
                    OnPropertyChanged();
                }

                return;
            }

            _languageTag = canonical;
            OnPropertyChanged();

            (_localizer ?? LocalizerHost.Current).SetLanguage(canonical);
            _preferences.SaveLanguage(canonical);
            LanguageChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>语言已切换（壳层据此重建托盘菜单；本次会话内界面文案已由绑定自动更新）。</summary>
    public event EventHandler? LanguageChanged;

    /// <summary>
    /// 三选一的统一落点：选中即写盘（改完立即生效于<b>下次启动</b>）。
    /// </summary>
    /// <param name="selected">单选按钮的选中态。</param>
    /// <param name="target">这一项对应的偏好。</param>
    /// <remarks>
    /// <para>
    /// <b>为什么 <paramref name="selected"/> 为 <c>false</c> 时直接返回</b>：切到另一项时 WPF 会先把
    /// 旧项的 <c>IsChecked</c> 置 false 并回写绑定。把 false 当成"用户选了别的"会让第二次写入
    /// 覆盖掉刚刚选中的那一项。
    /// </para>
    /// <para>
    /// <b>为什么本次不追溯执行</b>：接管/交还都会写硬件，而用户此刻想的是"下次别问了"。
    /// 立即执行等于把一次设置动作变成一次控制权变更——风扇会在用户没看风扇页的时候改变转速。
    /// </para>
    /// </remarks>
    private void SelectFanTakeover(bool selected, FanTakeoverPreference target)
    {
        if (!selected || _fanTakeover == target)
        {
            return;
        }

        _fanTakeover = target;
        OnPropertyChanged(nameof(IsFanTakeoverAsk));
        OnPropertyChanged(nameof(IsFanTakeoverAlways));
        OnPropertyChanged(nameof(IsFanTakeoverNever));

        // 立即落盘：设置页的三项是"启动行为"，与页面生命周期无关；等关窗再写会在异常退出时丢掉。
        _preferences.Save(target);
    }

    /// <summary>
    /// 重读风扇接管偏好（供壳层在<b>别的入口</b>改过偏好之后同步本页）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么需要这个显式方法</b>：偏好有两个写入口——本页的三选一，以及启动同意层。
    /// 同意层选了「接管」会把偏好改成 <c>always</c>，而设置页的初值只在构造时读过一次；
    /// 不重读的话，用户进设置页会看到「启动时询问」被选中，与刚发生的选择矛盾。
    /// </para>
    /// <para>
    /// <b>为什么不订阅存储的变更事件</b>：那会让视图模型持有对存储的反向订阅（生命周期、解绑、
    /// 线程都多一份要维护的东西），而写入口只有两处、都在壳层的视野里——由壳层在写完之后
    /// 调一次重读，链路短且能被用例直接断言。
    /// </para>
    /// </remarks>
    public void ReloadFanTakeover()
    {
        var value = _preferences.Read();
        if (value == _fanTakeover)
        {
            return;
        }

        _fanTakeover = value;
        OnPropertyChanged(nameof(IsFanTakeoverAsk));
        OnPropertyChanged(nameof(IsFanTakeoverAlways));
        OnPropertyChanged(nameof(IsFanTakeoverNever));
    }

    /// <summary>
    /// 重读「关闭窗口时提示确认」（供壳层在<b>别处</b>写过之后同步本页）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>第二个写入口是退出确认层</b>：用户在那里勾了「以后不再提示」，偏好就成了 <c>false</c>。
    /// 设置页的初值只在构造时读过一次，不重读的话，页面上的勾选框会与刚发生的事矛盾
    /// （勾着，但下次点 × 不会再问）。
    /// </para>
    /// <para>
    /// <b>为什么不走 <see cref="ConfirmOnClose"/> 的 setter</b>：setter 会回写存储。
    /// 这里只做"把磁盘现状搬进属性"，一次读配一次通知，不产生副作用。
    /// </para>
    /// </remarks>
    public void ReloadConfirmOnClose()
    {
        var value = _preferences.ReadConfirmOnClose();
        if (value == _confirmOnClose)
        {
            return;
        }

        _confirmOnClose = value;
        OnPropertyChanged(nameof(ConfirmOnClose));
    }

    /// <summary>
    /// 调试元素（facts/result 证据块）是否可见。
    /// </summary>
    /// <remarks>
    /// 由 <see cref="MainWindow"/> 在构造时按 selftest 验收模式置位。
    /// 证据串是实现细节，产品前端不展示；但验收截图仍需要它们做目视核对，
    /// 所以不删除数据链路，只控制可见性（用户 2026-10-31 指示：前端仅保留必要的调试接口）。
    /// </remarks>
    public bool IsDebugVisible
    {
        get => _isDebugVisible;
        set => SetProperty(ref _isDebugVisible, value);
    }

    /// <summary>构造。</summary>
    /// <param name="service">显示编排服务（唯一的状态与动作入口）。</param>
    /// <param name="backupExists">
    /// "是否存在显示配置快照"的判定。服务没有暴露只读的"有没有备份"查询，
    /// 而「恢复上次显示配置」必须在没备份时置灰，所以由壳层注入一个<b>文件存在性</b>判定
    /// （只读 <c>display-backup.json</c> 是否存在，不调平台端口）。
    /// </param>
    /// <param name="escapeHatchState">逃生口缺陷码（热键/托盘都失败时为 <c>EscapeHatchMissing</c>）。</param>
    /// <param name="report">状态条上报。</param>
    /// <param name="diagnosticFacts">
    /// 诊断报告的事实来源（壳层提供：当前页面、连接状态、读数、曲线点集等）。
    /// <c>null</c> = 报告里只写环境与界面日志。
    /// </param>
    /// <param name="preferences">
    /// 界面偏好存储（B1：风扇接管三选一）。<c>null</c> = 默认 JSON 文件。
    /// 传入的是壳层手里<b>同一个实例</b>：偏好只有一份，设置页改了之后下次启动的分支才跟着变。
    /// </param>
    /// <param name="localizer">
    /// 语言服务（B0-3：设置页「语言」一行）。<c>null</c> = 首次改语言时才取
    /// <see cref="LocalizerHost.Current"/>——纯逻辑用例（只验风扇三态/证据串）不必因此装载资源字典。
    /// </param>
    /// <param name="autoStartInstalled">
    /// 开机自启是否已由安装器布置（公共启动目录那份）。<c>null</c> = 检测
    /// <c>%ProgramData%\Microsoft\Windows\Start Menu\Programs\StartUp\AOOSTAR.lnk</c> 是否存在。
    /// 注入点存在是为了让用例能在不碰真实启动目录的前提下断言两种文案，而不是去改机器级启动项。
    /// </param>
    /// <param name="startup">
    /// 用户级自启快捷方式的读写入口（应用内开关）。<c>null</c> = 真实启动目录。
    /// 注入点让用例在临时目录里验"开→建、关→删"，不需要管理员权限也不污染本机。
    /// </param>
    /// <param name="detectedMachineName">
    /// 检测到的硬件名（CPU 名 + GPU 名，壳层拼接）。<c>null</c> = 没接检测源，「机型」一行按
    /// <see cref="MachineModel.Auto"/> 显示——本批只留接口，机型库还没有，识别不出来也不影响任何行为。
    /// </param>
    /// <param name="startup">
    /// 用户级自启快捷方式的读写入口（应用内开关）。<c>null</c> = 真实启动目录。
    /// 注入点让用例在临时目录里验"开→建、关→删"，不需要管理员权限也不污染本机。
    /// </param>
    /// <param name="installerMachine">
    /// 安装器写下的机型档案的读取口（M14）。<c>null</c> = 读真实 HKLM。
    /// 注入点让用例不碰注册表就能断言"安装器值被采用/被忽略"两条路。
    /// </param>
    /// <param name="bibiSpeak">
    /// 彩蛋朗读的出口（M15）。<c>null</c> = 自带 <see cref="BibiBoboPlayer"/>。
    /// 注入点让用例用计数委托断言「说！」真的把输入框的话读出去了，不必真的合成音频。
    /// <b>报错朗读不经过这里</b>：那条路在 <see cref="MainWindow"/> 层（开关判断也在那层），
    /// 本视图模型只管彩蛋（SDS §2 的分层）。
    /// </param>
    public SettingsViewModel(
        DisplaySessionService service,
        Func<bool> backupExists,
        Func<DisplayCode?> escapeHatchState,
        Action<DisplayCode?, string> report,
        Func<IReadOnlyList<KeyValuePair<string, string>>>? diagnosticFacts = null,
        IUiPreferencesStore? preferences = null,
        ILocalizer? localizer = null,
        Func<bool>? autoStartInstalled = null,
        Func<string?>? detectedMachineName = null,
        StartupShortcut? startup = null,
        Func<InstallerMachineProfile>? installerMachine = null,
        Action<string>? bibiSpeak = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _backupExists = backupExists ?? throw new ArgumentNullException(nameof(backupExists));
        _escapeHatchState = escapeHatchState ?? throw new ArgumentNullException(nameof(escapeHatchState));
        _report = report ?? throw new ArgumentNullException(nameof(report));
        _diagnosticFacts = diagnosticFacts;
        _preferences = preferences ?? new JsonFileUiPreferencesStore();
        _localizer = localizer;
        // 快捷方式对象必须先于默认检测器建好：默认检测器的唯一事实来源就是它的公共级路径。
        _startup = startup ?? new StartupShortcut();
        _autoStartInstalled = autoStartInstalled ?? (() => _startup.CommonLinkExists);

        // 语言初值走同一条优先级链（保存过的选择 → 启动时已解析的语言 → 系统语言 → 中文）：盘上可能是脏值，
        // 下拉框的选中值必须是支持列表里的规范标记，否则会出现"选着但显示空白"。
        _languageTag = LocalizationLanguage.Resolve(_preferences.ReadLanguage(), localizer?.Current.Name, CultureInfo.CurrentUICulture);

        // 构造时读一次：这个值只可能被本页改写，跟着 5 s 复核节拍去重读磁盘没有意义
        // （而且会让"用户刚点的那一项"在下一次 Refresh 时闪回旧值）。
        _fanTakeover = _preferences.Read();

        // 关闭确认的默认值来自存储（文件缺失/旧文件 → true）：勾选框的初值必须是磁盘现状，
        // 否则用户第一次打开设置页会看到一个"凭空勾上"的开关。
        _confirmOnClose = _preferences.ReadConfirmOnClose();

        // 监视刷新频率与开机自启在构造时读一次：前者只可能被本页改写，后者由安装器决定、
        // 运行期不会变——跟着 5 s 复核去查一次 ProgramData 既没意义，也会让用例依赖真实安装目录。
        _refreshIntervalMs = _preferences.ReadRefreshIntervalMs();
        _autoStartInstalledValue = _autoStartInstalled();
        // 初始 = 公共启动目录那份存在 **或** 用户启动目录那份存在：两处任一生效都算"已开启"，
        // 只认其中一处会让开关在另一种配置下显示成"关着"。
        _autoStartEnabled = _autoStartInstalledValue || _startup.UserLinkExists;
        RefreshAutoStartText();
        _detectedMachineName = detectedMachineName;

        // 机型档案构造时读一次（理由见字段区注释）：偏好两项 + 安装器值一次拿齐后立即解析，
        // 八颗机型单选的初始勾选态与来源行、摘要都以这份档案为准。
        // 偏好读出后先过读迁移（SDS §2）：旧文件把 HX370 记成"机型"，M14.1 起它只是
        // G-FLIP-AMD 下的一颗 CPU——迁移判据在 Domain 的 MachineModelMigration
        // （偏好 ReadPrefs / HKLM 读侧共用同一份），这里折内存形态，盘上旧值不动。
        _machineModelSource = _preferences.ReadMachineModelSource();
        var userModel = _preferences.ReadMachineModel();
        var cpuModel = _preferences.ReadCpuModel();
        (userModel, cpuModel) = MachineModelMigration.Normalize(userModel, cpuModel);
        _userModel = userModel;
        _cpuModel = cpuModel;
        _installerMachine = (installerMachine ?? InstallerMachineProfileReader.Read)();
        _machineChoices = CreateMachineChoices();
        _cpuChoices = CreateCpuChoices();
        _profile = RecomputeProfile();
        _machineProfileOrigin.Message = L10n.Of(OriginKey(_profile.Origin));

        // 悬浮框开关同样构造时读一次：它只可能被本页改写，跟着 5 s 复核重读只会让刚点的那一下闪回。
        _floatingWidgetEnabled = _preferences.ReadFloatingWidgetEnabled();

        // 报错朗读开关构造时读一次（理由同上）：壳层在 Report 路径上按它决定要不要出声。
        _bibiBoboSpeech = _preferences.ReadBibiBoboSpeech();

        // 彩蛋朗读的出口：默认自带的播放器；注入（用例）时自带实例闲置——它没有磁盘/句柄资源，
        // 不播放就不占任何东西，不值得为它引入 Dispose 生命周期。
        _bibiPlayer = new BibiBoboPlayer();
        _bibiSpeak = bibiSpeak ?? _bibiPlayer.Play;

        ApplyResolutionCommand = new DelegateCommand(
            ApplyResolutionAsync,
            () => DisplayWritable && !IsBusy && _canApplyResolution && !IsTopologyCommitPending,
            ReportUnexpected);
        RestoreBackupCommand = new DelegateCommand(RestoreBackupAsync, () => DisplayWritable && !IsBusy && _canRestoreBackup, ReportUnexpected);
        ToggleAutoMapCommand = new DelegateCommand(ToggleAutoMapAsync, () => CanMapTouch && !IsBusy && !IsTopologyCommitPending, ReportUnexpected);
        BindTouchCommand = new DelegateCommand(BindTouchAsync, () => _canBindTouch && CanMapTouch && !IsBusy && !IsTopologyCommitPending, ReportUnexpected);
        ToggleDisplayCommand = new DelegateCommand(
            ToggleDisplayAsync,
            () => DisplayWritable && !IsBusy && _canToggle && !IsTopologyCommitPending,
            ReportUnexpected);
        ApplyDisplayModeCommand = new DelegateCommand(
            ApplyDisplayModeAsync,
            () => DisplayWritable && !IsBusy && _canApplyDisplayMode && !IsTopologyCommitPending,
            ReportUnexpected);
        OpenLayoutEditorCommand = new DelegateCommand(
            () =>
            {
                OpenLayoutEditor();
                return Task.CompletedTask;
            },
            CanOpenLayoutEditor,
            ReportUnexpected);
        GenerateReportCommand = new DelegateCommand(GenerateReport);
        RequestBindTouchCommand = new DelegateCommand(RequestBindTouch, () => _canBindTouch && CanMapTouch && !IsBusy && !IsTopologyCommitPending, ReportUnexpected);
        CancelBindConfirmCommand = new DelegateCommand(
            () =>
            {
                IsBindConfirmOpen = false;
                return Task.CompletedTask;
            });
        ToggleAdvancedCommand = new DelegateCommand(
            () =>
            {
                IsAdvancedExpanded = !IsAdvancedExpanded;
                return Task.CompletedTask;
            });
        // 左列一级菜单：只切可见分区，不重建控件（控件常驻，FindName/自动化锚点不失效）。
        SelectSectionCommand = new ParameterDelegateCommand(parameter =>
        {
            Section = (parameter as string) switch
            {
                "Software" => SettingsSectionKind.Software,
                "Language" => SettingsSectionKind.Language,
                "Hardware" => SettingsSectionKind.Hardware,
                "About" => SettingsSectionKind.About,
                _ => SettingsSectionKind.Display,
            };
        });
        ShowTrayMenuCommand = new DelegateCommand(
            () =>
            {
                TrayMenuRequested?.Invoke(this, EventArgs.Empty);
                return Task.CompletedTask;
            });
        SelectMachineModelCommand = new ParameterDelegateCommand(p => SelectMachineModel(p as string));
        SelectCpuModelCommand = new ParameterDelegateCommand(p => SelectCpuModel(p as string));
        OpenBibiBoxCommand = new DelegateCommand(
            () =>
            {
                OpenBibiBox();
                return Task.CompletedTask;
            });
        CloseBibiBoxCommand = new DelegateCommand(
            () =>
            {
                IsBibiBoxOpen = false;
                return Task.CompletedTask;
            });
        PlayBibiBoboCommand = new DelegateCommand(
            () =>
            {
                _bibiSpeak(BibiBoboText);
                return Task.CompletedTask;
            });
        SaveBibiBoboWavCommand = new DelegateCommand(SaveBibiBoboWav);
    }

    /// <summary>
    /// 「生成诊断报告」：把运行状态、错误与最近的设置结果写成一个文本文件。
    /// </summary>
    /// <remarks>
    /// 报告路径要显示出来（用户得知道去哪里找文件），除此之外界面不多说一句——
    /// 报告内容本身是给维护者看的，不是给用户读的。
    /// </remarks>
    public DelegateCommand GenerateReportCommand { get; }

    /// <summary>报告生成结果（文件路径或失败原因）。空串时不显示。</summary>
    public string ReportPathText => _reportPath.Message is { } message ? Render(message) : string.Empty;

    private Task GenerateReport()
    {
        try
        {
            string path = DiagnosticReport.Write(_diagnosticFacts?.Invoke(), "manual");
            SetHint(_reportPath, L10n.Of("S.Settings.Report.Saved", ("path", path)));
            // 只记文件名：完整路径含用户名，而报告的日志段会被整段抄进后续报告。
            UiLog.Write("diagnostics", "manual report -> " + Path.GetFileName(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 只报"存不下来"，不把异常类型糊到界面上（那是排障数据）。
            SetHint(_reportPath, L10n.Of("S.Settings.Report.Failed"));
            UiLog.Error("diagnostics", "manual report failed", ex);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// 页内执行态（U-53）：显示应用/恢复/设为1920×1080/触控绑定执行中。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么是视图模型的状态而不是按钮自己的 Busy 七态</b>：这四类动作都会改硬件，
    /// 执行期间用户不该再点同一区里的任何另一个入口（"正在切模式又点了恢复"会写两次硬件）。
    /// 页面把它绑到 <c>BusyOverlay</c>，遮罩同时负责"看得见在做什么"与"点不进去"。
    /// </para>
    /// <para>
    /// <b>为什么只盖页内区</b>：状态条与导航必须留在可交互状态——正在切显示时用户更需要
    /// 看到"服务还连着吗"，把整扇窗盖住会让一次失败变成一片没有解释的静止画面。
    /// </para>
    /// </remarks>
    public bool IsBusy
    {
        get => _isBusy;
        internal set
        {
            if (SetProperty(ref _isBusy, value)) RaiseCommandStates();
        }
    }

    /// <summary>执行中的说明（"正在切换显示…"等；空串时遮罩只显示进度条）。</summary>
    /// <remarks>
    /// 键在 <see cref="RunBusyAsync"/> 进入时存下、结束（含失败）清空：遮罩通常只停留一两秒，
    /// 但"切语言恰好发生在执行中"不该让遮罩说另一种语言，所以同样走存键 + 现渲染。
    /// </remarks>
    public string BusyMessage => _busy.Message is { } message ? Render(message) : string.Empty;

    /// <summary>
    /// 「高级」分区是否展开（U-53：默认折叠）。
    /// </summary>
    /// <remarks>
    /// <b>为什么"高级"必须默认折叠</b>：设置页的预算只有 2600 DIP（ShellSlotTests），
    /// 显示器开关/风扇接管/诊断报告都属于"装完机调一次就不再碰"的项目；摊开会让常用项
    /// 被推到第二屏之外，而用户每次进设置页想改的几乎都是显示与语言。
    /// </remarks>
    public bool IsAdvancedExpanded
    {
        get => _isAdvancedExpanded;
        set => SetProperty(ref _isAdvancedExpanded, value);
    }

    /// <summary>「高级」折叠开关。</summary>
    public DelegateCommand ToggleAdvancedCommand { get; }

    /// <summary>
    /// 触控绑定的页内二次确认条是否展开（U-51 / L2）。
    /// </summary>
    /// <remarks>
    /// <b>为什么确认条做成"就地替换按钮"而不是弹窗</b>：绑错之后这台机器的唯一输入设备可能失效，
    /// 用户需要在同一个位置读后果、再决定；弹窗还会在可触控区域外多一层模态。
    /// 确认条复用 <c>ConfirmPanel</c>（3 s 无操作自动复位）。
    /// </remarks>
    public bool IsBindConfirmOpen
    {
        get => _isBindConfirmOpen;
        private set => SetProperty(ref _isBindConfirmOpen, value);
    }

    /// <summary>「一键绑定至小屏幕」的<b>第一步</b>：展开页内确认条（U-51）。</summary>
    public DelegateCommand RequestBindTouchCommand { get; }

    /// <summary>取消触控绑定确认。</summary>
    public DelegateCommand CancelBindConfirmCommand { get; }

    /// <summary>
    /// 打开托盘上下文菜单（U-14②：托盘右键在触屏上不可达，设置页给一个等价入口）。
    /// </summary>
    /// <remarks>
    /// <b>为什么不在这里自己拼菜单</b>：托盘菜单是壳层 <c>TrayAndHotkey</c> 的原生菜单，
    /// 三项（显示主界面 / 恢复上次显示配置 / 退出）与语言重取都在那一处。设置页只发"请求"，
    /// 由壳层调用同一个构造逻辑——两处各拼一份，切语言后必然有一份还是旧语言。
    /// </remarks>
    public DelegateCommand ShowTrayMenuCommand { get; }

    /// <summary>请求壳层打开托盘菜单（<see cref="ShowTrayMenuCommand"/> 触发）。</summary>
    public event EventHandler? TrayMenuRequested;

    /// <summary>机型卡的「机器型号」单选项（XAML 用 ItemsControl 渲染，列表不随选择重建）。</summary>
    public IReadOnlyList<MachineChoice> MachineModelChoices => _machineChoices;
    private string _machineQuery = string.Empty;
    public string MachineQuery
    {
        get => _machineQuery;
        set
        {
            if (_machineQuery == value) return;
            _machineQuery = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FilteredMachineChoices));
        }
    }

    public IReadOnlyList<MachineChoice> FilteredMachineChoices =>
        string.IsNullOrWhiteSpace(MachineQuery) ? _machineChoices :
        _machineChoices.Where(c => c.Token == MachineCatalog.TokenAuto ||
            (MachineCatalog.TryGetMachine(c.Token, out var machine) && machine.Matches(MachineQuery))).ToArray();

    internal string SelectedProfileToken => MachineModelTokens.ToToken(_profile.Model);
    private (string? Input, string Model, string Cpu)? _identity;
    private (string? Input, string Model, string Cpu) Identity
    {
        get
        {
            var input = _detectedMachineName?.Invoke();
            if (_identity is { } last && last.Input == input) return last;
            var result = (input, MachineCatalog.Devices.Detect(input), MachineCatalog.DetectCpu(input));
            _identity = result;
            return result;
        }
    }
    internal string DetectedProfileToken => Identity.Model;
    internal string DetectedCpuToken => Identity.Cpu;

    /// <summary>
    /// 机型卡的「CPU 型号」单选（首项「自动」+ 所选机型的 CPU 清单，随机型切换整份重建）。
    /// </summary>
    /// <remarks>
    /// <b>为什么列表实例随机型换</b>：CPU 的可选集合是机型的属性（SDS §3）——旧机型的清单
    /// 挂在新机型下就是错误硬件口径。ItemsControl 绑的是本属性，重建后必须发通知换源。
    /// </remarks>
    public IReadOnlyList<MachineChoice> CpuModelChoices => _cpuChoices;

    /// <summary>
    /// CPU 只读展示（2026-12-03 用户裁决：不再让用户选 CPU，功耗写入按硬件 CPU 检测）。
    /// 值取档案里的自动检测 token；空/清单外走「未识别」字典键。
    /// </summary>
    public string CpuAutoDetectedText
    {
        get
        {
            // 优先档案里显式保存的 token（-CpuModel CLI 或旧配置）；
            // 否则用壳层硬件检测串识别（UI 不再让用户选，新的安装默认走这条路）。
            if (MachineCatalog.TryGetCpu(MachineModel.Auto, _profile.CpuToken, out var saved))
            {
                return CpuDisplayName(saved);
            }

            var detected = DetectedCpuToken;
            if (MachineCatalog.TryGetCpu(MachineModel.Auto, detected, out var option))
            {
                return CpuDisplayName(option);
            }

            return (_localizer ?? LocalizerHost.Current).Get("S.Settings.Machine.Cpu.Unknown");
        }
    }

    /// <summary>
    /// 机型档案摘要（如 <c>GEM12 · Ryzen 7 8845HS</c>）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Model == Auto 时仍按检测串解析显示</b>：<see cref="MachineProfile.Model"/> 存的是
    /// 意愿（Auto = 按检测走），意愿原样进持久化与日志；渲染端把意愿折成
    /// <see cref="MachineModelResolver.Resolve"/> 的结果——检测串在第一帧读数到达后才会让
    /// 「自动」变成真实型号，这正是 <see cref="Refresh"/> 每拍通知 <see cref="MachineModelText"/>
    /// 的原因。把检测结果写回档案，会让"用户选了自动"被静默改写成"用户选了 GEM12"。
    /// </para>
    /// <para>
    /// <b>为什么实时求值而不缓存</b>：与 <see cref="MachineModelText"/> 同一条理由——检测源
    /// 在窗口构造时还没有读数。
    /// </para>
    /// </remarks>
    public string DeviceToken => _profile.Model == MachineModel.Auto ? DetectedProfileToken : SelectedProfileToken;
    public bool CanUsePanel => _detectedMachineName is null ? _service.SupportsTouchMapping :
        MachineCatalog.Devices.BranchFor(DetectedProfileToken)?.SupportsPanel == true;
    public bool CanMapTouch => CanUsePanel && _service.CanMapTouch && !App.ReadOnly;
    public bool CanMoveWindows => CanMapTouch && !IsBusy && !IsTopologyCommitPending && SmallPanelOn == true;
    public bool DisplayWritable => !App.ReadOnly;
    internal bool? SmallPanelOn => !CanUsePanel || _state is null ? null :
        GFlipTouch.Target(_state)?.IsActive ?? (_state.Topology == TopologyKind.ExternalOnly ? false : null);
    internal bool? PanelQuickAction => CanMapTouch && !IsBusy && _state is { HasPhysicalExternal: true } &&
        _state.Topology is TopologyKind.Extended or TopologyKind.ExternalOnly && !IsTopologyCommitPending
        ? SmallPanelOn : null;
    internal Func<bool, Task<bool>>? SwitchSmallPanel { get; set; }
    public bool AutoMapTouch => CanMapTouch && _service.AutoMapTouch;
    public DelegateCommand ToggleAutoMapCommand { get; }

    private async Task ToggleAutoMapAsync()
    {
        if (!CanMapTouch || IsBusy || IsTopologyCommitPending) return;
        bool enable = !AutoMapTouch;
        if (!_service.SetAutoMapTouch(enable))
            _report(DisplayCode.PlatformUnavailable, Render(L10n.Of("S.Settings.Display.AutoMapFailed")));
        else if (enable)
            await ApplyDefaultTouchAsync().ConfigureAwait(true);
        OnPropertyChanged(nameof(AutoMapTouch));
    }

    internal async Task ApplyDefaultTouchAsync()
    {
        if (!AutoMapTouch || IsBusy || IsTopologyCommitPending) return;
        var result = await _service.ApplyDefaultTouchAsync().ConfigureAwait(true);
        if (!result.Ok) _report(result.Code, result.Message);
        Refresh();
    }

    public string MachineProfileSummary =>
        DescribeMachineForDisplay() + " · " + CpuAutoDetectedText;

    /// <summary>机型档案的来源行（来源：软件内 / 安装器 / 默认；存键 + 现渲染）。</summary>
    internal bool ProfileSaveFailed { get; private set; }
    public string MachineProfileOriginText => ProfileSaveFailed
        ? (_localizer ?? LocalizerHost.Current).Get("S.Platform.Storage")
        : _machineProfileOrigin.Message is { } message ? Render(message) : string.Empty;

    /// <summary>
    /// 「机型」一行的取值（页脚状态行；含 CPU 摘要）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不缓存成一个字段</b>：检测源（<c>detectedMachineName</c>）在窗口构造时还没有读数
    /// ——GPU 适配器要等第一帧 <c>sense.read</c> 才到。做成实时求值 + 在 <see cref="Refresh"/>
    /// 里发一次通知，就能在"第一帧到达后的下一次复核"把「自动」换成真实型号，而不需要给检测源
    /// 加一套事件订阅。
    /// </para>
    /// <para>
    /// <b>为什么 Auto 走字典、具体型号走 <see cref="MachineModelResolver.Describe"/></b>：
    /// 「自动」是界面文案（英文界面必须显示 Auto），而 GEM12/HX370 是产品代号，两种语言写法相同。
    /// 让代号也进字典只会制造两个永远同步、永远不会分叉的键。
    /// </para>
    /// <para>
    /// <b>为什么值改自 <see cref="MachineProfileSummary"/></b>：M14 起页脚与机型卡说同一句话
    /// （含 CPU 摘要），两处各算一份迟早说岔——页脚保留绑定与通知（零高度成本），
    /// 内容收敛到一个出口。
    /// </para>
    /// </remarks>
    public string MachineModelText => MachineProfileSummary;

    /// <summary>
    /// 机型显示名（意愿 + 检测串 → 上屏结果；Auto 走字典，型号走代号）。
    /// </summary>
    private string DescribeMachineForDisplay()
    {
        var resolved = MachineModelTokens.FromToken(DeviceToken);
        return resolved == MachineModel.Auto
            ? (_localizer ?? LocalizerHost.Current).Get("S.Machine.Auto")
            : MachineModelResolver.Describe(resolved);
    }

    /// <summary>
    /// CPU 清单项的上屏文案：<see cref="MachineCatalog.TokenOther"/> 是界面词不是产品代号
    /// （英文界面不能漏出中文「其他」），走字典；其余项是产品代号，用目录里的固定写法。
    /// </summary>
    private string CpuDisplayName(MachineCpu option) =>
        option.Token == MachineCatalog.TokenOther
            ? (_localizer ?? LocalizerHost.Current).Get("S.Settings.Machine.Cpu.Other")
            : option.DisplayName;

    /// <summary>来源 → 字典键（三态一一对应，不在清单里的值编译期就红不了——switch 兜底 Default）。</summary>
    private static string OriginKey(MachineProfileOrigin origin) => origin switch
    {
        MachineProfileOrigin.User => "S.Settings.Machine.Origin.User",
        MachineProfileOrigin.Installer => "S.Settings.Machine.Origin.Installer",
        _ => "S.Settings.Machine.Origin.Default",
    };

    /// <summary>构造「机器型号」单选项（auto + 已注册机型平铺）；初始勾选态只认显式选择（Unset 一个都不亮）。</summary>
    /// <remarks>
    /// <b>为什么 Unset 时一个都不亮</b>：那是"没选过"的如实呈现——硬亮「自动」会把
    /// "从未选择"伪装成"选了自动"，用户从此看不出安装器值正在生效这件事。
    /// </remarks>
    private IReadOnlyList<MachineChoice> CreateMachineChoices()
    {
        var explicitModel = _machineModelSource == MachineModelSource.Unset
            ? (MachineModel?)null
            : _userModel;

        var choices = new List<MachineChoice>
        {
            new(
                MachineCatalog.TokenAuto, "S.Machine.Auto", string.Empty, SelectMachineModel, _localizer,
                isSelected: explicitModel == MachineModel.Auto),
        };

        // 机型项优先显示本机（用户裁决：一级不分大类组）；显示名是产品代号不进字典。
        foreach (var machine in MachineCatalog.ForPicker(DetectedProfileToken))
        {
            choices.Add(new MachineChoice(
                machine.Token,
                null,
                machine.DisplayName,
                SelectMachineModel,
                _localizer,
                isSelected: explicitModel == MachineModelTokens.FromToken(machine.Token)));
        }

        return choices;
    }

    /// <summary>构造「CPU 型号」单选：首项「自动」（token = 空串）+ 所选机型的 CPU 清单（顺序即界面顺序）。</summary>
    /// <remarks>
    /// <b>置灰是目录数据</b>：Unavailable 项照常渲染（灰字 + 备注小字）但 IsEnabled=false，
    /// WPF 兜住点击；auto 与 other 恒可选（other 是"用户声明"的意愿，不存在适配与否）。
    /// </remarks>
    private IReadOnlyList<MachineChoice> CreateCpuChoices()
    {
        var choices = new List<MachineChoice>
        {
            new(
                string.Empty, "S.Settings.Machine.Cpu.Auto", string.Empty, SelectCpuModel, _localizer,
                isSelected: _cpuModel.Length == 0),
        };

        foreach (var option in MachineCatalog.CpusFor(_userModel))
        {
            bool isOther = option.Token == MachineCatalog.TokenOther;
            choices.Add(new MachineChoice(
                option.Token,
                // other 的文案走字典（界面词）；产品代号不进字典（两语言写法相同）。
                isOther ? "S.Settings.Machine.Cpu.Other" : null,
                isOther ? string.Empty : option.DisplayName,
                SelectCpuModel, _localizer,
                isSelected: string.Equals(option.Token, _cpuModel, StringComparison.OrdinalIgnoreCase),
                isEnabled: option.FitState == CpuFitState.Available,
                // 备注走字典键（目录只存键名）：置灰理由是界面词，英文界面不能漏中文。
                noteKey: isOther ? null : option.NoteKey));
        }

        return choices;
    }

    /// <summary>
    /// 「机器型号」选择的统一落点（单选回调与命令共用）：落盘 → 重算档案 → 重建 CPU 清单 → 通知 → 记日志。
    /// </summary>
    /// <param name="token">选中项的 token（<see cref="MachineCatalog.AllMachineTokens"/> 之一）。</param>
    private void SelectMachineModel(string? token)
    {
        var normalized = token?.Trim().ToLowerInvariant();

        // 空参/认不出的参数不是一次选择：不落盘也不记日志（命令被程序误调时保持现状）。
        if (normalized is null || !MachineCatalog.AllMachineTokens.Contains(normalized))
        {
            return;
        }

        var target = MachineModelTokens.FromToken(normalized);

        // 机型切换的 CPU 级联（SDS §3）：旧 CPU 不在新机型的清单里 → 清空（= 未指定）+ 记一条
        // 可查的日志，绝不静默保留一个不属于该机型的 CPU——那等于按错误硬件口径下发参数。
        var cpuToken = _cpuModel;
        if (cpuToken.Length > 0 && !MachineCatalog.TryGetCpu(target, cpuToken, out _))
        {
            UiLog.Write(
                "ui.settings",
                "machine-cpu-reset: cpu=" + cpuToken + " not in machine=" + normalized + ", cleared");
            cpuToken = string.Empty;
        }

        // 选「自动」也是一次显式选择（ExplicitAuto）：它必须让安装器值让位，
        // 这正是三态来源存在的理由。
        ApplyMachineProfileChoice(target, MachineModelSourceFromModel(target), cpuToken);
    }

    /// <summary>「CPU 型号」选择的统一落点：同上，但机型保持当前选择。</summary>
    /// <param name="token">清单 token；空串 = 「自动」（未指定）。</param>
    private void SelectCpuModel(string? token)
    {
        var normalized = string.IsNullOrWhiteSpace(token) ? string.Empty : token.Trim().ToLowerInvariant();

        // 成对校验（SDS §3）：CPU 必须属于当前机型的清单（other 恒真）。清单外的 token 不是
        // 一次合法选择：静默忽略（设置页只从所选机型的清单里出值，能到这里说明调用方传了野值，
        // 写盘反而会制造一条读不回的记录）。
        if (normalized.Length > 0 && !MachineCatalog.TryGetCpu(_userModel, normalized, out _))
        {
            return;
        }

        ApplyMachineProfileChoice(_userModel, MachineModelSourceFromModel(_userModel), normalized);
    }

    /// <summary>按机型意愿推来源三态（选自动 = 显式自动，其余 = 显式）。</summary>
    private static MachineModelSource MachineModelSourceFromModel(MachineModel model) =>
        model == MachineModel.Auto ? MachineModelSource.ExplicitAuto : MachineModelSource.Explicit;

    /// <summary>
    /// 机型选择的执行体：一次整份落盘 → 重算档案 → 来源行 + 摘要 + 页脚通知 + CPU 清单重建 → 记审计日志。
    /// </summary>
    /// <param name="model">机型意愿。</param>
    /// <param name="source">来源三态（显式自动 / 显式型号）。</param>
    /// <param name="cpuToken">CPU token（空串 = 自动/未指定）。</param>
    /// <remarks>
    /// <b>为什么落盘后重算 <see cref="MachineProfileResolver.Resolve"/> 而不是手拼结果</b>：
    /// 三条规则的优先级只有一处实现——这里若按"刚选了什么"手拼，选择路径与构造路径
    /// 会各有一套优先级，两条路的显示迟早说岔。
    /// </remarks>
    private void ApplyMachineProfileChoice(MachineModel model, MachineModelSource source, string cpuToken)
    {
        ProfileSaveFailed = !_preferences.TrySaveMachineProfile(model, source, cpuToken);
        if (ProfileSaveFailed)
        {
            SyncChoiceSelection(_machineChoices, _machineModelSource == MachineModelSource.Unset
                ? "" : MachineModelTokens.ToToken(_userModel));
            SyncChoiceSelection(_cpuChoices, _cpuModel);
            OnPropertyChanged(nameof(MachineProfileOriginText));
            return;
        }
        _userModel = model;
        _machineModelSource = source;
        _cpuModel = cpuToken;
        _profile = RecomputeProfile();

        // 来源行换成"软件内"：选择生效的瞬间，来源必然变成 User（三条规则的第一条）。
        _machineProfileOrigin.Message = L10n.Of(OriginKey(_profile.Origin));

        SyncChoiceSelection(_machineChoices, MachineModelTokens.ToToken(model));

        // CPU 清单随机型重建（SDS §5）：字段已按新机型赋值，重建出的清单与勾选态才是新口径；
        // ItemsControl 绑的是 CpuModelChoices 属性，换实例必须发通知换源。
        _cpuChoices = CreateCpuChoices();
        SyncChoiceSelection(_cpuChoices, cpuToken);
        OnPropertyChanged(nameof(CpuModelChoices));
        OnPropertyChanged(nameof(CpuAutoDetectedText));
        OnPropertyChanged(nameof(CanUsePanel));
        OnPropertyChanged(nameof(CanMapTouch));
        OnPropertyChanged(nameof(AutoMapTouch));
        if (!CanMapTouch) IsBindConfirmOpen = false;
        OnPropertyChanged(nameof(DeviceToken));

        OnPropertyChanged(nameof(MachineProfileSummary));
        OnPropertyChanged(nameof(MachineProfileOriginText));
        OnPropertyChanged(nameof(MachineModelText));

        // 审计行：机型/CPU 两个字段谁被改成了什么，一行可查（cpu 为空写 "-"，与安装日志同形）。
        UiLog.Write(
            "ui.settings",
            "machine-profile: model=" + MachineModelTokens.ToToken(model)
            + " cpu=" + (cpuToken.Length == 0 ? "-" : cpuToken) + " (source=user)");
    }

    /// <summary>单选组的勾选态按当前值同步（程序化路径不经过 IsChecked 回调，必须显式同步）。</summary>
    private static void SyncChoiceSelection(IReadOnlyList<MachineChoice> choices, string selectedToken)
    {
        foreach (var choice in choices)
        {
            choice.SetSelectedSilently(string.Equals(choice.Token, selectedToken, StringComparison.Ordinal));
        }
    }

    /// <summary>按当前三路输入重算档案（构造与选择共用同一入口）。</summary>
    /// <remarks>
    /// <b>userModel 为什么直接传 <see cref="_userModel"/></b>：解析器按来源三态决定是否采用
    /// 软件内机型，意愿与来源总是成对出现（选择时同一次落盘），这里不做第二次判断。
    /// </remarks>
    private MachineProfile RecomputeProfile() =>
        MachineProfileResolver.Resolve(
            _userModel,
            _machineModelSource,
            _cpuModel,
            _installerMachine.Model,
            _installerMachine.CpuToken,
            _detectedMachineName?.Invoke());

    /// <summary>选择机器型号（参数 = token：<c>auto|gem12|hx370</c>）。</summary>
    /// <remarks>
    /// <b>为什么单选按钮走 IsChecked 回调、命令仍然保留</b>：XAML 侧的入口是
    /// <see cref="MachineChoice.IsSelected"/>（触屏单选的原生交互），命令给用例与
    /// 将来的其他入口一个与"点单选"完全同一条落盘路径的入口——两条路都汇到
    /// <see cref="SelectMachineModel"/>，不会出现"命令落盘、单选不落盘"的分叉。
    /// </remarks>
    public ParameterDelegateCommand SelectMachineModelCommand { get; }

    /// <summary>选择 CPU 型号（参数 = 清单 token；空串 = 「自动」）。</summary>
    public ParameterDelegateCommand SelectCpuModelCommand { get; }

    /// <summary>
    /// 监控刷新频率（毫秒，SDS E3）：0.5 / 1 / 2 Hz 三档。
    /// </summary>
    public int RefreshIntervalMs => _refreshIntervalMs;

    /// <summary>刷新频率已改变（壳层据此改计时器间隔与后台采样器周期）。</summary>
    public event EventHandler? RefreshIntervalChanged;

    /// <summary>刷新频率 = 0.5 Hz（每 2 s 一拍）。</summary>
    public bool IsRefreshRateSlow
    {
        get => _refreshIntervalMs == UiRefreshIntervals.SlowMs;
        set => SelectRefreshInterval(value, UiRefreshIntervals.SlowMs);
    }

    /// <summary>刷新频率 = 1 Hz（默认）。</summary>
    public bool IsRefreshRateNormal
    {
        get => _refreshIntervalMs == UiRefreshIntervals.NormalMs;
        set => SelectRefreshInterval(value, UiRefreshIntervals.NormalMs);
    }

    /// <summary>刷新频率 = 2 Hz（每 0.5 s 一拍）。</summary>
    public bool IsRefreshRateFast
    {
        get => _refreshIntervalMs == UiRefreshIntervals.FastMs;
        set => SelectRefreshInterval(value, UiRefreshIntervals.FastMs);
    }

    /// <summary>开机自启状态（安装器写入的公共级快捷方式是否存在；构造时读一次）。</summary>
    public bool IsAutoStartInstalled => _autoStartInstalledValue;

    /// <summary>开机自启状态文案（可读状态；由 <see cref="RefreshAutoStartText"/> 现渲染）。</summary>
    public string AutoStartText => _autoStart.Message is { } message ? Render(message) : string.Empty;

    /// <summary>
    /// 开机自启开关（应用内可改）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>初始值</b> = 公共启动目录那份 <c>AOOSTAR.lnk</c> 存在 <b>或</b> 用户启动目录那份存在。
    /// </para>
    /// <para>
    /// <b>打开</b> → 在用户启动目录建 <c>AOOSTAR.lnk</c>（<c>%APPDATA%\…\Startup</c>，不需要提权，幂等）。
    /// <b>关闭</b> → 删用户级那份。若公共级那份仍在，自启事实上没有关掉——此时状态文案
    /// 明说"已由安装器配置（重装时取消）"，而不是假装关成功了。
    /// </para>
    /// <para>
    /// <b>写入失败要回摆</b>：开关停在用户点下去的位置而磁盘上没有对应快捷方式，
    /// 是最容易让人误判的状态（下次登录没起来，用户会以为开关坏了）。
    /// </para>
    /// </remarks>
    public bool AutoStartEnabled
    {
        get => _autoStartEnabled;
        set
        {
            if (!SetProperty(ref _autoStartEnabled, value))
            {
                return;
            }

            bool ok = value ? _startup.Create() : _startup.Remove();
            if (!ok)
            {
                _autoStartEnabled = !value;
                OnPropertyChanged(nameof(AutoStartEnabled));
            }

            RefreshAutoStartText();
            UiLog.Write("settings", "autostart=" + (value ? "on" : "off")
                                    + " ok=" + ok
                                    + " user=" + _startup.UserLinkExists
                                    + " common=" + _startup.CommonLinkExists);
        }
    }

    /// <summary>
    /// "仅外接时显示悬浮框"开关（M13-C，设置页"软件设置"区）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么默认开</b>：主窗口在 ExternalOnly 下会被隐藏，悬浮框是用户唯一的可见入口
    /// （托盘在 Win11 会被折进溢出区）。默认关掉等于"程序还在跑但屏幕上什么都没有"。
    /// </para>
    /// <para>
    /// <b>关闭时必须把主窗口放回来</b>：这条恢复路径由 <see cref="FloatingWidgetEnabledChanged"/>
    /// 的订阅方（壳层 <c>ApplyChromeVisibility</c>）执行，决策表见 <see cref="FloatingVisibilityPolicy"/>。
    /// </para>
    /// </remarks>
    public bool FloatingWidgetEnabled
    {
        get => _floatingWidgetEnabled;
        set
        {
            if (!SetProperty(ref _floatingWidgetEnabled, value))
            {
                return;
            }

            // 立即落盘：这是"下次启动还要用"的偏好；等页面卸载再写会在异常退出时丢掉。
            _preferences.SaveFloatingWidgetEnabled(value);
            UiLog.Write("settings", "floatingWidget=" + (value ? "on" : "off"));
            FloatingWidgetEnabledChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private bool _floatingWidgetEnabled = true;

    // ---- 哔哔啵啵（M15，SDS §2/§3）：报错朗读开关在壳层判定；这里只有彩蛋的状态与命令。 ----
    private readonly BibiBoboPlayer _bibiPlayer;
    private readonly Action<string> _bibiSpeak;
    private string _bibiBoboText = string.Empty;
    private bool _isBibiBoxOpen;

    // 报错朗读开关：构造时从偏好读一次（与悬浮框开关同一条理由），本页改写即落盘。
    private bool _bibiBoboSpeech = true;

    /// <summary>
    /// 「报错时哔啵啵」开关（M15，设置页"软件设置"区）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么默认开</b>：报错的状态条 10 s 后收成 <c>!</c> 标记，用户背对屏幕时
    /// 声音是唯一不看屏幕也能收到的通道（同 <see cref="Services.UiPreferencesStore"/> 读侧的裁定）。
    /// </para>
    /// <para>
    /// <b>它只管报错朗读，不管彩蛋</b>：彩蛋是用户主动点出来的，"关掉报错朗读"不表达
    /// "别让我听见哔啵啵"——主动点 [说！] 的人显然想听。这条分界由测试钉住。
    /// </para>
    /// <para>
    /// <b>开关判断在壳层不在本类</b>：朗读发生在 <see cref="MainWindow.Report"/>（唯一报错漏斗），
    /// 本属性只是偏好的用户界面（SDS §2 分层）。
    /// </para>
    /// </remarks>
    public bool BibiBoboSpeech
    {
        get => _bibiBoboSpeech;
        set
        {
            if (!SetProperty(ref _bibiBoboSpeech, value))
            {
                return;
            }

            // 立即落盘：与悬浮框开关同一口径——这是"下次启动还要用"的偏好。
            _preferences.SaveBibiBoboSpeech(value);
            UiLog.Write("settings", "bibiBoboSpeech=" + (value ? "on" : "off"));
        }
    }

    /// <summary>彩蛋输入框的草稿（双向绑定；打开抽屉时预填默认文案，不记住上次输入）。</summary>
    public string BibiBoboText
    {
        get => _bibiBoboText;
        set => SetProperty(ref _bibiBoboText, value ?? string.Empty);
    }

    /// <summary>
    /// 哔哔啵啵小抽屉是否展开。
    /// </summary>
    /// <remarks>
    /// <b>为什么是 private set</b>：与风扇抽屉的 <c>IsProfilesOpen</c> 同一条纪律——抽屉在壳层，
    /// 开关由 <see cref="MainWindow"/> 的 PropertyChanged 推送单向同步；TwoWay 绑只读属性
    /// 附加即抛，OneWay 会被 <c>Drawer.Close()</c> 的那次 SetValue 摘掉（关一次就再也打不开）。
    /// </remarks>
    public bool IsBibiBoxOpen
    {
        get => _isBibiBoxOpen;
        private set => SetProperty(ref _isBibiBoxOpen, value);
    }

    /// <summary>双击天钡 logo：预填默认文案并打开小抽屉。</summary>
    public DelegateCommand OpenBibiBoxCommand { get; }

    /// <summary>关抽屉（遮罩/Esc/关闭按钮统一落在 <c>Drawer.CloseCommand</c> 上）。</summary>
    public DelegateCommand CloseBibiBoxCommand { get; }

    /// <summary>「说！」：把输入框的话读出去。</summary>
    /// <remarks>
    /// <b>不受 <see cref="BibiBoboSpeech"/> 约束</b>：那是"报错自动朗读"的开关，
    /// 主动点「说！」本身就是明确的"我要听"（见该属性的 remarks）。
    /// </remarks>
    public DelegateCommand PlayBibiBoboCommand { get; }

    /// <summary>「下载 WAV」：把当前草稿合成 WAV 另存。</summary>
    public DelegateCommand SaveBibiBoboWavCommand { get; }

    /// <summary>打开彩蛋抽屉：预填默认文案（α 简化：不记住上次输入，登记即可）。</summary>
    /// <remarks>
    /// <b>为什么每次都重置</b>：抽屉是双击 logo 唤出的隐藏彩蛋，上一次随手打的字留在输入框里，
    /// 下一次双击的人（可能是另一个人）会以为"程序记得我说过的话"；预填固定文案让它永远
    /// 从同一个起点开始。默认文案在打开时现取，切语言后下一次打开就是新语言。
    /// </remarks>
    private void OpenBibiBox()
    {
        BibiBoboText = Render(L10n.Of("S.BibiBobo.DefaultText"));
        IsBibiBoxOpen = true;
    }

    /// <summary>「下载 WAV」：合成当前草稿并另存；失败静默（只记日志，不打断彩蛋）。</summary>
    private Task SaveBibiBoboWav()
    {
        try
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                FileName = "bibibobo.wav",
                Filter = "WAV (*.wav)|*.wav",
            };
            if (dialog.ShowDialog() != true)
            {
                return Task.CompletedTask;
            }

            File.WriteAllBytes(dialog.FileName, BibiBobo.ToWav(BibiBobo.Synth(BibiBoboText)));
            // 只记文件名：完整路径含用户名（与诊断报告同一条口径）。
            UiLog.Write("bibi", "wav -> " + Path.GetFileName(dialog.FileName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 下载失败不该弹窗打断（SDS §3：失败静默 + UiLog）——彩蛋没有"必须完成"的语义。
            UiLog.Error("bibi", "save wav failed", ex);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// 按"磁盘现状 + 安装器那份是否还在"重算状态文案。
    /// </summary>
    /// <remarks>
    /// 三态而不是两态：<b>开关关着但公共级快捷方式还在</b>（用户点了关闭、自启却仍然生效）
    /// 必须单独说清楚，否则界面在骗人。文案走普通 <c>Text.Label</c>，不是警告色的 Hint。
    /// </remarks>
    private void RefreshAutoStartText()
    {
        string key = _autoStartInstalledValue && !_autoStartEnabled
            ? "S.Settings.Software.AutoStart.ManagedByInstaller"
            : _autoStartEnabled
                ? "S.Settings.Software.AutoStart.On"
                : "S.Settings.Software.AutoStart.Off";
        SetHint(_autoStart, L10n.Of(key));
    }

    /// <summary>
    /// 三档刷新频率的统一落点：选中即写盘并通知壳层改节拍。
    /// </summary>
    /// <param name="selected">单选按钮这一拍是否被选中。</param>
    /// <param name="milliseconds">这一档对应的毫秒间隔。</param>
    /// <remarks>
    /// <b>为什么 <paramref name="selected"/> 为 false 时直接返回</b>：切档时 WPF 会先回写旧档的
    /// <c>IsChecked=false</c>；把它当成"用户选了别的"会让刚选中的档被立刻覆盖（同风扇三选一）。
    /// </remarks>
    private void SelectRefreshInterval(bool selected, int milliseconds)
    {
        if (!selected || _refreshIntervalMs == milliseconds)
        {
            return;
        }

        _refreshIntervalMs = milliseconds;

        // 立即落盘：刷新频率是"下一次启动也要用"的偏好，等页面卸载再写会在异常退出时丢掉。
        _preferences.SaveRefreshIntervalMs(milliseconds);

        OnPropertyChanged(nameof(RefreshIntervalMs));
        OnPropertyChanged(nameof(IsRefreshRateSlow));
        OnPropertyChanged(nameof(IsRefreshRateNormal));
        OnPropertyChanged(nameof(IsRefreshRateFast));
        RefreshIntervalChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 先用确认条、再执行绑定：第一步只展开确认条（真正的写入仍走 <see cref="BindTouchCommand"/>）。
    /// </summary>
    private Task RequestBindTouch()
    {
        if (!_canBindTouch)
        {
            return Task.CompletedTask;
        }

        IsBindConfirmOpen = true;
        return Task.CompletedTask;
    }

    /// <summary>
    /// 把一段动作包进页内执行态（U-53）：进入先立遮罩，结束（含异常/失败）一律撤掉。
    /// </summary>
    /// <param name="messageKey">说明文案的字典键。</param>
    /// <param name="operation">要执行的动作。</param>
    private async Task RunBusyAsync(string messageKey, Func<Task> operation)
    {
        SetHint(_busy, L10n.Of(messageKey));
        IsBusy = true;
        try
        {
            await operation().ConfigureAwait(true);
        }
        finally
        {
            // 失败也必须撤遮罩：停在"正在切换显示…"上会让整页永久不可点。
            IsBusy = false;
            SetHint(_busy, null);
        }
    }

    /// <summary>显示配置或窗口几何发生变化（分辨率变了 / 拓扑变了），壳层据此重摆与重算缩放。</summary>
    public event EventHandler? LayoutChanged;

    /// <summary>拓扑切换成功（壳层必须接着做窗口迁移 + 覆盖层 + 15 s 倒计时）。</summary>
    public event EventHandler<TopologyChangeEventArgs>? TopologyChanged;

    /// <summary>
    /// 显示状态重读完成（每次 <see cref="Refresh"/> 之后）。
    /// </summary>
    /// <remarks>
    /// <b>为什么编辑窗口订阅这个而不是 <see cref="TopologyChanged"/></b>：拓扑切换后的
    /// 15 s 倒计时结束（保持/回滚）只触发 <see cref="Refresh"/>，不触发 <see cref="TopologyChanged"/>
    /// （发布点在设置页，那时事件已经发过了）。画布要在"每次状态可能变"之后重排，
    /// 单一信号源就是 Refresh 的完成点。
    /// </remarks>
    public event EventHandler? StateRefreshed;

    /// <summary>
    /// <b>生效拓扑</b>发生变化（M13-C：主窗口/悬浮框的可见性判据）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不能拿 <see cref="TopologyChanged"/> 当判据</b>：那个事件只覆盖"设置页发起"的切换，
    /// 而可见性必须跟随<b>实际状态</b>——托盘恢复、看门狗回滚、系统显示设置里改的拓扑、
    /// 启动时就已经是"仅外接"，这些都不经过设置页的发布点。
    /// </para>
    /// <para>
    /// <b>只在 <see cref="Refresh"/> 里比对</b>：它是所有"状态可能变了"的统一入口（含 5 s 复核、
    /// <c>WM_DISPLAYCHANGE</c>、覆盖层结算）。订阅方（壳层）不需要自己再判断"现在是不是仅外接"，
    /// 也就不可能各自算出一个不同的结论。
    /// </para>
    /// </remarks>
    public event EventHandler? EffectiveTopologyChanged;

    /// <summary>当前<b>生效</b>拓扑（最后一次 <see cref="Refresh"/> 读回的值；首读之前是 <c>Unknown</c>）。</summary>
    public TopologyKind EffectiveTopology => _lastTopology;

    /// <summary>"显示悬浮框"开关发生变化（M13-C：ExternalOnly 下关开关必须把主窗口放回来）。</summary>
    /// <remarks>
    /// <b>为什么要有这个事件</b>：开关只改偏好，而"主窗口/悬浮框该不该显示"是壳层的动作。
    /// 设置页直接调壳层会把两层粘死（且用例构造视图模型时没有窗口）；
    /// 发事件让壳层在<b>同一条</b> <c>ApplyChromeVisibility</c> 路径里处理。
    /// </remarks>
    public event EventHandler? FloatingWidgetEnabledChanged;

    /// <summary>「详细调整…」：打开位置编辑窗口（非模态单例）。</summary>
    public DelegateCommand OpenLayoutEditorCommand { get; }

    /// <summary>
    /// 拓扑切换的 15 s 倒计时是否进行中（位置编辑窗口的「应用」在此期间禁用）。
    /// </summary>
    /// <remarks>
    /// <b>为什么由壳层写入而不是视图模型自己推导</b>：倒计时 overlay 是壳层的状态
    /// （<c>Rollback.StartCountdown</c>），pending 文件的提交/回滚也发生在壳层。
    /// 视图模型只提供绑定属性；倒计时开始置 true、结算（保持/回滚）置 false，
    /// 两个写点都在 <c>MainWindow</c> 的 overlay 链里。
    /// </remarks>
    public bool IsTopologyCommitPending
    {
        get => _isTopologyCommitPending;
        set
        {
            if (!SetProperty(ref _isTopologyCommitPending, value))
            {
                return;
            }

            // 危险入口的可用性直接受 pending 影响（见 UpdateResolutionAvailability /
            // UpdateToggleAvailability / UpdateDisplayApplyAvailability）：不等下一次 5 s 复核，
            // 立刻让「显示器开关 / 应用 / 设为 1920×1080」变灰，否则用户在倒计时期间还能再点一次。
            RaiseCommandStates();
        }
    }

    private bool _isTopologyCommitPending;

    /// <summary>「设为 1920×1080」。</summary>
    public DelegateCommand ApplyResolutionCommand { get; }

    /// <summary>「恢复上次显示配置」。</summary>
    public DelegateCommand RestoreBackupCommand { get; }

    /// <summary>「一键绑定至小屏幕」。</summary>
    public DelegateCommand BindTouchCommand { get; }

    /// <summary>「关闭自带显示器」/「开启自带显示器」（单按钮双态）。</summary>
    public DelegateCommand ToggleDisplayCommand { get; }

    /// <summary>「应用」（SDS §5.9）：把三选一 + 相对位置的选择落到硬件，成功走 L3′ 倒计时。</summary>
    public DelegateCommand ApplyDisplayModeCommand { get; }

    /// <summary>
    /// 锁定模式（扩展 + 内置为主，SDS §5.8）。
    /// </summary>
    /// <remarks>
    /// <b>为什么由拓扑推导而不是一个开关</b>：本批不含「锁定在小屏」的持久化（SDS §7.3 没有这个字段），
    /// 而产品交付形态本身就是"控制中心恒在小屏"——扩展态即锁定态。将来加开关时，这个属性的
    /// 定义改为"开关 ∧ 扩展"，其余互锁判定一行都不用动。
    /// </remarks>
    public bool IsLockedMode
    {
        get => _isLockedMode;
        private set => SetProperty(ref _isLockedMode, value);
    }

    /// <summary>当前选择（尚未应用也算）的显示模式；<c>null</c> = 当前拓扑不是三选一里的任何一项（复制/读不出）。</summary>
    public DisplayModeChoice? SelectedDisplayMode
    {
        get => _selectedMode;
        private set
        {
            if (SetProperty(ref _selectedMode, value))
            {
                NotifyModeSelection();
            }
        }
    }

    /// <summary>三选一：扩展。</summary>
    public bool IsModeExtended
    {
        get => _selectedMode == DisplayModeChoice.Extended;
        set => SelectMode(value, DisplayModeChoice.Extended);
    }

    /// <summary>三选一：仅内置。</summary>
    public bool IsModeInternalOnly
    {
        get => _selectedMode == DisplayModeChoice.InternalOnly;
        set => SelectMode(value, DisplayModeChoice.InternalOnly);
    }

    /// <summary>三选一：仅外接。</summary>
    public bool IsModeExternalOnly
    {
        get => _selectedMode == DisplayModeChoice.ExternalOnly;
        set => SelectMode(value, DisplayModeChoice.ExternalOnly);
    }

    /// <summary>「扩展」是否可选（无物理外接时不可选）。</summary>
    public bool CanSelectExtended
    {
        get => _canSelectExtended;
        private set => SetProperty(ref _canSelectExtended, value);
    }

    /// <summary>「仅内置」是否可选（未识别到自带屏时不可选）。</summary>
    public bool CanSelectInternalOnly
    {
        get => _canSelectInternalOnly;
        private set => SetProperty(ref _canSelectInternalOnly, value);
    }

    /// <summary>「仅外接」是否可选（锁定模式下禁用：互锁第 1 条）。</summary>
    public bool CanSelectExternalOnly
    {
        get => _canSelectExternalOnly;
        private set => SetProperty(ref _canSelectExternalOnly, value);
    }

    /// <summary>相对位置：内置在外接右侧（SDS 默认，370 出厂布局）。</summary>
    public bool IsLayoutBuiltInRight
    {
        get => _layout == ExtendedLayout.BuiltInRight;
        set
        {
            if (value)
            {
                SelectLayout(true, ExtendedLayout.BuiltInRight);
            }
        }
    }

    /// <summary>相对位置：内置在外接左侧。</summary>
    public bool IsLayoutBuiltInLeft
    {
        get => _layout == ExtendedLayout.BuiltInLeft;
        set
        {
            if (value)
            {
                SelectLayout(true, ExtendedLayout.BuiltInLeft);
            }
        }
    }

    /// <summary>当前相对位置（诊断/用例用）。</summary>
    public ExtendedLayout RelativeLayout => _layout;

    /// <summary>状态行（SDS §5.9）：拓扑 + 降级 + 主屏归属；存键 + 现渲染。</summary>
    /// <remarks>
    /// 三段（拓扑 / 主屏归属 / 正常或降级）各自是键，靠**嵌套参数**装进整句：
    /// 先渲染成字符串再拼，切到英文后整句是英文的子句仍是中文——M11-A1 留下的混排形状。
    /// </remarks>
    public string DisplayStatusText => _displayStatus.Message is { } message ? Render(message) : string.Empty;

    /// <summary>显示模式的禁用原因（空串 = 三选一全部可选）。</summary>
    public string DisplayModeHint => _displayModeHint.Message is { } message ? Render(message) : string.Empty;

    /// <summary>相对位置的说明（非扩展态下"改了但还没生效"必须说出来）。</summary>
    public string LayoutHint => _layoutHint.Message is { } message ? Render(message) : string.Empty;

    /// <summary>「应用」的禁用原因。</summary>
    public string DisplayApplyHint => _displayApplyHint.Message is { } message ? Render(message) : string.Empty;

    /// <summary>显示区的证据（可复制）。</summary>
    public string DisplayEvidence
    {
        get => _displayEvidence;
        private set => SetProperty(ref _displayEvidence, value);
    }

    /// <summary>触控设备清单（含虚拟/远程设备，逐设备勾选）。</summary>
    public ObservableCollection<TouchDeviceItem> TouchItems { get; } = new();

    /// <summary>
    /// 逐显示器枚举视图（B1.5-d）：每块屏一行——友好名、状态、主屏徽标、分辨率、桌面相对位置。
    /// </summary>
    /// <remarks>
    /// <b>为什么 Refresh 时整表重建而不是像 TouchItems 那样增量同步</b>：显示器在两次刷新之间
    /// 可能被热插拔（身份是 GDI 名，会重排），逐项 diff 要处理"同名但 Bounds 变了"的全部字段，
    /// 而列表最多三五项、每 5 s 才刷一次——重建的成本远小于把 diff 写对的成本。
    /// </remarks>
    public ObservableCollection<DisplayMonitorItem> DisplayMonitors { get; } = new();

    /// <summary>当前是否已是 1920×1080。</summary>
    public bool IsNativeResolution
    {
        get => _isNativeResolution;
        private set => SetProperty(ref _isNativeResolution, value);
    }

    /// <summary>
    /// 版本号文案（设置页末尾）。
    /// </summary>
    /// <remarks>
    /// 取自 <c>AssemblyInformationalVersion</c>（由根 <c>Directory.Build.props</c> 的
    /// <c>AOOSTARAlphaVersion</c> 生成，如 <c>V0.01</c>），<b>不读安装包 manifest</b>：
    /// 便携版没有 manifest，安装包版本另算。截断 <c>+commit</c> 后缀，理由见 <see cref="ComposeVersionDisplay"/>。
    /// 版本号本身语言无关，但"版本未知"是文案——所以这一格也进 <see cref="TextSlots"/>：
    /// 否则拿不到版本号的构建上，切语言后那三个字永远是中文。
    /// </remarks>
    public string VersionText => _version.Message is { } message ? Render(message) : string.Empty;

    /// <summary>自带显示器文案（存键 + 现渲染：切语言后由通知重取）。</summary>
    public string BuiltInText => _builtInText.Message is { } message ? Render(message) : string.Empty;

    /// <summary>外接显示文案（没有物理外接时明确写"未检测到"；存键 + 现渲染）。</summary>
    public string ExternalText => _externalText.Message is { } message ? Render(message) : string.Empty;

    /// <summary>双态按钮文案（开 / 关两态各一键）。</summary>
    public string ToggleText => _toggle.Message is { } message ? Render(message) : string.Empty;

    /// <summary>「设为 1920×1080」的禁用原因（空串 = 可点）。</summary>
    public string ApplyHint => _applyHint.Message is { } message ? Render(message) : string.Empty;

    /// <summary>「恢复上次显示配置」的禁用原因。</summary>
    public string RestoreHint => _restoreHint.Message is { } message ? Render(message) : string.Empty;

    /// <summary>「一键绑定至小屏幕」的禁用原因。</summary>
    public string BindHint => _bindHint.Message is { } message ? Render(message) : string.Empty;

    /// <summary>开关按钮的禁用原因。</summary>
    public string ToggleHint => _toggleHint.Message is { } message ? Render(message) : string.Empty;

    /// <summary>显示适配区的证据（可复制）。</summary>
    public string ResolutionEvidence
    {
        get => _resolutionEvidence;
        private set => SetProperty(ref _resolutionEvidence, value);
    }

    /// <summary>触控绑定区的证据（可复制）。</summary>
    public string TouchEvidence
    {
        get => _touchEvidence;
        private set => SetProperty(ref _touchEvidence, value);
    }

    /// <summary>显示器开关区的证据（可复制）。</summary>
    public string ToggleEvidence
    {
        get => _toggleEvidence;
        private set => SetProperty(ref _toggleEvidence, value);
    }

    /// <summary>壳层把最新缩放口径推进来（设置页要显示它，A 类/AT-17 也要能读到同一份数值）。</summary>
    /// <param name="renderScale">渲染缩放倍数（挂在根容器 <c>LayoutTransform</c> 上的值）。</param>
    /// <param name="netScale">净比：设计单位 → 物理像素（= renderScale × dpiScale）。</param>
    /// <param name="dpiScale">dpi 系数。</param>
    /// <remarks>
    /// <b>不传"内容宽"</b>：D1 之后内容坐标系是恒定的设计尺寸 1920×1080（SDS §2.8 行 1），
    /// 拿它当"当前可见宽"展示会误导——125% 档的可见宽是 1536，而设计坐标一点没变。
    /// 真正会变的是 renderScale 与净比，所以只推这两个 + dpi。
    /// </remarks>
    public void SetScaleInfo(double renderScale, double netScale, double dpiScale)
    {
        _scale = renderScale;
        _netScale = netScale;
        _dpiScale = dpiScale;

        // 证据里的 render/net 也要跟着变：只更新显示行会让"截图上看到的因子"与
        // "复制出来的证据"对不上，而后者才是排查时真正被贴出去的东西。
        ComposeAllEvidence();
    }

    /// <summary>
    /// 重读状态并刷新全部只读属性与命令可执行性。
    /// </summary>
    /// <remarks>
    /// 每次操作后立即调用（P1-9），设置页可见时另有 5 s 低频复核（<c>WM_DISPLAYCHANGE</c>
    /// 不保证覆盖系统设置面板发起的每一次变化）。<b>不缓存</b>显示状态：缓存的按钮文案
    /// 会在拓扑变化后说谎，而"按钮显示『关闭』却执行了『开启』"是本模块最不能接受的错误。
    /// </remarks>
    public void Refresh()
    {
        var state = _service.GetState();
        var resolved = BuiltInDisplayResolver.ResolveTarget(state, SessionEnvironment.IsRemoteSession());

        _state = state;
        _isRemoteSession = SessionEnvironment.IsRemoteSession();
        _degraded = resolved.Degraded;
        _target = resolved.Target;
        _builtIn = BuiltInDisplayResolver.Resolve(state);

        IsNativeResolution = IsNativeMode(_target);

        // 自带屏：状态词（活动/已关闭）也是文案，整句成键——" · "与括号的用法随语言。
        _builtInText.Message = _builtIn is null
            ? L10n.Of("S.Settings.Display.BuiltIn.Unknown")
            : L10n.Of(
                "S.Settings.Display.BuiltIn.Value",
                ("name", _builtIn.GdiDeviceName),
                ("friendly", _builtIn.FriendlyName),
                ("state", L10n.Of(_builtIn.IsActive
                    ? "S.Settings.Display.BuiltIn.State.Active"
                    : "S.Settings.Display.BuiltIn.State.Inactive")));
        OnPropertyChanged(nameof(BuiltInText));

        _externalText.Message = DescribeExternal(state);
        OnPropertyChanged(nameof(ExternalText));

        var backup = _backupExists();
        UpdateResolutionAvailability();
        UpdateRestoreAvailability(backup);
        UpdateDisplaySelection(state);
        UpdateToggleAvailability(state);
        SyncMonitorItems(state);
        OnPropertyChanged(nameof(CanMapTouch));
        OnPropertyChanged(nameof(AutoMapTouch));
        if (!CanMapTouch) IsBindConfirmOpen = false;
        SyncTouchItems(CanMapTouch ? _service.GetTouchBindings() : []);
        UpdateBindAvailability();

        ComposeAllEvidence();
        RaiseCommandStates();

        // 机型一行的检测源（GPU 适配器名）要等第一帧读数才到：每次复核顺手通知一次，
        // 让「自动」在拿到硬件名之后变成具体型号，而不必为它单开一条订阅链。
        OnPropertyChanged(nameof(MachineModelText));

        StateRefreshed?.Invoke(this, EventArgs.Empty);

        // 生效拓扑的发布点（M13-C）：必须放在所有状态都写完**之后**——订阅方（壳层）
        // 会立刻按新拓扑决定隐藏/显示主窗口，早发一步就会读到上一轮的字段。
        // 首次 Refresh 也会发（Unknown → 实际值）：启动即"仅外接"时同样要把主窗口收起来。
        var effectiveChanged = state.Topology != _lastEffectiveTopology;
        _lastEffectiveTopology = state.Topology;
        if (effectiveChanged)
        {
            EffectiveTopologyChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// 显示区的状态回填：拓扑 → 三选一/主屏/锁定模式/状态行（SDS §5.9）。
    /// </summary>
    /// <param name="state">本次读回。</param>
    /// <remarks>
    /// <para>
    /// <b>只在拓扑真的变了时才改写选择值</b>：设置页每 5 s 复核一次（<c>WM_DISPLAYCHANGE</c> 不保证
    /// 覆盖系统设置面板发起的每次变化），无条件回填会把用户"选了还没点应用"的意图每秒清一次。
    /// 反过来，拓扑被别处改掉（托盘恢复、系统显示设置、热插拔）时又必须回填，否则三选一会一直
    /// 停在一个已经不成立的值上——用"拓扑是否变化"这一个判据同时满足两件事。
    /// </para>
    /// <para>
    /// <b>复制态/读不出来时不选中任何一项</b>：那不是用户能选的目标，硬选一个等于告诉他
    /// "你现在就在这个模式"。宁可三个都不亮，让下面那行状态如实写"复制/未知"。
    /// </para>
    /// </remarks>
    private void UpdateDisplaySelection(DisplayState state)
    {
        IsLockedMode = state.Topology == TopologyKind.Extended;

        if (state.Topology != _lastTopology)
        {
            _lastTopology = state.Topology;
            var applied = ModeOf(state.Topology);
            if (_selectedMode != applied)
            {
                _selectedMode = applied;
                OnPropertyChanged(nameof(SelectedDisplayMode));
                NotifyModeSelection();
            }
        }

        var escapeMissing = _escapeHatchState() == DisplayCode.EscapeHatchMissing;
        CanSelectExtended = !_isRemoteSession && state.HasPhysicalExternal;
        CanSelectInternalOnly = !_isRemoteSession && _builtIn is not null;
        // 互锁第 1 条（SDS §5.8）：锁定模式下不允许"关掉自带屏"——控制中心会无处显示。
        CanSelectExternalOnly = !_isRemoteSession
            && state.HasPhysicalExternal
            && !escapeMissing && _builtIn is not null;

        SetHint(_displayModeHint, DescribeModeHint(state, escapeMissing));

        SetHint(_layoutHint, IsLockedMode ? null : L10n.Of("S.Settings.Display.Hint.LayoutNeedsExtended"));

        UpdateDisplayApplyAvailability();
        SetHint(_displayStatus, ComposeDisplayStatus(state));
    }

    /// <summary>三选一里哪一项不能选的解释（只给一句最贴近用户当前处境的话）。</summary>
    private L10n? DescribeModeHint(DisplayState state, bool escapeMissing)
    {
        if (_isRemoteSession)
        {
            return L10n.Of("S.Settings.Display.Hint.Remote");
        }

        if (_builtIn is null)
        {
            return L10n.Of("S.Settings.Display.Hint.NoBuiltIn");
        }

        if (!state.HasPhysicalExternal)
        {
            return L10n.Of("S.Settings.Display.Hint.NoExternal");
        }

        if (escapeMissing)
        {
            return L10n.Of("S.Settings.Display.Hint.EscapeMissing");
        }

        // 锁定模式的解释放在最后：前面几项是"硬件上做不到"，这一项是"产品决定不做"，
        // 两者同时成立时先说前者，否则用户会以为插上外接屏就能关内置屏。
        return null;
    }

    /// <summary>「应用」的可执行性只由"选择 ≠ 当前拓扑"与"选择本身可选"两条决定。</summary>
    private void UpdateDisplayApplyAvailability()
    {
        // pending 未结算时"应用"同样禁用：它写的是拓扑，而盘上那份 pending 的回滚依据
        // 只对"上一次变更"有效，再写一次等于让覆盖层的「立即恢复」退回到一个中间态。
        if (IsTopologyCommitPending)
        {
            _canApplyDisplayMode = false;
            SetHint(_displayApplyHint, L10n.Of("S.Settings.Display.Hint.PendingUnresolved"));
            return;
        }

        var selectable = IsSelectable(_selectedMode);
        var changed = ModeOf(_lastTopology) != _selectedMode;

        _canApplyDisplayMode = !_isRemoteSession && selectable && changed;
        SetHint(_displayApplyHint, _canApplyDisplayMode || _isRemoteSession
                ? (_isRemoteSession ? L10n.Of("S.Settings.Display.Hint.Remote") : null)
                : changed
                    ? L10n.Of("S.Settings.Display.Hint.NotSelectable")
                    : L10n.Of("S.Settings.Display.Hint.UpToDate"));
    }

    private bool IsSelectable(DisplayModeChoice? choice) => choice switch
    {
        DisplayModeChoice.Extended => CanSelectExtended,
        DisplayModeChoice.InternalOnly => CanSelectInternalOnly,
        DisplayModeChoice.ExternalOnly => CanSelectExternalOnly,
        _ => false,
    };

    /// <summary>拓扑 → 三选一；复制/未知返回 <c>null</c>（不是可选目标，不得替用户选）。</summary>
    private static DisplayModeChoice? ModeOf(TopologyKind topology) => topology switch
    {
        TopologyKind.Extended => DisplayModeChoice.Extended,
        TopologyKind.InternalOnly => DisplayModeChoice.InternalOnly,
        TopologyKind.ExternalOnly => DisplayModeChoice.ExternalOnly,
        _ => null,
    };

    private void NotifyModeSelection()
    {
        OnPropertyChanged(nameof(IsModeExtended));
        OnPropertyChanged(nameof(IsModeInternalOnly));
        OnPropertyChanged(nameof(IsModeExternalOnly));
    }

    private void NotifyLayoutSelection()
    {
        OnPropertyChanged(nameof(IsLayoutBuiltInRight));
        OnPropertyChanged(nameof(IsLayoutBuiltInLeft));
        OnPropertyChanged(nameof(RelativeLayout));
    }

    /// <summary>三选一共用的选中落点。</summary>
    /// <param name="selected">单选按钮这一拍是否被选中。</param>
    /// <param name="choice">这一项对应的模式。</param>
    /// <remarks>
    /// <b>为什么 <paramref name="selected"/> 为 false 时直接返回</b>：切到另一项时 WPF 会先把
    /// 旧项的 <c>IsChecked</c> 置 false 并回写绑定；把 false 当成"用户选了别的"会把
    /// 刚刚选中的那一项覆盖掉（与风扇三选一同一条理由）。
    /// <para>
    /// <b>为什么不可选时要把选中态推回去</b>：控件被禁用时点不到，但绑定仍可能被代码写进来
    /// （用例、系统辅助工具）。推一次通知，界面回到"当前真实选择"，而不是停在一个不会生效的值上。
    /// </para>
    /// </remarks>
    private void SelectMode(bool selected, DisplayModeChoice choice)
    {
        if (!selected || _selectedMode == choice)
        {
            return;
        }

        if (!IsSelectable(choice))
        {
            NotifyModeSelection();
            return;
        }

        _selectedMode = choice;
        OnPropertyChanged(nameof(SelectedDisplayMode));
        NotifyModeSelection();
        UpdateDisplayApplyAvailability();
    }

    /// <summary>
    /// 相对位置：扩展态下<b>立即重摆</b>（SDS §5.8 互锁表 + §5.9「改变后重跑 EnsureExtendedAsync」）。
    /// </summary>
    /// <remarks>
    /// <b>为什么这一项不等「应用」</b>：位置只有扩展态下有意义，而扩展态下"选了却没生效"会让用户
    /// 对着两块屏反复点。立即重摆在失败时会由服务回滚到原快照，代价是一次闪屏；
    /// 非扩展态下只记下意图，等下次切到扩展时生效（并在说明行里写清楚）。
    /// </remarks>
    private void SelectLayout(bool selected, ExtendedLayout layout)
    {
        if (!selected || _layout == layout)
        {
            return;
        }

        _layout = layout;
        NotifyLayoutSelection();

        // 预设选择即最终意图：换算出的 offset 落盘，让启动扩展与这里的几何保持同源
        // （否则编辑窗口保存过的自定义布局会在"下次启动"压过这次预设选择）。
        if (TryPresetOffset(layout) is { } offset)
        {
            _preferences.SaveDisplayLayoutOffset(new UiDisplayLayoutOffset(offset.X, offset.Y));
        }

        if (!IsLockedMode)
        {
            return;
        }

        FireAndReport(ReapplyLayoutAsync);
    }

    /// <summary>
    /// 「应用」扩展时的几何来源：持久化 offset 优先，其次按当前预设换算，都不可得走旧枚举重载。
    /// </summary>
    /// <remarks>
    /// <b>为什么持久化值优先</b>：编辑窗口保存的自定义布局必须跨"模式切换"存活——
    /// 用户点「仅内置」再点回「扩展」，期待回到的是自己摆好的位置，而不是被预设冲掉。
    /// </remarks>
    private async Task<DisplayOperationResult> EnsureExtendedForApplyAsync() =>
        ResolveLayoutOffset() is { } offset
            ? await _service.EnsureExtendedAsync(offset).ConfigureAwait(true)
            : await _service.EnsureExtendedAsync(_layout).ConfigureAwait(true);

    /// <summary>
    /// 本次重摆应使用的 offset：持久化值优先（编辑窗口保存过），否则按预设换算。
    /// </summary>
    /// <returns>offset；几何信息凑不齐（主屏/内置屏任一不可得）为 <c>null</c>，调用方退回旧枚举重载。</returns>
    private LayoutOffset? ResolveLayoutOffset() =>
        ResolveLayoutOffsetCore(
            builtInIsPrimary: _builtIn is { } builtIn && builtIn.IsPrimary,
            persisted: _preferences.ReadDisplayLayoutOffset(),
            layout: _layout,
            anchor: PrimaryAnchor(_state),
            builtInBounds: _builtIn?.Bounds ?? default);

    /// <summary>左/右预设换算（持久化不参与），供预设选择落盘用。</summary>
    /// <param name="layout">要换算的预设方向。</param>
    private LayoutOffset? TryPresetOffset(ExtendedLayout layout) =>
        ResolveLayoutOffsetCore(
            builtInIsPrimary: _builtIn is { } builtIn && builtIn.IsPrimary,
            persisted: null,
            layout: layout,
            anchor: PrimaryAnchor(_state),
            builtInBounds: _builtIn?.Bounds ?? default);

    /// <summary>
    /// offset 解析的唯一决策点（internal：守卫与优先级是落点对错的全部规则，用例直接钉）。
    /// </summary>
    /// <param name="builtInIsPrimary">内置屏是否持 Windows 主屏标志（锚=内置）。</param>
    /// <param name="persisted">ui-prefs 里的持久化 offset（编辑窗口保存过；未保存为 null）。</param>
    /// <param name="layout">当前预设方向（持久化不可得时换算用）。</param>
    /// <param name="anchor">主屏锚（读不到为 null）。</param>
    /// <param name="builtInBounds">内置屏物理矩形（预设换算要它的宽）。</param>
    /// <returns>offset；不可得为 <c>null</c>，调用方退回旧枚举重载。</returns>
    /// <remarks>
    /// <para>
    /// <b>锚=内置的守卫排在持久化之前（审核 P2-2）</b>：锚（主屏）是内置屏时，预设方向要动的是
    /// 外接屏，而服务对 offset 的 override 恒落在内置屏上——这种形态传任何 offset（包括
    /// 持久化值）都等于移动锚本身，规划器明确不覆盖这种调用形态。守卫拦截后走旧枚举重载，
    /// 服务内部把方向换算到外接屏（TryConvertPreset 的锚取反分支）；该场景的跨次恢复由
    /// 预设方向承担（计划「已知限制」）。
    /// </para>
    /// <para>
    /// <b>几何定义</b>：右 = 内置屏贴在主屏右边缘（offset.X = 主屏宽）；左 = 内置屏贴在主屏
    /// 左边缘（offset.X = −内置屏宽）。Y 恒为 0（上下堆叠走编辑窗口）。锚不可得（读不到
    /// 主屏或内置屏，或宽高非正）返回 <c>null</c>——宁可用旧枚举重载让服务按自己的退化路径走，
    /// 也不猜坐标。
    /// </para>
    /// </remarks>
    internal static LayoutOffset? ResolveLayoutOffsetCore(
        bool builtInIsPrimary,
        UiDisplayLayoutOffset? persisted,
        ExtendedLayout layout,
        DisplayTarget? anchor,
        DisplayRect builtInBounds)
    {
        if (builtInIsPrimary)
        {
            return null;
        }

        if (persisted is { } saved)
        {
            return new LayoutOffset(saved.X, saved.Y);
        }

        if (anchor is not { } anchorTarget || anchorTarget.Bounds.Width <= 0 || builtInBounds.Width <= 0)
        {
            return null;
        }

        return layout switch
        {
            ExtendedLayout.BuiltInRight => new LayoutOffset(anchorTarget.Bounds.Width, 0),
            _ => new LayoutOffset(-builtInBounds.Width, 0),
        };
    }

    /// <summary>
    /// 主屏锚：活动屏里带 <c>IsPrimary</c> 徽标的那块；徽标全缺失（理论不可达）退化为
    /// <c>ActiveTargets[0]</c>。
    /// </summary>
    /// <remarks>
    /// <b>兜底口径必须与服务层同源（审核 P3-6③）</b>：服务的 <c>ResolvePrimaryTarget</c> 在
    /// 徽标全缺失时取 <c>ActiveTargets[0]</c>。编辑器若另立兜底（曾按"原点屏"挑），同一份退化态
    /// 下编辑器算出的锚与服务摆出去的锚会是两块屏——画布上贴好的位置一应用就读回不符。
    /// 锚只允许有一个定义，兜底也只允许有一个口径。
    /// </remarks>
    internal static DisplayTarget? PrimaryAnchor(DisplayState? state)
    {
        if (state is null)
        {
            return null;
        }

        return state.ActiveTargets.FirstOrDefault(target => target.IsPrimary)
            ?? state.ActiveTargets.FirstOrDefault();
    }

    /// <summary>重建逐显示器列表（B1.5-d，每次 <see cref="Refresh"/> 全量重建）。</summary>
    private void SyncMonitorItems(DisplayState state)
    {
        var primary = FindPrimaryTarget(state);
        DisplayMonitors.Clear();

        foreach (var target in state.AllTargets)
        {
            DisplayMonitors.Add(DisplayMonitorItem.Create(
                target,
                primary,
                () => SetPrimaryTargetAsync(target),
                _localizer));
        }
    }

    /// <summary>「设为主屏」：走服务的 pending + watchdog 链，成功后经 TopologyChanged 交给壳层倒计时。</summary>
    private async Task SetPrimaryTargetAsync(DisplayTarget target)
    {
        var result = await _service.SetPrimaryAsync(target).ConfigureAwait(true);
        _lastDisplay = result;
        _report(result.Code, result.Message);
        Refresh();

        if (!result.Ok)
        {
            return;
        }

        // 与「应用」同一条 L3′ 链路：设为主屏也是一次桌面几何变更，用户必须有回退机会。
        TopologyChanged?.Invoke(
            this,
            new TopologyChangeEventArgs(result, builtInActive: _builtIn?.IsActive ?? false));
    }

    /// <summary>
    /// 拖拽式「相对位置」编辑器的总开关。<b>当前为关闭</b>（2026-11-19 用户裁决：先拉黑，没做好）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 关闭只影响**入口**：<see cref="OpenLayoutEditorCommand"/> 恒不可执行、设置页「详细调整…」按钮折叠；
    /// <see cref="DisplayLayoutWindow"/>、<c>apply-layout</c> 与看门狗链路原样保留，重做后把这个常量改回
    /// <c>true</c> 即可复活（不删代码，避免下次重做时又要从头接一遍 pending/watchdog）。
    /// </para>
    /// <para>
    /// <b>「内置屏在左/在右」两个预设不走这个开关</b>：它们是"选方向 → 换算 offset → 落盘"的确定性路径，
    /// 用户要关的只是那个能自由拖动的窗口。两者混在一起关，会让扩展态彻底没有摆位入口。
    /// </para>
    /// </remarks>
    internal const bool LayoutEditorEnabled = false;

    /// <summary>设置页「详细调整…」按钮的可见性（与 <see cref="LayoutEditorEnabled"/> 同源，不另设状态）。</summary>
    public bool IsLayoutEditorVisible => LayoutEditorEnabled;

    /// <summary>
    /// 「详细调整…」的可执行判定：远程会话/非扩展态/没有外接/没有内置屏时编辑无从谈起。
    /// </summary>
    /// <remarks>
    /// <b>为什么加扩展态门（审核 P3-1，计划 §3.1）</b>：apply-layout 调整的是扩展态下两块屏的
    /// 相对位置——"仅外接"没有可摆的内置屏，"仅内置"连锚的对手都没有。非扩展态放开入口，
    /// 用户会打开一个画不出当前布局的画布，而不是得到一句"切到扩展再用"。
    /// <b>2026-11-19 起再加一道总开关</b>：<see cref="LayoutEditorEnabled"/> 为 false 时恒不可执行。
    /// </remarks>
    private bool CanOpenLayoutEditor() =>
        LayoutEditorEnabled
        && !_isRemoteSession
        && _state?.Topology == TopologyKind.Extended
        && _state.HasPhysicalExternal
        && _builtIn is not null;

    /// <summary>位置编辑窗口（非模态单例：重复打开只激活已有实例）。</summary>
    private DisplayLayoutWindow? _layoutWindow;

    /// <summary>
    /// 打开位置编辑窗口；无 WPF 宿主（纯逻辑用例）时是空操作。
    /// </summary>
    /// <remarks>
    /// <b>为什么窗口实例挂在视图模型上</b>：单例判据就是"这一份引用还活着"，挂在壳层要再加一条
    /// 接线；Owner 取 <c>Application.Current.MainWindow</c>，窗口随主窗口一起关闭（WPF 默认行为）。
    /// </remarks>
    private void OpenLayoutEditor()
    {
        if (System.Windows.Application.Current?.MainWindow is not { } owner)
        {
            // 没有 WPF 宿主：与 L() 的口径一致，纯逻辑用例不装载界面，命令执行为空操作。
            return;
        }

        if (_layoutWindow is { } existing)
        {
            existing.Activate();
            return;
        }

        _layoutWindow = new DisplayLayoutWindow(this, _service, _preferences) { Owner = owner };
        _layoutWindow.Closed += (_, _) => _layoutWindow = null;
        _layoutWindow.Show();
    }

    /// <summary>
    /// 位置编辑窗口的「应用」入口：走 <c>apply-layout</c> 的 pending + watchdog 链，
    /// 成功后由本视图模型发 <see cref="TopologyChanged"/>（保持单一发布点，B1.5-d P2-8）。
    /// </summary>
    /// <param name="offset">相对主屏锚的偏移（窗口拖动产出）。</param>
    /// <returns>服务返回，窗口据此更新自己的状态行。</returns>
    internal async Task<DisplayOperationResult> ApplyLayoutFromEditorAsync(LayoutOffset offset)
    {
        var result = await _service.ApplyExtendedLayoutAsync(offset).ConfigureAwait(true);
        _lastDisplay = result;
        _report(result.Code, result.Message);
        Refresh();

        if (result.Ok)
        {
            TopologyChanged?.Invoke(
                this,
                new TopologyChangeEventArgs(result, builtInActive: _builtIn?.IsActive ?? false));
        }

        return result;
    }

    private async Task ReapplyLayoutAsync()
    {
        // 预设换算成 offset 走新入口；几何信息凑不齐（理论不可达）时退回旧枚举重载，不猜坐标。
        var result = ResolveLayoutOffset() is { } offset
            ? await _service.EnsureExtendedAsync(offset).ConfigureAwait(true)
            : await _service.EnsureExtendedAsync(_layout).ConfigureAwait(true);
        _lastDisplay = result;
        _report(result.Code, result.Message);
        Refresh();

        if (result.Ok)
        {
            LayoutChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// 「应用」：把三选一落到硬件（SDS §5.9 操作按钮 + §5.8 的 L3′）。
    /// </summary>
    /// <remarks>
    /// <b>为什么三种模式共用一个命令</b>：它们的前置（远程会话、看门狗存活、快照、回滚、读回）
    /// 完全一样，服务里也是同一套 Core。分开写三个命令只会让"哪一种忘了报回滚"变成可能。
    /// 成功之后一律经 <see cref="TopologyChanged"/> 交给壳层做「迁移 → 覆盖层 → 15 s 倒计时」，
    /// 不在这里自造确认框。
    /// </remarks>
    private Task ApplyDisplayModeAsync() =>
        RunBusyAsync("S.Settings.Busy.ApplyMode", ApplyDisplayModeCoreAsync);

    private async Task ApplyDisplayModeCoreAsync()
    {
        if (_selectedMode is not { } choice)
        {
            // 复制态/读不出时三选一没有选中项，「应用」本就不可执行；这里只是纵深防御。
            return;
        }

        var result = choice switch
        {
            DisplayModeChoice.Extended => await EnsureExtendedForApplyAsync().ConfigureAwait(true),
            DisplayModeChoice.InternalOnly => await _service.ShowOnlyInternalAsync().ConfigureAwait(true),
            _ => await _service.ShowOnlyExternalAsync().ConfigureAwait(true),
        };

        _lastDisplay = result;
        _report(result.Code, result.Message);
        Refresh();

        if (!result.Ok)
        {
            return;
        }

        // L3′：壳层负责把窗口迁到剩余活动屏 + 弹倒计时覆盖层（与显示器开关同一条链路）。
        TopologyChanged?.Invoke(
            this,
            new TopologyChangeEventArgs(result, builtInActive: choice != DisplayModeChoice.ExternalOnly));
    }

    /// <summary>在 <see cref="Refresh"/> 之外发起一次"选择即生效"的动作，异常收敛到状态条。</summary>
    /// <remarks>
    /// <b>为什么不用 <c>async void</c></b>：那会把异常交给全局钩子（记录 + 可能崩进程），
    /// 而这一条是用户点出来的普通动作，失败该变成状态条上的一句话。
    /// <b>为什么不走 <see cref="DelegateCommand"/></b>：相对位置是单选按钮（没有命令入口），
    /// 用同一个 DelegateCommand 会把它的"执行期锁"绑到别处，反而让「应用」在重摆期间变灰。
    /// </remarks>
    private void FireAndReport(Func<Task> operation)
    {
        _ = RunAsync();

        async Task RunAsync()
        {
            try
            {
                await operation().ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ReportUnexpected(ex);
            }
        }
    }

    /// <summary>状态行：拓扑 + 主屏归属 + 是否降级（SDS §5.9，全部走字典键）。</summary>
    /// <remarks>
    /// <b>主屏归属读 Windows 真实主屏</b>（B1.5-d）：逐屏 <c>IsPrimary</c>（MONITORINFO 口径）
    /// 汇总而来，不再与拓扑绑死——"扩展 + 主屏在外接"是合法状态，旧实现一律报"主屏=内置"
    /// 会与用户眼前的 Windows 设置面板互相矛盾。克隆态下 MONITORINFO 的主屏仍然唯一，
    /// 同样按 <c>IsPrimary</c> 报；一块都读不到（理论不可达）时报"未知"，不猜。
    /// </remarks>
    private L10n ComposeDisplayStatus(DisplayState state)
    {
        var topology = L10n.Of(state.Topology switch
        {
            TopologyKind.Extended => "S.Settings.Display.Topology.Extended",
            TopologyKind.InternalOnly => "S.Settings.Display.Topology.InternalOnly",
            TopologyKind.ExternalOnly => "S.Settings.Display.Topology.ExternalOnly",
            TopologyKind.Cloned => "S.Settings.Display.Topology.Cloned",
            _ => "S.Settings.Display.Topology.Unknown",
        });

        // 主屏归属跟"当前读回的状态"走，不跟待应用的选择走：状态行说的是"现在是什么"。
        var primary = L10n.Of(PrimaryStatusKey(FindPrimaryTarget(state)));

        var condition = L10n.Of(_degraded
            ? "S.Settings.Display.Status.Degraded"
            : "S.Settings.Display.Status.Normal");

        // 三段作为嵌套参数装进整句（不是先渲染再拼）：语序由译文决定，中文"主屏=内置"、
        // 英文"primary: built-in"这类差异只有让整句走一个模板才成立。
        return L10n.Of(
            "S.Settings.Display.Status",
            ("topology", topology),
            ("primary", primary),
            ("state", condition));
    }

    /// <summary>读回状态里的 Windows 主屏；读不到（理论不可达）为 <c>null</c>，状态行据此报"未知"。</summary>
    internal static DisplayTarget? FindPrimaryTarget(DisplayState state) =>
        state.AllTargets.FirstOrDefault(target => target.IsPrimary);

    /// <summary>主屏归属的状态行键：按那块屏是内置还是外接说，读不到时用未知键。</summary>
    private static string PrimaryStatusKey(DisplayTarget? primary) => primary switch
    {
        null => "S.Settings.Display.Status.PrimaryUnknown",
        { IsInternal: true } => "S.Settings.Display.Status.PrimaryInternal",
        _ => "S.Settings.Display.Status.PrimaryExternal",
    };

    /// <summary>
    /// 取一条本地化文案；<b>没有 WPF 宿主时返回空串</b>。
    /// </summary>
    /// <remarks>
    /// <b>为什么不在无宿主时回落中文常量</b>：那会把用户可见文案以"兜底"的名义写回代码里，
    /// 中文门禁的"只减不增"立刻被绕过一次。返回空串的代价只是"纯逻辑用例看不到这行字"，
    /// 而这些行本来就只在有界面时才会显示。
    /// <b>为什么判 Application 而不是 try/catch</b>：语言服务是进程级单例，在 MTA 用例线程上
    /// 首次构造会把资源字典装到那条线程上，后续 STA 用例读到的 Freezable 属于别的线程——
    /// 表现为随机抛"调用线程无法访问此对象"。判据放在最前面，单例就不会被这类用例创建。
    /// </remarks>
    /// <summary>
    /// 把待渲染文案折成字符串：注入了 <see cref="ILocalizer"/> 就用它，否则走宿主口径。
    /// </summary>
    /// <remarks>
    /// <b>为什么实例方法另起一个名字而不是把 <c>L</c> 改成实例的</b>：<c>L</c> 有二十多个调用点，
    /// 其中一部分在静态上下文里；改名会连带改动一批与本批无关的行。这里只给"存键 + 现渲染"
    /// 的属性一个入口，两条路最终都落到 <see cref="LocalizedText.Format(ILocalizer?, string, (string, object?)[])"/>。
    /// </remarks>
    private string Render(L10n message) =>
        _localizer is { } localizer
            ? LocalizedText.Format(localizer, message.Key, message.Args)
            : L(message.Key, message.Args);

    /// <summary>
    /// 一格"存键 + 现渲染"的文案：待渲染内容 + 它对应的属性名（M11-C2b）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>属性名跟字段声明在一起（<c>nameof</c>），所以消息发错格在编译期就不可能发生</b>。
    /// 上一版是 <c>SetHint(ref _xMessage, nameof(YText), …)</c>：名字写成别处不会编译失败，
    /// 表现为"某一格永不更新"，而所有直读属性的用例都绿——本项目已经在这类缺陷上栽过三次。
    /// </para>
    /// <para>
    /// <b>为什么不是 <c>L10n?</c> 字段 + 一份静态属性名清单</b>：那份清单与字段是两处真源，
    /// 新增一格时漏登记不会报错。现在"清单"就是 <see cref="TextSlots"/>，它引用的是字段本身，
    /// 漏了字段会编译失败；漏把字段放进数组由用例 <c>每一格文案都必须在通知清单里</c> 兜住。
    /// </para>
    /// </remarks>
    internal sealed class TextSlot(string propertyName)
    {
        /// <summary>属性名（通知用；绑定按它重取文案）。</summary>
        internal string PropertyName { get; } = propertyName;

        /// <summary>待渲染文案；<c>null</c> = 这一格不显示。</summary>
        internal L10n? Message { get; set; }
    }

    /// <summary>写一条"存键 + 现渲染"的文案，并通知绑定重取。</summary>
    /// <param name="slot">目标格（<c>Message = null</c> 表示这一格不显示）。</param>
    /// <param name="message">待渲染文案。</param>
    /// <remarks>
    /// <b>无条件通知</b>：文案由属性现渲染，只改字段不发通知，绑定就停在旧文案上，
    /// 而直读属性的用例照样绿（M11-E1 实测过同一形状：删掉通知，属性和界面各说各话）。
    /// </remarks>
    private void SetHint(TextSlot slot, L10n? message)
    {
        slot.Message = message;
        OnPropertyChanged(slot.PropertyName);
    }

    /// <summary>
    /// 语言已切换：把"存键 + 现渲染"的属性逐个重发通知。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>不重跑 <see cref="Refresh"/></b>：那会重读显示拓扑（<c>GetState</c> + 逐屏枚举 + 可能的
    /// <c>pending</c> 查询），而切语言不是"硬件变了"的理由；也会把用户正在改的勾选态拍回去。
    /// </para>
    /// <para>
    /// <b>列表行要单独通知</b>：<see cref="DisplayMonitors"/> 里的每一项是独立对象，
    /// 它的三个文案属性不在本视图模型的通知列表里——漏掉这一句，切语言后列表停在旧语言，
    /// 而页面其余部分已经是新语言（最难解释的一种"翻译不全"）。
    /// </para>
    /// </remarks>
    public void OnLanguageChanged()
    {
        // 存键 + 现渲染的属性全部在这里登记。清单式而不是逐个 OnPropertyChanged，
        // 是为了让"哪些属性随语言变"一眼可数——散在方法体里时，新增一格很容易只加了字段。
        foreach (var slot in TextSlots)
        {
            OnPropertyChanged(slot.PropertyName);
        }

        foreach (var item in DisplayMonitors)
        {
            item.RaiseLanguageChanged();
        }

        // 触控行同理：列表不重建，行对象的文案要单独通知，否则只有这几行停在旧语言。
        foreach (var item in TouchItems)
        {
            item.RaiseLanguageChanged();
        }

        // 机型卡的两颗「自动」单选同理：行对象的 Label 是"存键 + 现渲染"，
        // 其余项是固定代号（语言无关），无需通知。
        foreach (var choice in _machineChoices.Concat(_cpuChoices))
        {
            choice.RaiseLanguageChanged();
        }

        // 机型摘要与页脚一行由「自动 / 未识别」两个字典键拼成：列表行通知不到它们，
        // 必须在这里显式补一次（MachineModelText 与摘要是同一个出口，一起通知）。
        OnPropertyChanged(nameof(MachineProfileSummary));
        OnPropertyChanged(nameof(MachineModelText));
        // CPU 只读展示含「未识别」字典键，实时求值且在此显式通知（不进 TextSlots）。
        OnPropertyChanged(nameof(CpuAutoDetectedText));
    }

    /// <summary>随语言变化、需要在切换后重发通知的属性（<see cref="OnLanguageChanged"/> 用）。</summary>
    /// <remarks>
    /// 只收"存键 + 现渲染"的属性。漏登记的表现是"切语言后页面大部分变了、某一格还是旧语言"，
    /// 由用例 `每一格文案都必须在通知清单里` 按反射兜底。
    /// </remarks>
    internal TextSlot[] TextSlots =>
    [
        _builtInText,
        _externalText,
        _toggle,
        _applyHint,
        _toggleHint,
        _bindHint,
        _restoreHint,
        _layoutHint,
        _displayApplyHint,
        _displayModeHint,
        _displayStatus,
        _reportPath,
        _busy,
        _autoStart,
        _version,
        _machineProfileOrigin,
    ];

    private static string L(string key, params (string Name, object? Value)[] arguments) =>
        System.Windows.Application.Current is null
            ? string.Empty
            : LocalizedText.Format(key, arguments);

    private void UpdateResolutionAvailability()
    {
        // pending 未结算排在第一位：此刻另一条显示变更的回滚依据还挂在盘上，
        // 再改一次分辨率会覆盖它（服务会拒绝并回 PendingUnresolved，但按钮先该是灰的）。
        if (IsTopologyCommitPending)
        {
            _canApplyResolution = false;
            SetHint(_applyHint, L10n.Of("S.Settings.Display.Hint.PendingUnresolved"));
            _applyBlocked = nameof(DisplayCode.PendingUnresolved);
            return;
        }

        if (_isRemoteSession)
        {
            _canApplyResolution = false;
            SetHint(_applyHint, L10n.Of("S.Settings.Display.Hint.Remote"));
            _applyBlocked = nameof(DisplayCode.RemoteSession);
            return;
        }

        if (_target is null)
        {
            _canApplyResolution = false;
            SetHint(_applyHint, L10n.Of("S.Settings.Display.Hint.NoActiveDisplay"));
            _applyBlocked = nameof(DisplayCode.NoActiveDisplay);
            return;
        }

        if (IsNativeResolution)
        {
            _canApplyResolution = false;
            // 用户语言：只说结果。零调用/置灰是实现细节，验收证据里有，不读给前端。
            // 尺寸取自 DisplaySessionService 的原生常量，不把 1920×1080 抄进文案（抄进去就会
            // 在换机型时变成一句谎话）。
            SetHint(_applyHint, L10n.Of(
                    "S.Settings.Display.Hint.NativeAlready",
                    ("width", DisplaySessionService.NativeWidth),
                    ("height", DisplaySessionService.NativeHeight)));
            _applyBlocked = "none";
            return;
        }

        _canApplyResolution = true;
        SetHint(_applyHint, null);
        _applyBlocked = "none";
    }

    private void UpdateRestoreAvailability(bool backupExists)
    {
        _canRestoreBackup = backupExists;
        SetHint(_restoreHint, backupExists ? null : L10n.Of("S.Settings.Display.Hint.NoBackup"));
        _restoreBlocked = backupExists ? "none" : nameof(DisplayCode.NoBackup);
    }

    private void UpdateToggleAvailability(DisplayState state)
    {
        var builtInActive = (SwitchSmallPanel is null ? _builtIn?.IsActive : SmallPanelOn) ?? false;
        SetHint(_toggle, L10n.Of(builtInActive
                ? "S.Settings.Display.Toggle.TurnOff"
                : "S.Settings.Display.Toggle.TurnOn"));

        // 同 UpdateResolutionAvailability：pending 期间任何拓扑/模式写入都会撞上未结算的回滚依据。
        if (IsTopologyCommitPending)
        {
            _canToggle = false;
            SetHint(_toggleHint, L10n.Of("S.Settings.Display.Hint.PendingUnresolved"));
            _toggleBlocked = nameof(DisplayCode.PendingUnresolved);
            return;
        }

        var escape = _escapeHatchState();

        if (escape == DisplayCode.EscapeHatchMissing)
        {
            _canToggle = false;
            SetHint(_toggleHint, L10n.Of("S.Settings.Display.Hint.EscapeMissing"));
            _toggleBlocked = nameof(DisplayCode.EscapeHatchMissing);
            return;
        }

        if (_isRemoteSession)
        {
            _canToggle = false;
            SetHint(_toggleHint, L10n.Of("S.Settings.Display.Hint.Remote"));
            _toggleBlocked = nameof(DisplayCode.RemoteSession);
            return;
        }

        if (SwitchSmallPanel is null ? _builtIn is null : SmallPanelOn is null || !CanMapTouch)
        {
            _canToggle = false;
            SetHint(_toggleHint, L10n.Of("S.Settings.Display.Hint.Toggle.NoBuiltIn"));
            _toggleBlocked = nameof(DisplayCode.NoBuiltIn);
            return;
        }

        if (builtInActive && !state.HasPhysicalExternal)
        {
            _canToggle = false;
            SetHint(_toggleHint, L10n.Of(state.HasVirtualExternal
                    ? "S.Settings.Display.Hint.Toggle.VirtualOnly"
                    : "S.Settings.Display.Hint.Toggle.NoPhysical"));
            _toggleBlocked = nameof(DisplayCode.NoExternalDisplay);
            return;
        }

        _canToggle = true;
        SetHint(_toggleHint, null);
        _toggleBlocked = "none";
    }

    private DisplayTarget? TouchTarget => CanMapTouch && _state is not null ? GFlipTouch.Target(_state) : null;

    private void UpdateBindAvailability()
    {
        var target = TouchTarget;
        if (target is null)
        {
            _canBindTouch = false;
            SetHint(_bindHint, L10n.Of("S.Settings.Display.Hint.Bind.NoBuiltIn"));
            _bindBlocked = nameof(DisplayCode.NoBuiltIn);
            return;
        }

        if (!target.IsActive)
        {
            _canBindTouch = false;
            SetHint(_bindHint, L10n.Of("S.Settings.Display.Hint.Bind.BuiltInInactive"));
            _bindBlocked = nameof(DisplayCode.BuiltInInactive);
            return;
        }

        // 两种"没得绑"必须分开说：一台设备都没检测到，和检测到了但用户没勾，
        // 前者要去看线/驱动，后者只需要勾一下——合并成一句会把用户引到错误的排查方向。
        if (TouchItems.Count == 0)
        {
            _canBindTouch = false;
            SetHint(_bindHint, L10n.Of("S.Settings.Display.Hint.Bind.NoDevice"));
            _bindBlocked = nameof(DisplayCode.NoTouchDevice);
            return;
        }

        if (SelectedDeviceCount() == 0)
        {
            _canBindTouch = false;
            SetHint(_bindHint, L10n.Of("S.Settings.Display.Hint.Bind.NoneSelected"));
            _bindBlocked = nameof(DisplayCode.NoTouchDevice);
            return;
        }

        _canBindTouch = true;
        SetHint(_bindHint, null);
        _bindBlocked = "none";
    }

    private void SyncTouchItems(IReadOnlyList<TouchBindingView> bindings)
    {
        var existing = new Dictionary<string, TouchDeviceItem>(StringComparer.OrdinalIgnoreCase);
        var physicalCount = bindings.Count(b => b.Device.IsPhysicalHid);
        var target = TouchTarget;
        foreach (var item in TouchItems)
        {
            existing[item.DevicePath] = item;
        }

        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;

        foreach (var binding in bindings)
        {
            var path = binding.Device.DevicePath;
            present.Add(path);

            // 只传事实（null = 未映射）：界面文案由行自己按字典渲染。
            // 这里塞一句中文的话，"未映射"就成了第二份文案（改字典不会同步），
            // 而且切语言后这一格永远是中文。
            var mapped = binding.MappedGdiName;
            var bound = target is not null && TouchBindingMatcher.IsBoundTo(binding, target);

            if (existing.TryGetValue(path, out var item))
            {
                item.UpdateMapping(mapped, bound, binding.Device.MonitorDevicePath);
            }
            else
            {
                item = new TouchDeviceItem(
                    path, binding.Device.ProductName, binding.Device.IsPhysicalHid, mapped, bound,
                    binding.Device.MonitorDevicePath, _localizer);
                item.PropertyChanged += OnTouchItemPropertyChanged;
                TouchItems.Insert(Math.Min(index, TouchItems.Count), item);
            }

            // 多个实体触控必须由用户勾选，不能默认把外接屏也映射到小屏。
            if (!_seededSelection && physicalCount == 1 && binding.Device.IsPhysicalHid)
            {
                _selectedPaths.Add(path);
            }

            item.IsSelected = _selectedPaths.Contains(path);

            // 用户显式取消勾选会被 IsSelected 的 setter 回写进集合，这里不能反过来"按集合覆盖"，
            // 因此只有在集合里没有该路径且默认勾选已落地时才补一次。
            if (item.IsSelected)
            {
                _selectedPaths.Add(path);
            }

            index++;
        }

        for (var i = TouchItems.Count - 1; i >= 0; i--)
        {
            var item = TouchItems[i];
            if (present.Contains(item.DevicePath))
            {
                continue;
            }

            item.PropertyChanged -= OnTouchItemPropertyChanged;
            TouchItems.RemoveAt(i);
        }

        _selectedPaths.RemoveWhere(path => !present.Contains(path));
        _seededSelection |= physicalCount > 0;
    }

    private void OnTouchItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TouchDeviceItem.IsSelected) || sender is not TouchDeviceItem item)
        {
            return;
        }

        if (item.IsSelected)
        {
            _selectedPaths.Add(item.DevicePath);
        }
        else
        {
            _selectedPaths.Remove(item.DevicePath);
        }

        UpdateBindAvailability();
        BindTouchCommand.RaiseCanExecuteChanged();
    }

    private int SelectedDeviceCount()
    {
        var count = 0;
        foreach (var item in TouchItems)
        {
            if (item.IsSelected)
            {
                count++;
            }
        }

        return count;
    }

    private void RaiseCommandStates()
    {
        OnPropertyChanged(nameof(CanMoveWindows));
        ApplyResolutionCommand.RaiseCanExecuteChanged();
        RestoreBackupCommand.RaiseCanExecuteChanged();
        BindTouchCommand.RaiseCanExecuteChanged();
        ToggleAutoMapCommand.RaiseCanExecuteChanged();
        ToggleDisplayCommand.RaiseCanExecuteChanged();
        ApplyDisplayModeCommand.RaiseCanExecuteChanged();
        OpenLayoutEditorCommand.RaiseCanExecuteChanged();
        RequestBindTouchCommand.RaiseCanExecuteChanged();
    }

    private void ComposeAllEvidence()
    {
        var resolutionFacts = string.Create(
            CultureInfo.InvariantCulture,
            $"target={_target?.GdiDeviceName ?? "none"} mode={_target?.CurrentMode?.ToString() ?? "unknown"} native={(IsNativeResolution ? "true" : "false")} degraded={(_degraded ? "true" : "false")} remote={(_isRemoteSession ? "true" : "false")} render={_scale:0.00} net={_netScale:0.00} design={UiScaleScope.DesignWidthPx}x{UiScaleScope.DesignHeightPx} dpi={_dpiScale:0.00} blocked={_applyBlocked} restoreBlocked={_restoreBlocked}");
        ResolutionEvidence = Compose(resolutionFacts, _lastResolution);

        var touchLines = new StringBuilder();
        touchLines.Append("devices=").Append(TouchItems.Count.ToString(CultureInfo.InvariantCulture));
        touchLines.Append(" selected=").Append(SelectedDeviceCount().ToString(CultureInfo.InvariantCulture));
        touchLines.Append(" blocked=").Append(_bindBlocked);
        touchLines.Append(" builtIn=").Append(_builtIn?.GdiDeviceName ?? "none");
        foreach (var item in TouchItems)
        {
            touchLines.Append(" | ").Append(item.ProductName)
                .Append(item.IsPhysicalHid ? " physical" : " virtual")
                .Append(" mapped=").Append(item.MappedDisplay)
                .Append(" bound=").Append(item.BoundToBuiltIn ? "true" : "false");
        }

        TouchEvidence = Compose(touchLines.ToString(), _lastTouch);

        var toggleFacts = string.Create(
            CultureInfo.InvariantCulture,
            $"builtIn={_builtIn?.GdiDeviceName ?? "none"} active={((_builtIn?.IsActive ?? false) ? "true" : "false")} physicalExternal={(_state?.HasPhysicalExternal == true ? "true" : "false")} virtualExternal={(_state?.HasVirtualExternal == true ? "true" : "false")} topology={_state?.Topology.ToString() ?? "Unknown"} remote={(_isRemoteSession ? "true" : "false")} blocked={_toggleBlocked}");
        ToggleEvidence = Compose(toggleFacts, _lastToggle);

        // 显示区的证据：三选一的可选性、锁定模式与"选择 vs 已生效"必须能一次性贴出来，
        // 否则"按钮为什么点不动"只能靠看代码解释。
        var displayFacts = string.Create(
            CultureInfo.InvariantCulture,
            $"topology={_lastTopology} selected={_selectedMode} locked={(IsLockedMode ? "true" : "false")} layout={_layout} canExtend={(CanSelectExtended ? "true" : "false")} canInternal={(CanSelectInternalOnly ? "true" : "false")} canExternal={(CanSelectExternalOnly ? "true" : "false")} canEditor={(CanOpenLayoutEditor() ? "true" : "false")} monitors={DisplayMonitors.Count.ToString(CultureInfo.InvariantCulture)} canApply={(_canApplyDisplayMode ? "true" : "false")} degraded={(_degraded ? "true" : "false")}");
        DisplayEvidence = Compose(displayFacts, _lastDisplay);
    }

    /// <summary>
    /// 版本号文案：α 版本号（如 <c>V0.01</c>）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 取 <see cref="AssemblyInformationalVersionAttribute"/> 而不是 <c>AssemblyVersion</c>：
    /// α 规则（2026-11-04）要求显示 <c>V0.01</c> 这种人类可读编号，而 <c>AssemblyVersion</c> 只有
    /// <c>0.0.1.0</c>，把 V 前缀与两位小数拼回来等于在显示层重新发明一遍版本规则。
    /// </para>
    /// <para>
    /// <b>必须截断 <c>+</c> 之后的部分</b>：SDK 默认 <c>IncludeSourceRevisionInInformationalVersion=true</c>，
    /// 编译产物是 <c>V0.01+9539f2d…</c>。直接显示会让用户看到一串哈希，并以为版本号本身很长。
    /// 哈希仍保留在程序集属性里，诊断需要时可取。
    /// </para>
    /// </remarks>
    /// <summary>版本行的待渲染文案：有版本给 <c>{version}</c> 模板，没有给"版本未知"键。</summary>
    /// <remarks>
    /// <b>为什么"版本未知"也走字典</b>：它是唯一会出现在这格的文案，写死在代码里就成了一条
    /// 永久中文账（en 界面上永远的那三个字）。
    /// </remarks>
    private static L10n VersionMessage() => ComposeVersionDisplay() is { } display
        ? L10n.Of("S.Settings.Version.Value", ("version", display))
        : L10n.Of("S.Settings.Version.Unknown");

    /// <returns>形如 <c>V0.01</c>；拿不到版本时为 <c>null</c>（界面显示"版本未知"键）。</returns>
    private static string? ComposeVersionDisplay()
    {
        var informational = typeof(SettingsViewModel).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        if (string.IsNullOrWhiteSpace(informational))
        {
            return null;
        }

        // plus <= 0 覆盖"没有 +"与"以 + 开头"两种：后者会让 [..0] 得到空串，
        // 界面上就变成一片空白（比"版本未知"更难解释）。
        var plus = informational.IndexOf('+', StringComparison.Ordinal);
        var display = plus <= 0 ? informational : informational[..plus];
        return string.IsNullOrWhiteSpace(display) ? null : display;
    }

    private static string Compose(string facts, DisplayOperationResult? result)
    {
        var builder = new StringBuilder();
        builder.Append("facts: ").AppendLine(facts);

        if (result is null)
        {
            builder.Append("result: （尚未执行操作）");
            return builder.ToString();
        }

        builder.Append("result: ").Append(result.Code.ToString()).Append(' ').AppendLine(result.Message);
        foreach (var line in result.Evidence)
        {
            builder.Append("  ").AppendLine(line);
        }

        return builder.ToString().TrimEnd();
    }

    /// <summary>
    /// 「设为 1920×1080」：走 B3b-1 的 pending + 看门狗链（U-50 / L3′），成功后由壳层弹 15 s 覆盖层。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不再用 <c>ApplyNativeResolutionAsync</c></b>：那条入口 <c>rollback:false</c>——
    /// 分辨率改黑时没有任何安全网。新入口先把"改之前的宽高"写进 pending 才动硬件，
    /// 超时由看门狗、立即恢复由覆盖层，两条路都落到同一个 <c>RestorePendingMode</c>。
    /// </para>
    /// <para>
    /// <b>三种结局的判据只认证据串</b>（不猜、不读 pending 文件）：
    /// <c>decision=no-op</c> = 本来就在 1920×1080，什么都没改 → 不弹覆盖层（弹了等于让用户
    /// 确认一次"删除不存在的变更"）；<c>pending=mode</c> = 真的写了 pending → 弹覆盖层；
    /// 其余失败 → 状态条（服务已自行回滚）。
    /// </para>
    /// </remarks>
    private Task ApplyResolutionAsync() =>
        RunBusyAsync("S.Settings.Busy.SetNative", ApplyResolutionCoreAsync);

    private async Task ApplyResolutionCoreAsync()
    {
        // 互锁第 3 条（SDS §5.8）：锁定模式下目标强制为内置屏，不看 ResolveTarget 的 ②③⑤ 结果。
        // ②③⑤ 是"内置屏识别不到时的兜底"，兜底选出来的可能是外接屏——那时改的是外接屏，
        // 小屏的分辨率一点没变，而按钮却报了成功。
        var pinned = IsLockedMode ? _builtIn : null;
        var result = await _service.ApplyNativeResolutionWithPendingAsync(pinned).ConfigureAwait(true);
        _lastResolution = result;
        _report(result.Code, result.Message);
        Refresh();

        if (!result.Ok)
        {
            return;
        }

        // "先定分辨率、后全屏定位"（SDS #74.6）：分辨率会改变显示器矩形，壳层必须重摆。
        LayoutChanged?.Invoke(this, EventArgs.Empty);

        if (HasEvidence(result, NoOpEvidence) || !HasEvidence(result, ModePendingEvidence))
        {
            // 已在 1920×1080：服务刻意没写 pending（本次没动硬件），覆盖层不该出现。
            return;
        }

        // L3′：壳层负责迁移窗口 + 弹倒计时覆盖层（标题/副标题按模式 pending 那一套文案）。
        TopologyChanged?.Invoke(
            this,
            new TopologyChangeEventArgs(
                result,
                builtInActive: _builtIn?.IsActive ?? false,
                pendingKind: PendingKind.Mode));
    }

    /// <summary>证据串里"本次没有改动硬件"的判据（服务在 no-op 分支写它）。</summary>
    private const string NoOpEvidence = "decision=no-op";

    /// <summary>证据串里"模式 pending 已写入"的判据（端口在写硬件前写它）。</summary>
    private const string ModePendingEvidence = "pending=mode";

    private static bool HasEvidence(DisplayOperationResult result, string marker)
    {
        foreach (var line in result.Evidence)
        {
            if (line.Contains(marker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private Task RestoreBackupAsync() =>
        RunBusyAsync("S.Settings.Busy.Restore", RestoreBackupCoreAsync);

    private async Task RestoreBackupCoreAsync()
    {
        // 互锁第 2 条（SDS §5.8）：恢复之后若仍在锁定模式，自动重新扩展。
        // 快照按定义是"扩展之前"的配置，直接恢复会一次性抹掉内置/外接的归属——
        // 判定"是否锁定"必须在恢复之前做（服务内部就是这么实现的）。
        var result = await _service.RestoreLastConfigKeepLockAsync().ConfigureAwait(true);
        _lastResolution = result;
        _report(result.Code, result.Message);
        Refresh();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private Task BindTouchAsync() =>
        RunBusyAsync("S.Settings.Busy.BindTouch", BindTouchCoreAsync);

    private async Task BindTouchCoreAsync()
    {
        // 确认条已完成使命：先收起，避免绑定失败后它仍停在"已确认"的样子。
        IsBindConfirmOpen = false;
        if (!CanMapTouch || IsTopologyCommitPending || TouchTarget is not { IsActive: true }) return;

        var selection = BuildSelection();
        if (selection.Count == 0)
        {
            _report(DisplayCode.NoTouchDevice, BindHint);
            return;
        }

        var result = await _service.BindTouchToBuiltInAsync(selection).ConfigureAwait(true);
        _lastTouch = result;
        _report(result.Code, result.Message);
        Refresh();
    }

    private async Task ToggleDisplayAsync()
    {
        if (SwitchSmallPanel is { } change)
        {
            if (SmallPanelOn is { } active) await change(!active).ConfigureAwait(true);
            return;
        }
        var wasActive = _builtIn?.IsActive ?? false;
        var result = await _service.ToggleBuiltInDisplayAsync().ConfigureAwait(true);
        _lastToggle = result;
        _report(result.Code, result.Message);

        if (!result.Ok)
        {
            Refresh();
            return;
        }

        // 先不要 Refresh 完事：壳层要拿"切换后的活动态"决定窗口迁到哪块屏，
        // 这里直接用"切换前是活动 → 切换后不活动"的确定语义，避免多读一次状态带来的歧义。
        Refresh();
        TopologyChanged?.Invoke(this, new TopologyChangeEventArgs(result, builtInActive: !wasActive));
    }

    private List<TouchDeviceView> BuildSelection()
    {
        var selection = new List<TouchDeviceView>(TouchItems.Count);
        foreach (var item in TouchItems)
        {
            if (!item.IsSelected)
            {
                continue;
            }

            // MonitorGdiName 传 null：服务只拿 DevicePath 做身份匹配（#77.4 调用前现取），
            // 这里的映射名是上一次读回的旧值，传进去反而会诱导它做"旧值判定"。
            //
            // MonitorDevicePath 必须原样带上：它是"映射到哪块玻璃"的身份，枚举来的
            // TouchDeviceView 本来就带着它；手工构视图时漏掉，请求里的身份就比枚举结果少一格，
            // 与 TouchBindingMatcher 的口径对不上（同一次判定在两处给出不同结论）。
            selection.Add(new TouchDeviceView(
                item.DevicePath, item.ProductName, MonitorGdiName: null, item.IsPhysicalHid)
            {
                MonitorDevicePath = item.MonitorDevicePath,
            });
        }

        return selection;
    }

    private static bool IsNativeMode(DisplayTarget? target) =>
        target?.CurrentMode is { } mode
        && mode.Width == DisplaySessionService.NativeWidth
        && mode.Height == DisplaySessionService.NativeHeight;

    private static L10n DescribeExternal(DisplayState state)
    {
        DisplayTarget? physical = null;
        var virtualCount = 0;

        foreach (var target in state.AllTargets)
        {
            if (target.IsInternal)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(target.MonitorDevicePath) && target.TargetAvailable)
            {
                physical ??= target;
                continue;
            }

            virtualCount++;
        }

        if (physical is not null)
        {
            return L10n.Of(
                "S.Settings.Display.External.Value",
                ("friendly", physical.FriendlyName),
                ("gdi", physical.GdiDeviceName));
        }

        return virtualCount > 0
            ? L10n.Of("S.Settings.Display.External.NoneVirtual", ("count", virtualCount))
            : L10n.Of("S.Settings.Display.External.None");
    }

    private void ReportUnexpected(Exception exception) =>
        _report(DisplayCode.PlatformUnavailable, LocalizedText.Format("S.Settings.UiException", ("detail", exception.Message)));
}
