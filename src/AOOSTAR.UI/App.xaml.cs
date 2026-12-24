using System.ComponentModel;
#if DEBUG
using XamlMcp.Wpf;
#endif
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using AOOSTAR.Application.Display;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Devices;
using AOOSTAR.Infrastructure.Display;
using AOOSTAR.UI.Services;
using AOOSTAR.UI.Services.Diagnostics;
using AOOSTAR.UI.Services.Ipc;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI;

/// <summary>
/// 应用入口：单实例（按会话）+ 命令行 <c>--windowed</c> + 组装。
/// </summary>
/// <remarks>
/// <para>
/// 基类显式写成 <c>System.Windows.Application</c>：<c>AOOSTAR.UI</c> 的项目引用里有了
/// <c>AOOSTAR.Application</c> 之后，在本命名空间内裸写 <c>Application</c> 会先命中
/// <b>命名空间</b> <c>AOOSTAR.Application</c>（CS0118）。
/// </para>
/// <para>
/// <b>为什么不用 <c>StartupUri</c></b>：启动顺序有硬约束（SDS §6.6）——
/// 单实例 → 残留 pending → 目标屏解析 → 摆放 → 缩放。交给 XAML 自动建窗就没法在
/// "Show 之前"插入这些步骤，而残留 pending 必须在用户看见第一帧之前处理掉。
/// </para>
/// <para>
/// <b>显示/触控的平台实现在这里注入一次</b>：UI 其余部分只认
/// <see cref="DisplaySessionService"/>（SDS #72.1）。<c>isRemoteSession</c> 传委托而不是
/// <c>bool</c>：RDP 可以在运行期连入/断开，构造期取一次会把之后所有判定钉在错误的一侧。
/// </para>
/// </remarks>
public partial class App : System.Windows.Application
{
    /// <summary>兼容已有快捷方式，普通启动和窗口化启动均打开 Rust 桌面。</summary>
    internal static bool ReadOnly { get; private set; }

    private static bool RelaunchForControl(bool windowed)
    {
        using var token = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (new System.Security.Principal.WindowsPrincipal(token).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            return false;

        ReadOnly = true;
        var exe = Environment.ProcessPath;
        if (exe is null || !string.Equals(Path.GetFileName(exe), "AOOSTARController.UI.exe", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            using var elevated = Process.Start(new ProcessStartInfo(exe)
            {
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = true, Verb = "runas", Arguments = windowed ? WindowedArgument : string.Empty
            });
            return elevated != null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            UiLog.Write("startup.readonly", ex.GetType().Name);
            return false;
        }
    }

    public const string WindowedArgument = "--windowed";

#if !AOOSTAR_SHIPPING
    /// <summary>
    /// 验收/排障开关：<c>selftest=&lt;json 路径&gt;</c>（见 <see cref="SelfTest"/>）。
    /// </summary>
    /// <remarks>
    /// <b>刻意不用 <c>--selftest</c></b>：<c>UiHarness</c> 的选项解析把"值以 <c>--</c> 开头"
    /// 一律当作下一个选项（<c>Program.cs:288</c>），传 <c>--selftest xxx</code> 会得到空参数、
    /// UI 变成普通全屏启动且永不退出——这在 370 上实际发生过。无 <c>--</c> 前缀的值绕开该解析器。
    /// </remarks>
    public const string SelfTestPrefix = "selftest=";

    /// <summary>
    /// 联调开关：<c>ipcprobe=&lt;json 路径&gt;</c>（见 <see cref="IpcProbe"/>）。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="SelfTestPrefix"/> 同理不用 <c>--</c> 前缀（<c>UiHarness</c> 的选项解析规则）。
    /// </remarks>
    public const string IpcProbePrefix = "ipcprobe=";
#endif

    /// <summary>
    /// 安装器自检开关：<c>handshake=&lt;json 路径&gt;</c>（见 <see cref="HandshakeProbe"/>）。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="SelfTestPrefix"/> 同理不用 <c>--</c> 前缀（<c>UiHarness</c> 的选项解析规则）。
    /// 它是安装期唯一的协议级判据：只连一次、读一次，绝不写硬件。
    /// </remarks>
    public const string HandshakePrefix = "handshake=";

#if !AOOSTAR_SHIPPING
    /// <summary>
    /// 排版自查开关：<c>uicap=&lt;目录&gt;</c> —— 逐页离屏渲染成 PNG 后退出。
    /// </summary>
    /// <remarks>
    /// 与 selftest / ipcprobe 同一套"值不带 -- 前缀"的约定。它只读渲染结果、不改任何状态，
    /// 也不连服务（服务未就绪时正好能拍到"无数据"态，这本身就是需要核查的一页）。
    /// </remarks>
    public const string UiCapturePrefix = "uicap=";

    /// <summary>
    /// 排版自查的渲染尺寸：<c>uicapsize=1920x1080</c>（<b>物理像素</b>）。不指定则用整屏。
    /// </summary>
    /// <remarks>
    /// <b>单位是物理像素，不是 DIP</b>（SDS §2.8 行 4）：出图的价值在于"同一元素在
    /// 100/125/150/200% 四档的像素宽度一致"，所以口径必须钉在物理像素上。
    /// 写进 <c>Window.Width</c> 时由 <see cref="MainWindow.CaptureAllPagesAsync"/>
    /// 除以 dpi（<c>Width = W / dpiScale</c>）。
    /// </remarks>
    public const string UiCaptureSizePrefix = "uicapsize=";

    /// <summary>排版自查的语言覆盖：<c>uicaplang=ja</c> 等（只与 uicap 同用，见 3.2 验收链）。</summary>
    public const string UiCaptureLanguagePrefix = "uicaplang=";
#endif

    private Mutex? _singleInstance;
    private MainWindow? _window;
    private AgentIpcClient? _ipc;
    private bool _errorHooksInstalled;

    internal static AgentIpcClient? DiagnosticChannel => (global::System.Windows.Application.Current as App)?._ipc;

    public App() => InstallGlobalErrorHooks();

    /// <summary>
    /// 主窗口标题（用 <c>global::</c> 限定：在本类里裸写 <c>MainWindow</c> 会先命中
    /// <c>Application.MainWindow</c> 这个<b>属性</b>，而不是同名的窗口类型）。
    /// </summary>
    private static readonly string WindowTitle = global::AOOSTAR.UI.MainWindow.WindowTitle;

    /// <summary>第二个实例投递的"切窗口化"命令标识。</summary>
    private static readonly long WindowedCommandId = global::AOOSTAR.UI.MainWindow.WindowedCommandId;

    /// <summary>
    /// 安装器写入的机器级默认语言（HKLM\SOFTWARE\AOOSTARController\InstallLanguage）。
    /// 读不到/权限不足返回 null——绝不阻断启动，也不覆盖用户显式选择。
    /// </summary>
    private static string? ReadInstallerLanguage()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\AOOSTARController", writable: false);
            return key?.GetValue("InstallLanguage") as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException
                                       or UnauthorizedAccessException
                                       or InvalidOperationException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

#if DEBUG
        // XamlMcp 运行时检查（仅 Debug 构建挂载；[Conditional("DEBUG")] 也会把库调用剥离）。
        // 开发机用法：设置 XAML_MCP=1 后启动，MCP 客户端 attach 即可检查可视化树。
        if (Environment.GetEnvironmentVariable("XAML_MCP") == "1")
        {
            this.AttachXamlMcp();
        }
#endif

        // 界面语言必须在**建窗之前**定下来（B0-3 / U-63）：XAML 解析期就会求值
        // {ui:LocalizedText}，晚一步用户会先看到一帧中文再跳成英文。
        // 优先级链：ui-prefs.language → 安装器 InstallLanguage → 系统 UI 语言（仅当认识）→ zh-Hans，
        // 判定与支持清单都在 LocalizationLanguage 里（纯逻辑，有用例逐分支钉住）。
        string? captureLanguage = null;
#if !AOOSTAR_SHIPPING
        var uiCaptureDirectory = ReadPrefixedValue(e.Args, UiCapturePrefix);
        if (uiCaptureDirectory is not null)
            captureLanguage = LocalizationLanguage.FromRaw(ReadPrefixedValue(e.Args, UiCaptureLanguagePrefix));
#endif
        LocalizerHost.Initialize(captureLanguage ?? LocalizationLanguage.Resolve(
            new JsonFileUiPreferencesStore().ReadLanguage(),
            ReadInstallerLanguage(),
            CultureInfo.CurrentUICulture));

        DesktopPreferences.Initialize();
        var windowed = HasArgument(e.Args, WindowedArgument);

#if !AOOSTAR_SHIPPING
        var selfTestPath = ReadPrefixedValue(e.Args, SelfTestPrefix);
        var ipcProbePath = ReadPrefixedValue(e.Args, IpcProbePrefix);
        var uiCaptureSize = ReadPrefixedValue(e.Args, UiCaptureSizePrefix);
#endif
        var handshakePath = ReadPrefixedValue(e.Args, HandshakePrefix);
        // 【安装器自检】handshake=<json 路径>：只读握手探针，跑完写 JSON 后退出（M12-A）。
        // 为什么插在**单实例检查之前**：探针只读 IPC，不建窗口、不碰显示配置，可以和用户正在跑的
        // UI 并存；放在单实例之后就会被运行中的 UI 挡成"让位 exit 0"的假通过——安装器看到
        // 进程成功退出，却没有任何协议证据（第二轮审核 #6）。
        if (handshakePath is not null)
        {
            var handshakeClient = new AgentIpcClient();
            _ipc = handshakeClient;
            var handshakeOut = handshakePath;

            _ = Task.Run(async () =>
            {
                // 只做一次连接 + 握手：不调 Start()，否则会拉起后台重连循环，退出路径变成竞态。
                var code = await HandshakeProbe.RunAsync(
                    ct => handshakeClient.ConnectOnceAsync(ct),
                    () => handshakeClient.LastFailure,
                    handshakeClient,
                    handshakeOut,
                    () => handshakeClient.LastFailureCode).ConfigureAwait(false);

                // 退出码必须落到 Environment.ExitCode：WPF 生成的 Main 丢弃 Run() 的返回值，
                // 单纯 Shutdown(code) 不改变进程退出码（现有 ipcprobe 的 0/1 也一直是 0，别当判据）。
                // 安装器真正的判据是 JSON 内容，退出码只是第二道证据。
                Dispatcher.Invoke(() =>
                {
                    Environment.ExitCode = code;
                    Shutdown(code);
                });
            });
            return;
        }

        // 单实例"按会话"：Local\ 本身已按会话隔离，名字里再带会话号是为了让
        // 多会话机器上的诊断（process explorer 里看内核对象）一眼能分清是谁的。
        var mutexName = @"Local\AOOSTARController.UI.Single." + CurrentSessionId();

        // 只作探针、不持锁：Mutex 的所有权是线程亲和的，跨线程释放会抛；
        // 而本进程要判断的只是"名字是否已存在"，createdNew 就够了。
        if (HasArgument(e.Args, "--small-screen-off") || HasArgument(e.Args, "--small-screen-on"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            SwitchPanelAsync(mutexName, HasArgument(e.Args, "--small-screen-on"),
                HasArgument(e.Args, "--panel-owner-only"));
            return;
        }
#if !AOOSTAR_SHIPPING
        if (selfTestPath is null && ipcProbePath is null && uiCaptureDirectory is null)
#endif
        {
            if (InstancePresent(mutexName))
            {

                if (windowed) SecondInstanceRequest.TryRequestWindowed();
                else
                {
                    ShutdownMode = ShutdownMode.OnExplicitShutdown;
                    ActivateRunningAsync();
                    return;
                }
                Shutdown(0);
                return;
            }
            if (RelaunchForControl(windowed))
            {
                Shutdown(0);
                return;
            }
            if (ReadOnly)
                MessageBox.Show(LocalizedText.Format("S.Platform.ReadOnlyStartup"), WindowTitle, MessageBoxButton.OK, MessageBoxImage.Information);
        }
        _singleInstance = new Mutex(initiallyOwned: false, mutexName, out var createdNew);
        if (!createdNew)
        {
            // 第二个实例：带 --windowed 时把请求投给已在运行的那个并让它切成窗口化
            // （SDS #73.5），自己不建窗口；不带参数时直接退出，不抢焦点。
            if (windowed)
            {
                SecondInstanceRequest.TryRequestWindowed();
            }

            Shutdown(0);
            return;
        }

#if !AOOSTAR_SHIPPING
        // 【联调诊断】ipcprobe=<json 路径>：只跑 IPC 全链路探测后退出。与 selftest 一样放在
        // 单实例检查之后——显示配置只允许一个 UI 存在时才能动；但放在看门狗/显示平台装配
        // 之前——探测只需要 IPC，那些装配对它全是副作用（改拓扑、拉看门狗都可能干扰探测结果）。
        // 探测全程不建任何窗口（用户 2026-10-31 指示产品界面不暴露实现细节，这里连诊断窗口也不弹）。
        if (ipcProbePath is not null)
        {
            _ipc = new AgentIpcClient();
            _ = Task.Run(async () =>
            {
                bool ok;
                try
                {
                    ok = await IpcProbe.RunAsync(_ipc, ipcProbePath).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // RunAsync 内部已按步骤兜底，这里是防"骨架异常导致永不退出"的最后防线：
                    // 卡死一个无窗口进程比拿到一份缺项的 JSON 更难排查。
                    Debug.WriteLine("ipcprobe 失败：" + ex.GetType().Name + ": " + ex.Message);
                    ok = false;
                }

                // 退出必须回到 UI 线程（Application 的成员不是线程安全的）。
                Dispatcher.Invoke(() => Shutdown(ok ? 0 : 1));
            });
            return;
        }
#endif

        ShutdownMode = ShutdownMode.OnMainWindowClose;

        var log = new DisplayActionLog(Path.Combine(DisplayStateFiles.DefaultDirectory, "ui-actions.log"));

        // 【M6x #80.2】拉起第四个进程 AOOSTAR.DisplayWatchdog（同目录、同用户、同会话、不提权）。
        // 必须在平台实现之前：F3 的第一项事前拒绝就是"看门狗存活"，晚一拍拉起会让用户
        // 在启动后的第一秒里点 F3 拿到 WatchdogNotAlive。失败不阻断启动（见 WatchdogLauncher）。
        WatchdogLauncher.EnsureStarted(log);

        var platform = Win32DisplayPlatform.CreateDefault();
        var service = new DisplaySessionService(
            platform,
            log,
            TimeProvider.System,
            SessionEnvironment.IsRemoteSession);

        // 调试类元素（缩放诊断串/证据块/启动检查文案）只在 selftest 验收模式可见；
        // 普通启动的产品界面不暴露实现细节（用户 2026-10-31 指示），selftest 开关本身保留。
        //
        // 服务端 IPC（本批交付）：监控四页与风扇控制接真实数据。
        // 连接与重连由 AgentIpcClient 自己在后台跑（200/400/800/1600/3200 ms 退避，之后每 5 s），
        // 因此这里不等握手——服务晚于 UI 启动时，界面先显示"读不到"，连上后下一拍自动恢复。
        _ipc = new AgentIpcClient();
        _ipc.Disconnected += (_, e) => UiLog.Write("ipc", "连接断开：" + e.Reason);
        _ipc.Start();

        // 总览改单页分段后不再有"视图偏好"要记：界面不再写 ui-settings.json
        // （旧文件留着不影响任何行为，也不再去读它）。
        //
        // uicap 传 uiCapture:true → 窗口<b>不挂全屏壳</b>（SDS §2.8 行 4）。原因写在
        // MainWindow.OnLoadedAsync：壳的 2 s 自检会 Place() 把窗口摆回整屏物理矩形，
        // 200% 档就是 2560 px，拍到一半尺寸就变，跨页对比失效。
#if AOOSTAR_SHIPPING
        _window = new MainWindow(service, windowed, ui: UiDataSources.FromChannel(_ipc));
        _window.EnableDesktop = true;
#else
        _window = new MainWindow(service, windowed, isSelfTest: selfTestPath is not null,
            ui: UiDataSources.FromChannel(_ipc), uiCapture: uiCaptureDirectory is not null);
        _window.EnableDesktop = selfTestPath is null && uiCaptureDirectory is null;
#endif
        if (_window.EnableDesktop)
        {
            // Initialize the message pump without displaying a second desktop.
            _window.ShowActivated = false;
            _window.ShowInTaskbar = false;
            _window.Opacity = 0;
            _window.IsHitTestVisible = false;
        }
        MainWindow = _window;
        _window.Show();

#if !AOOSTAR_SHIPPING
        if (uiCaptureDirectory is not null)
        {
            // 抓完就退：这是一个"自检开关"，不是常驻模式。失败也要退出（否则无人值守会挂住进程）。
            _ = Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    var (captureWidth, captureHeight) = ParseSize(uiCaptureSize);
                    var count = await _window
                        .CaptureAllPagesAsync(uiCaptureDirectory, captureWidth, captureHeight)
                        .ConfigureAwait(true);
                    // 把实际尺寸一起报出来：尺寸与预期不符时，"排版没问题"的结论就是假的。
                    // 口径：DIP（ActualWidth）× dpi = 物理像素，也就是 PNG 的像素尺寸；
                    // 两个数都打，才能一眼看出"uicapsize 的物理口径有没有落地"。
                    var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(_window);
                    Console.WriteLine(
                        "uicap: " + count + " pages -> " + uiCaptureDirectory
                        + " window=" + (_window.ActualWidth * dpi.DpiScaleX).ToString("F0", System.Globalization.CultureInfo.InvariantCulture)
                        + "x" + (_window.ActualHeight * dpi.DpiScaleY).ToString("F0", System.Globalization.CultureInfo.InvariantCulture)
                        + "px dips=" + _window.ActualWidth.ToString("F0", System.Globalization.CultureInfo.InvariantCulture)
                        + "x" + _window.ActualHeight.ToString("F0", System.Globalization.CultureInfo.InvariantCulture)
                        + " dpi=" + dpi.DpiScaleX.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Console.WriteLine("uicap 失败：" + ex.GetType().Name + ": " + ex.Message);
                }
                finally
                {
                    Shutdown(0);
                }
            });
        }

        if (selfTestPath is not null)
        {
            // 不 await：让消息泵先跑起来（自检里要先等布局/DPI 落定，再量窗口）。
            _ = SelfTest.RunAsync(_window, selfTestPath);
        }
#endif
    }

    /// <inheritdoc />
    protected override void OnExit(ExitEventArgs e)
    {
        // 关闭客户端会断开管道（服务端随即释放该连接上的租约），并停掉重连循环。
        // 关窗流程里有 2 s 的显式交还（MainWindow），这里只做兜底。
        if (_ipc is not null)
        {
            try
            {
                _ipc.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // 退出路径上的任何异常都不该阻止进程结束（管道可能已被对端先关）。
                Debug.WriteLine("关闭 IPC 客户端失败：" + ex.Message);
            }

            _ipc = null;
        }

        _singleInstance?.Dispose();
        _singleInstance = null;
        DesktopPreferences.Stop();
        base.OnExit(e);
    }

    /// <summary>
    /// 拉起 <c>AOOSTARController.DisplayWatchdog.exe</c>（SDS §5.7 #80.2 的"首次安装由 UI 用现取的同 token 拉起"）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么由 UI 拉起、而不是服务或 SYSTEM 计划任务</b>：看门狗必须与 UI <b>同用户、同会话</b>
    /// 才能对同一份显示配置做兜底回滚（<c>SetDisplayConfig</c> 按会话生效）。服务跑在会话 0，
    /// 计划任务要 <c>WTSQueryUserToken</c> 才能进会话 1——那条路径在 <c>UiHarness</c> 里已被记录为
    /// 非交付态，且引入了"令牌形态与 UI 不同"这个未经验证的前提。SDS 明令不用 SYSTEM 计划任务。
    /// 由 UI <c>Process.Start</c> 出去的子进程天然继承 explorer 的 token 与会话，不需要任何特权 API。
    /// </para>
    /// <para>
    /// <b>为什么不阻断启动</b>：看门狗缺席意味着 F3 被前置拒绝（<c>WatchdogNotAlive</c>），
    /// 但 F1/F2 与诊断页照常可用；让整个程序起不来是拿"一个功能不可用"换"全部功能不可用"。
    /// 失败只落一行操作日志，下次启动继续重试（#80.2：连续 2 次失败才报，<b>不持久禁用</b>）。
    /// </para>
    /// <para>
    /// <b>为什么放到后台线程</b>：<c>Process.Start</c> 在杀软/EDR 挂钩下可能慢到几百毫秒，
    /// 而这里在 UI 线程的 <c>OnStartup</c> 里——用户看到的是"双击图标后黑屏更久"。
    /// </para>
    /// </remarks>
    private static class WatchdogLauncher
    {
        /// <summary>看门狗二进制名（与 <c>src/AOOSTAR.DisplayWatchdog</c> 的 AssemblyName 一致）。</summary>
        private const string FileName = "AOOSTARController.DisplayWatchdog.exe";

        /// <summary>操作日志里的动作名（与显示动作同格式：小写连字符）。</summary>
        private const string Action = "watchdog-launch";

        /// <summary>连续尝试次数（#80.2 的"连续 2 次失败才报"）。</summary>
        private const int Attempts = 2;

        /// <summary>两次尝试之间的间隔：给"刚被上一个实例杀掉的路径/杀软扫描"一点时间。</summary>
        private const int RetryDelayMs = 400;

        /// <summary>确保看门狗在跑（已在跑则什么都不做，不重复拉起）。</summary>
        internal static void EnsureStarted(DisplayActionLog log)
        {
            // 互斥体是"已经在跑"的唯一判据（与 DisplayWatchdogClient 同源）：
            // 只判文件存在会把"上次崩溃留下的 exe"当成已在运行，而判进程名要枚举全表。
            if (GuardianAliveMutex.Exists(DisplayWatchdogClient.MutexName))
            {
                return;
            }

            _ = Task.Run(() => StartWithRetry(log));
        }

        private static void StartWithRetry(DisplayActionLog log)
        {
            var code = DisplayCode.WatchdogNotAlive;

            for (var attempt = 1; attempt <= Attempts; attempt++)
            {
                if (TryStart(out var failure))
                {
                    code = DisplayCode.Ok;
                    break;
                }

                // 失败细节只进调试输出（内容含本机路径，不进操作日志——日志字段是白名单的）。
                Debug.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"watchdog-launch 第 {attempt} 次失败：{failure}"));

                if (attempt < Attempts)
                {
                    Thread.Sleep(RetryDelayMs);
                }
            }

            // 无论成败都落一行（#80.12：UI 与看门狗的动作都进同一份操作日志）。
            // 失败时 UI 不会因此禁用 F3——F3 的门控由 DisplaySessionService 现探看门狗存活决定，
            // 这里只留证据。
            log.Write(
                DisplaySessionService.ActorUi,
                Action,
                code,
                rc: null,
                Array.Empty<string>(),
                mode: null,
                Array.Empty<string>(),
                rollback: false,
                durMs: 0);
        }

        private static bool TryStart(out string failure)
        {
            // 同目录：Debug/bin 与发布产物都把两个 exe 放在一起（csproj 未做额外拷贝规则），
            // 所以 AppContext.BaseDirectory 就是唯一正确的定位方式，不查注册表也不猜安装路径。
            var path = Path.Combine(AppContext.BaseDirectory, FileName);

            if (!File.Exists(path))
            {
                failure = "找不到 " + FileName;
                return false;
            }

            try
            {
                var startInfo = new ProcessStartInfo(path)
                {
                    // 不用 ShellExecute：走 CreateProcess 才能继承本进程的 token 与会话，
                    // 也才能带 CREATE_NO_WINDOW（CreateNoWindow）——否则每次启动都会闪一个黑框。
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = AppContext.BaseDirectory,
                };

                // 只关心"拉起来了没有"：句柄随 using 关掉，子进程独立存活（看门狗不随 UI 退出）。
                using var process = Process.Start(startInfo);
                if (process is null)
                {
                    failure = "Process.Start 返回 null";
                    return false;
                }

                failure = string.Empty;
                return true;
            }
            catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
            {
                // 三种可预期失败：没有执行权限/被杀软拦（Win32Exception）、
                // 已被 .NET 缓存但文件被替换（InvalidOperationException）、路径不可读（IOException）。
                failure = exception.GetType().Name + ": " + exception.Message;
                return false;
            }
        }
    }

    /// <summary>
    /// 取 <c>--选项 值</c> 形式的值；未出现或后面没有值时返回 <c>null</c>。
    /// </summary>
    /// <remarks>
    /// 刻意不做"缺值就报错退出"：验收脚本可能在无人值守的会话里跑，静默降级成普通启动
    /// 比让窗口一闪而过更难排查；调用方看到没有 JSON 落盘即可判定参数没被接受。
    /// </remarks>
    private static string? ReadPrefixedValue(string[] args, string prefix)
    {
        foreach (var arg in args)
        {
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var value = arg[prefix.Length..];
                return value.Length > 0 ? value : null;
            }
        }

        return null;
    }

#if !AOOSTAR_SHIPPING
    /// <summary>解析 <c>1920x1080</c> 形式的渲染尺寸；缺项或非法时返回 (null, null) —— 走整屏。</summary>
    private static (int? Width, int? Height) ParseSize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return (null, null);
        }

        var parts = text.Split('x', 'X');
        if (parts.Length != 2
            || !int.TryParse(parts[0], out var width)
            || !int.TryParse(parts[1], out var height)
            || width <= 0
            || height <= 0)
        {
            return (null, null);
        }

        return (width, height);
    }
#endif

    private static bool HasArgument(string[] args, string expected)
    {
        foreach (var arg in args)
        {
            if (string.Equals(arg, expected, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool InstancePresent(string name)
    {
        try
        {
            if (!Mutex.TryOpenExisting(name, out var existing)) return false;
            existing.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; }
    }

    private async void ActivateRunningAsync()
    {
        try
        {
            if (!await PanelRequest.ActivateAsync()) SecondInstanceRequest.TryRequestWindowed();
        }
        catch (Exception ex)
        {
            UiLog.Write("activate", ex.GetType().Name);
            SecondInstanceRequest.TryRequestWindowed();
        }
        finally { Shutdown(0); }
    }

    private async void SwitchPanelAsync(string mutexName, bool on, bool ownerOnly)
    {
        int code = 1;
        bool reported = false;
        string failure = "S.Platform.PanelFailed";
        try
        {
            if (SessionEnvironment.IsRemoteSession()) return;
            // A running controller owns the pending change and its watchdog.
            // Never start a competing topology change if the owner is busy.
            if (!ownerOnly && !InstancePresent(mutexName))
            {
                _singleInstance = new Mutex(false, mutexName, out var first);
                if (first)
                {
                    var platform = Win32DisplayPlatform.CreateDefault();
                    if (!platform.IsGFlip || platform.ReadPending() is not null) return;
                    var log = new DisplayActionLog(Path.Combine(DisplayStateFiles.DefaultDirectory, "ui-actions.log"));
                    var service = new DisplaySessionService(platform, log, TimeProvider.System, SessionEnvironment.IsRemoteSession);
                    WatchdogLauncher.EnsureStarted(log);
                    for (int i = 0; i < 25 && !platform.IsWatchdogAlive(); i++) await Task.Delay(200);
                    if (!platform.IsWatchdogAlive()) return;
                    var result = await PanelSwitch.ApplyAsync(service, on, ExtendedLayout.BuiltInRight,
                        new JsonFileUiPreferencesStore());
                    if (!result.Ok) { UiLog.Write("panel", result.Code.ToString()); return; }
                    if (result.Code == DisplayCode.TouchRebindFailed)
                        MessageBox.Show(LocalizerHost.Current.Get("S.Display.TouchRebindFailed"), WindowTitle,
                            MessageBoxButton.OK, MessageBoxImage.Warning);
                    code = 0;
                    return;
                }
            }
            try
            {
                if (await PanelRequest.SendAsync(on)) code = 0;
                else UiLog.Write("panel.owner", "operation-rejected");
            }
            catch (PanelRequest.ConnectDenied denied)
            {
                UiLog.Write("panel.connect", "access-denied");
                failure = "S.Display.AccessDenied";
                using var token = System.Security.Principal.WindowsIdentity.GetCurrent();
                bool admin = new System.Security.Principal.WindowsPrincipal(token)
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                var args = PanelRequest.RelayArguments(on, ownerOnly, admin, denied);
                if (args is null || Environment.ProcessPath is not { } exe ||
                    !string.Equals(Path.GetFileName(exe), "AOOSTARController.UI.exe", StringComparison.OrdinalIgnoreCase)) return;
                // Keep the owner-only pipe protections. The elevated process cannot
                // fall through to a standalone operation if the original owner exits.
                using var relay = Process.Start(new ProcessStartInfo(exe)
                {
                    WorkingDirectory = AppContext.BaseDirectory,
                    UseShellExecute = true, Verb = "runas", Arguments = args
                });
                if (relay is null) return;
                await relay.WaitForExitAsync();
                code = relay.ExitCode;
                reported = code == 1;
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            UiLog.Write("panel.elevation", "cancelled");
            failure = "S.Display.AccessDenied";
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            UiLog.Write("panel.timeout", ex.GetType().Name);
            failure = "S.Platform.Timeout";
        }
        catch (Exception ex) { UiLog.Write("panel", ex.GetType().Name); }
        finally
        {
            if (code != 0 && !reported) MessageBox.Show(LocalizerHost.Current.Get(failure), WindowTitle,
                MessageBoxButton.OK, MessageBoxImage.Warning);
            Environment.ExitCode = code;
            Shutdown(code);
        }
    }

    private static string CurrentSessionId() =>
        Process.GetCurrentProcess().SessionId.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// 第二个实例 → 第一个实例的单向投递（<c>FindWindow</c> + <c>WM_COPYDATA</c>）。
    /// </summary>
    /// <remarks>
    /// <b>为什么按窗口标题找</b>：WPF 的窗口类名是动态生成的（<c>HwndWrapper[...]</c>），
    /// 无法当作稳定的定位键；标题是本工程自己钉死的常量，且产品只允许一个主窗口。
    /// <b>为什么用 <c>WM_COPYDATA</c> 而不是自定义窗口消息</b>：跨进程自定义消息要
    /// <c>RegisterWindowMessage</c> 且消息 ID 在不同完整性级别下可能被过滤，
    /// 而 <c>WM_COPYDATA</c> 是系统保证会跨进程投递的那一个。
    /// </remarks>
    private static class SecondInstanceRequest
    {
        public static void TryRequestWindowed()
        {
            var hwnd = NativeUi.FindWindow(className: null, windowName: WindowTitle);
            if (hwnd == IntPtr.Zero)
            {
                // 找不到窗口（首个实例还在启动/已退出）：什么都不做，不抛。
                // 排障参数没生效是可以被用户重试的动作，不值得让进程崩掉。
                return;
            }

            // COPYDATASTRUCT 要求一个非空数据指针；命令本身在 dwData 里，内容长度给 1 字节。
            var payload = new byte[1];
            var handle = GCHandle.Alloc(payload, GCHandleType.Pinned);
            try
            {
                var data = new NativeUi.CopyDataStruct
                {
                    DwData = new IntPtr(WindowedCommandId),
                    CbData = payload.Length,
                    LpData = handle.AddrOfPinnedObject(),
                };

                NativeUi.SendMessageTimeout(hwnd, NativeUi.WmCopyData, IntPtr.Zero, ref data, 2, 1500, out _);
            }
            finally
            {
                handle.Free();
            }
        }
    }

    /// <summary>
    /// 全局错误钩子：未处理异常先记入 <see cref="UiLog"/>，再自动落一份诊断报告。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么三类都挂</b>：UI 线程异常（Dispatcher）、后台任务异常（TaskScheduler）、
    /// 非托管线程/终结器异常（AppDomain）是三条互不覆盖的路径；只挂 Dispatcher 时
    /// "点了没反应"这类问题在日志里完全是空白。
    /// </para>
    /// <para>
    /// <b>为什么 <c>Handled=false</c></b>：记录不等于吞掉。该崩还是要崩（崩溃本身是用户可见事实），
    /// 但崩溃前必须把现场留下来——否则拿到的是"程序闪退"四个字，没有任何可查的线索。
    /// </para>
    /// </remarks>
    private void InstallGlobalErrorHooks()
    {
        if (_errorHooksInstalled)
        {
            return;
        }

        DispatcherUnhandledException += (_, e) =>
        {
            UiLog.Error("unhandled.ui", e.Exception.GetType().Name, e.Exception);
            DiagnosticReport.TryAutoWrite(null, "unhandled");
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            UiLog.Error("unhandled.task", e.Exception.GetType().Name, e.Exception);
            DiagnosticReport.TryAutoWrite(null, "unhandled-task");
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                UiLog.Error("unhandled.domain", ex.GetType().Name, ex);
                DiagnosticReport.TryAutoWrite(null, "unhandled-domain");
            }
        };

        UiLog.Write("app", "started");
        _errorHooksInstalled = true;
    }
}
