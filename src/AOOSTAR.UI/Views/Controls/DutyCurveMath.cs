using System;
using System.Collections.Generic;
using System.Windows;
using AOOSTAR.UI.ViewModels;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>曲线上的一个工作点：横轴温度（℃）、纵轴占空比（%）。</summary>
public readonly record struct DutyPoint(double TemperatureC, double DutyPercent);

/// <summary>
/// <see cref="DutyCurveEditor"/> 的几何与命中判定（UI 2.0 SDS §1.3）：8 DIP 命中阈值、Y→占空比、投影。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么坐标系直接复用 <see cref="FanCurveGeometry"/></b>：画布 1700×390 与绘图区 40 DIP 内边距
/// 是风扇页的既有事实（SDS §3.2 明确"CanvasWidth/Height 不改"）。控件自己再抄一份常量，
/// 一旦 B2 接页面时两边差 1 DIP，滚动条、刻度与点就会错位半格——这类偏差在截图上极难发现。
/// 于是这里只借用公开常量，不碰 <c>FanControlViewModel</c> 的任何行为（SDS 要求 B0-2 不改 VM）。
/// </para>
/// <para>
/// <b>为什么命中阈值是"≤ 8 DIP"而不是"点中椭圆"</b>：椭圆的视觉半径 14 DIP，
/// 而手指落点标准差在 5 寸屏上约 6–8 DIP（SDS U-38 的实测依据）。
/// 让命中区小于视觉半径是刻意的：相邻两点靠得近时，按视觉边缘取点会命中错误的点。
/// </para>
/// </remarks>
public static class DutyCurveMath
{
    /// <summary>鼠标点按选中的最大距离（DIP）。</summary>
    public const double HitRadius = 8;

    /// <summary>
    /// 手指点按选中的最大距离（DIP）。
    /// </summary>
    /// <remarks>
    /// <b>为什么必须比鼠标大一档</b>：目标机是 5 英寸 1080P、100% 缩放 → 1 DIP = 1 px。
    /// 8 DIP 在物理上只有约 1.5 mm，而成年指尖接触面约 9 mm（≈48 px）——按 8 DIP 判定时
    /// 用户"十次有九次点空"，表现就是"拖不动"。26 DIP ≈ 7 mm，落在推荐的小目标下限（44 px）
    /// 附近，同时仍小于相邻点的最小间距（2 ℃ ≈ 46 DIP，横向拖动的钳制下限，见
    /// <see cref="MinTempGapC"/>），不会把两个点混起来。
    /// </remarks>
    public const double TouchHitRadius = 26;

    /// <summary>画布宽（DIP）。</summary>
    public const double CanvasWidth = FanCurveGeometry.CanvasWidth;

    /// <summary>画布高（DIP）。</summary>
    public const double CanvasHeight = FanCurveGeometry.CanvasHeight;

    /// <summary>绘图区内边距（DIP），与既有曲线页一致。</summary>
    public const double PlotPadding = FanCurveGeometry.Padding;

    /// <summary>占空比上下限（%）：纵轴满量程 0–100。</summary>
    public const double MinDuty = 0;

    /// <summary>占空比上限（%）。</summary>
    public const double MaxDuty = 100;

    /// <summary>± 按钮的步长（%）。</summary>
    public const double DutyStep = 1;

    /// <summary>温度 → 画布 X。</summary>
    public static double X(double temperatureC) => FanCurveGeometry.X(temperatureC);

    /// <summary>占空比 → 画布 Y（0 % 在轴底）。</summary>
    public static double Y(double dutyPercent) => FanCurveGeometry.Y(dutyPercent);

    /// <summary>点 → 画布坐标。</summary>
    public static Point Project(DutyPoint point) => new(X(point.TemperatureC), Y(point.DutyPercent));

    /// <summary>
    /// 画布 Y → 占空比。按<b>绘图区</b>（去掉上下各 40 DIP 内边距）折算，
    /// 与 <see cref="FanCurveGeometry.Y"/> 严格互逆；落在内边距里的坐标按边界钳制。
    /// </summary>
    public static double DutyFromY(double y)
    {
        var plotHeight = CanvasHeight - (PlotPadding * 2);
        if (plotHeight <= 0)
        {
            return MinDuty;
        }

        var clamped = Math.Clamp(y, PlotPadding, CanvasHeight - PlotPadding);
        var duty = (CanvasHeight - PlotPadding - clamped) / plotHeight * MaxDuty;
        return Math.Clamp(duty, MinDuty, MaxDuty);
    }

    /// <summary>
    /// 竖直位移（DIP，<b>向上为正</b>）→ 占空比增量。相对拖动的唯一换算入口。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="DutyFromY"/> 的区别：那个把"绝对 Y"换算成占空比，依赖按下点与画布坐标系的
    /// 每一次对齐；这个只换算"手指移动了多少"，按下点偏在圆点边缘时不会把点拽走。
    /// </remarks>
    public static double DutyDelta(double dy) =>
        dy / (CanvasHeight - (PlotPadding * 2)) * MaxDuty;

    /// <summary>拖动落点吸附到 1 % 栅格：与 ± 按钮同档，避免"拖出来是 55.37 %"这种到不了的刻度。</summary>
    public static double SnapDuty(double dutyPercent) =>
        Math.Clamp(Math.Round(dutyPercent, MidpointRounding.AwayFromZero), MinDuty, MaxDuty);

    /// <summary>
    /// 横向拖动时相邻点必须保留的最小温度间隔（℃）。
    /// </summary>
    /// <remarks>
    /// 与「加点」的"至少 2 ℃ 才有可安全插入的间隔"是同一条规则（<c>FanCurveInsertion</c> 对
    /// 每侧要求 ≥1 ℃，一段里两侧合计 2 ℃）：拖动若允许压到 2 ℃ 以下，就等于开辟了第二条
    /// 更松的间距档——加点会被"没有可安全插入的间隔"拒绝、拖点却能造出那种间隔，两套规则
    /// 互相矛盾。禁止 0 宽段（两点同温）也在这一档里一并解决。
    /// </remarks>
    public const double MinTempGapC = 2;

    /// <summary>
    /// 水平位移（DIP，<b>向右为正</b>）→ 温度增量（℃）。横向相对拖动的唯一换算入口。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="DutyDelta"/> 同口径：只换算"手指移动了多少"，不把按下的绝对 X 映射成温度。
    /// 手指按在圆点边缘时，绝对映射的第一帧会把点猛拽到手指所在温度——相对拖动结构上没有
    /// 这个常量偏移。X 与温度同向增大，不需要像 Y 那样取反。
    /// </remarks>
    public static double TempDelta(double dx) =>
        dx / (CanvasWidth - (PlotPadding * 2)) * (FanCurveGeometry.MaxTempC - FanCurveGeometry.MinTempC);

    /// <summary>拖动落点吸附到 1 ℃ 栅格：与占空比的 <see cref="SnapDuty"/> 同档，落点始终是读得出来的刻度。</summary>
    public static double SnapTemp(double tempC) =>
        Math.Clamp(
            Math.Round(tempC, MidpointRounding.AwayFromZero),
            FanCurveGeometry.MinTempC,
            FanCurveGeometry.MaxTempC);

    /// <summary>
    /// 把目标温度钳进合法域：全局 [MinTempC, MaxTempC]，且与给出的邻居各留 ≥
    /// <see cref="MinTempGapC"/> ℃。
    /// </summary>
    /// <param name="tempC">目标温度（已吸附栅格）。</param>
    /// <param name="leftNeighborTempC">左邻温度；没有左邻（首点）传 <c>null</c>，跳过左侧钳制。</param>
    /// <param name="rightNeighborTempC">右邻温度；没有右邻（末点）传 <c>null</c>，跳过右侧钳制。</param>
    /// <returns>
    /// 钳制后的温度；左右约束塌陷（两邻间距不足 2×<see cref="MinTempGapC"/>，任何落点都挤爆
    /// 一侧）时为 <c>null</c>——此时横向拖动应当原地不动，调用方保持原温。
    /// </returns>
    /// <remarks>
    /// 返回可空而不是在塌陷时挑一边：挑边必然把另一侧压到最小间隔以下（"选一个违规"），
    /// 而不动是唯一两侧都不违规的选择。塌陷只发生在加点造出的 1 ℃ 密集段上
    /// （拖动本身被本函数钳住，造不出 < 2 ℃ 的间隔）。
    /// </remarks>
    public static double? ClampTemp(double tempC, double? leftNeighborTempC, double? rightNeighborTempC)
    {
        var lower = FanCurveGeometry.MinTempC;
        var upper = FanCurveGeometry.MaxTempC;
        if (leftNeighborTempC is { } left)
        {
            lower = Math.Max(lower, left + MinTempGapC);
        }

        if (rightNeighborTempC is { } right)
        {
            upper = Math.Min(upper, right - MinTempGapC);
        }

        return lower > upper ? null : Math.Clamp(tempC, lower, upper);
    }

    /// <summary>命中最靠近 <paramref name="position"/> 的点；超过 <paramref name="radius"/> 返回 -1。</summary>
    public static int HitTest(IReadOnlyList<DutyPoint> points, Point position, double radius = HitRadius)
    {
        ArgumentNullException.ThrowIfNull(points);

        var bestIndex = -1;
        var bestDistance = double.PositiveInfinity;

        for (var i = 0; i < points.Count; i++)
        {
            var projected = Project(points[i]);
            var distance = (projected - position).Length;
            if (distance < bestDistance)
            {
                bestDistance = distance;
                bestIndex = i;
            }
        }

        return bestDistance <= radius ? bestIndex : -1;
    }
}
