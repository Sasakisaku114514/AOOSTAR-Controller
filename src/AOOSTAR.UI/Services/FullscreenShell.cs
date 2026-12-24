using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using AOOSTAR.Application.Display;
using AOOSTAR.Domain;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.Services;

/// <summary>
/// 全屏壳：整屏摆放、消息重摆、2 s 归属自检、窗口化排障（SDS §5.7 #73 / §5.2）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不用 <c>WindowState = Maximized</c></b>：它只会"在主屏的工作区最大化"。
/// 目标是 5 寸自带屏时，最大化会把窗口摆到别的屏并露出任务栏。这里用
/// <c>SetWindowPos</c> 摆到目标屏的<b>整屏物理矩形</b>（含任务栏），再靠 <c>Topmost</c> 压住任务栏。
/// </para>
/// <para>
/// <b>为什么退化时先摆位再 <c>Maximized</c></b>：<c>Maximized</c> 认的是"窗口当前所在的屏"，
/// 所以必须先把它挪到目标屏上，否则退化的结果是在错误的屏上最大化——比不退化更难排查。
/// </para>
/// <para>
/// <b>本类不直接调 <c>IDisplayPlatform</c></b>（SDS #72.1）：目标屏解析用
/// <see cref="BuiltInDisplayResolver.ResolveTarget"/> 的纯函数，状态经
/// <see cref="DisplaySessionService.GetState"/> 取，回滚经 <c>RestoreLastConfigAsync</c>。
/// </para>
/// </remarks>
public sealed class FullscreenShell : IDisposable
{
    /// <summary>归属自检周期（SDS #73.7）。</summary>
    public const int SelfCheckIntervalMs = 2000;

    /// <summary>任务栏重压是否已在上个周期发生（用于"只在翻转时报一次"）。</summary>
    private bool _taskbarReasserted;

    /// <summary>「读不到显示器状态」是否已报过（只在第一次跳过自检时写一次诊断，避免每 2 s 刷）。</summary>
    private bool _stateUnavailableLogged;

    /// <summary>摆放结果的容忍误差（物理像素）。整屏矩形与实测值应当逐像素相等，留 2 px 只为避开 DPI 取整。</summary>
    private const int BoundsTolerancePx = 2;

    private readonly Window _window;
    private readonly DisplaySessionService _service;
    private readonly Action<DisplayCode?, string> _report;
    private readonly IUiPreferencesStore? _preferences;
    private readonly DispatcherTimer _selfCheck;

    private HwndSource? _source;
    private IntPtr _hwnd;
    private bool _attached;
    private bool _disposed;
    private bool _windowed;
    private bool _placing;

    // ui-prefs 的 builtInRect 缓存：懒读一次（构造期不碰磁盘——窗口用例构造窗口时不该有文件 IO），
    // 之后每次成功摆放都就地更新，避免"每拍都读一次 JSON"。
    private DisplayRect? _cachedBuiltInRect;

    /// <summary>缓存矩形对应的 GDI 名（换屏后同名矩形也算"变了"，必须重写）。</summary>
    private string? _cachedBuiltInGdi;

    private bool _cachedBuiltInLoaded;

    /// <summary>是否是"无解时自动降级"进窗口化的（与用户主动 --windowed 区分开）。</summary>
    private bool _windowedByFallback;

    /// <summary>构造。</summary>
    /// <param name="window">主窗口。</param>
    /// <param name="service">显示编排服务（唯一的状态与动作入口）。</param>
    /// <param name="report">状态条上报（<c>Code</c> + 短文案；<c>Code</c> 为 <c>null</c> 表示纯信息）。</param>
    /// <param name="preferences">
    /// 用户级界面偏好（SDS §5.5 的 <c>builtInRect</c> 缓存介质）。<c>null</c> = 不持久化：
    /// 摆放仍按本拍读到的内置屏算，只是重启后没有"上一次的矩形"可参考。
    /// </param>
    public FullscreenShell(
        Window window,
        DisplaySessionService service,
        Action<DisplayCode?, string> report,
        IUiPreferencesStore? preferences = null)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _report = report ?? throw new ArgumentNullException(nameof(report));
        _preferences = preferences;
        _selfCheck = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(SelfCheckIntervalMs),
        };
        _selfCheck.Tick += OnSelfCheckTick;
    }

    /// <summary>摆放完成（含消息触发的重摆）时触发，供外层重算缩放因子。</summary>
    public event EventHandler? Placed;

    /// <summary>
    /// 收到 <c>WM_DISPLAYCHANGE</c> / <c>WM_DPICHANGED</c>：显示配置可能变了，外层应重读设置状态。
    /// </summary>
    /// <remarks>
    /// <b>为什么需要这个事件而不是让壳层自己订阅 <see cref="Placed"/></b>：<see cref="Placed"/> 只说明
    /// "窗口摆好了"，而 M13-C 要的是"拓扑读回值也更新了"。两者的差别正是隐藏状态下的恢复路径：
    /// 主窗口被"仅外接"藏起来时，<c>Place()</c> 被新加的守卫直接挡回（否则 <c>SWP_SHOWWINDOW</c>
    /// 会把隐藏窗口拉回来），<see cref="Placed"/> 不发——不在这里补一条通知，插回内置屏后主窗口永远不回来。
    /// </remarks>
    public event EventHandler? DisplayChanged;

    /// <summary>
    /// 是否存在<b>本进程发起、尚未提交</b>的拓扑变更（决定 2 s 自检要不要回滚拓扑）。
    /// </summary>
    /// <remarks>
    /// 由倒计时覆盖层的生命周期维护：覆盖层开始计时前置 <c>true</c>，
    /// 「保持」/「立即恢复」/超时后置回 <c>false</c>。
    /// </remarks>
    public bool HasUncommittedChange { get; set; }

    /// <summary>当前是否处于整屏全屏态（退化 <c>Maximized</c> 时为 <c>false</c>）。</summary>
    public bool IsFullscreen { get; private set; }

    /// <summary>是否已被切成窗口化（排障态 <c>--windowed</c>）。</summary>
    public bool IsWindowed => _windowed;

    /// <summary>最近一次摆放解析出的目标屏；<c>null</c> = 本次不全屏。</summary>
    public DisplayTarget? Target { get; private set; }

    /// <summary>挂接窗口句柄、消息钩子与自检定时器。<b>必须在 <c>Show()</c> 之后调用</b>。</summary>
    /// <remarks>
    /// <c>Load</c> 里挂不上：WPF 的 HWND 在 <c>Window</c> 构造期还没建，
    /// 而 <c>Loaded</c> 事件里 <c>GetWindowRect</c> 实测仍是 <c>(0,0,0,0)</c>（SDS #73.9），
    /// 所以在 <c>Show()</c> 之后由 App/窗口显式挂。
    /// </remarks>
    public void Attach()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_attached)
        {
            return;
        }

        _hwnd = new WindowInteropHelper(_window).Handle;
        if (_hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException("窗口句柄尚未创建：FullscreenShell.Attach 必须在 Window.Show() 之后调用。");
        }

        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(OnWindowMessage);
        _attached = true;
        _selfCheck.Start();
    }

    /// <summary>
    /// 按当前状态重新解析目标屏并摆放。远程会话/无活动屏时**不全屏**——切窗口化并上报。
    /// </summary>
    /// <returns>是否达成整屏摆放。</returns>
    public bool Place()
    {
        if (!_attached || _windowed)
        {
            return false;
        }

        // M13-C：主窗口被"仅外接 + 悬浮框"策略藏起来时，这里绝不能往下走——
        // 下面那次 SetWindowPos 带 <c>SWP_SHOWWINDOW</c>，会把隐藏的窗口重新显示出来，
        // 于是"隐藏"只维持到下一次自检/消息（2 s），用户看到的是主窗口自己闪回来。
        if (!_window.IsVisible)
        {
            return false;
        }

        // 防重入：SetWindowPos 会触发 WM_WINDOWPOSCHANGED，进而可能有别的重算路径回来。
        if (_placing)
        {
            return false;
        }

        _placing = true;
        try
        {
            var isRemote = SessionEnvironment.IsRemoteSession();
            var state = _service.GetState();

            // 缓存只作"内置屏识别失败"时的参考，且 UnresolvedPlacement 只在它被活动屏覆盖时才采用——
            // 上一次「仅外接」之前的坐标不会把窗口拉到一块已经关掉的屏上。
            var resolved = BuiltInDisplayResolver.ResolveTarget(state, isRemote, CachedBuiltInRect());
            Target = resolved.Target;

            if (resolved.Target is null)
            {
                // 第 0 级（远程）与第 ④ 级（无活动屏）都在这里落地（SDS §5.5）：
                // 全屏无解时不再"报码 + 停在原地"——停在原地意味着窗口可能在用户的视线之外，
                // 切窗口化至少把界面交回给用户（1280×720 下导航每格仍有 ≈172 物理 px，
                // 「图标 + 页名」横向装得下，见 U-04 的 1280）。
                IsFullscreen = false;

                // 记下"这次是自动降级"：WM_DISPLAYCHANGE 收到后要能试着重回全屏。
                // 用户主动 --windowed 进的不置这个标志，否则会把他的选择也覆盖掉。
                _windowedByFallback = true;
                SwitchToWindowed();
                return false;
            }

            var target = resolved.Target;
            var (left, top, width, height) = FullscreenPlacement.NativeRect(target);

            _window.WindowState = WindowState.Normal;
            _window.Topmost = true;

            var moved = NativeUi.SetWindowPos(
                _hwnd,
                NativeUi.HwndTopmost,
                left,
                top,
                width,
                height,
                NativeUi.SwpShowWindow);

            // GetLastError 必须在 SetWindowPos 之后立刻取：中间任何一次 Win32 调用都会覆盖它。
            var nativeError = moved ? 0 : Marshal.GetLastWin32Error();

            if (moved && MatchesBounds(left, top, width, height))
            {
                IsFullscreen = true;

                // 摆放成功才刷新 builtInRect（SDS §5.5）：这是"内置屏上次真的在这儿"的唯一事实来源，
                // 下一次识别不出内置屏时（默认走 ⑤ 兜底）它能把落点钉回用户实际的那块屏。
                // 只在目标是内置屏时写：降级/仅外接时把外接屏的矩形写进去，等于把缓存投毒。
                if (target.IsInternal)
                {
                    RememberBuiltInRect(target);
                }

                // 前台化：Topmost 带内的 z 序跟随"最近置顶者"，任务栏会周期性自保。
                // 370 实机验收实测：非前台启动的窗口即使 HWND_TOPMOST 也会被任务栏压住
                // （WindowFromPoint 命中任务栏）。前台窗口不会被反超，这也是 kiosk 启动
                // 的正常语义（用户要用的就是这个界面）。
                try
                {
                    _window.Activate();
                    // WPF Activate 在"无前台窗口的会话"里可能被系统前台锁拒绝（harness 启动场景），
                    // 直调 Win32 再试一次；两处都失败时由 2 s 自检的重压兜底。
                    NativeUi.SetForegroundWindow(_hwnd);
                }
                catch (Exception exception)
                {
                    // 激活失败（例如系统正持有前台锁）不算摆放失败：矩形与 Topmost 都已达成，
                    // 只会在下一次 2 s 自检里再次尝试压住任务栏。
                    System.Diagnostics.Debug.WriteLine("activate failed: " + exception.GetType().Name);
                }

                if (resolved.Degraded)
                {
                    // 落点由 UnresolvedPlacement 决定（可能是"非主屏那块"），所以这里不写"主屏"。
                    _report(null, LocalizedText.Format("S.Shell.DegradedToActiveDisplay", ("device", target.GdiDeviceName)));
                }

                Placed?.Invoke(this, EventArgs.Empty);
                return true;
            }

            // 退化：先确保窗口已经在目标屏上，再 Maximized（Maximized 认"窗口所在屏"）。
            _window.WindowState = WindowState.Maximized;
            IsFullscreen = false;
            _report(
                DisplayCode.PlatformUnavailable,
                LocalizedText.Format("S.Shell.FallbackToMaximized", ("rc", nativeError.ToString(System.Globalization.CultureInfo.InvariantCulture))));
            Placed?.Invoke(this, EventArgs.Empty);
            return false;
        }
        finally
        {
            _placing = false;
        }
    }

    /// <summary>
    /// 拓扑变更后把窗口迁到**剩余活动屏**上（#80.6）。
    /// </summary>
    /// <returns>迁移后窗口确实落在某块活动屏内为 <c>true</c>。</returns>
    /// <remarks>
    /// 必须在<b>覆盖层开始计时之前</b>调用：窗口若还停在被关掉的那块屏上，
    /// 覆盖层也跟着待在那块不存在的屏上，用户既看不到也点不到「保持」——
    /// 15 s 倒计时会退化成"必然自动回滚"（P0-4）。
    /// </remarks>
    public bool MigrateToActiveDisplay()
    {
        if (!_attached)
        {
            return false;
        }

        if (_windowed)
        {
            // 窗口化排障态不参与全屏迁移，但拓扑变更照样可以提交。
            return true;
        }

        Place();

        var state = _service.GetState();
        if (state.ActiveTargets.Count == 0)
        {
            return false;
        }

        return IsWindowOnActiveDisplay(state);
    }

    /// <summary>窗口（按 <c>GetWindowRect</c>）是否与某块活动屏相交（拓扑变更后的<b>迁移</b>判据）。</summary>
    /// <remarks>
    /// <b>为什么这里仍是"相交"而不是"目标屏包含"</b>：它回答的问题不同——迁移只关心
    /// "窗口还看得见吗"（覆盖层的「保持」按钮必须落在某块活动屏上，P0-4），窗口比屏宽/跨屏
    /// 时照样可用。2 s 自检问的是"还在我们选的那块屏上"，用的是 <see cref="Decide"/> 里的
    /// 包含判据（U-66）。<b>两者不可互换</b>：把它们并成一个判据，要么自检对"拖到外接屏半截"
    /// 视而不见，要么迁移把"看得见但跨屏"的窗口每 2 s 判成脱屏。
    /// </remarks>
    public bool IsWindowOnActiveDisplay(DisplayState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (!SessionEnvironment.TryGetWindowRect(_hwnd, out var rect))
        {
            return false;
        }

        return IsRectOnActiveDisplay(rect, state);
    }

    /// <summary>
    /// <see cref="IsWindowOnActiveDisplay"/> 的纯几何部分：窗口矩形是否与某块活动屏<b>相交</b>。
    /// </summary>
    /// <remarks>
    /// 拆出来是为了让"相交语义"能在无窗口的用例里钉死：句柄只能在真实窗口上取，而判据本身是纯几何。
    /// 它是 P0-4 的前提——覆盖层的「保持」按钮必须落在看得见的屏上，窗口跨屏也算"看得见"。
    /// </remarks>
    internal static bool IsRectOnActiveDisplay(DisplayRect windowRect, DisplayState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        return FullscreenPlacement.IsOnAnyDisplay(windowRect, state.ActiveTargets);
    }

    /// <summary>
    /// 覆盖层是否**整体**落在某块活动屏内（#80.6）。
    /// </summary>
    /// <param name="element">倒计时覆盖层。</param>
    /// <remarks>
    /// 用 <see cref="DisplayRect.Contains"/> 而不是相交：被切掉一半的「保持」按钮点不到，
    /// 功能会退化成"必然自动回滚"——这正是 P0-4 要拦的形态。
    /// </remarks>
    public bool IsVisibleOnActiveDisplay(FrameworkElement element)
    {
        ArgumentNullException.ThrowIfNull(element);

        if (!element.IsVisible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
        {
            return false;
        }

        Point topLeft;
        Point bottomRight;
        try
        {
            topLeft = element.PointToScreen(new Point(0, 0));
            bottomRight = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
        }
        catch (InvalidOperationException)
        {
            // 元素还没接到 PresentationSource（这一拍还没布局完）：此时"在哪块屏"无从判断。
            // 按不可见处理，让调用方回滚拓扑——宁可多回滚一次，也不能把覆盖层画在看不见的地方。
            return false;
        }

        var rect = new DisplayRect(
            (int)Math.Floor(topLeft.X),
            (int)Math.Floor(topLeft.Y),
            (int)Math.Ceiling(bottomRight.X),
            (int)Math.Ceiling(bottomRight.Y));

        foreach (var target in _service.GetState().ActiveTargets)
        {
            if (target.Bounds.Contains(rect))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 切成窗口化（排障态）：<c>--windowed</c> 启动，或第二个实例用 <c>WM_COPYDATA</c> 请求（#73.5）。
    /// </summary>
    /// <remarks>
    /// 生产不提供 UI 退出全屏的入口，所以这条路径必须存在且必须能远程触发：
    /// 否则一旦全屏摆到了错误的屏上，用户没有任何手段把窗口拖回来。
    /// </remarks>
    public void SwitchToWindowed(bool onDesktop = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_windowed)
        {
            _window.Activate();
            return;
        }

        _windowed = true;
        IsFullscreen = false;

        _window.Topmost = false;
        _window.WindowState = WindowState.Normal;
        _window.WindowStyle = WindowStyle.SingleBorderWindow;
        _window.ResizeMode = ResizeMode.CanResize;

        // 尺寸走常量（1280×720）：1280 物理宽把 1920 设计坐标缩到 0.667，等分导航每格仍是
        // 258 设计 DIP（≈172 物理 px），「图标 32 + 间距 8 + 页名 133」的自然宽 205 DIP 装得下；
        // 1024 会缩到 0.533，每格 ≈137 物理 px、页签高 ≈65 px，"图标 + 页名"一格就挤不开了。
        // （页签 MinWidth 已删，"7×220=1540 溢出"不再是理由。SDS §5.5 / U-04。）
        //
        // <b>单位必须折算</b>：WPF 的 Width/Height/Left/Top 是 DIP，而 target.Bounds 是物理像素。
        // 直接混用在 150%/200% 缩放的机器上会把窗口放大 dpi 倍、坐标也偏 dpi 倍——
        // 表现是"排障窗口跑到屏外"或"窗口比屏还大"，而这正是窗口化唯一要解决的场景。
        // 同仓 MainWindow.xaml.cs 的启动尺寸也是按 1280/dpiScale 折算的，这里跟同一条规则。
        var scale = SessionEnvironment.TryGetDpiScale(_hwnd, out var dpiScale) && dpiScale > 0
            ? dpiScale
            : 1.0;

        _window.Width = FullscreenPlacement.WindowedWidth / scale;
        _window.Height = FullscreenPlacement.WindowedHeight / scale;

        // 居中到<b>内置</b>矩形（或它被覆盖时的缓存），不是 SystemParameters.WorkArea——
        // 后者是主屏工作区，而主屏在扩展态就是外接屏：窗口化是给 5 寸面板排障用的，
        // 摆到外接屏上等于"用户点了排障，界面跑到另一块屏去了"。
        // 原点按物理像素算（与 viewport 同一坐标系）再折回 DIP。
        if (onDesktop)
        {
            var area = SystemParameters.WorkArea;
            _window.Width = Math.Min(area.Width, _window.Width);
            _window.Height = Math.Min(area.Height, _window.Height);
            _window.Left = area.Left + (area.Width - _window.Width) / 2;
            _window.Top = area.Top + (area.Height - _window.Height) / 2;
            Placed?.Invoke(this, EventArgs.Empty);
            return;
        }
        var viewport = WindowedViewport();
        var (x, y) = FullscreenPlacement.WindowedOrigin(
            viewport,
            FullscreenPlacement.WindowedWidth,
            FullscreenPlacement.WindowedHeight);
        _window.Left = x / scale;
        _window.Top = y / scale;

        _window.Activate();
        _report(null, LocalizedText.Format("S.Shell.SwitchedWindowed"));
        Placed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 窗口化窗口的居中视口：内置屏矩形 → 被活动屏覆盖的缓存 → 第一块活动屏 → 主屏工作区。
    /// </summary>
    /// <remarks>
    /// <b>为什么最后才退到 <see cref="SystemParameters.WorkArea"/></b>：它是主屏工作区，
    /// 只在"一块活动屏都读不到"时才用它兜底（否则窗口连坐标都没有）。只要读得到活动屏，
    /// 落点就必须落在那块屏上——"居中到一块看不见的屏"和脱屏没有区别。
    /// </remarks>
    private DisplayRect WindowedViewport()
    {
        var state = _service.GetState();

        var active = new DisplayRect[state.ActiveTargets.Count];
        DisplayRect? primary = null;
        for (var i = 0; i < state.ActiveTargets.Count; i++)
        {
            active[i] = state.ActiveTargets[i].Bounds;
            if (primary is null && active[i].Left == 0 && active[i].Top == 0)
            {
                primary = active[i];
            }
        }

        // 主屏缺失（桌面原点不在任何活动屏上）时按第一块活动屏算：UnresolvedPlacement 只用它区分
        // "非主屏那块"，给一个活动屏里的确定性答案就够了。
        primary ??= active.Length > 0 ? active[0] : null;

        var landing = UnresolvedPlacement.Resolve(
            state.BuiltIn?.Bounds ?? CachedBuiltInRect(),
            active,
            primary,
            SessionEnvironment.IsRemoteSession());

        if (landing is { } rect)
        {
            return rect;
        }

        var work = SystemParameters.WorkArea;
        return new DisplayRect((int)work.Left, (int)work.Top, (int)work.Right, (int)work.Bottom);
    }

    /// <summary>
    /// 2 s 自检每一拍该做什么（<b>纯决策</b>，SDS §5.5 / U-66）。
    /// </summary>
    /// <param name="state">当前显示状态（每拍只取一次，由调用方传进来）。</param>
    /// <param name="windowRect">窗口的物理像素矩形（<c>GetWindowRect</c> 的结果）。</param>
    /// <param name="cachedBuiltIn">ui-prefs 里的内置屏缓存矩形（可 <c>null</c>）。</param>
    /// <param name="isRemoteSession">是否远程会话。</param>
    /// <param name="coversBottomStrip">窗口当前是否盖住屏底的任务栏带（<c>WindowCoversBottomStrip</c> 的结果）。</param>
    /// <returns>本拍的动作；调用方按枚举分派，不再各自判一遍几何。</returns>
    /// <remarks>
    /// <para>
    /// <b>为什么把整拍决策抽成纯函数</b>：原先"没有 target 就整拍跳过"这条瞬断保护只写在定时器回调里，
    /// 而回调要真窗口才能跑——<b>删掉那句 <c>return</c> 而用例全绿</b>，保护可以被静默移除。
    /// 抽成纯函数后，"读不到任何显示器"这条走 <see cref="SelfCheckAction.Skip"/> 是可以被断言的，
    /// 而不是只能靠真机观察。
    /// </para>
    /// <para>
    /// <b>为什么"一个 target 都读不到"必须跳过而不是迁移</b>：此刻"读失败"（服务忙、刚改完模式、
    /// 连接抖动）与"真没有屏"不可区分，而误判的代价不对称——判成"不在位"就会调到
    /// <see cref="Place"/>，它在无目标屏时切窗口化；而窗口化回全屏只有 <c>OnWindowMessage</c>
    /// 这一条路（它同时处理 <c>WM_DISPLAYCHANGE</c> 与 <c>WM_DPICHANGED</c>，且只在
    /// <c>_windowedByFallback</c>＝自动降级时才会把窗口拉回全屏，用户主动 <c>--windowed</c>
    /// 进来的不会被覆盖）。一次瞬断仍可能把整屏应用钉在排障窗口里，与 P0-4 的"不可恢复的降级"
    /// 同类。<b>宁可放过一拍（下一拍再判），也不在信息不足时降级。</b>
    /// </para>
    /// <para>
    /// <b>解析不到目标屏</b>（远程会话 / 一块活动屏都没有）走
    /// <see cref="SelfCheckAction.UnresolvedTarget"/>，与"读失败"区分开：那不是信息不足，而是
    /// 真的无解，既有契约仍是交给 <see cref="Place"/> 的窗口化分支。
    /// </para>
    /// <para>
    /// <b>几何判据是"包含"而不是"相交"</b>：自检要回答的是"还在我们选的那块屏上"，不是
    /// "在某块屏上"。用户把窗口拖到外接屏上（哪怕只露出半截），"相交"依然为真——于是自检
    /// 修不了这件事，表现为"内置屏一片空白，程序却坚持自己摆好了"（U-66）。
    /// 迁移判据（<see cref="IsRectOnActiveDisplay"/>）刻意保留相交语义，两者不可互换。
    /// </para>
    /// <para>
    /// <b>为什么每拍重新解析目标屏，而不是读 <see cref="Target"/></b>：<see cref="Target"/> 是
    /// 上一次 <see cref="Place"/> 的结果。拓扑变更（<c>WM_DISPLAYCHANGE</c>）之后它可能指向一块
    /// 已经关掉的屏，用它判"在位"会把正确的新位置判成脱屏，然后每 2 s 迁一次——那正是
    /// 计划 §6.4 记下的"迁回死坐标、状态条永久刷屏"。解析顺序沿用既有链路
    /// （<see cref="BuiltInDisplayResolver.ResolveTarget"/> → <see cref="UnresolvedPlacement"/>），
    /// 不另造一套"该摆哪块屏"的选择逻辑。
    /// </para>
    /// </remarks>
    /// <summary>这一拍的显示状态是否<b>不可信</b>（一个 target 都读不到）。</summary>
    /// <remarks>
    /// <para>
    /// 读失败与"真的一块屏都没有"在数据上不可区分，处置必须一样：<b>什么都别做</b>。
    /// 一次 IPC/QDC 瞬断若被当成"窗口脱屏"，就会走 <c>Place()</c> → 窗口化；而窗口化回全屏
    /// 只有 <c>WM_DISPLAYCHANGE</c> / <c>WM_DPICHANGED</c> 且 <c>_windowedByFallback</c> 时才会重试，
    /// 于是"一次抖动 = 整屏应用永久退化成排障窗口"。
    /// </para>
    /// <para>
    /// <b>为什么单独抽一个判据而不是在调用处内联</b>：自检拍里"先判状态、再探窗口矩形"的顺序
    /// 是这条保护成立的前提（顺序反过来时，零 target 且矩形读不到会先进 <c>RecoverOwnership()</c>）。
    /// 判据内联就会被写成两份，改一处漏一处——那正是这条保护上一次被删掉还没人发现的原因。
    /// </para>
    /// </remarks>
    internal static bool ShouldSkipSelfCheck(DisplayState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        return state.AllTargets.Count == 0;
    }

    internal static SelfCheckAction Decide(
        DisplayState state,
        DisplayRect windowRect,
        DisplayRect? cachedBuiltIn,
        bool isRemoteSession,
        bool coversBottomStrip)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (ShouldSkipSelfCheck(state))
        {
            return SelfCheckAction.Skip;
        }

        if (BuiltInDisplayResolver.ResolveTarget(state, isRemoteSession, cachedBuiltIn).Target is not { } target)
        {
            return SelfCheckAction.UnresolvedTarget;
        }

        if (!IsInsideTargetBounds(target.Bounds, windowRect))
        {
            return SelfCheckAction.Migrate;
        }

        return coversBottomStrip ? SelfCheckAction.Healthy : SelfCheckAction.TaskbarReassert;
    }

    /// <summary>
    /// 窗口矩形是否落在目标屏内（判据是<b>包含</b>，带 <see cref="BoundsTolerancePx"/> 的向内放宽）。
    /// </summary>
    /// <param name="targetBounds">目标屏整屏矩形。</param>
    /// <param name="windowRect">窗口矩形（<c>GetWindowRect</c> 的结果）。</param>
    /// <remarks>
    /// <para>
    /// <b>为什么和 <see cref="MatchesBounds"/> 用同一个常量</b>：两者量的是同一个几何——
    /// <c>SetWindowPos</c> 摆出去的那块矩形与 <c>GetWindowRect</c> 读回来的值。<c>SetWindowPos</c>
    /// 是"客户区 + 非客户区"的组装结果，某些机器/主题下 <c>GetWindowRect</c> 会比入参大 1–2 px。
    /// 摆放路径用 ±2 px 认它成功（<see cref="MatchesBounds"/>），自检却用严格包含的话，
    /// 同一次摆放会"摆成功但每 2 s 判脱屏"，然后 <see cref="Place"/> + 状态条刷屏——
    /// 正是计划 §6.4 要避免的形态。<b>同一个误差必须只由一个常量表达</b>，否则调了一处忘了另一处。
    /// </para>
    /// <para>
    /// 放宽的是<b>判据</b>而不是几何口径：目标屏矩形每边向外扩 <see cref="BoundsTolerancePx"/> 再判包含，
    /// 所以"窗口只在屏内露出半截"依旧是脱屏（U-66 不被削弱），被吸收的只有 1–2 px 的取整/非客户区误差。
    /// </para>
    /// </remarks>
    internal static bool IsInsideTargetBounds(DisplayRect targetBounds, DisplayRect windowRect)
    {
        var slack = new DisplayRect(
            targetBounds.Left - BoundsTolerancePx,
            targetBounds.Top - BoundsTolerancePx,
            targetBounds.Right + BoundsTolerancePx,
            targetBounds.Bottom + BoundsTolerancePx);

        return slack.Contains(windowRect);
    }

    /// <summary>读 ui-prefs 的 <c>builtInRect</c>（懒读一次；解析不出有效矩形就是 <c>null</c>）。</summary>
    private DisplayRect? CachedBuiltInRect()
    {
        if (_cachedBuiltInLoaded)
        {
            return _cachedBuiltInRect;
        }

        _cachedBuiltInLoaded = true;
        if (_preferences?.ReadBuiltInRect() is { } stored && stored.W > 0 && stored.H > 0)
        {
            _cachedBuiltInRect = new DisplayRect(stored.X, stored.Y, stored.X + stored.W, stored.Y + stored.H);
        }

        return _cachedBuiltInRect;
    }

    /// <summary>记下内置屏这次的矩形（内存 + ui-prefs）。</summary>
    private void RememberBuiltInRect(DisplayTarget target)
    {
        var rect = target.Bounds;

        // 值没变就不写盘。2 s 自检在"任务栏压住底条"的分支里每拍都会调 Place()，
        // 无条件写盘就是每 2 s 一次"读整份 JSON + 截断重写"——既是没必要的 SSD 写入，
        // 也让"文件正在被写"的窗口期反复出现（真正的读取方是下次启动，没必要陪它抖）。
        var same = _cachedBuiltInLoaded
            && _cachedBuiltInGdi == target.GdiDeviceName
            && _cachedBuiltInRect == rect;

        _cachedBuiltInLoaded = true;
        _cachedBuiltInRect = rect;
        _cachedBuiltInGdi = target.GdiDeviceName;

        if (same)
        {
            return;
        }

        _preferences?.SaveBuiltInRect(
            new UiBuiltInRect(target.GdiDeviceName, rect.Left, rect.Top, rect.Width, rect.Height));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _selfCheck.Stop();
        _selfCheck.Tick -= OnSelfCheckTick;

        if (_source is not null)
        {
            _source.RemoveHook(OnWindowMessage);
            _source = null;
        }

        _attached = false;
    }

    private bool MatchesBounds(int left, int top, int width, int height)
    {
        if (!SessionEnvironment.TryGetWindowRect(_hwnd, out var rect))
        {
            return false;
        }

        return Math.Abs(rect.Left - left) <= BoundsTolerancePx
            && Math.Abs(rect.Top - top) <= BoundsTolerancePx
            && Math.Abs(rect.Width - width) <= BoundsTolerancePx
            && Math.Abs(rect.Height - height) <= BoundsTolerancePx;
    }

    /// <summary>
    /// 2 s 归属自检（SDS #73.7）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么"回滚拓扑"必须有未提交变更这条前置</b>：窗口脱屏的成因有一大半是用户自己造成的
    /// （Win+D、最小化、把窗口拖到屏外）。没有这条前置时，每次脱屏都会用旧快照覆盖当前配置——
    /// 用户刚刚在系统设置里改过的拓扑会被程序每 2 s 抹掉一次，表现为"显示设置自己变回去"。
    /// 只有在"脱屏 ∧ 我们自己刚切过拓扑且还没提交"时，回滚才是唯一正确的动作
    /// （那说明新拓扑把窗口放到了不存在的屏上）。
    /// </para>
    /// <para>
    /// <b>为什么状态每拍只取一次</b>：原先"在位"判据内部自己又取一次，等于每拍两次 QDC 读。
    /// 读的是同一帧，两次结果还可能不同（两次之间拓扑正好变了），判据与动作因此可能对不上。
    /// </para>
    /// <para>
    /// <b>为什么"读不到状态"要整拍跳过</b>：见 <see cref="Decide"/>——信息不足时降级是不可恢复的：
    /// 窗口化回全屏要等 <c>OnWindowMessage</c> 收到 <c>WM_DISPLAYCHANGE</c> / <c>WM_DPICHANGED</c>，
    /// 而且只有自动降级（<c>_windowedByFallback</c>）才允许重试全屏；用户主动 <c>--windowed</c>
    /// 进来的不会被自动覆盖。
    /// </para>
    /// <para>
    /// <b>为什么决策抽到 <see cref="Decide"/> 而这里只做分派</b>：动作与判据原本揉在一起时，
    /// 只能靠真窗口触发，瞬断保护就没有任何用例能钉住（删掉"零 target 就跳过"仍然全绿）。
    /// 现在每个分支的动作都写在下面这一段 switch 里，判据由纯函数给出、由用例断死。
    /// </para>
    /// </remarks>
    private void OnSelfCheckTick(object? sender, EventArgs e)
    {
        if (!_attached || _windowed || _hwnd == IntPtr.Zero)
        {
            return;
        }

        if (!SessionEnvironment.IsWindowEligibleForOwnershipCheck(_hwnd))
        {
            return;
        }

        var state = _service.GetState();

        // 顺序不能反：先判"这一拍的状态可不可信"，再去探窗口矩形。
        // 反过来的话，「零 target ∧ 矩形也读不到」会落到下面的 RecoverOwnership() → Place() →
        // 窗口化，一次瞬断就把整屏应用永久钉在排障窗口里（见 ShouldSkipSelfCheck 的 remarks）。
        if (ShouldSkipSelfCheck(state))
        {
            // 本拍什么都不做：不调 Place()、不报码。只在第一次跳过时写一行诊断，避免每 2 s 刷。
            if (!_stateUnavailableLogged)
            {
                _stateUnavailableLogged = true;
                System.Diagnostics.Debug.WriteLine(
                    "fullscreen: display state unavailable (no targets); ownership self-check skipped");
            }

            return;
        }

        // 状态可信才复位诊断标志：下次再遇到"读不到"要重新写那行。
        _stateUnavailableLogged = false;

        // 窗口矩形读不到同样不算"在位"（既有处置：交给 Place 重摆/退化）。这条留在决策函数外：
        // 它的入参必须是可用的矩形，"读不到"混进枚举会让纯函数多一条只能靠真机触发的分支。
        if (!SessionEnvironment.TryGetWindowRect(_hwnd, out var rect))
        {
            RecoverOwnership();
            return;
        }

        // coversBottomStrip 在这里就探：它是只读探针（WindowFromPoint），无副作用；
        // 换成"按需再调"会让 Healthy / TaskbarReassert 两支各判一遍，判据又散回两处。
        var action = Decide(
            state,
            rect,
            CachedBuiltInRect(),
            SessionEnvironment.IsRemoteSession(),
            SessionEnvironment.WindowCoversBottomStrip(_hwnd));

        switch (action)
        {
            case SelfCheckAction.Skip:
                // 上面已判过（ShouldSkipSelfCheck），这里只为让 switch 穷尽全部取值：
                // 真走到说明两个判据的入参被人改岔了，保守起跳（不迁移、不报码）。
                return;

            case SelfCheckAction.UnresolvedTarget:
                // 有 target 却解析不出目标屏（远程会话 / 一块活动屏都没有）：这是"真无解"而不是
                // "读不到"，既有契约仍是交给 Place() 的窗口化分支——启动期该降级就降级。
                RecoverOwnership();
                return;

            case SelfCheckAction.Migrate:
                // 窗口不在目标屏上（可能还有未提交的拓扑变更）：先按需回滚，再 Place()。
                RecoverOwnership();
                return;

            case SelfCheckAction.TaskbarReassert:
                // 窗口在屏 ≠ 盖住任务栏：Topmost 带内 z 序会被任务栏反超（370 实测）。
                // 点不中就重新压一次；只在状态翻转时报一次，避免每 2 s 刷日志。
                if (!_taskbarReasserted)
                {
                    // 不进状态条：这是"系统自己修正了一次摆放"的内部动作，用户既做不了什么、
                    // 也不需要知道（原先这里写的是"任务栏浮到全屏之上 → 重新压 Topmost（R-1）"，
                    // R-1 是需求编号，术语与编号都不该出现在产品界面上）。诊断走 Debug 输出。
                    System.Diagnostics.Debug.WriteLine("fullscreen: taskbar overlapped bottom strip; reasserting topmost");
                    _taskbarReasserted = true;
                }

                Place();
                return;

            case SelfCheckAction.Healthy:
                break;
        }

        _taskbarReasserted = false;
    }

    /// <summary>自检判"不在位"后的处置：有未提交拓扑先回滚，再重新摆放。</summary>
    /// <remarks>
    /// 回滚要同步取结果：服务的方法内部无 IO 等待（返回已完成的 <c>Task</c>），
    /// 用 <c>async void</c> 反而会让"回滚 → 迁移"两段之间被别的消息插入。
    /// </remarks>
    private void RecoverOwnership()
    {
        _taskbarReasserted = false;

        if (HasUncommittedChange)
        {
            var result = _service.RestoreLastConfigAsync().GetAwaiter().GetResult();
            HasUncommittedChange = false;
            _report(result.Code, LocalizedText.Format("S.Shell.OffscreenRolledBack", ("detail", result.Message)));
        }
        else
        {
            // 只迁窗口、不动拓扑：这是用户自己的窗口跑到屏外时的唯一正确处置。
            _report(null, LocalizedText.Format("S.Shell.OffscreenMigrated"));
        }

        Place();
    }

    private IntPtr OnWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != NativeUi.WmDisplayChange && msg != NativeUi.WmDpiChanged)
        {
            return IntPtr.Zero;
        }

        // 不吞消息：WPF 自己要处理 WM_DPICHANGED（PerMonitorV2 的非客户区/字体度量）。
        // 放到 Loaded 优先级再重算，保证本次布局已经跑完，量到的是新尺寸。
        _window.Dispatcher.BeginInvoke(
            DispatcherPriority.Loaded,
            new Action(() =>
            {
                if (_disposed)
                {
                    return;
                }

                // 自动降级进窗口化不是单向的：外接屏插回来 / RDP 断开后回到控制台 /
                // 启动瞬间读到的"零活动屏"恢复，都应该重新尝试全屏。
                // 之前这里是 `if (_windowed) return;`，于是一次瞬时无解就永久停在排障窗口里，
                // 连"为什么不全屏"的原因码也没了（用户只能重启应用）。
                // 外层重读状态必须**无条件**执行（M13-C 审核）：手动窗口化（非 fallback）时
                // 这里原来直接 return，连 DisplayChanged 都不发——而设置页不可见时 5 s 复核不跑，
                // 于是"隐藏态下插回内置屏，主窗口永远不回来"在窗口化分支原样复现。
                // 先重读再摆放：反过来会在"窗口还藏着"的时候 Place 一次，被守卫挡回等于白丢一拍。
                DisplayChanged?.Invoke(this, EventArgs.Empty);

                if (_windowed)
                {
                    if (!_windowedByFallback)
                    {
                        return;   // 手动窗口化：只重读状态，不重摆几何
                    }

                    _windowed = false;
                    _windowedByFallback = false;
                }

                Place();
                Placed?.Invoke(this, EventArgs.Empty);
            }));

        handled = false;
        return IntPtr.Zero;
    }
}

/// <summary>
/// 2 s 自检一拍的动作（<see cref="FullscreenShell.Decide"/> 的输出）。
/// </summary>
/// <remarks>
/// <b>为什么用枚举而不是几个 bool</b>：原来"跳不跳过 / 迁不迁移 / 要不要重压任务栏"散在三条
/// 互斥判断里，读代码时无法一眼看出这一拍到底只做一件事。枚举把"优先级"写进类型：
/// <see cref="Skip"/> 必须最先判（信息不足），<see cref="UnresolvedTarget"/> 次之（真无解），
/// 再是几何（<see cref="Migrate"/>），最后才是任务栏带（<see cref="TaskbarReassert"/>）。
/// 每拍有且只有一个动作，也就只有一条路径能被用例钉住。
/// </remarks>
internal enum SelfCheckAction
{
    /// <summary>读不到任何显示器：整拍跳过（不迁移、不报码）。<b>瞬断保护就落在这个值上。</b></summary>
    Skip = 0,

    /// <summary>读到了显示器但解析不出目标屏（远程会话 / 无活动屏）：交给既有降级路径。</summary>
    UnresolvedTarget = 1,

    /// <summary>窗口不在目标屏内：回滚未提交拓扑（若有）并重摆。</summary>
    Migrate = 2,

    /// <summary>窗口在目标屏内但没盖住屏底的任务栏带：重压 Topmost。</summary>
    TaskbarReassert = 3,

    /// <summary>在位且盖住底条：什么都不做。</summary>
    Healthy = 4,
}
