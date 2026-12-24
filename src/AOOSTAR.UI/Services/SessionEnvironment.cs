using AOOSTAR.Application.Display;

namespace AOOSTAR.UI.Services;

/// <summary>
/// 会话环境采集：<c>SM_REMOTESESSION</c> / <c>GetDpiForWindow</c> / 窗口物理矩形。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么单独一层</b>：应用层拿不到系统度量（<c>AOOSTAR.Application</c> 是 <c>net10.0</c>，
/// 而 <c>BuiltInDisplayResolver.ResolveTarget(state, isRemoteSession)</c> 与
/// 缩放契约 <c>renderScale = min(1, 物理宽/1920)/dpi</c> 都要这两个值。
/// 采集责任在 UI（<c>net10.0-windows</c>），注入责任也在这里——服务那边只接一个委托，
/// 不缓存值（RDP 可以在运行期连入/断开）。
/// </para>
/// <para>
/// <b>全部返回 bool 而不是抛异常</b>：<c>Loaded</c> 时刻句柄可能还没建好、
/// <c>GetDpiForWindow</c> 在 395 上实测返回过 0（SDS #73.9）。这些是时序事实而非缺陷，
/// 调用方据此"这一拍不算缩放"即可；抛出来会打断窗口的第一帧。
/// </para>
/// </remarks>
public static class SessionEnvironment
{
    /// <summary>DPI 的基准（96 = 100%）。</summary>
    public const double BaseDpi = 96.0;

    /// <summary>窗口最小化时 <c>GetWindowRect</c> 的哨兵坐标（SDS #73.7）。</summary>
    public const int MinimizedSentinel = -32000;

    /// <summary>
    /// 是否远程会话（<c>SM_REMOTESESSION != 0</c>）。
    /// </summary>
    /// <remarks>
    /// <b>每次现取、不缓存</b>：RDP 可以在 UI 运行期间连入/断开（#81.3 的原话）。
    /// 缓存成字段会让"会话中途变成远程"之后的所有判定停在错误的一侧，
    /// 而那一侧最贵的错误是在远程会话里真的执行 <c>SetMode</c>（写机器级显示库且退出不还原）。
    /// </remarks>
    public static bool IsRemoteSession()
    {
        if (NativeUi.GetSystemMetrics(NativeUi.SmRemoteSession) != 0)
        {
            return true;
        }

        // <b>再兜一层会话号</b>：`SM_REMOTESESSION` 只反映 RDP / 远程控制台，
        // 通过 SSH（或服务、计划任务）在会话 0 跑起来的进程该值是 0 —— 看起来"不是远程"，
        // 实则根本不在用户的交互会话里。此时一旦执行 SetDisplayConfig，改的是
        // 用户当前看不到的那套桌面，且退出不会还原。
        // 判据很便宜：本进程所在会话 == 活动控制台会话，才算"在用户面前"。
        // 查不到会话号时按"不安全"处理（宁可拒绝改拓扑，也不要盲改）。
        if (NativeUi.WTSGetActiveConsoleSessionId() == uint.MaxValue)
        {
            // 没有活动控制台（纯远程/无登录）：这不是"用户正看着"的场景。
            return true;
        }

        if (!NativeUi.ProcessIdToSessionId((uint)Environment.ProcessId, out var sessionId))
        {
            return true;
        }

        return sessionId != NativeUi.WTSGetActiveConsoleSessionId();
    }

    /// <summary>读窗口的 DPI 缩放系数（<c>GetDpiForWindow / 96</c>）。</summary>
    /// <param name="hwnd">窗口句柄。</param>
    /// <param name="dpiScale">成功时为 <c>dpi/96</c>；失败时为 0。</param>
    /// <remarks>
    /// <b>这里是"物理 = 设计 × renderScale × dpi"里那个 dpi 的唯一来源</b>（SDS §2.1）。
    /// 返回 0 的两种情形都真实出现过：句柄为 0（窗口还没建），
    /// 以及 <c>Loaded</c> 时刻取到 0（395 实测）。两种都必须由调用方"这一拍跳过"，
    /// 不能拿 0 去除（<see cref="UiScaleScope.TryApply"/> 会返回 <c>false</c>）。
    /// </remarks>
    public static bool TryGetDpiScale(IntPtr hwnd, out double dpiScale)
    {
        if (hwnd == IntPtr.Zero)
        {
            dpiScale = 0;
            return false;
        }

        var dpi = NativeUi.GetDpiForWindow(hwnd);
        if (dpi == 0)
        {
            dpiScale = 0;
            return false;
        }

        dpiScale = dpi / BaseDpi;
        return true;
    }

    /// <summary>读窗口的物理像素矩形。</summary>
    /// <param name="hwnd">窗口句柄。</param>
    /// <param name="rect">成功时为物理像素矩形（桌面坐标）。</param>
    public static bool TryGetWindowRect(IntPtr hwnd, out DisplayRect rect)
    {
        if (hwnd != IntPtr.Zero && NativeUi.GetWindowRect(hwnd, out var native))
        {
            rect = new DisplayRect(native.Left, native.Top, native.Right, native.Bottom);
            return true;
        }

        rect = default;
        return false;
    }

    /// <summary>
    /// 读窗口的物理宽高（缩放契约的输入，SDS §2.1：<c>renderScale = min(1, 物理宽/1920)/dpi</c>）。
    /// </summary>
    /// <remarks>
    /// <b>口径</b>：这里返回的是 <c>GetWindowRect</c> 的<b>物理像素</b>，<b>不做任何 DIP 换算</b>——
    /// 换算（<c>物理 = 设计 × renderScale × dpi</c>）只在 <see cref="UiScaleScope"/> 里做一次。
    /// 若在此处先除 dpi 再交给缩放契约，就是同一份换算做了两遍（125% 档会少缩 20%）。
    /// </remarks>
    public static bool TryGetPhysicalSize(IntPtr hwnd, out int width, out int height)
    {
        if (TryGetWindowRect(hwnd, out var rect) && rect.Width > 0 && rect.Height > 0)
        {
            width = rect.Width;
            height = rect.Height;
            return true;
        }

        width = 0;
        height = 0;
        return false;
    }

    /// <summary>
    /// 读窗口客户区的物理宽高（窗口化排障态用）。
    /// </summary>
    /// <remarks>
    /// <b>为什么需要它</b>：全屏壳是 <c>WindowStyle=None</c>，窗口矩形与客户区相等；
    /// 但 <c>--windowed</c> 排障态有标题栏与边框，用窗口矩形算内容高会把状态条挤出客户区
    /// （表现为"窗口化之后状态条看不见"）。全屏态的判据仍按 SDS #75.1 用窗口物理宽。
    /// <para>
    /// <b>口径</b>：同样是<b>物理像素</b>，不在这里做 DIP 换算（见 <see cref="TryGetPhysicalSize"/>）。
    /// </para>
    /// </remarks>
    public static bool TryGetClientSize(IntPtr hwnd, out int width, out int height)
    {
        if (hwnd != IntPtr.Zero && NativeUi.GetClientRect(hwnd, out var rect) && rect.Right > 0 && rect.Bottom > 0)
        {
            width = rect.Right - rect.Left;
            height = rect.Bottom - rect.Top;
            return true;
        }

        width = 0;
        height = 0;
        return false;
    }

    /// <summary>
    /// 窗口当前是否挂在某块显示器上（<c>MonitorFromWindow(MONITOR_DEFAULTTONULL) != NULL</c>）。
    /// </summary>
    /// <remarks>
    /// 用 <c>MONITOR_DEFAULTTONULL</c> 而不是 <c>DEFAULTTOPRIMARY</c>：后者在窗口脱屏时
    /// 会<b>返回主屏句柄</b>，"是否脱屏"这个判断就永远为假（SDS #73.7 明确写死前者）。
    /// </remarks>
    /// <summary>
    /// 窗口底部条带的中心点是否仍命中本窗口。
    /// </summary>
    /// <remarks>
    /// 全屏矩形对了 ≠ 盖住了任务栏：任务栏同样是 Topmost 带，z 序会被它反超
    /// （370 实机验收实测：矩形全对但 <c>WindowFromPoint</c> 命中的是任务栏）。
    /// 所以 2 s 自检里要用"点一下"来验，点不中就重新压 Topmost。
    /// </remarks>
    public static bool WindowCoversBottomStrip(IntPtr hwnd)
    {
        if (!TryGetWindowRect(hwnd, out var rect))
        {
            return false;
        }

        var probe = new NativeUi.PointStruct
        {
            X = rect.Left + (rect.Width / 2),
            Y = rect.Bottom - 8,
        };
        return NativeUi.WindowFromPoint(probe) == hwnd;
    }

    public static bool IsAttachedToAnyMonitor(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && NativeUi.MonitorFromWindow(hwnd, NativeUi.MonitorDefaultToNull) != IntPtr.Zero;

    /// <summary>
    /// 窗口是否"值得做归属判定"（<c>IsWindowVisible && !IsIconic</c> 且矩形不是最小化哨兵）。
    /// </summary>
    /// <remarks>
    /// <b>这三条前置是必需的</b>：用户按 Win+D 或最小化时窗口本来就不在任何显示器上，
    /// 2 s 自检若不加这层过滤，会每分钟 30 次把用户自己最小化的窗口"迁回来"，
    /// 顺带（在有未提交变更时）反复回滚显示配置——看起来像"程序自己在乱改屏幕"。
    /// </remarks>
    public static bool IsWindowEligibleForOwnershipCheck(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeUi.IsWindowVisible(hwnd) || NativeUi.IsIconic(hwnd))
        {
            return false;
        }

        if (!TryGetWindowRect(hwnd, out var rect))
        {
            return false;
        }

        return !(rect.Left == MinimizedSentinel && rect.Top == MinimizedSentinel);
    }
}
