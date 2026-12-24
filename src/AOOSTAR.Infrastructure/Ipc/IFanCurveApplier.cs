using AOOSTAR.Domain;

namespace AOOSTAR.Infrastructure.Ipc;

/// <summary>
/// 用户自定义曲线的应用入口（<c>fan.curve</c> 的唯一依赖，SDS #111）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么与 <see cref="IFanPresetApplier"/> 分成两个接口而不是加两个方法</b>：两者共用同一套
/// "首拍求值 + 装入 1 Hz 泵"的落地方式，但输入的<b>可信度</b>不同——预设是编译期校验过的常量，
/// 自定义曲线是客户端输入，校验责任在分派器（本端口只接受<b>已通过</b>
/// <see cref="FanCurve.TryCreate"/> 的点集）。把两者分开，可以让"谁负责校验"这件事在类型上看得见。
/// </para>
/// <para>
/// <b>实现与预设共用同一个对象</b>（组合根只装配一次）：两条 op 最终都走
/// <c>FanCurvePump.SwapCurve</c>，两套实现会分叉出两条限斜率/滞回口径。
/// </para>
/// </remarks>
public interface IFanCurveApplier
{
    /// <summary>
    /// 按当前最热关键温度代入给定点集，求首拍应下发的占空比。
    /// </summary>
    /// <param name="points">已通过 fail-closed 校验的点集（3–8 点，温度严格递增）。</param>
    /// <returns>首拍占空比；<b>无有效关键温度时为 <c>null</c></b>——没有温度就没有可信档位，
    /// 编一个默认值下发等于伪造数值（SDS §3.5）。</returns>
    double? EvaluateFirstDuty(IReadOnlyList<FanCurvePoint> points);

    /// <summary>把点集装入既有 1 Hz 曲线应用路径（换曲线实例 + 复位滞回状态）。</summary>
    /// <param name="points">已通过校验的点集。</param>
    void Arm(IReadOnlyList<FanCurvePoint> points);
}

/// <summary>
/// <c>fan.curve</c> 参数拒绝的<b>固定词表</b>（SDS #111）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是固定词表而不是把校验错误原文回传</b>：<see cref="FanCurve"/> 的错误文本是
/// 面向开发者的中文长句（含具体数值），既不稳定（改文案就变词），也会把"哪个点越界"这类
/// 内部结构细节暴露给客户端。客户端需要的是<b>可行动的一类原因</b>（点数不对 / 斜率超限…），
/// 具体数值它自己手里的点集就有。
/// </para>
/// <para>
/// <b>为什么这些串都以 <c>curve:</c> 开头</b>：与 <see cref="ControlReasons"/> 的
/// <c>missing:*</c> 同款——前缀本身就是"这类词属于曲线校验"的自说明，日志里一眼可辨来源。
/// </para>
/// </remarks>
public static class CurveReasons
{
    /// <summary>参数形状不对（<c>points</c> 缺失/不是数组/元素不是对象/字段类型不符）。</summary>
    public const string Args = "curve:args";

    /// <summary>点数不在 3–8。</summary>
    public const string PointCount = "curve:point-count";

    /// <summary>存在 NaN/Inf（JSON 用超出 double 范围的数字表达时也归到这里）。</summary>
    public const string NotFinite = "curve:not-finite";

    /// <summary>温度未严格递增。</summary>
    public const string TempOrder = "curve:temp-order";

    /// <summary>占空比超出设备可写窗口 [minPercent, maxPercent]。</summary>
    public const string DutyRange = "curve:duty-range";

    /// <summary>占空比低于产品地板 15 %（实测转速地板上沿，SDS #106）。</summary>
    public const string DutyFloor = "curve:duty-floor";

    /// <summary>占空比随温度下降（曲线必须单调不减）。</summary>
    public const string DutyDecreasing = "curve:duty-decreasing";

    /// <summary>点间斜率超过 2 %/℃。</summary>
    public const string Slope = "curve:slope";

    /// <summary>首点温度高于 30 ℃（低负载段没有可用的最低档）。</summary>
    public const string FirstTemp = "curve:first-temp";

    /// <summary>末点不是 (100 ℃, 100 %)（散热保护条款，SDS §7.4）。</summary>
    public const string LastPoint = "curve:last-point";

    /// <summary>全部词表（测试据此断言"回传的串一定在表内"）。</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        Args, PointCount, NotFinite, TempOrder, DutyRange,
        DutyFloor, DutyDecreasing, Slope, FirstTemp, LastPoint,
    ];

    /// <summary>该串是否属于本词表（谓词式判定，与 <see cref="ControlReasons.IsReportable"/> 同款）。</summary>
    /// <param name="reason">待判定的串。</param>
    public static bool IsKnown(string? reason)
    {
        if (reason is null)
        {
            return false;
        }

        foreach (var candidate in All)
        {
            if (string.Equals(candidate, reason, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
