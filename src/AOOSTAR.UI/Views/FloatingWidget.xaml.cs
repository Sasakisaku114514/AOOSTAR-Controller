using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AOOSTAR.UI.Services;
using AOOSTAR.UI.Services.Ipc;
using AOOSTAR.UI.ViewModels;

namespace AOOSTAR.UI.Views;

/// <summary>
/// 贴边悬浮框（M13-C）：仅外接形态下的常驻读数与主窗口入口。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么它自己订阅快照中枢</b>：<c>ReadAsync</c> 是发请求不是缓存，悬浮框再读一次就是
/// 每拍多一条 IPC（见 <see cref="SnapshotHub"/>）。这里只消费后台采样器已经拿到的帧，
/// 主窗口隐藏与否都不影响数据——采样器的生命周期跟随窗口，不跟随页面。
/// </para>
/// <para>
/// <b>为什么收起/展开用 <see cref="DoubleAnimation"/> 且 <c>FillBehavior=Stop</c></b>：
/// <c>HoldEnd</c> 会把动画值钉在属性上，之后每次 <c>Width = …</c> 都被动画覆盖，
/// 于是"收起一次之后再也展不开"——只在真机上点两下才会发现。Stop 让动画结束后回到基值，
/// 基值由本类显式设置。
/// </para>
/// <para>
/// <b>为什么坐标全走 Win32 物理像素</b>：吸附阈值 24 是物理像素（与
/// <see cref="DisplayLayoutGeometry.SnapAxis"/> 同口径），而窗口的 DIP 尺寸在多 DPI 下
/// 与物理尺寸差一个系数；先用 <c>GetWindowRect</c> 取物理尺寸再算落点，就少一次换算。
/// </para>
/// </remarks>
public partial class FloatingWidget : Window
{
    /// <summary>展开宽度（DIP，SDS 定值）。</summary>
    private const double ExpandedWidthDip = 220;

    /// <summary>收起后的竖条宽度（DIP）：8 是"看得见、点得中"的下限（5 寸触屏上仍可命中）。</summary>
    private const double CollapsedWidthDip = 8;

    /// <summary>收起/展开动画时长（毫秒，SDS 定值 120）。</summary>
    private const int AnimationMilliseconds = 120;

    /// <summary>位移小于它（DIP）视为点击而不是拖动。</summary>
    private const double ClickThresholdDip = 4;

    private readonly SnapshotHub _hub;
    private readonly IUiPreferencesStore _preferences;
    private readonly Action _openMainWindow;
    private readonly FloatingWidgetViewModel _viewModel = new();
    private readonly DispatcherTimer _ageTimer;

    private IntPtr _hwnd;
    private bool _allowClose;
    private bool _collapsed;
    private bool _snapped;

    // 拖动期间不许响应进出：DragMove 的模态移动循环里窗口会从光标下方移走，
    // 触发的 MouseLeave 会把正在拖的窗口收成 8 DIP 竖条（用户看到的是"拖到一半消失了"）。
    private bool _dragging;
    private FloatingEdge _edge = FloatingEdge.Right;
    private double _topRatio = 0.5;
    private string? _monitorGdi;

    /// <summary>构造。</summary>
    /// <param name="hub">快照中枢（后台采样器的唯一广播点）。</param>
    /// <param name="preferences">偏好存储（位置三项与开关）。</param>
    /// <param name="openMainWindow">点一下悬浮框要展开主窗口（由壳层提供，悬浮框不持有主窗口引用）。</param>
    internal FloatingWidget(SnapshotHub hub, IUiPreferencesStore preferences, Action openMainWindow)
    {
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _openMainWindow = openMainWindow ?? throw new ArgumentNullException(nameof(openMainWindow));

        InitializeComponent();
        DataContext = _viewModel;

        // 没有新帧时也要能把读数降级成 --：年龄判据只在"现在"这一刻成立，
        // 而快照一到就不再触发任何事件（读失败时中枢根本不发布）。
        _ageTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _ageTimer.Tick += OnAgeTick;

        _hub.Updated += OnSnapshotUpdated;
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
    }

    /// <summary>
    /// 由壳层在关闭主窗口时调用（<c>Owner=null</c> 之后系统不会替我们收掉它）。
    /// </summary>
    /// <remarks>
    /// <b>为什么必须有一个"放行"标志</b>：用户按 Alt+F4 关悬浮框时 <see cref="OnWindowClosing"/>
    /// 会取消关闭并展开主窗口（见那里的注释）。程序退出时若也走那条路径，主窗口已经关闭而悬浮框
    /// 拒绝关闭——进程会留下一个"没有任何窗口、托盘也没了"的孤儿。
    /// </remarks>
    internal void CloseForShutdown()
    {
        _allowClose = true;
        Close();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_hub.Last is { } last)
        {
            _viewModel.Apply(last, _hub.PublishAt);
        }
        else
        {
            // 首帧还没到：显式刷一次，保证三行是 -- 而不是 XAML 里的初值（两者恰好相同，
            // 但这条路径要能被"后续改动初值"时立刻暴露）。
            _viewModel.Update(Environment.TickCount64);
        }

        _ageTimer.Start();
    }

    private void OnAgeTick(object? sender, EventArgs e) => _viewModel.Update(Environment.TickCount64);

    private void OnSnapshotUpdated(object? sender, SensorSnapshot snapshot)
    {
        if (!Dispatcher.CheckAccess())
        {
            // 中枢由后台采样器发布；本窗口的绑定只能在 UI 线程上改。
            _ = Dispatcher.BeginInvoke(new Action(() => _viewModel.Apply(snapshot, _hub.PublishAt)));
            return;
        }

        _viewModel.Apply(snapshot, _hub.PublishAt);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        RestorePosition();
    }

    /// <summary>按偏好恢复落点（显示器名失效 → 主屏；比例越界 → 夹回）。</summary>
    private void RestorePosition()
    {
        if (!NativeUi.GetWindowRect(_hwnd, out var rect))
        {
            return;
        }

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        _monitorGdi = _preferences.ReadFloatingMonitor();
        _edge = _preferences.ReadFloatingEdge();
        _topRatio = _preferences.ReadFloatingTopRatio();

        var position = FloatingGeometry.ComputeSnappedLocation(ReadScreens(), _monitorGdi, _edge, _topRatio, width, height);
        MoveTo(position.Left, position.Top);

        _monitorGdi = position.MonitorGdi;
        _edge = position.Edge;
        _topRatio = position.TopRatio;
        _snapped = true;
    }

    /// <summary>拖动结束：贴边则吸附并收起；不贴边则只记位置语义（下次启动仍回边）。</summary>
    /// <remarks>
    /// <b>为什么不贴边也保存</b>：偏好只有"屏 + 边 + 比例"三项（SDS §4），没有自由坐标。
    /// 不保存等于用户每次开机都要重新拖一次；保存成"最近的边 + 当前比例"至少让下一次启动
    /// 落在用户意图附近，且永远是合法的贴边形态。
    /// </remarks>
    private void SnapAfterDrag()
    {
        if (!NativeUi.GetWindowRect(_hwnd, out var rect))
        {
            return;
        }

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var screen = ScreenOf(_hwnd);
        if (screen is not { } current)
        {
            return;
        }

        var travel = current.Height - height;
        var ratio = travel > 0 ? (rect.Top - current.Top) / travel : 0.5;
        ratio = double.IsFinite(ratio) ? Math.Clamp(ratio, 0, 1) : 0.5;

        var snappedEdge = FloatingGeometry.FindSnapEdge(current, rect.Left, width, FloatingGeometry.SnapThresholdPixels);
        var edge = snappedEdge ?? NearestEdge(current, rect.Left, width);

        _monitorGdi = current.Gdi;
        _edge = edge;
        _topRatio = ratio;

        // 拖到中间之后就不再是"贴边窗"：下一次划出窗口不该把它收成竖条。
        _snapped = snappedEdge is not null;
        if (_snapped)
        {
            var position = FloatingGeometry.ComputeSnappedLocation(
                [current], current.Gdi, edge, ratio, width, height);
            MoveTo(position.Left, position.Top);
            Collapse();
        }

        _preferences.SaveFloatingMonitor(_monitorGdi);
        _preferences.SaveFloatingEdge(_edge);
        _preferences.SaveFloatingTopRatio(_topRatio);
    }

    /// <summary>把窗口按物理像素挪到指定左/上边缘（不改尺寸、不改 z 序、不抢焦点）。</summary>
    private void MoveTo(double left, double top)
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        // 落点必须是有限值：NaN/Infinity 会让 SetWindowPos 直接失败，窗口停在原处而没有任何提示。
        if (!double.IsFinite(left) || !double.IsFinite(top))
        {
            return;
        }

        _ = NativeUi.SetWindowPos(
            _hwnd,
            IntPtr.Zero,
            (int)Math.Round(left),
            (int)Math.Round(top),
            0,
            0,
            NativeUi.SwpNoSize | NativeUi.SwpNoZOrder | NativeUi.SwpNoActivate);
    }

    /// <summary>窗口此刻所在的显示器工作区（最近的显示器；枚举失败时 <c>null</c>）。</summary>
    private static FloatingScreen? ScreenOf(IntPtr hwnd)
    {
        var monitor = NativeUi.MonitorFromWindow(hwnd, NativeUi.MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
        {
            return null;
        }

        var info = new NativeUi.MonitorInfoEx { CbSize = Marshal.SizeOf<NativeUi.MonitorInfoEx>() };
        if (!NativeUi.GetMonitorInfo(monitor, ref info))
        {
            return null;
        }

        return new FloatingScreen(
            info.SzDevice,
            info.Work.Left,
            info.Work.Top,
            info.Work.Right - info.Work.Left,
            info.Work.Bottom - info.Work.Top,
            (info.Flags & NativeUi.MonitorInfoPrimary) != 0);
    }

    /// <summary>枚举当前全部显示器（按偏好里的 GDI 名找回上次那块屏）。</summary>
    private static IReadOnlyList<FloatingScreen> ReadScreens()
    {
        var screens = new List<FloatingScreen>();

        // 委托必须在枚举期间存活：内联 lambda 可能在原生回调途中被 GC 回收（只在副屏机器上偶发）。
        NativeUi.MonitorEnumProc callback = (monitor, _, _, _) =>
        {
            var info = new NativeUi.MonitorInfoEx { CbSize = Marshal.SizeOf<NativeUi.MonitorInfoEx>() };
            if (NativeUi.GetMonitorInfo(monitor, ref info))
            {
                screens.Add(new FloatingScreen(
                    info.SzDevice,
                    info.Work.Left,
                    info.Work.Top,
                    info.Work.Right - info.Work.Left,
                    info.Work.Bottom - info.Work.Top,
                    (info.Flags & NativeUi.MonitorInfoPrimary) != 0));
            }

            return true;
        };

        _ = NativeUi.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        return screens;
    }

    /// <summary>窗口中心落在工作区中点哪一侧，就记哪条边（不贴边时的持久化语义）。</summary>
    private static FloatingEdge NearestEdge(FloatingScreen screen, double left, double width) =>
        left + (width / 2) < screen.Left + (screen.Width / 2) ? FloatingEdge.Left : FloatingEdge.Right;

    private void OnCardMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        // 收起态上按下先展开：用户瞄的是"点它"，不该先去猜自己点的是 8 DIP 的条。
        Expand();

        var startLeft = Left;
        var startTop = Top;

        // DragMove 阻塞到松开为止：返回时窗口已在最终位置，位移差就是"拖了多远"的全部事实。
        _dragging = true;
        try
        {
            DragMove();
        }
        finally
        {
            _dragging = false;
        }

        if (Math.Abs(Left - startLeft) + Math.Abs(Top - startTop) < ClickThresholdDip)
        {
            _openMainWindow();
            return;
        }

        SnapAfterDrag();
    }

    private void OnCardMouseEnter(object sender, MouseEventArgs e)
    {
        if (!_dragging)
        {
            Expand();
        }
    }

    private void OnCardMouseLeave(object sender, MouseEventArgs e)
    {
        if (_dragging)
        {
            return;
        }

        // 只收"贴过边"的：自由拖动中鼠标划出窗口就收成条，会让用户以为窗口被吃掉了。
        if (_snapped)
        {
            Collapse();
        }
    }

    private void Collapse()
    {
        if (_collapsed)
        {
            return;
        }

        _collapsed = true;
        ContentPanel.Visibility = Visibility.Hidden;
        AnimateWidth(ExpandedWidthDip, CollapsedWidthDip);
    }

    private void Expand()
    {
        if (!_collapsed)
        {
            return;
        }

        _collapsed = false;
        ContentPanel.Visibility = Visibility.Visible;
        AnimateWidth(CollapsedWidthDip, ExpandedWidthDip);
    }

    /// <summary>宽度动画；贴右边时同步平移左边缘，让"贴着的那条边"不动。</summary>
    /// <remarks>
    /// <b>为什么同时动 Left</b>：只改宽度会让右边贴边的窗口"往里缩"，收起后那条 8 DIP 竖条
    /// 停在离屏幕边缘 212 DIP 的地方——用户看到的是一条漂在内容上的细线，而不是贴边条。
    /// 两个属性用同一时长同时启动，布局上就是一次缩放。
    /// </remarks>
    private void AnimateWidth(double from, double to)
    {
        var duration = new Duration(TimeSpan.FromMilliseconds(AnimationMilliseconds));
        var keepRight = _edge == FloatingEdge.Right;
        var fromLeft = Left;
        var toLeft = keepRight ? fromLeft + (from - to) : fromLeft;

        // 先写基值再挂动画：FillBehavior=Stop 的动画结束后回落到基值，基值必须就是目标值。
        Width = to;
        if (keepRight)
        {
            Left = toLeft;
        }

        BeginAnimation(WidthProperty, new DoubleAnimation(from, to, duration) { FillBehavior = FillBehavior.Stop });
        if (keepRight)
        {
            BeginAnimation(LeftProperty, new DoubleAnimation(fromLeft, toLeft, duration) { FillBehavior = FillBehavior.Stop });
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose)
        {
            return;
        }

        // Alt+F4 不能让"UI 全没了但进程还在"：取消关闭并把用户送回主窗口
        // （托盘在 Win11 会被折进溢出区，不能当作唯一入口）。
        e.Cancel = true;
        _openMainWindow();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _ageTimer.Stop();
        _ageTimer.Tick -= OnAgeTick;

        // 中枢的生命周期比本窗口长：不解绑就会留一个已关闭窗口的订阅（主窗口重建时尤其明显）。
        _hub.Updated -= OnSnapshotUpdated;
    }
}
