namespace AOOSTAR.UI.Views;

using AOOSTAR.Application.Display;

/// <summary>
/// 位置编辑窗口的纯几何（B1.5-d）：吸附判定与 DPI 换算系数。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么抽成静态纯函数</b>：吸附阈值与换算是"拖完之后落点对不对"的唯一定义，
/// 挂在窗口事件流里就没法用例钉住（拖拽本身要真机）。这里只给"输入 → 输出"，
/// 事件流负责取当前值喂进来。
/// </para>
/// <para>
/// <b>吸附与落点的单位口径是物理像素（审核 P1-1）</b>：混合 DPI 下若吸附在被拖屏自己的
/// DIP 空间进行、落点又统一乘锚系数，"贴锚左/上外侧"两个候选换算回物理会多乘一次
/// 系数——要么与锚重叠约 20% 被规划器拒绝（用户看到"吸附成功、一点应用就报拒绝"），
/// 要么静默产生非意图 gap。画布<b>显示</b>仍按各屏系数换算（位置沿锚系数、尺寸按各屏系数，
/// 见 <see cref="DisplayLayoutWindow"/> 的 remarks），但那只决定"画多大"，不决定"落哪里"。
/// </para>
/// </remarks>
internal static class DisplayLayoutGeometry
{
    /// <summary>
    /// 吸附阈值（DIP，96 参考系）：被拖矩形边缘与锚屏边缘的距离小于它时对齐。
    /// </summary>
    /// <remarks>
    /// 8 DIP 与 Windows 显示设置的手感一致：太小学不动（要停在离对齐 1 DIP 处），
    /// 太大抢操作（想留 5 DIP 缝隙会被吸走）。调用点把它乘锚系数换算成物理像素再喂给
    /// <see cref="SnapAxis"/>——手感按 DIP 定义，判定按物理像素执行。
    /// </remarks>
    public const double SnapThresholdDip = 8;

    /// <summary>
    /// 单轴吸附：返回被拖矩形在该轴上应对齐到的坐标（矩形左/上边缘，相对锚原点）。
    /// </summary>
    /// <param name="moving">当前被拖矩形边缘坐标（左/上边缘）。</param>
    /// <param name="size">被拖矩形该轴尺寸（<b>物理像素</b>）。</param>
    /// <param name="anchorLow">锚屏该轴低边缘（左/上，物理像素）。</param>
    /// <param name="anchorHigh">锚屏该轴高边缘（右/下，物理像素）。</param>
    /// <param name="threshold">吸附阈值（与上述同单位；窗口喂 8 DIP × 锚系数的物理像素）。</param>
    /// <returns>
    /// 吸附后的边缘坐标；没有候选落在阈值内时原样返回 <paramref name="moving"/>。
    /// </returns>
    /// <remarks>
    /// <b>四个候选</b>：左对锚左（水平相接在锚右侧）、右对锚右（水平相接在锚左侧）、
    /// 右对锚左（跨过锚，留缝/重叠由 Windows 校验拦）、左对锚右。X 与 Y 独立判定——
    /// "内置屏在锚右侧且顶边对齐"正是两个轴各自吸附的结果。
    /// <b>候选必须与锚同单位且都是物理像素</b>：混合 DPI 下"贴锚左外侧"候选
    /// （<c>anchorLow − size</c>）只有用被拖屏的<b>物理</b>宽才算得出 −内置物理宽；
    /// 任何一次 DPI 系数换算混进来，这个候选就不是"贴靠"而是"重叠或留缝"。
    /// </remarks>
    public static double SnapAxis(double moving, double size, double anchorLow, double anchorHigh, double threshold)
    {
        var best = moving;
        var bestDistance = threshold;

        foreach (var candidate in new[]
                 {
                     anchorLow,
                     anchorHigh - size,
                     anchorLow - size,
                     anchorHigh,
                 })
        {
            var distance = Math.Abs(candidate - moving);
            if (distance < bestDistance)
            {
                best = candidate;
                bestDistance = distance;
            }
        }

        return best;
    }

    /// <summary>某屏的 DPI 换算系数（<c>96</c> = 1.0，即 1 DIP = 1 物理像素）。</summary>
    /// <remarks>
    /// 仅用于<b>画布显示</b>：位置沿锚系数（桌面坐标差只有一种换算）、尺寸按各屏系数。
    /// 吸附与落点不经过它（见类型 remarks 的物理像素口径）。
    /// </remarks>
    public static double DpiScale(uint dpi) => dpi / 96.0;
}
