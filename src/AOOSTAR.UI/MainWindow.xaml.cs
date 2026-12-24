using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AOOSTAR.Application.Display;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Display;
using AOOSTAR.UI.Services;
using AOOSTAR.UI.Services.Diagnostics;
using AOOSTAR.UI.Services.Ipc;
using AOOSTAR.UI.Services.Localization;
using AOOSTAR.UI.ViewModels;
using AOOSTAR.UI.Views;
using AOOSTAR.UI.Views.Controls;
using AOOSTAR.UI.Views.Pages;

namespace AOOSTAR.UI;

/// <summary>
/// 主窗口：全屏壳 + 左侧竖排导航 + 右侧内容区 + 状态条 + 15 s 回滚覆盖层。
/// </summary>
/// <remarks>
/// <para>
/// <b>本类只做壳层的事</b>：摆放窗口、切页、把服务的结果画到状态条、
/// 在拓扑切换成功后启动"迁移 → 覆盖层 → 倒计时"（SDS #80.0 的 S7/S8 属于 UI）。
/// 功能区的判定与动作全部在各视图模型与 <see cref="DisplaySessionService"/>，
/// 这里不出现任何 <c>IDisplayPlatform</c> 调用。
/// </para>
/// <para>
/// <b>为什么覆盖层要等窗口迁移后才计时</b>：关掉自带屏之后，窗口若还停在那块已经
/// 不存在的屏上，覆盖层也画在那里——用户看不见「保持」，15 s 后必然自动回滚，
/// 功能退化成"什么都做不了"。所以顺序固定为：迁移窗口 → 显示覆盖层 →
/// <c>PointToScreen</c> 复核它整块落在活动屏内 → 才开始计时（P0-4）。
/// </para>
/// </remarks>
public partial class MainWindow : Window
{
    /// <summary>窗口标题。<b>也是单实例投递的定位依据</b>（第二个实例按标题找窗口，SDS #73.5）。</summary>
    public const string WindowTitle = "AOOSTAR Controller"; // i18n:ignore 品牌名

    /// <summary><c>WM_COPYDATA.dwData</c> 的"切窗口化"命令标识（"GFLP"）。</summary>
    public const long WindowedCommandId = 0x47464C50;

    /// <summary>
    /// 倒计时秒数（R-4 / SDS #80.7）。
    /// </summary>
    /// <remarks>
    /// <b>必须与服务层的 pending deadline 同源</b>（B3b-1）：取值直接引用
    /// <see cref="DisplaySessionService.ConfirmCountdownSeconds"/>，而不是各写一个 15——
    /// 两边一旦漂移就会出现"UI 还在倒计时、看门狗已经开始回滚"的最后一拍冲突。
    /// </remarks>
    public const int RollbackSeconds = DisplaySessionService.ConfirmCountdownSeconds;

    /// <summary>
    /// 数据刷新的单一计时器周期（SDS §5.2：禁止每控件各自计时）。
    /// </summary>
    /// <remarks>
    /// <b>1 Hz 是全部"按拍数计时"常量的基准</b>（D3 / P1-4）：用户把刷新频率改成 0.5 / 2 Hz 之后，
    /// 以"拍"为单位的常量（<see cref="SettingsRefreshEveryTicks"/>、<see cref="FanStateRefreshEveryTicks"/>、
    /// 风扇去抖的 2 拍、判"本机型不支持"的 5 帧）墙钟时长会按比例缩放，数值本身不换算。
    /// 这是刻意的：它们表达的是"连续 N 次观察"，而不是"N 秒"。
    /// </remarks>
    public const int RefreshIntervalMs = 1000;

    /// <summary>稳态功耗的独立节拍（U9：SMU 直读 5 s 一拍，不与 1 s sense.read 抢链路）。</summary>
    public const int SteadyPowerIntervalMs = 5000;

    /// <summary>设置页可见时的低频复核间隔（拍数，#80 的 P1-9）。</summary>
    public const int SettingsRefreshEveryTicks = 5;

    /// <summary>非风扇页上复核风扇状态的间隔（拍数，B1：只为让状态条能反映断连）。</summary>
    public const int FanStateRefreshEveryTicks = 5;

    /// <summary>
    /// 读数算过期的年龄（D3）：超过即点亮状态条的黄点。
    /// </summary>
    /// <remarks>
    /// <b>为什么是 15 s</b>：要能覆盖常见的 10 s 级外设采样周期——阈值取 5 s 时，一块按 10 s
    /// 上报的传感器每拍都"过期"，黄点会常亮，用户很快学会无视它；同时 15 s 仍远短于"人会不会
    /// 看错"的量级，真停更（服务挂了、设备不再上报）依然能被发现。
    /// </remarks>
    public static readonly TimeSpan StaleThreshold = TimeSpan.FromSeconds(15);

    private readonly DisplaySessionService _service;
    private readonly bool _startWindowed;

    private readonly bool _uiCapture;
    private readonly UiScaleScope _scale;
    private readonly FullscreenShell _shell;
    private readonly SettingsViewModel _settings;
    private readonly OverviewViewModel _overview;
    private readonly CpuViewModel _cpu;
    private readonly GpuViewModel _gpu;
    private readonly StorageViewModel _storage;
    private readonly FanControlViewModel _fan;
    private readonly PowerViewModel _power;
    private readonly PageFooterService _pageFooter;
    private readonly StatusMessageViewModel _status;
    private readonly UiDataSources _ui;
    private readonly IUiPreferencesStore _preferences;
    private Dictionary<string, FrameworkElement> _pages = new(StringComparer.Ordinal);

    // ---- 报错朗读（M15，SDS §2）：唯一出口是 Report（Danger 时出声），开关从 _preferences 读。 ----
    // 为什么实例放窗口而不是视图模型：朗读发生在壳层的报错漏斗里，视图模型不感知（SDS §2 分层）。
    private readonly BibiBoboPlayer _bibi = new();

    /// <summary>
    /// 报错朗读的可注入缝：默认走 <see cref="_bibi"/>；测试给本委托换计数实现，
    /// 就能拦截/断言"Danger 时读、截 48 字"，不必真的合成音频。
    /// </summary>
    internal Action<string> BibiSpeak = _ => { };

    private TrayAndHotkey? _tray;
    private HwndSource? _source;
    private IntPtr _hwnd;
    private DispatcherTimer? _refreshTimer;
    private DispatcherTimer? _steadyPowerTimer;
    private CancellationTokenSource _pageCts = new();
    private CancellationTokenSource _autoTakeoverCts = new();
    private CancellationTokenSource _overviewSamplerCts = new();
    private SensorSnapshot? _lastSnapshot;

    // 快照的单一广播点（M13-C）：后台采样器写、悬浮框读。放在窗口里而不是 App 里，
    // 是因为采样器的生命周期本来就跟随窗口（Closed 才停），两者拆开就要额外处理"谁先死"。
    private readonly SnapshotHub _hub = new();

    // 「仅外接」形态下的常驻读数窗（懒创建：普通形态下根本不建 HWND）。
    private FloatingWidget? _widget;

    // 主窗口是否被"仅外接"策略藏起来过。只有我们藏的才由我们放回来：
    // 系统/用户用别的方式藏掉窗口（最小化、别的模块 Hide）时，这里不该抢着 Show。
    private bool _chromeHidden;

    // 监控刷新间隔（D3）：初值来自偏好（OnLoadedAsync 才读盘，构造期不碰磁盘）。
    private int _refreshIntervalMs = RefreshIntervalMs;

    // 覆盖层当前结算的是哪一类 pending（B3b-1）：拓扑 → 整套快照，模式 → 只还原分辨率。
    private PendingKind _overlayPendingKind = PendingKind.Topology;

    // 上一次写进诊断日志的过期集合（只在内容变化时记一次，避免 1 s 节拍刷屏）。
    private string _lastStaleDetail = string.Empty;
    private string _currentPageKey = "desktop";
    private int _ticks;
    private bool _overlayBusy;

    // Loaded 的防重入闸（N12）：窗口被重新挂到另一棵树、或主题/DPI 变化都可能再次触发 Loaded，
    // 而启动序列里有"补拓扑""挂托盘"这类只能做一次的动作。
    private int _loadedGuard;

    // 关窗是否已"被允许"（B6）：用户点过确认、或托盘显式退出、或系统正在结束会话。
    // 只有它为 true 时 Closing 才放行——否则第一次点 × 只是弹确认层。
    private bool _exitConfirmed;

    /// <summary>构造。</summary>
    /// <param name="service">显示编排服务（唯一的状态与动作入口）。</param>
    /// <param name="startWindowed">是否以窗口化启动（<c>--windowed</c>，排障用）。</param>
    /// <param name="isSelfTest">是否为 selftest 验收模式：调试类元素（缩放诊断串、证据块、
    /// 启动检查文案）只在该模式可见——<b>这是前端唯一保留的调试接口</b>，
    /// 普通模式不把实现细节暴露给产品界面（用户 2026-10-31 指示）。</param>
    /// <param name="ui">
    /// 服务端数据源（组合根组装）。<c>null</c> = 不接入：数据页退回占位页，
    /// 风扇区显示"未接入"。<b>保留这条路径</b>是为了让无服务环境与单测仍能构造窗口，
    /// 而不是把"没接线"伪装成"读不到"。
    /// </param>
    /// <param name="preferences">
    /// 用户级界面偏好（B1：风扇接管三态）。<c>null</c> = 默认 JSON 文件（<see cref="JsonFileUiPreferencesStore"/>）。
    /// 注入点存在是为了让用例能在临时文件上验证"启动读哪条分支"，而不是读写真实用户目录。
    /// </param>
    /// <param name="statusDelay">
    /// 状态条消息的等待器（D2）。<c>null</c> = 真实 <see cref="Task.Delay(TimeSpan, CancellationToken)"/>。
    /// 注入点存在是为了让"5 s 后清除 / 10 s 后收起"能被用例一步跨过，而不是真的等十秒。
    /// </param>
    /// <param name="uiCapture">
    /// 是否为 <c>uicap=</c> 离屏出图模式（SDS §2.8 行 4）：<b>不挂全屏壳</b>，
    /// 窗口尺寸完全由 <see cref="CaptureAllPagesAsync"/> 决定。见该参数在 <c>OnLoadedAsync</c> 里的用法。
    /// </param>
    public MainWindow(
        DisplaySessionService service,
        bool startWindowed,
        bool isSelfTest = false,
        UiDataSources? ui = null,
        IUiPreferencesStore? preferences = null,
        Func<TimeSpan, CancellationToken, Task>? statusDelay = null,
        bool uiCapture = false)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _startWindowed = startWindowed;
        _uiCapture = uiCapture;
        IsSelfTest = isSelfTest;
        _ui = ui ?? UiDataSources.NotConnected;
        // 状态条的"就绪/已复制/复制失败"也走语言服务（C3）：不注入的话这三处
        // 只能按宿主解析，无宿主的调用方（诊断模式）会拿到空串。
        _status = new StatusMessageViewModel(statusDelay, copy: null, localizer: LocalizerHost.Current);

        // 偏好只在这里取一次路径：真正读取放在 Loaded（见 OnLoadedAsync），
        // 构造期不碰磁盘——导航/排版用例构造窗口时不应当有文件 IO 副作用。
        _preferences = preferences ?? new JsonFileUiPreferencesStore();

        // 语言服务就位（B0-3）：XAML 里的 {ui:LocalizedText} 与设置页下拉框都挂在它上面。
        // 正常启动时 App.OnStartup 已经按优先级链初始化过；直接 new 窗口（用例/诊断）时在这里补齐，
        // 保证"第一次求值文案"之前字典已装载。
        LocalizerHost.EnsureInitialized();

        InitializeComponent();

        // X3 审核 P2-b：缩放诊断串 XAML 默认 Collapsed（普通模式不暴露内部口径），
        // 但 selftest 验收模式要恢复可见——验收截图靠它目视核对 scale/dpi/物理尺寸。
        // **必须在 InitializeComponent 之后**：`ScaleStatus` 是 XAML 的 x:Name 字段，
        // 在它之前访问拿到的是 null（2026-11-17 真机实测：`--selftest` 启动即
        // NullReferenceException，产品启动路径不经过这里，所以一直没被发现）。
        if (isSelfTest)
        {
            ScaleStatus.Visibility = Visibility.Visible;
        }

        Title = WindowTitle;

        // 状态条消息区绑到生命周期模型（D2）：视图只负责显示，计时与复制都在模型里，
        // 这样切页/重绘不会打断"10 秒后收起"。
        StatusMessageArea.DataContext = _status;

        // 空闲不占位（2026-12-01）：状态条只在有消息时展开，省下的一行留给页面内容。
        _status.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(StatusMessageViewModel.HasMessage))
            {
                StatusBarHost.Visibility = _status.HasMessage ? Visibility.Visible : Visibility.Collapsed;
            }
        };
        StatusBarHost.Visibility = _status.HasMessage ? Visibility.Visible : Visibility.Collapsed;

        // 滚动条 1 DIP 容差（SDS §2.8 行 7）：renderScale 非整数时（1280 宽 → 0.6667），
        // 1920×0.667 的浮点误差会让"内容恰好装满"多出 0.06 DIP 的 ScrollableHeight，
        // 于是 Auto 闪出一条滚动条、视口宽度再变 12 DIP，页面横向抖一帧。
        PageScroll.ScrollChanged += OnPageScrollChanged;

        _scale = new UiScaleScope(ScaleRoot);
        _shell = new FullscreenShell(this, service, Report, _preferences);
        _shell.Placed += OnShellPlaced;
        // M13-C 修订 2：WM_DISPLAYCHANGE 时拓扑可能变了但设置状态没重读（壳层只在 Place 路径里动窗口）。
        // 不重读的话，"仅外接"隐藏期间插回内置屏 → 主窗口永远不回来。
        _shell.DisplayChanged += OnShellDisplayChanged;

        _settings = new SettingsViewModel(
            service,
            backupExists: BackupFileExists,
            escapeHatchState: () => _tray?.EscapeHatchCode,
            report: Report,
            diagnosticFacts: BuildDiagnosticFacts,
            preferences: _preferences,
            localizer: LocalizerHost.Current,
            detectedMachineName: DetectedMachineName);
        _settings.LayoutChanged += OnLayoutChanged;
        _settings.SwitchSmallPanel = on => SetPanelFromUiAsync(on, notify: true);
        _settings.TopologyChanged += OnTopologyChanged;
        // M13-C：主窗口/悬浮框的可见性只认这两个信号（生效拓扑变化 + 开关本身）。
        // 不订阅 TopologyChanged：那个事件在覆盖层流程**之前**就发出来了，那时不能动窗口（见 ApplyChromeVisibility 的闸）。
        _settings.EffectiveTopologyChanged += OnEffectiveTopologyChanged;
        _settings.FloatingWidgetEnabledChanged += OnFloatingWidgetEnabledChanged;
        // D3：刷新频率与托盘入口都落在壳层（计时器与原生菜单都只在这里），视图模型只发意图。
        _settings.RefreshIntervalChanged += OnRefreshIntervalChanged;
        _settings.TrayMenuRequested += OnTrayMenuRequested;
        // 哔啵啵抽屉的开关走**代码同步**（M15 §3）：与风扇抽屉同一条纪律——
        // IsBibiBoxOpen 是 private set，TwoWay 绑定附加即抛；OneWay 会被 Drawer.Close()
        // 的 SetValue 摘掉。视图模型 → 抽屉在 OnSettingsPropertyChanged 里推，反向走 CloseBibiBoxCommand。
        _settings.PropertyChanged += OnSettingsPropertyChanged;

        // 证据块（facts/result）的可见性随验收模式走：普通模式隐藏，验收模式保留目视核对能力。
        _settings.IsDebugVisible = isSelfTest;

        // 四个监控页共用同一批数据源：每拍只发一条 sense.read（页面不可见时连这一条都不发），
        // 否则四个视图模型各自轮询会把 1 Hz 变成 4 Hz，而服务端读设备是串行的。
        // 总览订阅功耗读源与控制源（SDS §2.3）：状态区要显示当前档位与"谁在控制"。
        // 两个实例都来自 _ui 这个组合根——控制源与风扇页共享同一个 ControlLease，
        // 这里**不**新建连接、不申请租约（总览是只读页）。
        _overview = new OverviewViewModel(
            _ui.Sensors,
            _ui.PowerRead,
            _ui.Power,
            LocalizerHost.Current);
        _cpu = new CpuViewModel(_ui.Sensors);
        _gpu = new GpuViewModel(_ui.Sensors);
        // 详情卡的完整 SMART 走服务端 smart.detail（内置 CrystalDiskInfo）：视图模型不持有 IPC
        // 通道，数据源由这个组合根随其它五个一起注入（SDS §4 的"插入点"裁决）。
        // 2026-11-30 用户要求：SMART 详情落盘缓存——下次进存储页直接用上次读数渲染，
        // 选中时后台静默刷新一次（CDI 一次要几秒，冷启动不该让用户看转圈）。
        _storage = new StorageViewModel(
            _ui.Sensors,
            smartDetail: _ui.SmartDetail,
            smartCacheStore: new SmartDetailCacheFile())
        {
            // 2026-11-27：卡片健康列要显示"剩余寿命百分比"，而百分比只有 CDI 扩展读取才给得出。
            // 打开预热后，进存储页会自动按盘补一次（每盘一次、失败不重试），用户不必先点开详情。
            DetailWarmupEnabled = true,
        };

        // 页脚反馈条（UI 2.0 §4）：服务先就位、再交给消费者。DataContext 也必须在这里赋——
        // FeedbackBar 只吃服务对象，没有自有依赖属性（见该控件 remarks）。
        _pageFooter = new PageFooterService();
        PageFooter.DataContext = _pageFooter;
        _pageFooter.PropertyChanged += OnPageFooterChanged;

        _fan = new FanControlViewModel(
            _ui.Fan,
            _ui.ControlState,
            _ui.Sensors,
            _ui.Capabilities,
            footer: _pageFooter,
            // 与 _overview 同形：显式注入宿主语言服务。不注入会落到 LocalizedText.Format 的
            // "没有注入就看 Application 在不在"分支——生产上确实有 App，但那条分支没有断言，
            // 万一退化就会把键名（S.Fan.Map.Idle）画到界面上。
            localizer: LocalizerHost.Current);
        _power = new PowerViewModel(
            _ui.PowerRead,
            _ui.Power,
            _ui.Capabilities,
            delay: null,
            // 与 _fan 同一理由：显式注入宿主的语言服务，不走 LocalizedText.Format 的
            // "有没有 Application" 分支——那条分支没有断言，退化时会把键名画到界面上。
            localizer: LocalizerHost.Current);

        // 曲线配置抽屉（B2 §3）：它挂在壳层 OverlayHost 里，而 OverlayHost 之上**没有**风扇视图模型
        // （窗口不给 DataContext：每个页/插槽各自显式赋值，见 PageFooter/StatusMessageArea）。
        // 不在这里赋值，抽屉里所有 {Binding Profiles}/{Binding IsProfilesOpen} 都静默落空——
        // 打开是一片空白，没有异常、没有日志、也没有红字，只有"点了没反应"。
        // Debug.Assert 把这行变成结构约束：将来有人搬走它会当场断言失败，而不是等真机截图。
        FanProfileDrawer.DataContext = _fan;
        Debug.Assert(
            FanProfileDrawer.DataContext is FanControlViewModel,
            "配置抽屉的 DataContext 必须是风扇视图模型（抽屉在壳层，继承不到页面的上下文）"); // i18n:ignore 仅 Debug 断言，不进界面

        // 哔哔啵啵抽屉（M15 §3）：同在 OverlayHost 宿主里，DataContext 必须显式赋成设置视图模型
        // （抽屉内容绑 BibiBoboText / 四个命令；CloseCommand 绑定也吃同一个上下文）。
        BibiBoboDrawer.DataContext = _settings;
        Debug.Assert(
            BibiBoboDrawer.DataContext is SettingsViewModel,
            "哔啵啵抽屉的 DataContext 必须是设置视图模型（抽屉在壳层，继承不到页面的上下文）"); // i18n:ignore 仅 Debug 断言，不进界面

        // 报错朗读的出口：默认接自带播放器；测试在构造后换掉 BibiSpeak 即可拦截。
        BibiSpeak = text => _bibi.Play(text);

        BuildPages();

        Rollback.KeepRequested += OnOverlayKeep;
        Rollback.RestoreRequested += OnOverlayRestore;
        FanConsent.Decided += OnFanConsentDecided;
        ExitConfirm.Confirmed += OnExitConfirmed;
        ExitConfirm.Cancelled += OnExitCancelled;

        // 语言切换订阅放在 _fan 建好之后：OnLanguageChanged 要通知风扇页的 push 文案，
        // 若在 _fan 赋值前就订阅，理论上存在"语言一变就 NullReference"的窗口（顺序靠巧合不叫安全）。
        _settings.LanguageChanged += OnLanguageChanged;

        // 状态条的风扇状态跟着视图模型走：接管/交还/断连都会改 IsManual / IsAvailable，
        // 等 1 s 节拍轮询只能保证"最多晚一秒"，而用户点完「交还」就要立刻看到结果。
        _fan.PropertyChanged += OnFanPropertyChanged;

        // 触摸手势必须在窗口层截：见 OnWindowPreviewTouchDown 的注释。
        PreviewTouchDown += OnWindowPreviewTouchDown;
        PreviewTouchUp += OnWindowPreviewTouchUp;
        LostTouchCapture += OnWindowLostTouchCapture;

        Loaded += OnLoadedAsync;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
    }

    /// <summary>
    /// 缩放根容器（诊断用）。
    /// </summary>
    /// <remarks>
    /// 自检 <c>V1-scale-is-identity</c> 要读它的 <c>LayoutTransform</c>：只有"根容器上没有变换"
    /// 才能证明 1 DIP = 1 px，而不是"变换恰好等于 1"。
    /// </remarks>
    internal FrameworkElement ScaleRootElement => ScaleRoot;

    /// <summary>
    /// 活跃的缩放作用域（诊断用）。
    /// </summary>
    /// <remarks>
    /// 自检 <c>V1-scale-live</c> 必须读<b>产品自己算出来的</b>缩放与净比，而不是在自检里拿公式
    /// 另算一遍并断言常量：后者测的是"公式对不对"，前者才是"这一刻界面到底有没有被缩放"。
    /// M7 首版正是拿公式断言 2.5（旧 <c>UiScalePolicy</c> 的 Compute，已随 D1 删除）而 UI 实际走 1:1，
    /// 产生了 false-green。
    /// </remarks>
    internal UiScaleScope ScaleScope => _scale;

    /// <summary>
    /// 是否为 selftest 验收模式。
    /// </summary>
    /// <remarks>
    /// 调试类元素（缩放诊断串、启动检查文案）只在该模式可见。
    /// 这是前端<b>唯一</b>保留的调试接口形态：验收截图要靠它们目视核对，
    /// 但普通用户不该在产品界面里看到实现细节（用户 2026-10-31 指示）。
    /// </remarks>
    internal bool IsSelfTest { get; }


    /// <summary>
    /// 设置页视图模型（诊断/用例用）。
    /// </summary>
    /// <remarks>
    /// B1 要断言"同意层落盘之后设置页跟着变了"——那正是本轮修掉的缺陷（偏好已是 always、
    /// 设置页却还选着"启动时询问"）。断言真实窗口里那个实例，比另起一个视图模型喂同一个
    /// 存储更能证明接线存在。
    /// </remarks>
    internal SettingsViewModel Settings => _settings;

    /// <summary>
    /// 状态条的消息模型（诊断/用例用）。
    /// </summary>
    /// <remarks>
    /// D2 的存活时间与 D3 的黄点都落在状态条上，而"码非空且非 Ok 才算错误"这条判定在
    /// <see cref="Report"/> 里。用例要断言的是**窗口真的按这条判定分了两档**，
    /// 因此读的就是窗户上那个实例，而不是另建一个同类型对象。
    /// </remarks>
    internal StatusMessageViewModel StatusMessage => _status;

    /// <summary>
    /// 页脚反馈服务（诊断/用例用）。
    /// </summary>
    /// <remarks>
    /// 用例要断言的是<b>插槽真的跟着服务切了可见性</b>（Hidden ↔ Visible），而不是"服务里存了这句话"。
    /// 暴露窗口里那个实例，才能验证"服务 → DataContext → 行可见性"这条接线存在。
    /// </remarks>
    internal PageFooterService Footer => _pageFooter;

    private async void OnLoadedAsync(object sender, RoutedEventArgs e)
    {
        // 重入直接返回：再一次 Loaded 会把托盘图标、采样器、计时器各建一份，
        // 而副作用只有一个方向——泄漏与双份节拍。
        if (Interlocked.Exchange(ref _loadedGuard, 1) == 1)
        {
            return;
        }

        if (!_uiCapture && !IsSelfTest && CloudClient.Current.Enabled) _ = CampaignLoopAsync(_campaigns.Token);
        DesktopPreferences.PaletteChanged += SyncDetailTheme;
        SyncDetailTheme();
        _hwnd = new WindowInteropHelper(this).Handle;
        if (EnableDesktop) Hide();
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(OnWindowMessage);

        // 关机/注销时无条件放行关窗（B6）。挂在这里而不是构造期：测试环境没有 Application，
        // 而构造窗口的用例不该顺手去订阅一个进程级事件。
        if (System.Windows.Application.Current is { } application)
        {
            application.SessionEnding += OnSessionEnding;
        }

        // uicap 必须<b>绕开全屏壳</b>（SDS §2.8 行 4）：壳的 2 s 自检会在拍到一半时
        // Place() 把窗口摆回整屏物理矩形——200% 档就是 2560 px，于是同一批截图里
        // 前几张 1920、后几张 2560，跨页对比直接失效（旧版实测发生过）。
        // 这里连 Attach 都不做：不挂消息钩子、不起定时器，Place() 因未挂接恒返回 false，
        // 窗口保持 WindowStyle=None（无标题栏），所以 Window.Width 就是客户区宽，
        // "物理宽 = Width × dpi" 这条换算链不会多出边框那十几个 DIP。
        if (!_uiCapture)
        {
            _shell.Attach();
        }

        // S2（#80.12）：启动时先读先持锁处理残留 pending-topology。
        // 必须在**任何摆放之前**：残留的拓扑变更可能改变屏的矩形，先 Place 再结算
        // 等于按旧拓扑摆一次、屏幕上闪一下；而这一段是唯一能在用户看见第一帧之前把拓扑恢复回来的地方。
        var pending = await _service.TryResolvePendingAsync();

        // 两个 await 都是"让出线程"的机会：会话注销 / 程序化关闭可以正好落在等待窗口里，
        // 那时 OnWindowClosed 已经跑完（_status / _tray / _overview / _pageCts 都已 Dispose）。
        // 续体若不在这里停住，就会往一个已关闭的窗口上写状态条、挂托盘图标、起一个永不停的
        // 刷新计时器去撞已 Dispose 的总览模型——修复前这段全是同步 code，这种时序不可能存在。
        // 判据用 IsLoaded 而不是某个自设标志：它在关窗时由 WPF 自己置回 false，不会漏。
        if (!IsLoaded)
        {
            return;
        }

        if (IsSelfTest)
        {
            // 启动检查文案是实现细节（pending-topology 等内部词），只在验收模式上报。
            Report(pending.Code, LocalizedText.Format("S.App.StartupCheck", ("detail", pending.Message)));
        }
        else if (pending.Code != DisplayCode.Ok)
        {
            // 普通模式只在真出错时报：用户需要知道“有残留拓扑没处理完”，
            // 但不需要看到“无需恢复”这类正常态说明。
            Report(pending.Code, pending.Message);
        }

        // 启动顺序（SDS §5.8 末行）：TryResolvePendingAsync → ReadState → 锁定模式且外接存在
        // 且非扩展 → EnsureExtendedAsync → Place。
        // 为什么不能省：370 冷启动时外接屏往往比内置屏晚就绪，系统把拓扑落成"仅内置"；
        // 不在这里补一次，用户每次开机都要进设置页点一次「扩展」。
        // 判定放在 <see cref="ShouldEnsureExtendedOnStartup"/> 里（纯函数，逐分支有用例）：
        // 远程会话、验收/截图这类"只读"模式不得改拓扑。
        var startupState = _service.GetState();
        // B1.5-d：启动扩展的几何来源 = 编辑窗口保存过的持久化 offset 优先；
        // 没保存过（用户只点过预设单选，只记了方向没记坐标）回退到设置页预设方向（旧枚举重载）。
        // 读偏好放在 UI 层（UiPreferencesStore 是 UI 类型），把值当参数传给服务——服务不碰盘。
        var persistedOffset = _preferences.ReadDisplayLayoutOffset();
        await ApplyStartupDisplayAsync(
            ShouldEnsureExtendedOnStartup(
                startupState,
                SessionEnvironment.IsRemoteSession(),
                passive: _uiCapture || IsSelfTest || !_settings.CanMapTouch || DesktopPreferences.PanelOff),
            () => persistedOffset is { } offset
                ? _service.EnsureExtendedAsync(new LayoutOffset(offset.X, offset.Y))
                : _service.EnsureExtendedAsync(_settings.RelativeLayout),
            // 失败不阻断启动：拓扑没补上只影响"外接屏是扩展还是没亮"，界面本身仍然可用。
            // 用户拿到的是一条状态条结论 + 证据（服务已把失败原因写进 Evidence）。
            ensured => Report(
                ensured.Code,
                LocalizerHost.Current.Get("S.Settings.Display.StartupExtendFailed")
                    .Replace("{reason}", ensured.Message, StringComparison.Ordinal)));

        // 第二个 await 同样有让出点：关窗若落在 EnsureExtendedAsync 里，续体下面的
        // AttachTray / StartRefreshTimer / StartOverviewSampler 全是"往已释放的窗口上挂东西"。
        if (!IsLoaded)
        {
            return;
        }

        if (!_uiCapture && !IsSelfTest && !App.ReadOnly && !DesktopPreferences.PanelOff && _settings.CanMapTouch)
        {
            await _settings.ApplyDefaultTouchAsync();
            if (!IsLoaded) return;
        }

        if (!_uiCapture)
        {
            if (EnableDesktop)
            {
                // Native settings, consent and rollback stay on the main desktop.
                // GEM12 belongs to the Rust renderer, including after a display change.
                _shell.SwitchToWindowed(onDesktop: true);
                // Windows supplies the close button for stand-alone detail tools.
                CloseButton.Visibility = Visibility.Collapsed;
            }
            else if (_startWindowed)
            {
                _shell.SwitchToWindowed();
            }
            else
            {
                _shell.Place();
            }

            ApplyChromeVisibility();
        }

        // 只在这里刷一次缩放：上一步曾经也调过一次（移动代码时留下的），
        // 两次调用的结果完全一样，而 Refresh 可能改设置页里的读数，放在它后面才是需要的时机。
        _settings.Refresh();
        ApplyScale();

        AttachTray();
        if (!_uiCapture && !IsSelfTest)
            _ = PanelRequest.ListenAsync(on => SetPanelFromUiAsync(on, notify: false), _campaigns.Token, PresentController);

        // D3：刷新间隔的初值在第一次起计时器之前读盘（构造期不碰磁盘，见构造函数的注释）。
        // 与设置页视图模型读的是同一个字段，因此"上次选 0.5 Hz"这次启动就是 0.5 Hz。
        _refreshIntervalMs = _preferences.ReadRefreshIntervalMs();
        StartRefreshTimer();
        StartSteadyPowerTimer();

        // 2026-11-13 用户裁决：不要曲线图。总览趋势卡连同"把刷新频率推给曲线"的那一跳
        // 一起删除，这里不再有第二处需要跟主计时器对齐的东西。

        // 后台采样器的唯一写者：随窗口起、随窗口停，不随切页取消（状态条时效黄点要一份
        // 独立于当前页的最近帧）。
        StartOverviewSampler();

        // × = 退出，但首次要确认（B6）：这里只调 Close()，拦截统一由 OnWindowClosing 做——
        // 若在这一行就先弹层，Alt+F4 会绕过它，两个入口就有两套行为。
        CloseButton.Click += (_, _) => Close();

        StartFanTakeoverFlow();
        if (EnableDesktop && !CanPark) ShowMainWindow();

        _ = RefreshOverviewAsync();
        StartDesktop();
    }

    /// <summary>
    /// 启动时的风扇接管分支（B1）：<c>always</c> 直接接管，<c>never</c> 只监控，<c>ask</c> 先问。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么默认是"问"而不是沿用 U8 的无条件自动接管</b>：接管会写硬件（<c>fan.preset</c>
    /// 立刻改变转速曲线）。写硬件之前必须有明确的用户同意，这既是产品要求（审计 #1），
    /// 也是 <c>always</c>/<c>never</c> 两个选项能成立的前提——没有"问"就没有"被问到"的那一刻。
    /// </para>
    /// <para>
    /// <b>为什么不在这里写偏好</b>：读与写偏好放在同一条编排里，才能保证"下次启动跑哪条分支"
    /// 只有一个答案。询问路径把写入交给 <see cref="OnFanConsentDecided"/>。
    /// </para>
    /// <para>
    /// <c>internal</c> 而不是 <c>private</c>：三条分支（问/总是/从不）必须有用例盯着——
    /// 而拉起真窗口的 <c>Loaded</c> 会摆放窗口、挂托盘、开计时器，测试环境里既慢又碰系统。
    /// 这个方法本身就是产品路径，用例调它走的是同一条分支，不是测试专用旁路。
    /// </para>
    /// </remarks>
    internal void StartFanTakeoverFlow()
    {
        var preference = _preferences.Read();

        if (ShouldAutoTakeover(preference))
        {
            _ = RunFanAutoTakeoverAsync();
            return;
        }

        if (preference == FanTakeoverPreference.Never)
        {
            // 静默：B2.1 起固件态连状态条风扇位也整钮收起（DescribeFanState 返回空串），
            // "谁在管风扇"这个事实不再由任何常驻句表达——"永远固件管"是用户自己选的偏好，
            // 界面不必替他重复。启动期的 StatusText 可能正显示拓扑告警（pending-topology 失败等），
            // 拿一句风扇状态盖掉它，等于抹掉唯一一条用户还不知道的坏消息。
            return;
        }

        // ask：先弹同意层。此刻还没接管，状态条风扇位整钮收起（固件态不占位）；
        // 接管成功后 UpdateFanState 才让它以「风扇：AOOSTARController 接管中」出现。
        FanConsent.Present();
    }

    /// <summary>偏好 → 是否自动接管（纯函数：不读盘、不改状态，便于逐值断言）。</summary>
    /// <param name="preference">用户偏好。</param>
    /// <returns><c>true</c> = 启动即接管；<c>false</c> = 不接管（<c>ask</c> 走询问层，<c>never</c> 只监控）。</returns>
    internal static bool ShouldAutoTakeover(FanTakeoverPreference preference) =>
        preference == FanTakeoverPreference.Always;

    /// <summary>
    /// 启动时是否要先把拓扑补成扩展（SDS §5.8 末行：锁定模式且外接存在且非扩展）。
    /// </summary>
    /// <param name="state">启动时的读回。</param>
    /// <param name="isRemoteSession">是否远程会话。</param>
    /// <param name="passive">
    /// 只读模式（<c>uicap=</c>/<c>selftest=</c>）：这两个开关的契约是"只读渲染/只跑判据"，
    /// 让它们顺手改拓扑等于让一次截图把验收机的配置改了。
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>为什么"锁定模式"在这里不另设开关</b>：本批没有为锁定意图增加持久化字段
    /// （SDS §7.3 只列了 <c>language</c>/<c>builtInRect</c>），而产品的交付形态就是
    /// "控制中心恒在内置小屏"——扩展态即锁定态。等开关落地时，只需在这里与
    /// <see cref="SettingsViewModel.IsLockedMode"/> 各加一个与门。
    /// </para>
    /// <para>
    /// <b>为什么远程会话必须排除</b>：RDP 的虚拟屏不是"内置 + 外接"，改它的拓扑会写机器级
    /// 显示库且退出不还原（<see cref="DisplayCode.RemoteSession"/> 的全部理由）。
    /// </para>
    /// </remarks>
    internal static bool ShouldEnsureExtendedOnStartup(DisplayState state, bool isRemoteSession, bool passive) =>
        !passive
        && !isRemoteSession
        && state.HasPhysicalExternal
        && state.Topology != TopologyKind.Extended;

    /// <summary>
    /// 启动判定为真时调用一次扩展入口，并在失败时交给调用方上报。
    /// </summary>
    /// <param name="shouldEnsure">判定结果（来自 <see cref="ShouldEnsureExtendedOnStartup"/>）。</param>
    /// <param name="ensure">扩展入口；产品路径传 <c>EnsureExtendedAsync(RelativeLayout)</c>。</param>
    /// <param name="onFailed">失败上报；成功时不打扰用户。</param>
    /// <returns>本次是否真的调用了扩展入口。</returns>
    /// <remarks>
    /// <b>为什么把这两行抽成静态方法</b>：<c>Loaded</c> 只有真跑起来才执行，而"判定为真 →
    /// 真的调了一次扩展入口"这一步在此前没有任何用例——只有判定的纯函数被钉住。
    /// 把调用删掉、或让它无条件调用，判定用例都是绿的，而"开机补拓扑"这条功能会静默消失
    /// （370 冷启动时外接屏晚就绪，系统落成"仅内置"的实景）。抽出来之后，用例用计数委托
    /// 走的是产品路径上的同一条语句，不是测试专用旁路。
    /// </remarks>
    internal static async Task<bool> ApplyStartupDisplayAsync(
        bool shouldEnsure,
        Func<Task<DisplayOperationResult>> ensure,
        Action<DisplayOperationResult> onFailed)
    {
        if (!shouldEnsure)
        {
            return false;
        }

        // onFailed 会更新状态条，必须回到 Loaded 的 UI 同步上下文。
        var ensured = await ensure();
        if (!ensured.Ok)
        {
            onFailed(ensured);
        }

        return true;
    }

    /// <summary>
    /// 同意层的结果：落盘偏好，接管则执行一次接管编排。
    /// </summary>
    /// <param name="sender">事件源（同意层）。</param>
    /// <param name="takeover"><c>true</c> = 接管，<c>false</c> = 仅监控。</param>
    /// <remarks>
    /// <b>为什么选了「接管」就记 <c>always</c></b>：同意层问的是"要不要 AOOSTARController 管风扇"，
    /// 不是"这一次要不要"。用户答了一次之后每次启动再问一遍，是把同一个问题重复成噪音。
    /// 想改回来由设置页的三选一负责（那里也有「启动时询问」这个回退项）。
    /// </remarks>
    private void OnFanConsentDecided(object? sender, bool takeover)
    {
        _preferences.Save(takeover ? FanTakeoverPreference.Always : FanTakeoverPreference.Never);
        StartDesktop();

        // 设置页的初值只在构造时读过一次：不在这里重读，用户进设置页会看到
        // 「启动时询问」被选中，与刚刚的选择矛盾（偏好真正的值已经是 always / never）。
        _settings.ReloadFanTakeover();

        if (takeover)
        {
            _ = RunFanAutoTakeoverAsync();
            return;
        }
    }

    /// <summary>风扇状态变化 → 重画状态条（只关心决定这句话的两个属性）。</summary>
    private void OnFanPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {

        // 抽屉开关（B2 §3）走**代码同步**而不是 XAML 绑定，原因有两条，缺一不可：
        // ① 视图模型的 IsProfilesOpen 是 private set，TwoWay 绑定在附加那一刻就抛
        //    "无法对只读属性进行 TwoWay 绑定"（整窗构造失败）；
        // ② 退一步写成 OneWay 也不行：Drawer.Close() 是 IsOpen=false（SetValue），
        //    那次赋值会**摘掉**绑定，此后视图模型再怎么置 true 抽屉都不会再开。
        // 所以：视图模型 → 抽屉在这里推；抽屉 → 视图模型由 CloseProfilesCommand 负责。
        if (e.PropertyName is nameof(FanControlViewModel.IsProfilesOpen))
        {
            FanProfileDrawer.IsOpen = _fan.IsProfilesOpen;
        }

    }

    /// <summary>设置视图模型的相关属性变化 → 抽屉 IsOpen 代码同步（M15 §3）。</summary>
    /// <remarks>
    /// 推送方向是单向的（视图模型 → 抽屉）：反向（遮罩/Esc/关闭按钮）由
    /// <see cref="Views.Controls.Drawer.CloseCommand"/> 落到 <c>CloseBibiBoxCommand</c>，
    /// 两条路都只改 <c>IsBibiBoxOpen</c> 这一个事实源，不会出现半截状态。
    /// </remarks>
    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsViewModel.IsBibiBoxOpen))
        {
            BibiBoboDrawer.IsOpen = _settings.IsBibiBoxOpen;
        }
    }

    /// <summary>
    /// 手指落在"自己拥有这次手势"的控件上时，在<b>窗口层</b>先把页面滚动的触摸平移关掉。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不能在控件/页面内部关</b>（B2 的原始做法）：ScrollViewer 的触摸平移在
    /// ScrollContentPresenter 上启动并<b>捕获 TouchDevice</b>；等事件走到画布、画布再回头把
    /// <c>PanningMode</c> 设成 None 时，设备已经在滚动容器手里了——于是 <c>CaptureTouch</c> 失败，
    /// TouchMove 全被拿去滚页面，真机表现就是"点不动、页面在滚"（2026-11-11 用户实测）。
    /// 窗口的 PreviewTouchDown 是整条隧道的最外层，早于 ScrollViewer，只有在这里关才来得及。
    /// </para>
    /// <para>
    /// <b>哪两类控件需要这一层</b>：曲线画布（手指拖控制点）与滑块（手指拖拇指）。两者形状不同
    /// ——滑块是横向的——但冲突同源：ScrollViewer 只认"这一下有没有竖直分量"，
    /// 判断出竖直平移就抢走整次手势的设备，横向拖动随之丢失。所以判定按控件类型，
    /// 不按坐标轴。
    /// </para>
    /// <para>
    /// <b>为什么不是"编辑器打开 / 页面有滑块就整页禁滚"</b>：两者所在页面都可能高于 802 视口
    /// （曲线编辑器 973、功率页展开态也接近一屏），整页禁滚会让页面下部的按钮既看不见也摸不到。
    /// 这里只在手指确实落在这些控件上时禁滚，抬手/丢失捕获立刻恢复，页面其它区域照常可以划动。
    /// </para>
    /// </remarks>
    private void OnWindowPreviewTouchDown(object? sender, TouchEventArgs e)
    {
        if (IsInsideTouchOwnedControl(e.OriginalSource as DependencyObject))
        {
            ScrollViewer.SetPanningMode(PageScroll, PanningMode.None);
        }
    }

    private void OnWindowPreviewTouchUp(object? sender, TouchEventArgs e) => RestorePagePanning();

    /// <summary>手势被系统收走（来电、切窗）时也要恢复，否则整页从此划不动。</summary>
    private void OnWindowLostTouchCapture(object? sender, TouchEventArgs e) => RestorePagePanning();

    private void RestorePagePanning() =>
        ScrollViewer.SetPanningMode(PageScroll, PanningMode.VerticalOnly);

    /// <summary>
    /// 视觉树里往上找，判断这次触摸是不是落在<b>自己拥有手势</b>的控件内。
    /// </summary>
    /// <remarks>
    /// 只认这两类：曲线画布的拖动（<see cref="Views.Controls.DutyCurveEditor"/>）与滑块
    /// （<see cref="System.Windows.Controls.Slider"/>）。两者都要独占 TouchDevice 才能工作，
    /// 又都可能落在可滚动页面里——新增第三类控件时请先确认它同样"拖到一半不能被页面滚走"，
    /// 而不是顺手加进来（禁用页面滚动是有代价的）。
    /// </remarks>
    private static bool IsInsideTouchOwnedControl(DependencyObject? node)
    {
        for (var current = node; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is Views.Controls.DutyCurveEditor or System.Windows.Controls.Slider)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 页脚有无内容 → 插槽 <c>Hidden</c>/<c>Visible</c>。
    /// </summary>
    /// <remarks>
    /// <b>为什么不用 <c>Collapsed</c></b>：页脚行是固定 76 的布局占位（SDS §2.1），Collapsed 也缩不了行高，
    /// 反而会让人以为"隐藏时视口会变大"。保持 Hidden 才是那个不变式：视口恒定 802。
    /// </remarks>
    private void OnPageFooterChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PageFooterService.IsVisible) or nameof(PageFooterService.Text))
        {
            PageFooterHost.Visibility = _pageFooter.IsVisible ? Visibility.Visible : Visibility.Hidden;
        }
    }

    /// <summary>
    /// 关窗前是否要弹确认（纯函数：不读盘、不改状态，便于逐值断言）。
    /// </summary>
    /// <param name="confirmOnClose">偏好：关闭前是否提示。</param>
    /// <param name="alreadyConfirmed">本次退出是否已经被确认过（确认/托盘退出/会话结束）。</param>
    /// <returns><c>true</c> = 拦下这次关闭并弹确认层。</returns>
    internal static bool ShouldConfirmExit(bool confirmOnClose, bool alreadyConfirmed) =>
        confirmOnClose && !alreadyConfirmed;

    /// <summary>
    /// 窗口关闭前的最后一道门（B6）：第一次点 × 只弹确认层，不退出。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么拦在 Closing 而不是加一个"退出前先问"的按钮</b>：退出的入口不止一个
    /// （顶栏 ×、Alt+F4、托盘"退出"），只有 Closing 是所有入口的必经之路。托盘菜单是显式
    /// 选择"退出"，因此它自己置位后调用 <see cref="ExitExplicitly"/>，不再被问第二遍——
    /// 用户已经在菜单里表达了意图，再弹一层是把同一个问题问两次。
    /// </para>
    /// <para>
    /// <b>为什么偏好是每次现读</b>：用户在本次会话里勾了「以后不再提示」之后，同一个进程内的
    /// 下一次关闭必须立刻生效，不能等重启（那样这一勾看起来毫无作用）。
    /// </para>
    /// </remarks>
    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_desktopReady && !_exitConfirmed)
        {
            e.Cancel = true;
            if (CanPark) PresentController();
            return;
        }
        if (!ShouldConfirmExit(_preferences.ReadConfirmOnClose(), _exitConfirmed))
        {
            return;
        }

        // 已经弹着就不再重复呈现：连点 × 会把勾选状态重置掉（用户勾了"不再提示"又被清掉）。
        e.Cancel = true;
        if (ExitConfirm.Visibility != Visibility.Visible)
        {
            ExitConfirm.Present();
        }
    }

    /// <summary>
    /// 退出确认层的「退出」：记下"不再提示"（若勾选），然后真正关窗。
    /// </summary>
    /// <remarks>
    /// <b>先置位再 Close</b>：<c>Close()</c> 会同步重入 <see cref="OnWindowClosing"/>，
    /// 顺序反了就会当场再弹一次确认层（表现为点「退出」没反应）。
    /// </remarks>
    private void OnExitConfirmed(object? sender, EventArgs e)
    {
        if (ExitConfirm.DontAskAgain)
        {
            _preferences.SaveConfirmOnClose(false);

            // 设置页与原文件共用同一份偏好：不重读的话，用户下次进设置页会看到"关闭时提示确认"
            // 还勾着，而实际已经不会再问——与 B1 里同意层写偏好后同步设置页是同一条链路。
            _settings.ReloadConfirmOnClose();
        }

        ExitConfirm.Dismiss();
        _exitConfirmed = true;
        Close();
    }

    /// <summary>退出确认层的「取消」：只收起层，窗口照常留着。</summary>
    private void OnExitCancelled(object? sender, EventArgs e)
    {
        ExitConfirm.Dismiss();
        if (!_resumeDesktop) return;
        _resumeDesktop = false;
        StartDesktop();
    }

    /// <summary>
    /// 显式退出（托盘菜单「退出」）：不再询问，直接关窗。
    /// </summary>
    /// <remarks>
    /// <b>为什么托盘不问</b>：在托盘菜单里点「退出」是一个不可能被误读的动作，而且此刻窗口
    /// 很可能根本不可见——再弹一层确认层等于把窗口强行拉回前台问一句用户刚刚才回答过的话。
    /// </remarks>
    internal void ExitExplicitly()
    {
        _exitConfirmed = true;
        Close();
    }

    /// <summary>
    /// 系统正在关机/注销（B6）：无条件放行关窗。
    /// </summary>
    /// <remarks>
    /// <b>为什么这里必须绕过确认</b>：<see cref="OnWindowClosing"/> 在未确认时会
    /// <c>e.Cancel = true</c>。若关机路径也走到那里，Windows 会收到"窗口拒绝关闭"——
    /// 轻则会话结束卡住几十秒（用户看到关机画面停在原地），重则触发系统的"此程序阻止关机"
    /// 甚至直接强杀进程；强杀会跳过 <see cref="OnWindowClosed"/> 的租约交还与清理。
    /// 用户此刻要的是关机，不是一次关于 × 的问答。
    /// </remarks>
    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e) => _exitConfirmed = true;

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        DesktopPreferences.PaletteChanged -= SyncDetailTheme;
        StopDesktop();
        _campaigns.Cancel();
        _refreshTimer?.Stop();
        if (_refreshTimer is not null)
        {
            _refreshTimer.Tick -= OnRefreshTick;
            _refreshTimer = null;
        }

        if (_steadyPowerTimer is not null)
        {
            _steadyPowerTimer.Stop();
            _steadyPowerTimer.Tick -= OnSteadyPowerTick;
            _steadyPowerTimer = null;
        }

        // 解绑自己挂上去的两个订阅：视图模型与同意层都不是本窗口私有的短命对象，
        // 留着订阅等于让已经关闭的窗口继续被回调（状态条控件已不可用，重画就是碰运气）。
        _fan.PropertyChanged -= OnFanPropertyChanged;
        _settings.PropertyChanged -= OnSettingsPropertyChanged;

        // 报错朗读随窗口停：关窗后不该再有任何播放（SoundPlayer 的播放线程生命周期由它自己管）。
        _bibi.Dispose();

        // 风扇视图模型自己也订着后端（LeaseLost，N35）：后端的生命周期比窗口长，
        // 不解绑就有"关窗后事件还在改属性"的窗口。
        _fan.Dispose();
        _pageFooter.PropertyChanged -= OnPageFooterChanged;
        _overview.Dispose();
        FanConsent.Decided -= OnFanConsentDecided;
        ExitConfirm.Confirmed -= OnExitConfirmed;
        ExitConfirm.Cancelled -= OnExitCancelled;

        // 进程级事件更要解绑：窗口对象会被用例反复构造，漏掉一个订阅就留一个不死的窗口在内存里。
        if (System.Windows.Application.Current is { } application)
        {
            application.SessionEnding -= OnSessionEnding;
        }

        // 状态条的计时随窗口一起停：否则关窗后还有一条 await 会回来改已经不存在的控件。
        _status.Dispose();

        _autoTakeoverCts.Cancel();

        // 只 Cancel、不 Dispose：采样循环此刻可能正挂在 ReadAsync/WaitForNextTick 上，
        // 对已 Dispose 的 CTS 注册回调会抛 ObjectDisposedException，而那个异常会被 `_ =` 静默丢掉。
        // CTS 随窗口对象一起回收，不 Dispose 没有资源泄漏风险。
        _overviewSamplerCts.Cancel();

        _pageCts.Cancel();
        _pageCts.Dispose();

        // 关窗即交还控制权：服务端在断连时也会释放，但显式释放能让"立刻重开窗口"直接拿到租约，
        // 而不必等 15 s TTL 到期（那 15 s 里用户看到的是"另一个窗口正在控制风扇"）。
        _ = ReleaseFanLeaseAsync();

        if (_source is not null)
        {
            _source.RemoveHook(OnWindowMessage);
            _source = null;
        }

        _tray?.Dispose();
        _tray = null;

        // 悬浮框是 Owner=null 的独立窗口：主窗口关闭时它不会跟着走，必须显式收掉
        // （否则进程会留下一个"只显示读数、点开却打不开主窗口"的僵尸窗）。
        _widget?.CloseForShutdown();
        _widget = null;

        // M13-C 的两条订阅与壳层的显示变化钩子都在窗口关闭时解绑：视图模型/壳层都是比本窗口长寿的对象，
        // 留着订阅等于让已关闭的窗口继续被回调（主窗口重建时还会重复订阅一次）。
        _settings.EffectiveTopologyChanged -= OnEffectiveTopologyChanged;
        _settings.FloatingWidgetEnabledChanged -= OnFloatingWidgetEnabledChanged;
        _shell.DisplayChanged -= OnShellDisplayChanged;

        _shell.Dispose();
    }

    /// <summary>
    /// 关窗时的租约交还（上界 2 s：退出流程不能被一次无响应的管道拖住）。
    /// </summary>
    /// <remarks>
    /// 失败只落调试输出：服务端在连接断开时同样会释放租约（<c>SessionEndedAsync</c>），
    /// 这里是一次"抢在 TTL 之前"的加速，不是唯一路径。
    /// </remarks>
    private async Task ReleaseFanLeaseAsync()
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _ui.Fan.ReleaseLeaseAsync(deadline.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 超时即放弃：TTL 与断连释放兜底。
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine("交还风扇租约失败：" + ex.Message);
        }
    }

    private void BuildPages() =>
        _pages = CreatePages(_settings, _cpu, _gpu, _storage, _fan, _power);

    /// <summary>
    /// 导航页面的装配（<b>窗口不参与</b>，便于用例断言页序与可达性）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 上下文按 <see cref="object"/> 收，是为了让导航用例不必构造真实的视图模型
    /// （<see cref="SettingsViewModel"/> 依赖显示编排服务，构造它会拉进整条平台链）。
    /// 生产调用点传的就是真实视图模型，页面与键名的对应关系在这一个地方定义。
    /// </para>
    /// <para>
    /// <b>监控数据页的上下文为 <c>null</c> 时退回占位页</b>：那是"确实没有数据源"的装配态
    /// （<see cref="UiDataSources.NotConnected"/> 的极端情况）。占位页说的是"本页需要系统服务数据"，
    /// 而不是画一屏 <c>--</c> 让用户以为传感器全坏了。
    /// <b>fan 与 power 恒为真页面</b>（M10-3）：两者都是带写入入口的控制页，"未接入"
    /// 是它们自己该显示的状态（生产装配点永远传 NotConnected 源的视图模型），不是占位页的职责。
    /// </para>
    /// </remarks>
    /// <param name="settingsContext"><c>settings</c> 页的 DataContext。</param>
    /// <param name="cpuContext"><c>cpu</c> 页的 DataContext；<c>null</c> = 占位页。</param>
    /// <param name="gpuContext"><c>gpu</c> 页的 DataContext；<c>null</c> = 占位页。</param>
    /// <param name="storageContext"><c>storage</c> 页的 DataContext；<c>null</c> = 占位页。</param>
    /// <param name="fanContext"><c>fan</c> 页的 DataContext。</param>
    /// <param name="powerContext"><c>power</c> 页的 DataContext。</param>
    internal static Dictionary<string, FrameworkElement> CreatePages(
        object settingsContext,
        object? cpuContext = null,
        object? gpuContext = null,
        object? storageContext = null,
        object? fanContext = null,
        object? powerContext = null)
    {
        // 四个数据页各写"将来提供什么"（具体到读数项），未接入说明由 PlaceholderPage 统一给。
        return new Dictionary<string, FrameworkElement>(StringComparer.Ordinal)
        {
            ["cpu"] = cpuContext is null
                ? new PlaceholderPage(LocalizedText.Format("S.Nav.Cpu"), LocalizedText.Format("S.Placeholder.Cpu"))
                : new CpuPage { DataContext = cpuContext },
            ["gpu"] = gpuContext is null
                ? new PlaceholderPage(LocalizedText.Format("S.Nav.Gpu"), LocalizedText.Format("S.Placeholder.Gpu"))
                : new GpuPage { DataContext = gpuContext },
            ["storage"] = storageContext is null
                ? new PlaceholderPage(LocalizedText.Format("S.Nav.Storage"), LocalizedText.Format("S.Placeholder.Storage"))
                : new StoragePage { DataContext = storageContext },
            ["fan"] = new FanPage { DataContext = fanContext },
            ["power"] = new PowerPage { DataContext = powerContext },
            ["settings"] = new SettingsPage { DataContext = settingsContext },
        };
    }

#if !AOOSTAR_SHIPPING
    /// <summary>
    /// 逐页离屏渲染成 PNG（排版自查用，<c>uicap=</c> 开关触发）。
    /// </summary>
    /// <param name="directory">输出目录（不存在则创建）。</param>
    /// <param name="physicalWidth">目标图的<b>物理像素</b>宽（<c>uicapsize=</c> 的左半边）；<c>null</c> = 整屏。</param>
    /// <param name="physicalHeight">目标图的<b>物理像素</b>高；<c>null</c> = 整屏。</param>
    /// <returns>写出的页数。</returns>
    /// <remarks>
    /// <para>
    /// <b>为什么要进程内渲染</b>：截断/重叠/溢出只在真机尺寸与缩放下暴露，读 XAML 算不出来；
    /// 而外部截图工具（Add-Type / 反射加载）在受限环境被安全策略拦。RenderTargetBitmap 是
    /// WPF 自带能力，无需任何外部依赖。
    /// </para>
    /// <para>
    /// <b>尺寸口径（SDS §2.8 行 4）</b>：<c>uicapsize</c> 是<b>物理像素</b>，而
    /// <c>Window.Width/Height</c> 是 DIP，所以写进窗口的是 <c>物理 / dpiScale</c>。完整换算链
    /// （200% 档、<c>uicapsize=1920x1080</c>）：
    /// <c>Width = 1920/2 = 960 DIP</c> → <c>renderScale = min(1, 1920/1920)/2 = 0.5</c> →
    /// 设计坐标 1920 DIP × 0.5 = 960 DIP → 位图像素 = <c>ActualWidth × dpi</c> = 960×2 = <b>1920</b>。
    /// 旧版把 <c>uicapsize</c> 当 DIP 写进 <c>Width</c>，200% 档拍出来是 3840×2160。
    /// </para>
    /// <para>
    /// <b>为什么要等</b>：切页瞬间布局还没跑完、数据绑定还在路上，直接抓会得到半成品——
    /// 那样拍出来的"缺陷"是假的，比不拍更糟。因此每页先让出一轮 Background 优先级
    /// （布局/绑定都在这之后），再等一小段让节流刷新与首帧动画走完。
    /// </para>
    /// </remarks>
    internal async Task<int> CaptureAllPagesAsync(string directory, int? physicalWidth = null, int? physicalHeight = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory.CreateDirectory(directory);

        // 尺寸可显式指定：远程/SSH 会话拿到的虚拟显示常与用户物理屏不同
        // （实测同一台 370：SSH 会话说 1024x768，用户物理屏是 1920x1080）。
        // 在错误尺寸上拍的排版结论对用户毫无意义，因此必须能按目标尺寸渲染。
        var dpiScale = CaptureDpiScale();
        WindowState = WindowState.Normal;

        if (physicalWidth is { } w && physicalHeight is { } h)
        {
            Width = w / dpiScale;
            Height = h / dpiScale;
        }
        else
        {
            // 不给尺寸 = 整屏（DIP 口径取主屏全幅，不是工作区）：
            // uicap 不挂全屏壳，Maximized 只会铺满工作区并留出边框，拍出来的不是整屏。
            Width = SystemParameters.PrimaryScreenWidth;
            Height = SystemParameters.PrimaryScreenHeight;
        }

        Left = 0;
        Top = 0;

        // 等窗口尺寸稳定再拍：改 Width/Height 之后 HWND 的重排是异步的，量到的是中间态。
        // 拍在错误的尺寸上，排版结论全错——这比不拍更糟，所以宁可多等一会儿。
        // 每一拍都重算缩放：ApplyScale 读的是<b>物理</b>尺寸，尺寸没定之前它算出的 renderScale 是旧的。
        var lastSize = (Width: 0.0, Height: 0.0);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            ApplyScale();
            await Task.Delay(150).ConfigureAwait(true);
            if (Math.Abs(ActualWidth - lastSize.Width) < 0.5 && Math.Abs(ActualHeight - lastSize.Height) < 0.5)
            {
                break;
            }

            lastSize = (ActualWidth, ActualHeight);
        }

        var written = 0;
        foreach (var key in _pages.Keys)
        {
            ShowPage(key);

            // 每页都重新压回目标尺寸：切页会触发 UpdateLayout 与节流刷新，窗口尺寸也可能被
            // 系统的最大化/还原逻辑改动；实测拍到一半尺寸就变了（overview 1920、后面几张 2560），
            // 那样跨页对比无效。换算口径同上：物理 → DIP 才写进 Width。
            if (physicalWidth is { } pw && physicalHeight is { } ph)
            {
                Width = pw / dpiScale;
                Height = ph / dpiScale;
                Left = 0;
                Top = 0;
            }

            // 让出一轮：布局、数据绑定、渲染都在 Background 之后完成。
            await Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.Background).Task
                .ConfigureAwait(true);
            await Task.Delay(350).ConfigureAwait(true);

            // 尺寸稳定之后再算一次缩放，并把变换真正应用下去：ApplyScale 改的是根容器的
            // Width/Height 与 LayoutTransform，不 UpdateLayout 的话这一帧还是旧的排版。
            ApplyScale();
            UpdateLayout();

            if (ActualWidth <= 0 || ActualHeight <= 0)
            {
                // 窗口还没拿到尺寸（无桌面会话）：这一页拍不了，跳过而不是写一张空图。
                continue;
            }

            // 位图尺寸是**物理像素**：ActualWidth 是 DIP，乘 dpi 才是像素数。
            // 这不是"重复换算"——请求的物理宽已经在上面除过一次 dpi（W/dpi DIP），
            // 这里乘回来恰好还原成 W。200% 档：960 DIP × 2 = 1920 px。
            // dpi 必须与上面 Width = W/dpiScale 用的是**同一个**来源：Width 走 GetDpiForWindow
            // （CaptureDpiScale），位图这里若改用 VisualTreeHelper.GetDpi，两者在 WM_DPICHANGED
            // 未处理完 / 跨屏时会不一致，商与积不抵消——200% 档可能出 960×540 而不是 1920×1080。
            // 存储页先等按盘 SMART 预热落地（卡片健康列要显示"剩余寿命百分比"）：
            // 上限 8 s（CDI 子进程约 2–5 s），超时照拍——拍到的是"还没预热完"的真实首屏。
            if (key == "storage")
            {
                var warmupDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
                while (!_storage.DetailsWarmed && DateTime.UtcNow < warmupDeadline)
                {
                    await Task.Delay(200).ConfigureAwait(true);
                }
            }

            // CPU/GPU 页等趋势图攒够两拍（1 Hz 采样，切页后第 2 拍才画得出折线）：
            // 上限 4 s，超时照拍——拍到的是"刚进页、还没有历史"的真实首屏。
            if (key == "cpu")
            {
                var trendDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(4);
                while (DateTime.UtcNow < trendDeadline && _cpu.LoadTrend.Count < 2)
                {
                    await Task.Delay(200).ConfigureAwait(true);
                }
            }

            if (await CaptureWindowAsync(directory, key + ".png", dpiScale).ConfigureAwait(true))
            {
                written++;
            }

            // 附加取证档（V0.9.1 P-3）：不做鼠标点击注入（SSH 计划任务点击实测不可靠，
            // 疑为应用恢复上次页面 + 坐标漂移），全部编程触发——同一渲染管线，证据口径一致。
            if (key == "storage" && _storage.Partitions.Count > 0)
            {
                // 详情态：编程选中第一块盘（等价于点列表行的「详情」）。
                _storage.SelectPartitionCommand.Execute(_storage.Partitions[0].Key);

                // 等扩展 SMART 读完再拍（SDS §4「uicap 取证」）：固定 4 s 会拍到卡内加载态。
                // 上限 16 s 略大于客户端 15 s（ProtocolOps.SmartDetailClientTimeout）——超时（服务
                // 没起 / 盘不响应）也继续拍，那几张是"失败态 + 重试按钮"，同样是有验收价值的最终态。
                var detailDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(16);
                while (_storage.DetailLoading && DateTime.UtcNow < detailDeadline)
                {
                    await Task.Delay(200).ConfigureAwait(true);
                }

                await Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.Background).Task
                    .ConfigureAwait(true);
                await Task.Delay(400).ConfigureAwait(true);
                UpdateLayout();
                if (await CaptureWindowAsync(directory, "storage-detail.png", dpiScale).ConfigureAwait(true))
                {
                    written++;
                }

                // 滚动到底：SMART 详情卡的底部字段（通电时间/次数/主机读写）必须完整落在
                // 视口内才有验收价值（2026-11-23：SRC 回退接通后这些字段有值，截断口径收口）。
                PageScroll.ScrollToEnd();
                await Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.Background).Task
                    .ConfigureAwait(true);
                await Task.Delay(400).ConfigureAwait(true);
                UpdateLayout();
                if (await CaptureWindowAsync(directory, "storage-detail-bottom.png", dpiScale).ConfigureAwait(true))
                {
                    written++;
                }
            }

            if (key == "settings")
            {
                // 滚动到底：验收口径是"滚到底后「应用 / 恢复上次显示配置」完整落在视口内"。
                PageScroll.ScrollToEnd();
                await Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.Background).Task
                    .ConfigureAwait(true);
                await Task.Delay(400).ConfigureAwait(true);
                UpdateLayout();
                if (await CaptureWindowAsync(directory, "settings-bottom.png", dpiScale).ConfigureAwait(true))
                {
                    written++;
                }
            }
        }

        // 存储详情「SMART 信息」展开取证（2026-12-01，uiskin=smart）：
        // 接口 / 接口速率 / 固件 / 序列号都在这一层，默认折叠时拍不到。
        if (Environment.GetCommandLineArgs().Contains("uiskin=smart", StringComparer.Ordinal))
        {
            ShowPage("storage");
            if (_storage.Partitions.Count > 0)
            {
                _storage.SelectPartitionCommand.Execute(_storage.Partitions[0].Key);
                _storage.ToggleSmartInfoCommand.Execute(null);
            }

            await Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.Background).Task
                .ConfigureAwait(true);
            await Task.Delay(600).ConfigureAwait(true);
            UpdateLayout();
            if (await CaptureWindowAsync(directory, "storage-smart.png", dpiScale).ConfigureAwait(true))
            {
                written++;
            }
        }

        // 设置页「关于」取证（2026-12-01，uiskin=about）：左列换成关于分区后单独拍一张，
        // 否则整页滚到底也到不了最后一个分区（显示区内容比一屏长）。
        if (Environment.GetCommandLineArgs().Contains("uiskin=about", StringComparer.Ordinal))
        {
            ShowPage("settings");
            _settings.SelectSectionCommand.Execute("About");
            await Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.Background).Task
                .ConfigureAwait(true);
            await Task.Delay(400).ConfigureAwait(true);
            UpdateLayout();
            if (await CaptureWindowAsync(directory, "settings-about.png", dpiScale).ConfigureAwait(true))
            {
                written++;
            }
        }

        return written;
    }

    /// <summary>把当前窗口渲染成 PNG 写入 <paramref name="directory"/>；窗口无尺寸（无桌面会话）返回 false。</summary>
    private async Task<bool> CaptureWindowAsync(string directory, string fileName, double dpiScale)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0)
        {
            return false;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var pixelWidth = (int)Math.Round(ActualWidth * dpi.DpiScaleX);
        var pixelHeight = (int)Math.Round(ActualHeight * dpi.DpiScaleY);

        // 不一致就直接暴露，不靠"看起来对"糊过去（Debug 下会在这里停住）。
        System.Diagnostics.Debug.Assert(
            Math.Abs(dpi.DpiScaleX - dpiScale) < 1e-6,
            "uicap 的 DIP↔像素换算用了两套 DPI（窗口=" + dpiScale.ToString("0.###") // i18n:ignore 仅 Debug.Assert 诊断串，不进界面
                + "，视觉树=" + dpi.DpiScaleX.ToString("0.###") + "）"); // i18n:ignore 同上

        var bitmap = new RenderTargetBitmap(
            pixelWidth, pixelHeight, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(this);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var path = Path.Combine(directory, fileName);
        using (var stream = File.Create(path))
        {
            encoder.Save(stream);
        }

        await Task.CompletedTask.ConfigureAwait(true);
        return true;
    }

    /// <summary>
    /// 出图用的 dpi 系数：优先取窗口 DPI（与缩放契约同源），取不到时退回 WPF 的渲染 DPI。
    /// </summary>
    /// <remarks>
    /// 两个来源在正常路径上相等（同一个 <c>WM_DPICHANGED</c>）。优先 <see cref="SessionEnvironment"/>
    /// 是因为缩放契约 <c>renderScale = min(1, 物理宽/1920)/dpi</c> 用的就是它——出图与排版必须同源，
    /// 否则"排版按 1.25 算、位图按 1.0 出"会得到一张内容被裁掉 20% 的图。
    /// </remarks>
    private double CaptureDpiScale()
    {
        if (_hwnd != IntPtr.Zero
            && SessionEnvironment.TryGetDpiScale(_hwnd, out var dpiScale)
            && dpiScale > 0)
        {
            return dpiScale;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        return dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
    }
#endif

    /// <summary>
    /// 切页（导航点击与启动都走这一条）。
    /// </summary>
    /// <param name="key">页面键，必须存在于 <see cref="CreatePages"/> 的字典里。</param>
    /// <remarks>
    /// <c>internal</c> 而不是 <c>private</c>：导航用例要真跑一次切页再断言
    /// <c>PageView.Content</c>（P2-9）。它是产品路径本身，不是测试专用的旁路——
    /// 用例走的就是用户点导航走的那条路。
    /// </remarks>
    internal void ShowPage(string key)
    {
        if (_pages.Count == 0)
        {
            return;
        }

        if (!_pages.TryGetValue(key, out var page))
        {
            return;
        }

        _currentPageKey = key;
        DetailTitle.Text = DetailName(key);
        PageView.Content = page;
        // 切页即回到页顶（SDS §2.1）：上一页的滚动位置对新页毫无意义，
        // 而 PageScroll 是壳层唯一的滚动所有者，页面自己不会（也不该）复位。
        // 入口只在这里——Content 的每一次变更都走 ShowPage，别让页面各写一遍。
        ResetPageScroll();

        // 切页先把平移恢复成默认值，再交给风扇页的编辑器状态决定（见 ApplyEditorPanning）。
        ScrollViewer.SetPanningMode(PageScroll, PanningMode.VerticalOnly);

        // 切页即取消上一页还在飞的读：那一拍的结果已经没人要看，留着只会占住连接。
        ResetPageToken();

        if (key == "fan")
        {
            // 风扇页进页立刻取一拍（转速/模式/Auto-Manual），否则第一秒全是 --。
            _ = _fan.RefreshAsync(PageToken);
        }
        else if (key == "power")
        {
            // 功耗页进页立刻取一拍（限额/档位/封印位/自动恢复偏好），否则卡片初态是占位符。
            // 可写区间另探一次（B3a / U-43）：区间随 BIOS / 驱动变化且端口契约要求不得缓存，
            // 所以每次进页都要重探。这里只登记"进页了"，真正探在 RefreshAsync 的读拍之后——
            // 两件事共用一次读拍才不会连探两次（B3a-2 审核 P3-①）。
            _power.RequestRangeProbe();
            _ = _power.RefreshAsync(PageToken);
        }
        else if (key == "settings")
        {
            // OnNavigatedTo 语义（P1-9）：进页先重读一次，不依赖计时器刚好走到第 5 拍。
            _settings.Refresh();
            ApplyScale();
        }
        else
        {
            _ = RefreshMonitorAsync();
        }
    }

    private void SyncDetailTheme() => DetailBrand.IsDarkTheme = !DesktopPreferences.IsLight;

    private static string DetailName(string key) => key switch
    {
        "cpu" => LocalizerHost.Current.Get("S.Nav.Cpu"),
        "gpu" => LocalizerHost.Current.Get("S.Nav.Gpu"),
        "storage" => LocalizerHost.Current.Get("S.Nav.Storage"),
        "fan" => LocalizerHost.Current.Get("S.Nav.Fan"),
        "power" => LocalizerHost.Current.Get("S.Nav.Power"),
        "settings" => LocalizerHost.Current.Get("S.Nav.Settings"),
        _ => string.Empty,
    };
    /// <summary>滚动条容差：不足这个 DIP 的"可滚距离"视为装满，不显示滚动条（SDS §2.8 行 7）。</summary>
    /// <remarks>
    /// <c>renderScale</c> 非整数时（1280 宽 → 0.6667），<c>1920×0.667</c> 的浮点误差会让
    /// 内容恰好装满的页面多出 0.06 DIP 的 <c>ScrollableHeight</c>，Auto 于是闪出一条滚动条。
    /// 1 DIP 是"肉眼看不见但浮点误差级"的量级：真实溢出通常 ≥ 一行（40+ DIP）。
    /// </remarks>
    internal const double ScrollBarShowToleranceDips = 1.0;

    /// <summary>正在按容差改写滚动条可见性（挡住由此引发的那一轮 <c>ScrollChanged</c>）。</summary>
    private bool _fixingScrollBar;

    /// <summary>
    /// 按可滚距离决定纵向滚动条可见性（纯函数：便于逐值断言）。
    /// </summary>
    /// <param name="scrollableHeight">当前 <c>ScrollViewer.ScrollableHeight</c>（DIP）。</param>
    /// <returns><c>0 &lt; h &lt; 1</c> → <see cref="ScrollBarVisibility.Hidden"/>，否则 <c>Auto</c>。</returns>
    /// <remarks>
    /// <b>用 Hidden 而不是 Disabled</b>：<c>Disabled</c> 会连滚轮/程序化滚动一起禁掉，
    /// 而这里要的只是"不显示那条 12 DIP 的条"，滚动手感必须保留。
    /// </remarks>
    internal static ScrollBarVisibility ScrollBarVisibilityFor(double scrollableHeight) =>
        scrollableHeight > 0 && scrollableHeight < ScrollBarShowToleranceDips
            ? ScrollBarVisibility.Hidden
            : ScrollBarVisibility.Auto;

    /// <summary>
    /// 内容高度/视口高度变化后重判滚动条（1 DIP 容差）。
    /// </summary>
    /// <remarks>
    /// 只在"内容高"或"视口高"变化时重判：单纯滚动位移不改变"该不该有滚动条"，
    /// 每帧都改一次 <c>VerticalScrollBarVisibility</c> 会引入额外的布局轮次（5 寸屏上是可见的抖）。
    /// 值不变时不写回，避免"设置 → 触发变更 → 再设置"的自激。
    /// </remarks>
    private void OnPageScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0)
        {
            return;
        }

        // 重入保护：改可见性会让 ScrollViewer 重新量一次（条占 12 DIP → 视口变宽 → 内容可能变矮），
        // 进而再触发 ScrollChanged。WPF 不会同步递归，但会多跑一轮；这里把"因我而起的下一轮"
        // 直接跳过，避免依赖"变宽后内容不变高"这个单调假设。
        if (_fixingScrollBar)
        {
            return;
        }

        var desired = ScrollBarVisibilityFor(PageScroll.ScrollableHeight);
        if (PageScroll.VerticalScrollBarVisibility == desired)
        {
            return;
        }

        _fixingScrollBar = true;
        try
        {
            PageScroll.VerticalScrollBarVisibility = desired;
        }
        finally
        {
            _fixingScrollBar = false;
        }
    }

    /// <summary>
    /// 把内容区滚回顶部（SDS §2.1）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么由壳层做</b>：<c>PageScroll</c> 是整页唯一的滚动所有者（页面自己不许带
    /// <c>ScrollViewer</c>），滚动位置属于壳层状态，
    /// 与"当前是哪一页"同生命周期。让每页在 <c>OnNavigatedTo</c> 里各写一遍，
    /// 漏一页的表现就是"从长页切到短页时内容凭空停在中间"。
    /// </para>
    /// <para>
    /// <b>为什么要钉两次</b>：<c>ScrollToVerticalOffset(0)</c> 只改当前 ScrollInfo；
    /// 内容替换后下一次测量会用新页的 <c>ScrollableHeight</c> 重建 ScrollInfo，并把**旧偏移**
    /// 原样保留（只要它没超出新范围）。实测：设置页滚到 200 再切到风扇页（1648 高），偏移仍是 200。
    /// 所以先归零、强制一次布局让新 ScrollInfo 就位，再归零一次把残留值钉死。
    /// </para>
    /// <para>
    /// <b>为什么用 <c>UpdateLayout</c> 而不是 <c>Dispatcher.BeginInvoke</c></b>：切页本来就要布局，
    /// 这里只是把这一轮提前到"返回之前"；用调度器会把复位推成异步，测试与"切页后可立即断言顶部"
    /// 的语义都会变成时序赌博（B0-0 的测试宿主正因这类赌博才需要 Drain）。
    /// </para>
    /// </remarks>
    internal void ResetPageScroll()
    {
        PageScroll.ScrollToVerticalOffset(0);
        PageScroll.UpdateLayout();
        PageScroll.ScrollToVerticalOffset(0);
    }

    private void ResetPageToken()
    {
        var previous = _pageCts;
        _pageCts = new CancellationTokenSource();

        // 只取消、不当场 Dispose：上一页在飞的读仍持有这个 token，
        // 立刻释放会让它内部的注册抛 ObjectDisposedException（表现为切页时的偶发异常）。
        // 没有定时器的 CTS 不持有需要释放的句柄，交给 GC 即可。
        previous.Cancel();
    }

    /// <summary>当前页的取消令牌（切页/关窗时取消在飞的读）。</summary>
    private CancellationToken PageToken => _pageCts.Token;

    /// <summary>刷新当前可见的监控页（只刷一页：不可见的页面既不取数也不占连接）。</summary>
    private Task RefreshMonitorAsync() => _currentPageKey switch
    {
        "desktop" => RefreshOverviewAsync(),
        "cpu" => _cpu.RefreshAsync(PageToken),
        "gpu" => _gpu.RefreshAsync(PageToken),
        "storage" => _storage.RefreshAsync(PageToken),
        _ => Task.CompletedTask,
    };

    /// <summary>
    /// 总览一拍：传感器读数 + 功耗读数（状态区的"功率模式 / 控制器状态"）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么功耗读放在壳层而不是 VM 的 <c>RefreshAsync</c> 里</b>：与 CPU 页的稳态功耗
    /// 同一条既有做法（<c>_cpu.ApplySteadyPower</c>）——读源由装配点决定节拍，VM 只接收结论。
    /// 若让每个 VM 自己拉取，四个页面的节拍就再也没法在一处统一。
    /// </para>
    /// <para>
    /// <b>为什么两条读串行而不是并行</b>：它们共用一条 IPC 通道（服务端读设备是串行的），
    /// 并发只会把两拍的顺序搅乱，省不下时间。
    /// </para>
    /// </remarks>
    private bool _overviewRefreshing;

    private async Task RefreshOverviewAsync()
    {
        if (_overviewRefreshing) return;
        _overviewRefreshing = true;
        var token = PageToken;
        try
        {
            await _overview.RefreshAsync(token).ConfigureAwait(true);
            if (token.IsCancellationRequested) return;

            var power = await _ui.PowerRead.ReadAsync(token).ConfigureAwait(true);
            if (!token.IsCancellationRequested) _overview.ApplyPower(power);
        }
        catch (OperationCanceledException)
        {
            // 切页 / 关窗的正常路径：保留上一拍的档位。
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 已接入的实现里抛异常 = 这一拍没读到：按"读失败"处置（档位保留上一拍）。
            if (!token.IsCancellationRequested) _overview.ApplyPower(PowerReadResult.Unavailable);
        }
        finally { _overviewRefreshing = false; }
    }

    /// <summary>
    /// 非风扇页上的风扇状态轻读（B1）：失败静默，只为让状态条那句话重新对上事实。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不用 <c>_fan</c> 的 1 s 节拍把风扇页也一起刷</b>：风扇页的刷新要读状态、
    /// 能力、探测窗口、转速与温度，比其它页的 <c>sense.read</c> 重得多；每拍都发会拖慢
    /// 用户正在看的那一页。这里 5 拍一次、且与页面自己的读并行（<c>_ =</c> 不等待），
    /// 拿到的只是"谁在管风扇"这一个结论。
    /// </para>
    /// <para>
    /// <b>为什么异常要吞</b>：这是后台补读，失败了下一拍/下一轮还有机会；把一次读失败
    /// 写成状态条上的错误，会让"风扇状态"这条常驻信息在服务抖动时反复闪红。
    /// 断开本身由视图模型置 <c>IsAvailable=false</c>，状态条会自动退回"固件控制"。
    /// </para>
    /// </remarks>
    private async Task RefreshFanStateQuietlyAsync()
    {
        try
        {
            await _fan.RefreshAsync(PageToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 切页 / 关窗的正常路径。
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine("风扇状态复核失败：" + ex.Message);
        }
    }

    private void StartRefreshTimer()
    {
        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(_refreshIntervalMs),
        };
        _refreshTimer.Tick += OnRefreshTick;
        _refreshTimer.Start();
    }

    /// <summary>
    /// 刷新频率改变（D3）：改主计时器间隔并重启后台采样器，两处必须同时换节拍。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么采样器要重启而不是只改间隔</b>：后台采样器用 <c>PeriodicTimer</c> 构造时就把周期
    /// 固定了，没有"改周期"的 API。不重启的话，状态条时效黄点的数据源仍按旧频率更新，
    /// "读数是不是旧的"这一句就会与页面的刷新节拍对不上。
    /// </para>
    /// <para>
    /// <b>为什么先取消再换 CTS</b>：<c>PeriodicTimer</c> 的等待是不可中断的，取消旧 CTS 让旧的
    /// 循环尽快退出；新的循环用新周期起步。这里不等待旧循环落地——它没有共享可变状态。
    /// </para>
    /// </remarks>
    private void OnRefreshIntervalChanged(object? sender, EventArgs e)
    {
        var milliseconds = _settings.RefreshIntervalMs;
        if (milliseconds == _refreshIntervalMs)
        {
            return;
        }

        _refreshIntervalMs = milliseconds;
        if (_refreshTimer is not null)
        {
            _refreshTimer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        }

        _overviewSamplerCts.Cancel();
        _overviewSamplerCts = new CancellationTokenSource();
        StartOverviewSampler();
    }

    /// <summary>
    /// 设置页的「打开托盘菜单」（U-14②）：复用托盘自己那套原生菜单构造逻辑。
    /// </summary>
    /// <remarks>
    /// <b>为什么不在设置页里拼一份 WPF 菜单</b>：三项目标动作（显示主界面 / 恢复上次显示配置 / 退出）
    /// 与"每次现取语言"都在 <see cref="TrayAndHotkey"/> 里；两处各拼一份，切语言后必然有一份还是旧语言。
    /// 托盘不可用时这里是空操作——同一句话由状态条给出（托盘 Attach 失败时已有逃生口上报）。
    /// </remarks>
    private void OnTrayMenuRequested(object? sender, EventArgs e) => _tray?.ShowContextMenu();

    private void OnRefreshTick(object? sender, EventArgs e)
    {
        _ticks++;

        // 风扇状态每拍对一次账（B1）：属性变化只在"这一页正在刷"时才发生，
        // 切页/断连期间状态条不能停在上一句话上。放在 overlayBusy 之前——
        // 回滚覆盖层挡住页面时，状态条仍是用户能看到的唯一事实。

        // 数据时效（D3）：帧不变、时间在走，所以每拍都要重算一次；
        // 回滚覆盖层期间同样要算——那时候用户更只能靠状态条判断屏幕上的数是不是旧的。
        UpdateStaleIndicator();

        if (_overlayBusy)
        {
            return;
        }

        // 非风扇页也要拿到风扇状态：离开风扇页之后没有人再调 _fan.RefreshAsync，
        // 服务此刻断掉的话 IsManual 会永久停在 true，状态条于是一直说"AOOSTARController 接管中"。
        // 这里每 5 拍补一次轻读（风扇页自己每拍都读，不重复），只为让那句话能退回"固件控制"。
        if (PageView.Content is not FanPage && _ticks % FanStateRefreshEveryTicks == 0)
        {
            _ = RefreshFanStateQuietlyAsync();
        }

        // 单一计时器（SDS §5.2）：默认 1 s 一拍；D3 起节拍可由用户改成 0.5 / 2 Hz。
        // 设置页可见时每 5 拍复核一次显示状态（WM_DISPLAYCHANGE 不保证覆盖系统设置面板发起的每一次变化，P1-9）。
        // 注意：5 拍是"连续 5 次观察"，墙钟时长随频率缩放（2 Hz → 2.5 s，0.5 Hz → 10 s）。
        if (PageView.Content is SettingsPage)
        {
            if (_ticks % SettingsRefreshEveryTicks == 0)
            {
                _settings.Refresh();
            }

            return;
        }

        // 风扇页每拍刷一次转速与 Auto/Manual（用户正在看滑块，转速是唯一的即时反馈）。
        if (PageView.Content is FanPage)
        {
            _ = _fan.RefreshAsync(PageToken);
            return;
        }

        // 功耗页每拍刷一次快照（限额/档位/封印位/自动恢复偏好对账）。
        if (PageView.Content is PowerPage)
        {
            _ = _power.RefreshAsync(PageToken);
            return;
        }

        // 监控页：只刷当前可见的那一页（每拍一条 sense.read，不叠请求）。
        _ = RefreshMonitorAsync();
    }

    /// <summary>
    /// 稳态功耗的独立 5 s 节拍（U9）：只在 CPU 页可见时取数（不占连接、不打扰 1 s 链路）。
    /// </summary>
    private void StartSteadyPowerTimer()
    {
        _steadyPowerTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(SteadyPowerIntervalMs),
        };
        _steadyPowerTimer.Tick += OnSteadyPowerTick;
        _steadyPowerTimer.Start();
    }

    private async void OnSteadyPowerTick(object? sender, EventArgs e)
    {
        if (PageView.Content is not CpuPage)
        {
            return;
        }

        try
        {
            var result = await _ui.SteadyPower.ReadAsync(PageToken).ConfigureAwait(true);
            _cpu.ApplySteadyPower(result);
        }
        catch (OperationCanceledException)
        {
            // 切页 / 关窗的正常路径。
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 已接入的实现里抛异常 = 这一拍没取到：VM 保留上一个稳态值并按估算口径标注。
            _cpu.ApplySteadyPower(UiReadResult<SteadyPowerSample>.Unavailable(UiFailure.Raw(ex.Message)));
        }
    }

    /// <summary>
    /// 后台采样器（V0.07 起 1 s 一拍）：状态条时效黄点的<b>唯一数据源</b>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不复用 <see cref="OnRefreshTick"/></b>：那个节拍只刷"当前可见页"，
    /// 切到 CPU 页就不再取数——<c>_lastSnapshot</c> 会停在切页那一刻，黄点按最后一帧的年龄
    /// 一直亮着（或者反过来，永远不亮），整条时效提示就失真了。
    /// 这里用独立 CTS：切页不取消，只有关窗才停。
    /// </para>
    /// <para>
    /// <b>为什么每拍多一条 <c>sense.read</c></b>：时效判定要的是一份"独立于当前页"的最近帧，
    /// 而各页的取数各管各的——没有这一跳，切页后的最近帧就没人更新。多出来这一条已按 Q10 裁决接受。
    /// </para>
    /// </remarks>
    private void StartOverviewSampler() => _ = RunOverviewSamplerAsync(_overviewSamplerCts.Token);

    private async Task RunOverviewSamplerAsync(CancellationToken ct)
    {
        // 周期取当前偏好（D3）：改频率时 OnRefreshIntervalChanged 会取消本循环并用新 CTS 起一轮，
        // 因此这里读到的值在整个循环生命周期内都是稳定的。
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_refreshIntervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(true))
            {
                try
                {
                    var result = await _ui.Sensors.ReadAsync(ct).ConfigureAwait(true);
                    if (result.Status == UiReadStatus.Ok && result.Value is { } snapshot)
                    {
                        // D3：留一份最近帧给状态条的时效判定。读失败时故意不覆盖——
                        // 保留层补回的旧帧正是黄点要提示的那件事，抹掉它反而永远提示不出来。
                        // 这一段是 UpdateStaleIndicator → ApplyStaleIds 的唯一数据源。
                        // 2026-11-13 用户裁决：不要曲线图。趋势的"拍末断口"记账随之删除，
                        // 循环与 CTS 仍要为时效判定留着，整段删掉黄点会永久失效。
                        _lastSnapshot = snapshot;

                        // M13-C：同一帧也发给悬浮框。不在这里发布的话，悬浮框只能自己再读一次
                        // （ReadAsync 是发请求不是缓存），每拍就多一条 IPC。
                        _hub.Publish(snapshot, Environment.TickCount64);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // 单拍失败只跳过这一拍：下一拍会重新读，_lastSnapshot 保持不动——
                    // 时效黄点要的正是"最近一次成功读数有多旧"。
                    Debug.WriteLine("后台采样失败：" + ex.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 关窗的正常路径。
        }
    }

    /// <summary>
    /// U8 自动接管编排：lease.acquire → fan.takeover → fan.preset(balanced)，失败 2 s 退避重试 3 次。
    /// </summary>
    /// <remarks>
    /// 服务晚于 UI 启动是常态（AgentIpcClient 自带重连退避），因此编排的前几次尝试
    /// 折在"连接未建立"上是预期内的——重试链条天然覆盖它。
    /// </remarks>
    /// <summary>启动静默重试的间隔与轮数（就绪类原因专用：约 10 分钟的上限）。</summary>
    internal const int StartupReadinessRetryDelayMs = 15_000;

    /// <summary>启动静默重试的最大轮数。</summary>
    internal const int StartupReadinessRetryRounds = 40;

    private async Task RunFanAutoTakeoverAsync()
    {
        if (App.ReadOnly) return;
        _fan.OnAutoTakeover(started: true);

        try
        {
            var pilot = new FanAutoTakeover(_ui.Fan, localizer: LocalizerHost.Current);
            var result = await RunWithReadinessRetryAsync(
                () => pilot.RunAsync(_autoTakeoverCts.Token),
                milliseconds => Task.Delay(milliseconds, _autoTakeoverCts.Token),
                _autoTakeoverCts.Token).ConfigureAwait(true);
            _fan.OnAutoTakeover(started: false, failureReason: result.Succeeded ? null : result.Reason);

            if (result.Succeeded)
            {
                // 成功后立刻取一拍：让"手动 + 滑块"马上出现，不等下一个 1 s 节拍。
                _ = _fan.RefreshAsync(PageToken);
            }
        }
        catch (OperationCanceledException)
        {
            // 关窗的正常路径。
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _fan.OnAutoTakeover(started: false, failureReason: UiText.Sanitize(ex.Message));
        }
    }

    /// <summary>
    /// 自动接管：就绪类失败（温度还没读上来）静默重试，硬失败立即返回。
    /// </summary>
    /// <param name="run">跑一轮编排。</param>
    /// <param name="delay">等待（毫秒 → Task）；用例注入假等待。</param>
    /// <param name="ct">取消。</param>
    /// <remarks>
    /// <para>
    /// <b>为什么要静默重试</b>：服务刚起时 LHM 出数要几秒到几十秒，这段窗口里接管必然回
    /// <c>missing:temps</c>。用户什么都没做，界面却把"还没准备好"报成"失败"并留一条常驻红条
    /// （370 真机每次开机都有，用户 2026-11-13 报的第 5 条）。就绪类结论对用户不是结论，
    /// 等到真做不成（权限/能力/通道）或重试耗尽，才给红条。
    /// </para>
    /// <para>
    /// <b>为什么单独抽成方法</b>：循环 + 上限 + "只有就绪类才重试"这三件事都要能被用例钉住，
    /// 而 <see cref="RunFanAutoTakeoverAsync"/> 依赖真实窗口与计时器；这里只吃两个委托。
    /// </para>
    /// </remarks>
    internal static async Task<FanAutoTakeoverResult> RunWithReadinessRetryAsync(
        Func<Task<FanAutoTakeoverResult>> run,
        Func<int, Task> delay,
        CancellationToken ct)
    {
        var result = await run().ConfigureAwait(false);
        var rounds = 0;

        while (!result.Succeeded
               && FanAutoTakeover.IsReadinessReason(result.RawReason)
               && rounds < StartupReadinessRetryRounds)
        {
            ct.ThrowIfCancellationRequested();
            rounds++;
            await delay(StartupReadinessRetryDelayMs).ConfigureAwait(false);
            result = await run().ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// 设置页改了界面语言：重建托盘菜单与 <c>SzTip</c>（B0-3）。
    /// </summary>
    /// <remarks>
    /// <b>为什么必须显式重建</b>：托盘菜单是原生 <c>TrackPopupMenuEx</c>，文字在
    /// <c>ShowTrayMenu</c> 里逐项拼出来，不吃 WPF 绑定；<c>SzTip</c> 更是只有 <c>NimModify</c>
    /// 才能改。WPF 界面自己的文案由 <c>{ui:LocalizedText}</c> 绑定自动更新，这一条只管"窗口外"的那部分。
    /// </remarks>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        _tray?.RefreshText();

        // 视图模型里"已经算好存字段"的文案（push 字段）不会因为字典换了就自动重算：
        // 它们存的是字符串。切语言后要显式通知这些属性重新取值，否则这些位置停在旧语言。
        // 每条 push 字段的转换（M11-B/C/D）都从这里挂进来，保证只有一个人负责触发。
        _fan.OnLanguageChanged();
        _status.OnLanguageChanged();
        _power.OnLanguageChanged();
        _settings.OnLanguageChanged();

        // 数据页的渲染期文案（读取中… / 本机型不支持 / 总量 …）不存字段，
        // 只靠绑定重算；不给它们发通知就会停在旧语言。
        DetailTitle.Text = DetailName(_currentPageKey);
        _overview.OnLanguageChanged();
        _cpu.OnLanguageChanged();
        _gpu.OnLanguageChanged();
        _storage.OnLanguageChanged();
        PublishLanguage();
    }

    private void AttachTray()
    {
        _tray = new TrayAndHotkey(
            _service,
            Report,
            showWindow: () => PresentController(),
            afterRestore: OnEscapeHatchRestored,
            // 托盘「退出」是显式动作：走 ExitExplicitly（置位后关窗），不弹退出确认层（B6）。
            exit: ExitExplicitly);
        _tray.Attach();

        // 逃生口的两条通道决定开关按钮能否使用（EscapeHatchMissing → 禁用），
        // 因此托盘/热键建好之后必须重算一次可执行性。
        _settings.Refresh();
    }

    private bool PresentController()
    {
        if (!IsLoaded) return false;
        if (EnableDesktop && CanPark)
        {
            if (!_desktopReady || _desktop?.Present(null) != true) return false;
            if (!_desktopParked) ParkPanel();
            return true;
        }
        ShowMainWindow();
        return true;
    }

    private void ShowMainWindow()
    {
        _desktopParked = false;
        if (EnableDesktop)
        {
            Opacity = 1;
            IsHitTestVisible = true;
            ShowInTaskbar = true;
        }
        Show();
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        NativeUi.SetWindowPos(
            hwnd,
            IntPtr.Zero,
            0,
            0,
            0,
            0,
            NativeUi.SwpShowWindow | NativeUi.SwpNoMove | NativeUi.SwpNoSize | NativeUi.SwpNoZOrder);
        WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>
    /// 最近一次 <see cref="ApplyChromeVisibility"/> 的决策（主窗口侧）。
    /// </summary>
    /// <remarks>
    /// <b>为什么用例读这个而不是 <c>IsVisible</c></b>：无头用例里的窗口从未 <c>Show()</c>
    /// （那会真建 HWND 并触发 <c>Loaded</c> 的整套启动编排，见 NavigationTests 的同一条约定），
    /// <c>IsVisible</c> 恒为 false，无法区分"策略要求显示"与"策略要求隐藏"。
    /// 这里记录的是<b>策略落到主窗口这一次决策的结果</b>，与真正执行 Hide/Show 的是同一个值。
    /// </remarks>
    internal bool ChromeShowsMainWindow { get; private set; }

    /// <summary>最近一次 <see cref="ApplyChromeVisibility"/> 的决策（悬浮框侧，理由同上）。</summary>
    internal bool ChromeShowsFloatingWidget { get; private set; }

    /// <summary>
    /// 按"生效拓扑 + 悬浮框开关"决定主窗口与悬浮框的可见性（M13-C 决策表）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>提交期必须整段跳过</b>：覆盖层（<c>Rollback</c>）是主窗口内部的元素。拓扑刚切、15 s 倒计时
    /// 刚开始的那一刻把主窗口藏起来，用户就看不见「保持」——倒计时到点必然自动回滚，
    /// 功能退化成"什么都做不了"。因此 <see cref="SettingsViewModel.IsTopologyCommitPending"/> 与
    /// <c>_overlayBusy</c> 任一成立时直接返回，<b>不记录也不动作</b>。
    /// </para>
    /// <para>
    /// <b>调用点必须落在覆盖层结算之后</b>：<c>OnOverlayKeep</c> / <c>OnOverlayRestore</c> 在
    /// <c>finally</c> 里 <see cref="EndOverlayFlow"/>，隐藏/显示的调用在 <c>finally</c> 之后——
    /// 放在流程内部会被上面那道闸吞掉，ExternalOnly 下主窗口就再也不消失了。
    /// </para>
    /// <para>
    /// <b>恢复路径</b>：仅外接 + 开关关闭时主窗口必须留着。否则用户既看不到主窗口、也没有悬浮框，
    /// 只能去 Win11 的托盘溢出区里翻——那不是入口，是寻宝。
    /// </para>
    /// </remarks>
    internal void ApplyChromeVisibility()
    {
        if (EnableDesktop || (_desktopParked && CanPark)) return;
        // 离屏出图（uicap）不建第二个窗口：那批截图要的是"单窗口、尺寸可控"，多一个 Topmost 窗口
        // 会出现在同屏截图的边缘，且它的 HWND 会干扰壳层的尺寸测量。
        if (_uiCapture)
        {
            return;
        }

        // 提交期闸（SDS v1.1 修订 1）：必须在决策之前判，连"记录决策"也不做——
        // 这一拍的结果不是可见性结论，而是"现在不许动"。
        if (_settings.IsTopologyCommitPending || _overlayBusy)
        {
            return;
        }

        var decision = FloatingVisibilityPolicy.Decide(
            _settings.EffectiveTopology,
            _settings.FloatingWidgetEnabled,
            _shell.IsWindowed);
        ChromeShowsMainWindow = decision.ShowMainWindow;
        ChromeShowsFloatingWidget = decision.ShowFloatingWidget;

        // 无头用例（窗口从未 Show）：决策已经记录，真正建 HWND 的动作一律不做。
        if (!IsLoaded)
        {
            return;
        }

        if (decision.ShowMainWindow)
        {
            if (_chromeHidden || !IsVisible)
            {
                ShowMainWindow();
                _chromeHidden = false;

                // Show 之后必须重摆并重算缩放：藏起来期间的拓扑/DPI 变化不会自己落到窗口上，
                // 停在旧几何上就是"回来了但整块跑到已经不存在的屏"。
                _shell.Place();
                ApplyScale();
            }

            HideFloatingWidget();
            return;
        }

        ShowFloatingWidget();
        if (IsVisible)
        {
            Hide();
            _chromeHidden = true;
        }
    }

    private void ShowFloatingWidget()
    {
        // 懒创建：普通形态（扩展/仅内置）根本不需要这个 HWND。
        _widget ??= new FloatingWidget(_hub, _preferences, OnFloatingWidgetOpenMainWindow);
        if (!_widget.IsVisible)
        {
            _widget.Show();
        }
    }

    /// <summary>
    /// 悬浮框被点击（或按 Alt+F4）时展开主窗口。
    /// </summary>
    /// <remarks>
    /// <b>为什么要把 <c>_chromeHidden</c> 清掉</b>：用户显式点开等于"我现在要用主窗口"。
    /// 不清的话下一次结算会再 Show 一次（无害但会重复 <c>Place</c>/<c>ApplyScale</c>），
    /// 更重要的是状态会与屏幕上看到的不一致。回收时机交给下一次生效拓扑变化。
    /// </remarks>
    private void OnFloatingWidgetOpenMainWindow()
    {
        // 必须补 Place + ApplyScale（M13-C 审核阻断）：ExternalOnly 下点悬浮框是用户把主窗口
        // 叫回来的**唯一实际路径**，而 _chromeHidden 一旦在这里清零，策略分支就再也进不了
        // Show 分支的重摆逻辑——主窗口会停在隐藏前的旧几何/旧 DPI 上，然后再也不会被纠正。
        _shell.Place();
        ApplyScale();
        ShowMainWindow();
        _chromeHidden = false;
    }

    private void HideFloatingWidget()
    {
        if (_widget is { IsVisible: true })
        {
            _widget.Hide();
        }
    }

    private void OnEffectiveTopologyChanged(object? sender, EventArgs e) => ApplyChromeVisibility();

    private void OnFloatingWidgetEnabledChanged(object? sender, EventArgs e) => ApplyChromeVisibility();

    /// <summary>
    /// <c>WM_DISPLAYCHANGE</c>：壳层已经重摆，但设置状态还是旧的——必须重读一次，
    /// 让"生效拓扑变化"这条单一信号也走一遍（否则隐藏状态下插回内置屏，主窗口永远不回来）。
    /// </summary>
    private void OnShellDisplayChanged(object? sender, EventArgs e)
    {
        _settings.Refresh();
        RefreshTouchPlacement();
    }

    private void OnEscapeHatchRestored()
    {
        _shell.Place();
        ApplyScale();
        _settings.Refresh();
    }

    private void OnShellPlaced(object? sender, EventArgs e) => ApplyScale();

    private void OnLayoutChanged(object? sender, EventArgs e)
    {
        _shell.Place();
        ApplyScale();
    }

    /// <summary>
    /// 重算缩放形态（SDS §2.1/§2.8 行 1）：输入是窗口<b>物理</b>宽与 <c>GetDpiForWindow/96</c>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 公式只有一条：<c>renderScale = min(1, 物理宽/1920) / dpiScale</c>，根容器恒为 1920×1080，
    /// <c>LayoutTransform</c> 只在 <c>renderScale ≠ 1</c> 时挂。于是净比（设计单位 → 物理像素）
    /// = <c>renderScale × dpiScale = min(1, 物理宽/1920)</c>：100/125/150/200% 四档在 1920
    /// 物理宽下都是 1，物理尺寸一致。
    /// </para>
    /// <para>
    /// <b>降级横幅只看 <c>IsDegraded</c>（物理宽 &lt; 1920）</b>，不看 renderScale：
    /// 后者在 125%/150%/200% 档恒 &lt; 1，按它判会让三档常亮降级（U-03 的反面）。
    /// </para>
    /// </remarks>
    private void ApplyScale()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }


        if (!SessionEnvironment.TryGetDpiScale(_hwnd, out var dpiScale))
        {
            // 启动早期或句柄异常：这一拍不算缩放，状态条如实说明（不假装 1.0 是结论）。
            ScaleStatus.Text = "scale=— (GetDpiForWindow=0)";
            return;
        }

        // 全屏态（WindowStyle=None）窗口矩形 = 客户区，按 SDS #75.1 用窗口物理宽；
        // 窗口化排障态有标题栏/边框，用客户区，否则内容高会把状态条挤到客户区之外。
        var sized = _shell.IsWindowed
            ? SessionEnvironment.TryGetClientSize(_hwnd, out var width, out var height)
            : SessionEnvironment.TryGetPhysicalSize(_hwnd, out width, out height);

        if (!sized)
        {
            return;
        }

        // 窗口下限按 DPI 折算，不能写死 DIP（SDS §2.8 行 4）：
        // MinWidth 的单位是 DIP，写 1280 会在 200% 档（设计窗口仅 960 DIP）把窗口钳到
        // 1280 DIP = 2560 物理，renderScale 契约当场失效；250% 档（768 DIP）更会直接被撑出屏。
        // 实测：Window.MinWidth 连 SetWindowPos 都会被 WPF 钳，不只是改 Width。
        // 语义是"物理可用宽不低于 1280 px"，所以按 dpiScale 折算；uicap 请求的尺寸同样受此保护。
        MinWidth = 1280.0 / dpiScale;
        MinHeight = 720.0 / dpiScale;

        if (!_scale.TryApply(width, height, dpiScale))
        {
            return;
        }

        ScaleStatus.Text = _scale.Describe();

        // 降级徽章已按用户 2026-11-27 裁决从状态条移除；降级事实仍进诊断日志
        // （A-4 判据：IsDegraded = 物理宽 < 1920，不是 renderScale < 1——125/150/200%
        // 三档的 renderScale 恒 < 1 但净比是 1，物理尺寸与 100% 一致，不算降级）。
        if (_scale.IsDegraded)
        {
            UiLog.Write("scale.degraded", _scale.Describe());
        }

        // 传 renderScale + 净比，而不是"内容宽"：D1 之后内容坐标系恒为设计尺寸 1920×1080，
        // 把它当"当前可见宽"展示会让 125% 档显示 1536（可见宽），而设计坐标根本没变。
        _settings.SetScaleInfo(_scale.Scale, _scale.NetScale, dpiScale);
    }

    /// <summary>
    /// 把一条结果写进状态条（D2：错误 10 s 后收成 <c>!</c>，普通消息 5 s 后清除）。
    /// </summary>
    /// <param name="code">显示码；<c>null</c> 或 <see cref="DisplayCode.Ok"/> 即"不是错误"。</param>
    /// <param name="text">一句话结论。</param>
    /// <remarks>
    /// <b>为什么错误与普通消息要分开</b>：普通消息（"已切换到窗口化"）看过就不需要了，
    /// 到期该消失；错误是用户必须读到的东西，到期消失等于"看漏了就没了"，
    /// 所以它收起成标记，随时可以调回来。判定只认"非空且非 Ok"，与状态条左侧那格同源，
    /// 避免"左侧标红、右侧却 5 秒就消失"的自相矛盾。
    /// <para>
    /// <b>部分回滚是第三档</b>（SDS §5.4）：<see cref="DisplayCode.PartialRestore"/> 同样要用户读到
    /// （10 s + 标记），但颜色给黄色——屏幕已经能看，只要位置没回去；给它红色会让人以为还得走逃生口。
    /// </para>
    /// </remarks>
    internal void Report(DisplayCode? code, string text)
    {
        // 三态（SDS §5.4）：Ok 绿 / PartialRestore 黄 / 其余红。
        // PartialRestore 走 Warn 而不是 Danger——屏幕已经能看，只有位置没回去，不该让人去找逃生口。
        // TouchRebindFailed 同走黄色（B1.5-d）：显示切换本身成功了，只是触控没绑回来——
        // 按失败（红）读会让人以为屏幕切换也失败了，而实际上他要做的只是去点一次「一键绑定」。
        var severity = code switch
        {
            null => StatusSeverity.Normal,
            DisplayCode.Ok => StatusSeverity.Normal,
            DisplayCode.PartialRestore or DisplayCode.TouchRebindFailed => StatusSeverity.Warn,
            _ => StatusSeverity.Danger,
        };

        // 状态条只说人话：枚举名是实现细节（证据框与操作日志里都有），不读给产品前端。
        // 这里不写 code!.Value：那条隐式不变量（"非 Normal 时 code 一定非空"）以后加一个调用点就会变成 NRE。
        _status.Report(
            severity,
            severity == StatusSeverity.Normal || code is null ? string.Empty : UiText.DescribeCode(code.Value),
            text);

        // 报错朗读（M15 §2）：只在 Danger 时出声。Warn 不读——PartialRestore/触控重绑是"能用"态，
        // 读了反而制造紧张（SDS §2 的裁定）；朗读失败在播放器内部静默，不影响状态条流程。
        if (severity == StatusSeverity.Danger)
        {
            SpeakReport(text);
        }
    }

    /// <summary>报错朗读的截断上限（字符）：一句话的结论就够，整段证据读出去既慢又听不出重点。</summary>
    private const int MaxReportSpeechChars = 48;

    /// <summary>Danger 报错的哔啵啵朗读（M15 §2）。</summary>
    /// <remarks>
    /// <b>为什么开关实时读偏好而不是构造时缓存</b>：设置页的开关改完必须立刻生效，
    /// 缓存会让"刚关掉还在读"（下一次 5 s 复核也不会回读——朗读不走那个节拍）。
    /// 偏好读盘很便宜，而报错本身是罕见事件，这条路径不在乎多一次文件读。
    /// </remarks>
    private void SpeakReport(string text)
    {
        if (!_preferences.ReadBibiBoboSpeech())
        {
            return;
        }

        BibiSpeak(text.Length <= MaxReportSpeechChars ? text : text[..MaxReportSpeechChars]);
    }

    /// <summary>
    /// 按"这一帧里哪些读数过期了"写诊断日志（D3 的日志半边；黄点 UI 已按用户 2026-11-27
    /// 裁决从状态条移除）。
    /// </summary>
    /// <param name="staleIds">过期读数 id（来自 <see cref="SensorSnapshot.StaleIds"/>）。</param>
    /// <remarks>
    /// <b>为什么日志只在这里去重</b>：1 s 节拍会把同一条重复写满磁盘；
    /// "这一帧的过期集合"没变就不写。id（<c>cpu.temperature.package</c> 之类）是排障信息，
    /// 进诊断日志（<see cref="UiLog"/>）而不是用户界面。
    /// </remarks>
    internal void ApplyStaleIds(IReadOnlyList<string> staleIds)
    {
        ArgumentNullException.ThrowIfNull(staleIds);

        // 只在"这一帧的过期集合"真的变了时记一次日志：1 s 节拍会把同一条重复写满磁盘。
        var detail = string.Join("、", staleIds);
        if (!string.Equals(detail, _lastStaleDetail, StringComparison.Ordinal))
        {
            _lastStaleDetail = detail;
            UiLog.Write("status.stale", "超过 " + (int)StaleThreshold.TotalSeconds + " s 未更新的读数："
                + staleIds.Count + " 项 · " + detail);
        }
    }

    /// <summary>每拍按当前时刻重算一次过期判定（帧不变，时间在走）。</summary>
    private void UpdateStaleIndicator() =>
        ApplyStaleIds(_lastSnapshot?.StaleIds(DateTimeOffset.UtcNow, StaleThreshold) ?? Array.Empty<string>());

    /// <summary>
    /// 诊断报告的事实清单：只放"排障需要的状态"，不放用户名/路径/窗口标题等隐私数据。
    /// </summary>
    /// <remarks>
    /// 读数取自当前帧（可能过期），报告里带"数据过期"标记由 <c>UiLog</c> 的时序体现；
    /// 曲线点集整段写出来——"用户设了什么"是曲线类问题唯一的现场。
    /// </remarks>
    private IReadOnlyList<KeyValuePair<string, string>> BuildDiagnosticFacts()
    {
        using var frozen = new OverviewViewModel(_ui.Sensors, localizer: LocalizerHost.Current);
        if (_lastSnapshot is { } snapshot)
            frozen.Apply(UiReadResult<SensorSnapshot>.Ok(snapshot));
        var channel = App.DiagnosticChannel;
        var facts = new List<KeyValuePair<string, string>>
        {
            new("当前页面", _currentPageKey),
            new("解析机型 / CPU", _settings.MachineProfileSummary), // i18n:ignore 诊断报告字段
            new("机型配置来源", _settings.MachineProfileOriginText), // i18n:ignore 诊断报告字段
            new("IPC 已连接", channel?.IsConnected == true ? "是" : "否"), // i18n:ignore 诊断报告字段
            new("IPC 最近错误码", channel?.LastFailureCode ?? "无"), // i18n:ignore 诊断报告字段
            new("IPC 最近错误", channel?.LastFailure ?? "无"), // i18n:ignore 诊断报告字段
            new("CPU 温度", frozen.CpuTemperatureHeroText),
            new("CPU 功率", frozen.CpuPowerText),
            new("CPU 占用", frozen.CpuLoadText),
            new("内存占用", frozen.MemoryUsedText),
            // 双路分开记（B1）：只写第一路时，第二路停转在报告里完全看不见。
            // 用纯数字版而不是带单位的读数：它的无值文案是 `--` 而不是"读取中…"，
            // 写进静态报告就永远是那句话，事后读报告的人分不清"当时没读到"与"生成报告时没读到"。
            new("CPU 风扇转速", frozen.CpuFanRpmText),
            new("SSD 风扇转速", frozen.SsdFanRpmText),
            new("风扇状态", _fan.StatusText),
            new("风扇模式", _fan.ModeText),
            new("风扇反馈", _fan.FeedbackText),
            new("风扇可用", _fan.IsAvailable ? "是" : "否"),
            new("曲线点数", _fan.CurvePoints.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            // 功率取"最近一次动作的结论"而不是状态槽文案（B3a / U-49）：状态槽会随连接态变
            // （断连时它只说"服务未连接"），排障要的却是上一次动作到底怎么了。
            new("功率最近动作", _power.LastActionResultText),
            new("功率档位命中", DescribePowerTier()),
        };

        for (int i = 0; i < _fan.CurvePoints.Count; i++)
        {
            var point = _fan.CurvePoints[i];
            facts.Add(new KeyValuePair<string, string>(
                "曲线点 " + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                point.TempC.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) + " " + Units.Celsius + " / "
                + point.DutyPercent.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) + " %"));
        }

        return facts;
    }

    private string DescribePowerTier()
    {
        if (_power.IsPerformanceActive)
        {
            return "性能";
        }

        if (_power.IsBalancedActive)
        {
            return "平衡";
        }

        return _power.IsQuietActive ? "安静" : "未判定";
    }

    /// <summary>
    /// 拓扑/分辨率切换成功后的 UI 序列：迁移窗口 → 显示覆盖层 → 复核可见性 → 开始 15 s 计时。
    /// </summary>
    private async void OnTopologyChanged(object? sender, TopologyChangeEventArgs e)
    {
        try
        {
            await EnterCommitFlowAsync(e.Result, e.PendingKind);
        }
        catch (Exception ex)
        {
            Report(DisplayCode.PlatformUnavailable,
                LocalizedText.Format("S.Display.SwitchIncomplete", ("detail", UiText.Sanitize(ex.Message))));
        }
    }

    /// <summary>
    /// 覆盖层文案的字典键（B3b-1 参数化）。
    /// </summary>
    /// <param name="kind">pending 类型。</param>
    /// <returns>标题键、副标题键、保持按钮键。</returns>
    /// <remarks>
    /// <b>为什么把键的选择提成静态方法</b>：拓扑与分辨率各一套文案，取错一套的后果是
    /// "用户以为整块桌面被换掉了"或反之。把它做成纯函数，用例可以逐值钉住，
    /// 不必构造窗口/覆盖层；壳层只负责取字典值。
    /// </remarks>
    internal static (string TitleKey, string SubtitleKey, string KeepKey) OverlayTextKeys(PendingKind kind) =>
        kind == PendingKind.Mode
            ? ("S.Settings.Overlay.Resolution.Title", "S.Settings.Overlay.Resolution.Subtitle", "S.Settings.Overlay.Keep")
            : ("S.Settings.Overlay.Topology.Title", "S.Settings.Overlay.Topology.Subtitle", "S.Settings.Overlay.Keep");

    /// <summary>
    /// 超时/「立即恢复」该走哪条回滚入口（B3b-1）。
    /// </summary>
    /// <param name="kind">pending 类型。</param>
    /// <returns>模式 pending → 只还原分辨率；其余 → 整套快照。</returns>
    /// <remarks>
    /// <b>为什么这里不能一律 RestoreLastConfigAsync</b>：分辨率 pending 只动了某块屏的模式，
    /// 用整套快照回滚会把用户刚摆好的拓扑/位置/触控一起拆掉——他只是没在 15 s 内点「保持」。
    /// </remarks>
    internal static bool RestoreModeOnly(PendingKind kind) => kind == PendingKind.Mode;

    /// <summary>
    /// 进入一次覆盖层结算（提交/保持/恢复三条路径共用的闸门，N13）。
    /// </summary>
    /// <returns><c>true</c> = 拿到闸门，调用方必须在 <c>finally</c> 里 <see cref="EndOverlayFlow"/>。</returns>
    /// <remarks>
    /// <b>为什么必须有闸</b>：提交路径与「保持 / 立即恢复」并发进来时，两条路都会写
    /// <c>HasUncommittedChange</c>、都会结算 pending；后一条用的是前一条改过的状态，
    /// 于是回滚可能按错的快照执行——一次 15 s 内的双重点击就能把用户刚摆好的布局换成别的。
    /// </remarks>
    internal bool TryBeginOverlayFlow()
    {
        if (_overlayBusy)
        {
            return false;
        }

        _overlayBusy = true;
        return true;
    }

    /// <summary>释放 <see cref="TryBeginOverlayFlow"/> 拿到的闸门。</summary>
    internal void EndOverlayFlow() => _overlayBusy = false;

    /// <summary>
    /// 字段里记的 pending 种类（诊断/用例用）。
    /// </summary>
    /// <remarks>
    /// 暴露的是"字段此刻是什么"而不是某个方法的返回值：M1 要钉住的恰是<b>闸被拒之后字段有没有更新</b>，
    /// 而那条分支没有任何可观察的外部副作用（不弹层、不记状态条）。
    /// </remarks>
    internal PendingKind OverlayPendingKind => _overlayPendingKind;

    /// <summary>
    /// 进入一次拓扑/分辨率提交的结算流程（迁移窗口 → 覆盖层 → 15 s 倒计时）。
    /// </summary>
    /// <param name="result">切换结果（决定状态条与覆盖层正文）。</param>
    /// <param name="kind">本次 pending 的种类（决定覆盖层文案与回滚入口）。</param>
    /// <remarks>
    /// <c>internal</c> 而不是 <c>private</c>：闸被拒的那条分支只在"两次提交真并发"时出现，
    /// 而窗口用例没有并发时序可编排。用例直接把闸拿在手里再调一次本方法，走的是同一条产品路径。
    /// </remarks>
    internal async Task EnterCommitFlowAsync(DisplayOperationResult result, PendingKind kind)
    {
        if (!TryBeginOverlayFlow())
        {
            // 闸被拒：这一次结算不该发生（flow#1 还在跑），但它仍然是"服务端当下 pending 是哪一类"
            // 的最新已知事实。不写进字段的话，字段会停在上一类 pending 上——flow#1 超时回滚时
            // 按旧 kind 选入口，本该只还原分辨率的场景会去拆整套快照。
            // flow#1 内部已全部改用它的局部值，这里改字段不会污染那一次结算。
            _overlayPendingKind = kind;
            return;
        }

        // 快照到局部并在本流程内只用局部值：下面的 await 期间字段可能被别的入口改写，
        // 而"这一次要结算的是哪一类 pending"必须始终是进入时的那一份。
        var pendingKind = kind;
        _overlayPendingKind = pendingKind;

        try
        {
            if (!_shell.MigrateToActiveDisplay())
            {
                await RestoreNowAsync(
                    LocalizedText.Format("S.Display.MigrateFailed", ("reason", UiText.DescribeCode(result.Code))),
                    pendingKind);
                return;
            }

            ApplyScale();

            // 先显示、再复核：IsVisible 与 PointToScreen 都要求已经布局完成。
            var texts = OverlayTextKeys(pendingKind);
            var localizer = LocalizerHost.Current;
            Rollback.Present(
                result.Message,
                localizer.Get(texts.TitleKey),
                localizer.Get(texts.SubtitleKey),
                localizer.Get(texts.KeepKey));
            UpdateLayout();

            if (!_shell.IsVisibleOnActiveDisplay(Rollback))
            {
                Rollback.Dismiss();
                await RestoreNowAsync(
                    LocalizedText.Format("S.Display.OverlayOffscreenRollback"),
                    pendingKind);
                return;
            }

            // 到这里才允许计时：窗口已在剩余活动屏、覆盖层整块落在活动屏内。
            _shell.HasUncommittedChange = true;
            // B1.5-d：倒计时期间位置编辑窗口的「应用」必须禁用（pending 还挂着，二次 apply-layout
            // 会把未确认的拓扑又改一遍）。结算点在 OnOverlayKeep / OnOverlayRestore。
            // B3b-2：同一个标志同时挡住「显示器开关 / 应用 / 设为 1920×1080」（pending 只有一份）。
            _settings.IsTopologyCommitPending = true;
            Rollback.StartCountdown(TimeSpan.FromSeconds(RollbackSeconds));
            Report(result.Code, LocalizedText.Format("S.Display.KeepWindowHint", ("detail", UiText.Sanitize(result.Message))));
            _settings.Refresh();
        }
        finally
        {
            EndOverlayFlow();
        }
    }

    private async void OnOverlayKeep(object? sender, EventArgs e)
    {
        if (!TryBeginOverlayFlow())
        {
            return;
        }

        try
        {
            Rollback.StopCountdown();

            // 「保持」两条路径同一个动作：把 pending 标成 committed（拓扑/模式都走 commit-pending）。
            var result = await _service.CommitPendingAsync();
            if (!result.Ok)
            {
                // 提交失败不能就这么停在这里：pending 还在，而倒计时已经停了。
                // 直接回滚，让用户回到一个确定的、可用的形态上。
                Rollback.Dismiss();
                await RestoreNowAsync(
                    LocalizedText.Format("S.Display.CommitFailed", ("reason", UiText.DescribeCode(result.Code))),
                    _overlayPendingKind);
                return;
            }

            var topology = _service.GetState().Topology;
            if (_settings.CanUsePanel && topology is (TopologyKind.ExternalOnly or TopologyKind.Extended or TopologyKind.InternalOnly))
                DesktopPreferences.PanelOff = topology == TopologyKind.ExternalOnly;
            _shell.HasUncommittedChange = false;
            _settings.IsTopologyCommitPending = false;
            Rollback.Dismiss();
            Report(result.Code, result.Message);
            _settings.Refresh();
        }
        catch (Exception ex)
        {
            Report(DisplayCode.PlatformUnavailable,
                LocalizedText.Format("S.Display.CommitException", ("detail", UiText.Sanitize(ex.Message))));
        }
        finally
        {
            EndOverlayFlow();
        }

        // 结算完成（pending 与 _overlayBusy 都已清零）之后才允许动窗口：
        // 放在 finally 之前会被 ApplyChromeVisibility 自己的提交期闸吞掉（SDS v1.1 修订 1/3）。
        ApplyChromeVisibility();
    }

    private async void OnOverlayRestore(object? sender, EventArgs e)
    {
        if (!TryBeginOverlayFlow())
        {
            return;
        }

        try
        {
            // 状态条上的这句要如实说"退回去的是什么"（B3b-1）：拓扑退回整套配置，模式只退回分辨率。
            var reasonKey = RestoreModeOnly(_overlayPendingKind)
                ? "S.Settings.Overlay.RestoreReason.Mode"
                : "S.Settings.Overlay.RestoreReason.Topology";
            await RestoreNowAsync(LocalizerHost.Current.Get(reasonKey), _overlayPendingKind);
        }
        catch (Exception ex)
        {
            Report(DisplayCode.PlatformUnavailable,
                LocalizedText.Format("S.Display.RestoreException", ("detail", UiText.Sanitize(ex.Message))));
        }
        finally
        {
            EndOverlayFlow();
        }

        // 回滚也是一次结算：ExternalOnly → 扩展之后，主窗口要回来、悬浮框要收起
        // （放在 finally 之后，理由同 OnOverlayKeep）。
        ApplyChromeVisibility();
    }

    /// <summary>
    /// 结算失败/超时的回滚：停倒计时、收起覆盖层，按 <paramref name="kind"/> 选回滚入口。
    /// </summary>
    /// <param name="reason">进状态条的原因（要说清"退回去的是什么"）。</param>
    /// <param name="kind">本次要结算的 pending 种类。</param>
    /// <remarks>
    /// <b>为什么 kind 必须由调用方传进来</b>：本方法跨 <c>await</c>，而字段
    /// <c>_overlayPendingKind</c> 在等待期间可能被另一个入口（比如被闸挡下、只回写了字段的那次提交）
    /// 改写。提交流程自己已经只用局部值，若这里再读字段，同一次结算的前半段与后半段就会按两种
    /// 不同的 pending 走——本该只还原分辨率，却拆掉整套快照。
    /// </remarks>
    private async Task RestoreNowAsync(string reason, PendingKind kind)
    {
        Rollback.StopCountdown();
        Rollback.Dismiss();
        _shell.HasUncommittedChange = false;
        // 回滚（手动「立即恢复」或倒计时超时）结算了 pending：编辑窗口的「应用」恢复可用。
        _settings.IsTopologyCommitPending = false;

        // 两条回滚路径（B3b-1）：模式 pending 只还原那块屏的分辨率；拓扑 pending 还原整套快照。
        // 用错入口的代价不对称——模式变更套整套快照会拆掉用户没动过的布局。
        var result = RestoreModeOnly(kind)
            ? await _service.RestorePendingModeAsync()
            : await _service.RestoreLastConfigAsync();
        Report(result.Code, reason + " → " + UiText.Sanitize(result.Message));

        _shell.Place();
        ApplyScale();
        _settings.Refresh();
    }

    /// <summary>
    /// 单实例投递：第二个实例带 <c>--windowed</c> 启动时，让本实例切成窗口化（SDS #73.5）。
    /// </summary>
    private IntPtr OnWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != NativeUi.WmCopyData)
        {
            return IntPtr.Zero;
        }

        var data = Marshal.PtrToStructure<NativeUi.CopyDataStruct>(lParam);
        if (data.DwData.ToInt64() != WindowedCommandId)
        {
            return IntPtr.Zero;
        }

        if (EnableDesktop) PresentController();
        else
        {
            _shell.SwitchToWindowed();
            ApplyChromeVisibility();
            ShowMainWindow();
            ApplyScale();
        }
        handled = true;
        return IntPtr.Zero;
    }

    /// <summary>
    /// 「恢复上次显示配置」的可用性判据：快照文件是否存在。
    /// </summary>
    /// <remarks>
    /// <b>为什么不问服务</b>：<c>DisplaySessionService</c> 没有暴露"有没有备份"的只读查询，
    /// 而 UI <b>不得</b>直接调 <c>IDisplayPlatform</c>（SDS #72.1）。
    /// 这里是纯粹的文件存在性检查（不读内容、不改状态），因此不越过那条边界。
    /// </remarks>
    private static bool BackupFileExists()
    {
        var files = new DisplayStateFiles(DisplayStateFiles.DefaultDirectory);
        return File.Exists(files.BackupPath);
    }

    /// <summary>
    /// 机型检测串：CPU 标识 + 已拿到的 GPU 适配器名（机型接口预留）。
    /// </summary>
    /// <returns>拼好的检测串；一个来源都没有时返回 <c>null</c>（「机型」一行按自动显示）。</returns>
    /// <remarks>
    /// <para>
    /// <b>为什么用 <c>PROCESSOR_IDENTIFIER</c> 而不是 WMI</b>：WMI 查询要开 COM、可能在缺省权限下
    /// 卡住，而设置页只是显示一行只读信息；环境变量是进程启动时就有的，零成本。
    /// </para>
    /// <para>
    /// <b>为什么 GPU 名要现取而不是从 <see cref="_gpu"/> 缓存一份</b>：适配器列表随第一帧读数到达，
    /// 本方法由设置页在需要时调用（<see cref="SettingsViewModel.MachineModelText"/>），
    /// 现取才能拿到"此刻已经读到的那一帧"。
    /// </para>
    /// </remarks>
    private static readonly Lazy<string?> ProcessorName = new(ReadProcessorName);

    private static readonly Lazy<string?> ProductName = new(ReadProductName);

    private static string? ReadProductName()
    {
        try
        {
            using var bios = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            foreach (string key in new[] { "SystemProductName", "BaseBoardProduct", "SystemFamily" })
                if (bios?.GetValue(key) is string name && MachineCatalog.Devices.Detect(name + " " + ProcessorName.Value) != MachineCatalog.TokenAuto)
                    return name;
        }
        catch (Exception ex) { UiLog.Write("device", ex.GetType().Name); }
        return null;
    }

    private string? DetectedMachineName()
    {
        // 2026-12-03：PROCESSOR_IDENTIFIER 只有 "AMD64 Family 25 Model 116 Stepping 1"，
        // 不含 8945HS 这类营销名 → MachineCatalog.DetectCpu 永远匹配不到，关于页显示"未识别"。
        // 优先取注册表 ProcessorNameString，回退到 Win32_Processor.Name（诊断报告 DiagnosticSnapshot 已在用同一来源）。
        var product = ProductName.Value;
        var cpu = ProcessorName.Value;
        var gpu = _gpu is null
            ? null
            : string.Join(' ', _gpu.Adapters.Select(adapter => adapter.Name));

        var combined = string.Join(' ', new[] { product, cpu, gpu }.Where(part => !string.IsNullOrWhiteSpace(part)));
        return combined.Length == 0 ? null : combined;
    }

    /// <summary>读取启动时登记的 CPU 名称，缺失时才查 WMI。选择机型不依赖管理服务权限。</summary>
    private static string? ReadProcessorName()
    {
        try
        {
            using var cpu = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (cpu?.GetValue("ProcessorNameString") is string text && !string.IsNullOrWhiteSpace(text))
                return text.Trim();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            UiLog.Write("device", ex.GetType().Name);
        }
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(
                "SELECT Name FROM Win32_Processor");
            searcher.Options.Timeout = TimeSpan.FromSeconds(2);
            using var rows = searcher.Get();
            foreach (System.Management.ManagementObject item in rows)
            using (item)
            {
                var name = item["Name"] as string;
                if (!string.IsNullOrWhiteSpace(name))
                {
                    return name.Trim();
                }
            }
        }
        catch (Exception ex) when (ex is System.Management.ManagementException
                                       or UnauthorizedAccessException
                                       or InvalidOperationException or PlatformNotSupportedException or System.Runtime.InteropServices.COMException)
        {
            // WMI 不可用（权限/服务未起）时回退环境变量，不阻断 UI。
        }

        return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
    }
}
