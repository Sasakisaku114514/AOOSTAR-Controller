using System;
using System.Windows;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>数字键盘面板的三种落位（SDS §1.4「自避让」的三条优先级）。</summary>
public enum PadPlacement
{
    /// <summary>首选取位：贴在输入框下方。</summary>
    Below = 0,

    /// <summary>下方放不下时翻到输入框上方。</summary>
    Above = 1,

    /// <summary>上下都放不下：水平居中，遮住输入框上方内容但不出视口。</summary>
    Centered = 2,
}

/// <summary>一次落位计算的结果（坐标与视口同单位、同原点）。</summary>
/// <param name="Left">面板左上角 X。</param>
/// <param name="Top">面板左上角 Y。</param>
/// <param name="Placement">命中的分支，只用于断言与诊断。</param>
public readonly record struct PadGeometry(double Left, double Top, PadPlacement Placement)
{
    /// <summary>换算成矩形（宽高由调用方给出，本结构不重复存面板尺寸）。</summary>
    public Rect Bounds(double width, double height) => new(Left, Top, width, height);
}

/// <summary>
/// <see cref="NumericPad"/> 的几何规则：自避让落位 + 打开时滚动到输入框（UI 2.0 SDS §1.4）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是纯静态函数</b>：三条分支的差别只有几 DIP（"距屏底差 2 DIP"就要翻到上方），
/// 靠真机截图判分支既不可复现、也判不出"居中那一支到底有没有出视口"。
/// 把矩形算完再交给控件去 <c>Canvas.SetLeft/Top</c>，A 类用例就能对每条分支直接断言。
/// </para>
/// <para>
/// <b>坐标系约定</b>：<paramref name="anchor"/> 与 <paramref name="viewport"/> 必须同单位同原点
/// （本仓是 D1 设计坐标下的 DIP）。控件在调用前把输入框矩形换算到"自己的坐标空间"，
/// 不做屏幕像素/DIP 混合——混着算在 renderScale=0.6667 的 5 寸屏上会差 1–2 DIP，
/// 正好够让"贴边不越界"的断言失效。
/// </para>
/// </remarks>
public static class NumericPadGeometry
{
    /// <summary>面板与输入框之间的间隙（DIP）：手指按在输入框边缘时不会误触键盘首行。</summary>
    public const double Gap = 8;

    /// <summary>打开键盘时把输入框滚进视口所留的上下余量（DIP）。</summary>
    public const double ScrollMargin = 24;

    /// <summary>按"下方优先 → 上方 → 居中"计算面板左上角。</summary>
    /// <remarks>
    /// 水平方向始终先夹进视口（面板 520 宽，右边缘的输入框若贴屏幕右侧，居左对齐会出界）；
    /// 垂直方向只有 <see cref="PadPlacement.Centered"/> 一支需要夹，因为它要"尽量往上盖"。
    /// </remarks>
    public static PadGeometry Arrange(
        Rect anchor,
        double panelWidth,
        double panelHeight,
        Rect viewport,
        double gap = Gap)
    {
        if (panelWidth <= 0 || panelHeight <= 0)
        {
            // 面板还没量出尺寸（首次 Open 在布局之前）：给视口左上角，调用方在 SizeChanged 里重算。
            return new PadGeometry(viewport.Left, viewport.Top, PadPlacement.Centered);
        }

        var maxLeft = Math.Max(viewport.Left, viewport.Right - panelWidth);
        var left = Math.Clamp(anchor.Left, viewport.Left, maxLeft);

        var below = anchor.Bottom + gap;
        if (below + panelHeight <= viewport.Bottom)
        {
            return new PadGeometry(left, below, PadPlacement.Below);
        }

        var above = anchor.Top - gap - panelHeight;
        if (above >= viewport.Top)
        {
            return new PadGeometry(left, above, PadPlacement.Above);
        }

        // 上下都放不下：水平居中；垂直方向贴住"输入框上方还能盖到的最远处"，再夹进视口。
        var centeredLeft = Math.Clamp(
            viewport.Left + ((viewport.Width - panelWidth) / 2),
            viewport.Left,
            maxLeft);
        var maxTop = Math.Max(viewport.Top, viewport.Bottom - panelHeight);
        var top = Math.Clamp(anchor.Top - gap - panelHeight, viewport.Top, maxTop);
        return new PadGeometry(centeredLeft, top, PadPlacement.Centered);
    }

    /// <summary>
    /// 打开键盘时要把 <c>PageScroll</c> 滚到哪（"输入框已完整可见就不动"）。
    /// </summary>
    /// <param name="currentOffset">当前 <c>VerticalOffset</c>。</param>
    /// <param name="anchorTopInContent">输入框在<b>滚动内容</b>坐标系里的顶边。</param>
    /// <param name="anchorHeight">输入框高度。</param>
    /// <param name="viewportHeight">滚动视口高度。</param>
    /// <param name="scrollableHeight">可滚动总量（<c>ScrollableHeight</c>）。</param>
    /// <param name="margin">上下余量。</param>
    /// <remarks>
    /// <b>为什么"已可见就不动"要写进纯函数</b>：SDS 要求关闭后<b>不</b>改变 offset，
    /// 而每次打开都强制居中会让"打开又取消"这一最常见操作把页面滚走半屏。
    /// 只有输入框贴着（或越过）视口边缘时才滚，且只滚到"留出 margin"为止，不做居中。
    /// </remarks>
    public static double ScrollOffsetFor(
        double currentOffset,
        double anchorTopInContent,
        double anchorHeight,
        double viewportHeight,
        double scrollableHeight,
        double margin = ScrollMargin)
    {
        if (viewportHeight <= 0)
        {
            return Math.Max(0, currentOffset);
        }

        var topInViewport = anchorTopInContent - currentOffset;
        if (topInViewport >= margin && topInViewport + anchorHeight <= viewportHeight - margin)
        {
            return currentOffset;
        }

        var desired = anchorTopInContent - margin;
        var maxOffset = Math.Max(0, scrollableHeight);
        return Math.Clamp(desired, 0, maxOffset);
    }
}
