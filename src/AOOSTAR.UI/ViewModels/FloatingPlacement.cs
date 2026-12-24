namespace AOOSTAR.UI.ViewModels;

using AOOSTAR.UI.Services;
using AOOSTAR.UI.Views;

/// <summary>
/// 一块显示器的工作区（<b>物理像素</b>）：悬浮框吸附与位置持久化的唯一坐标系。
/// </summary>
/// <param name="Gdi">GDI 设备名（<c>\\.\DISPLAYn</c>），偏好里存的就是它。</param>
/// <param name="Left">工作区左边缘（桌面坐标，物理像素）。</param>
/// <param name="Top">工作区上边缘。</param>
/// <param name="Width">工作区宽（不含任务栏那一条的另一侧）。</param>
/// <param name="Height">工作区高（<b>不含任务栏</b>：贴底被任务栏盖住等于看不见）。</param>
/// <param name="IsPrimary">是否主屏（存过的 GDI 名失效时的回退目标）。</param>
internal readonly record struct FloatingScreen(
    string Gdi,
    double Left,
    double Top,
    double Width,
    double Height,
    bool IsPrimary);

/// <summary>悬浮框的落点（物理像素）与这次落点对应的持久化语义。</summary>
/// <param name="MonitorGdi">落点所在显示器。</param>
/// <param name="Left">窗口左边缘（物理像素）。</param>
/// <param name="Top">窗口上边缘（物理像素）。</param>
/// <param name="TopRatio">纵向比例（已夹到 <c>[0,1]</c>）。</param>
/// <param name="Edge">贴的是哪一条边。</param>
internal readonly record struct FloatingPosition(
    string MonitorGdi,
    double Left,
    double Top,
    double TopRatio,
    FloatingEdge Edge);

/// <summary>
/// 悬浮框的纯几何（M13-C）：贴边落点与"拖到哪算贴边"。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么与窗口事件流分开</b>：拖拽本身要真机，但"贴左/贴右/比例钳制/监视器名失效"这四件事
/// 是可以逐值断言的。放进窗口代码里就只能靠人拖一遍看对不对，而那正是最容易"看着差不多"的地方。
/// </para>
/// <para>
/// <b>单位一律物理像素</b>（与 <see cref="DisplayLayoutGeometry.SnapAxis"/> 的口径一致）：
/// 混合 DPI 下用 DIP 判定会让"24 px 的吸附手感"在 200% 屏上变成 48 px，
/// 而落点最终又必须回到物理坐标去调 <c>SetWindowPos</c>——中间换一次单位就多一次系数乘错的机会。
/// </para>
/// </remarks>
internal static class FloatingGeometry
{
    /// <summary>吸附阈值（<b>物理像素</b>，SDS 定值 24）：拖到离工作区左/右边缘这么近就算贴边。</summary>
    public const double SnapThresholdPixels = 24;

    /// <summary>没有任何显示器（枚举失败）时的兜底工作区。</summary>
    /// <remarks>
    /// 只用于"连主屏都读不到"的极端情形：此时窗口总得落在一个有限坐标上，
    /// 否则 <c>NaN</c>/<c>Infinity</c> 会让 <c>SetWindowPos</c> 直接拒绝。
    /// 不用屏幕参数猜（读不到屏时那些值同样不可信）。
    /// </remarks>
    private static readonly FloatingScreen FallbackScreen = new(string.Empty, 0, 0, 1920, 1080, IsPrimary: true);

    /// <summary>按"显示器名 + 贴边方向 + 纵向比例"算出落点（启动恢复与吸附共用）。</summary>
    /// <param name="screens">当前全部显示器（顺序无关）。</param>
    /// <param name="monitorGdi">偏好里存的显示器名；<c>null</c>/失效 → 回退主屏。</param>
    /// <param name="edge">贴哪条边。</param>
    /// <param name="topRatio">纵向比例（可为负或大于 1，内部夹到 <c>[0,1]</c>）。</param>
    /// <param name="width">窗口宽（物理像素）。</param>
    /// <param name="height">窗口高（物理像素）。</param>
    /// <returns>落点与<b>夹过之后</b>的比例（调用方应把夹过的比例写回偏好，而不是写回原值）。</returns>
    public static FloatingPosition ComputeSnappedLocation(
        IReadOnlyList<FloatingScreen> screens,
        string? monitorGdi,
        FloatingEdge edge,
        double topRatio,
        double width,
        double height)
    {
        ArgumentNullException.ThrowIfNull(screens);

        var screen = ResolveScreen(screens, monitorGdi);
        var ratio = double.IsFinite(topRatio) ? Math.Clamp(topRatio, 0, 1) : 0.5;

        // 可用纵向行程：窗口比工作区还高时为负，下面两个 Clamp 会把它按到上边缘。
        var travel = screen.Height - Math.Max(0, height);
        var top = screen.Top + (travel > 0 ? travel * ratio : 0);

        var horizontalTravel = screen.Width - Math.Max(0, width);
        var left = edge == FloatingEdge.Left
            ? screen.Left
            : screen.Left + (horizontalTravel > 0 ? horizontalTravel : 0);

        return new FloatingPosition(screen.Gdi, left, top, ratio, edge);
    }

    /// <summary>
    /// 判断一次拖拽结束时窗口是否落在"贴边阈值"内；是则给出该贴的边。
    /// </summary>
    /// <param name="screen">窗口所在显示器的工作区。</param>
    /// <param name="left">窗口左边缘（物理像素）。</param>
    /// <param name="width">窗口宽（物理像素）。</param>
    /// <param name="threshold">阈值（物理像素）。</param>
    /// <returns>贴边方向；不贴边时 <c>null</c>。</returns>
    /// <remarks>
    /// <b>复用 <see cref="DisplayLayoutGeometry.SnapAxis"/> 而不是另写一段</b>：它的四个候选
    /// （贴内两条 + 跨屏两条）已经把"边缘距离小于阈值"这件事定义清楚了。这里只做一次收窄：
    /// 跨屏那两个候选会算出<b>工作区之外</b>的坐标（贴到屏外侧），夹回后就不再是"贴边"，
    /// 因此必须返回 <c>null</c> 而不是把窗口留在屏外。
    /// </remarks>
    public static FloatingEdge? FindSnapEdge(FloatingScreen screen, double left, double width, double threshold)
    {
        var snapped = DisplayLayoutGeometry.SnapAxis(left, width, screen.Left, screen.Left + screen.Width, threshold);
        var maxLeft = screen.Left + Math.Max(0, screen.Width - width);

        // 0.5 px 容差：SnapAxis 返回的是阈值内最接近的候选，命中的是常量还是原值没有别的判据。
        if (Math.Abs(snapped - screen.Left) < 0.5)
        {
            return FloatingEdge.Left;
        }

        if (Math.Abs(snapped - maxLeft) < 0.5)
        {
            return FloatingEdge.Right;
        }

        return null;
    }

    /// <summary>按 GDI 名找显示器；找不到 → 主屏；连主屏都没有 → 第一块；空清单 → 兜底工作区。</summary>
    /// <param name="screens">当前全部显示器。</param>
    /// <param name="monitorGdi">偏好里存的显示器名。</param>
    private static FloatingScreen ResolveScreen(IReadOnlyList<FloatingScreen> screens, string? monitorGdi)
    {
        if (screens.Count == 0)
        {
            return FallbackScreen;
        }

        if (!string.IsNullOrWhiteSpace(monitorGdi))
        {
            foreach (var screen in screens)
            {
                if (string.Equals(screen.Gdi, monitorGdi, StringComparison.OrdinalIgnoreCase))
                {
                    return screen;
                }
            }
        }

        foreach (var screen in screens)
        {
            if (screen.IsPrimary)
            {
                return screen;
            }
        }

        return screens[0];
    }
}
