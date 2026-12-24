namespace AOOSTAR.Application.Display;

/// <summary>
/// 全屏摆放的几何计算（SDS §5.7 #73.2–#73.4、#75.4）。
/// </summary>
/// <remarks>
/// <para>
/// <b>只算，不做</b>：真正的 <c>SetWindowPos</c> 在 UI 层（那需要窗口句柄，而句柄不许进
/// Application —— §4.7 第 2 条：<c>nint</c> 不出实现层）。这里输出的是"应该摆成什么样"，
/// 于是「整屏 vs 工作区」「DPI 换算」「越界钳制」都能在无窗口的测试里断言。
/// </para>
/// <para>
/// <b>为什么是整屏而不是工作区</b>：370 实测整屏 <c>(0,0,1920,1080)</c>、工作区
/// <c>(0,0,1920,1032)</c>。按工作区摆会露出 48 px 的任务栏，而这块屏是被当作"嵌入式面板"用的，
/// 露出任务栏既难看也会被误触。任务栏由 <c>Topmost</c> 压下去。
/// </para>
/// </remarks>
public static class FullscreenPlacement
{
    /// <summary>
    /// 窗口化排障态的窗口宽（物理像素）。
    /// </summary>
    /// <remarks>
    /// <b>1280 是按"页签格仍然可读"取的</b>（SDS §5.5 / U-04）：内容坐标系恒为 1920 设计 DIP，
    /// 窗口化后由 <c>LayoutTransform</c> 缩到 <c>1280/1920 = 0.667</c>；等分导航每格 258 设计 DIP
    /// （≈172 物理 px），「图标 32 + 间距 8 + 页名 133」的自然宽 205 设计 DIP 仍装得下，
    /// 122 高的页签缩到 ≈81 物理 px 也仍在 44 DIP 触控下限之上。
    /// 旧值 1024 会把整幅缩到 0.533：每格 ≈137 物理 px、页签高 ≈65 px，一格塞"图标 + 页名"开始不可读。
    /// （页签的 <c>MinWidth</c> 已在等分改造时删掉，"7 × 220 = 1540 溢出"不再是这里的理由。）
    /// </remarks>
    public const int WindowedWidth = 1280;

    /// <summary>窗口化排障态的窗口高（物理像素，1280×720 的 16:9）。</summary>
    public const int WindowedHeight = 720;

    /// <summary>目标屏的整屏物理矩形（<b>含任务栏</b>）。</summary>
    public static DisplayRect PhysicalBounds(DisplayTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.Bounds;
    }

    /// <summary>整屏物理矩形展开成"左/上/宽/高"（<c>SetWindowPos</c> 的入参形态）。</summary>
    public static (int Left, int Top, int Width, int Height) NativeRect(DisplayTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var bounds = target.Bounds;
        return (bounds.Left, bounds.Top, bounds.Width, bounds.Height);
    }

    /// <summary>
    /// 窗口是否还落在任一块活动屏上（<c>MonitorFromWindow(..., MONITOR_DEFAULTTONULL) != NULL</c>
    /// 的几何投影，#73.7 的 2 s 自检用）。
    /// </summary>
    /// <remarks>
    /// 用<b>相交</b>而不是包含：窗口比屏大（或跨屏）时包含判定为假，会把一个完全看得见的窗口
    /// 判成"脱屏"并每 2 s 迁一次，形成抖动。
    /// </remarks>
    public static bool IsOnAnyDisplay(DisplayRect window, IReadOnlyList<DisplayTarget> active)
    {
        ArgumentNullException.ThrowIfNull(active);

        foreach (var target in active)
        {
            if (window.IntersectsWith(target.Bounds))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 窗口化窗口在给定视口里的左上角（居中 + 钳进视口）。
    /// </summary>
    /// <remarks>
    /// <b>为什么要单独一个函数</b>（SDS §5.5）：旧实现居中到 <c>SystemParameters.WorkArea</c>，
    /// 那是<b>主屏 = 外接</b>的工作区——内置屏（5 寸面板）上的窗口会跑到用户没在看的那块屏上。
    /// 视口由调用方按"内置矩形/缓存"算好后传进来，这里只做纯几何，于是"居中到哪块屏"
    /// 可以被单测钉死，而不必把机器改成双屏。
    /// </remarks>
    /// <param name="viewport">居中目标矩形（内置屏整屏矩形，或退化的活动屏矩形）。</param>
    /// <param name="width">窗口宽（物理像素）。</param>
    /// <param name="height">窗口高（物理像素）。</param>
    public static (double X, double Y) WindowedOrigin(DisplayRect viewport, double width, double height)
    {
        var x = viewport.Left + ((viewport.Width - width) / 2);
        var y = viewport.Top + ((viewport.Height - height) / 2);

        // 视口比窗口小时居中会得到负偏移，钳回去保证标题栏在屏内（可拖动）。
        return ClampIntoViewport(x, y, width, height, viewport);
    }

    /// <summary>
    /// 把窗口左上角钳进视口，使 <c>[x, x+w] × [y, y+h]</c> 落在 <paramref name="viewport"/> 内。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 恢复保存过的窗口位置时必须钳：显示器可能已经拔掉/换了分辨率，
    /// 直接用旧坐标会把窗口摆到不存在的桌面区域，用户看到的是"程序启动了但界面上没有"。
    /// </para>
    /// <para>
    /// 窗口比视口还大时上界会小于下界，此时钳到下界（<c>Left</c>/<c>Top</c>）——
    /// 保证左上角（标题栏/菜单）可见，多余部分溢出到屏外。反过来钳到上界会让左上角跑出屏外，
    /// 用户连拖动都做不到。
    /// </para>
    /// </remarks>
    public static (double X, double Y) ClampIntoViewport(double x, double y, double w, double h, DisplayRect viewport)
    {
        var maxX = Math.Max(viewport.Left, viewport.Right - w);
        var maxY = Math.Max(viewport.Top, viewport.Bottom - h);

        // NaN 会让 Math.Clamp 抛 ArgumentException；NaN 只可能来自调用方的算术 bug，
        // 这里直接落到下界（比崩在窗口恢复路径上更安全）。
        var clampedX = double.IsNaN(x) ? viewport.Left : Math.Clamp(x, viewport.Left, maxX);
        var clampedY = double.IsNaN(y) ? viewport.Top : Math.Clamp(y, viewport.Top, maxY);
        return (clampedX, clampedY);
    }
}
