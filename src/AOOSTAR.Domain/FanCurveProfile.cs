namespace AOOSTAR.Domain;

/// <summary>
/// 一条可持久化的风扇曲线配置（SDS §7.8）：点集 + 滞回带宽 + 最低启动占空比 + 启用位。
/// </summary>
/// <remarks>
/// <para>
/// <b>它为什么是一个独立的 record</b>：<see cref="FanCurve"/> 只描述「温度 → 占空比」，
/// 滞回与最低启动属于<b>用户策略</b>（谁来决定多迟钝、要不要静音），而 <see cref="FanLimits"/>
/// 描述的是<b>设备能力</b>。把三者分开，才能做到「换机器只换 limits」「换用户只换 profile」，
/// 且 <see cref="FanCurve.Validate"/> 的判据始终只反映设备事实（SDS §7.2 的下限理由）。
/// </para>
/// <para>
/// <b>为什么 <see cref="Validate"/> 不做斜率与机器限值校验</b>：那两项需要设备实测的
/// <see cref="FanLimits"/>（且斜率阈值由调用方按 SDS §7.1 传入），本类型无从得知。
/// 这里只做<b>不依赖任何外部事实</b>的结构校验，保证「存进文件的值本身自洽」；
/// 机器相关校验在加载后由 <see cref="FanCurve.Validate"/> 完成。
/// </para>
/// </remarks>
/// <param name="Version">配置格式版本（SDS §7.8：当前为 <see cref="CurrentVersion"/>）。</param>
/// <param name="Name">预设名（给人看，不参与任何判断）。</param>
/// <param name="Points">曲线点，温度严格递增，数量 3–8。</param>
/// <param name="HysteresisC">降档滞回带宽（℃），0–5；0 = 纯阶梯。</param>
/// <param name="MinStartupPercent">最低启动占空比（%），1–100，只在输出端生效。</param>
/// <param name="Enabled">用户是否开启本曲线（写意图的第一道门，见 SDS §7.3）。</param>
public sealed record FanCurveProfile(
    int Version,
    string Name,
    IReadOnlyList<FanCurvePoint> Points,
    double HysteresisC,
    double MinStartupPercent,
    bool Enabled)
{
    /// <summary>当前配置格式版本（SDS §7.8：<c>version==1</c> 为当前）。</summary>
    public const int CurrentVersion = 1;

    /// <summary>滞回带宽下界（℃）。</summary>
    public const double MinHysteresisC = 0.0;

    /// <summary>滞回带宽上界（℃）。超过 5 ℃ 的滞回会让降档明显滞后于实际降温。</summary>
    public const double MaxHysteresisC = 5.0;

    /// <summary>最低启动占空比下界（%）。</summary>
    public const double MinStartupPercentLowerBound = 1.0;

    /// <summary>最低启动占空比上界（%）。</summary>
    public const double MinStartupPercentUpperBound = 100.0;

    /// <summary>
    /// 校验结构不变量，一次返回全部问题（配置来自文件，用户需要看到所有错误而不是逐条试错）。
    /// </summary>
    /// <remarks>
    /// <see cref="Enabled"/> 不做校验：任何取值都合法，「关着」本来就是一种有效状态
    /// （SDS §7.3：未开启时不下发，交还固件即可）。
    /// <b>不在这里抛异常</b>：入参来自落盘文件与用户输入，属于可恢复的配置错误，
    /// 调用方要能把它转成「拒绝加载并回落默认」的提示，而不是让控制环崩在一次反序列化上。
    /// </remarks>
    public ValidationResult Validate()
    {
        var errors = new List<string>();

        if (Points is null)
        {
            errors.Add("点集不能为 null");
            return ValidationResult.Fail(errors.ToArray());
        }

        if (Points.Count < FanCurve.MinPoints || Points.Count > FanCurve.MaxPoints)
        {
            errors.Add($"曲线点数必须在 {FanCurve.MinPoints}..{FanCurve.MaxPoints}，实际 {Points.Count}");
        }

        for (var i = 0; i < Points.Count; i++)
        {
            var point = Points[i];
            if (point is null)
            {
                errors.Add($"第 {i} 个曲线点为 null");
                continue;
            }

            if (!double.IsFinite(point.TempC) || !double.IsFinite(point.DutyPercent))
            {
                errors.Add($"第 {i} 点含 NaN/Inf（TempC={point.TempC}, Duty={point.DutyPercent}）");
                continue;
            }

            if (point.DutyPercent < 0.0 || point.DutyPercent > FanCurveEvaluator.MaxDutyPercent)
            {
                errors.Add(
                    $"第 {i} 点占空比 {point.DutyPercent} 超出 0..{FanCurveEvaluator.MaxDutyPercent}");
            }

            if (i > 0 && Points[i - 1] is { } previous && !(point.TempC > previous.TempC))
            {
                errors.Add($"第 {i} 点温度 {point.TempC} 未严格大于前一点 {previous.TempC}");
            }
        }

        if (!(HysteresisC >= MinHysteresisC) || !(HysteresisC <= MaxHysteresisC))
        {
            errors.Add($"滞回带宽 {HysteresisC} 超出 [{MinHysteresisC}, {MaxHysteresisC}]");
        }

        if (!(MinStartupPercent >= MinStartupPercentLowerBound)
            || !(MinStartupPercent <= MinStartupPercentUpperBound))
        {
            errors.Add(
                $"最低启动占空比 {MinStartupPercent} 超出 [{MinStartupPercentLowerBound}, {MinStartupPercentUpperBound}]");
        }

        return errors.Count == 0 ? ValidationResult.Ok : ValidationResult.Fail(errors.ToArray());
    }

    /// <summary>
    /// 出厂默认 profile：直接引用「平衡（Balanced）」预设（SDS #106）；
    /// 旧口径「45 ℃/30 % → 80 ℃/75 % → 100 ℃/100 %」三点曲线自 #106 起作废。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么改为引用预设而不是内联字面量</b>：默认 profile 与 UI 预设必须是同一份数据。
    /// 两处各写一遍，任何一侧调参都会让「装好就是平衡档」变成一句空话，且两边都能通过校验、
    /// 看不出差异。<see cref="FanCurvePresets.All"/> 是唯一真源，本方法只是把它转成可持久化的形状。
    /// </para>
    /// <para>
    /// <b>锚点随出厂模板走</b>（2026-11-05 起平衡档为 10/30、30/30、45/30、60/40、75/60、
    /// 85/80、100/100）：10–30 ℃ 恒 30 % 是用户真机裁决，30 % ≈1012 rpm；
    /// 末点 100 ℃/100 % 是 SDS §7.4 的硬约束；75 ℃ ≥ 50 % 与 85 ℃ ≥ 70 % 是由
    /// 「100 ℃ = 100 % + 点间斜率 ≤ 2 %/℃」反推的数学下限。峰值斜率 2.00（等号合法）。
    /// </para>
    /// <para>
    /// <see cref="MinStartupPercent"/> 是<b>求值器地板</b>（15 %），不要求与首点同值：
    /// 模板首点 30 % 高于地板，输出仍按曲线走；人工曲线若拖到 20 % 也不会被抬到 30 %。
    /// </para>
    /// <para>
    /// <b><see cref="Enabled"/> 为 false</b>：预设只是「填好的表单」，开启写硬件必须由用户显式确认
    /// （SDS §7.7 二次确认）。默认开启等于安装即接管风扇，进程崩溃就把用户留在手动曲线上。
    /// 本批只改曲线<b>内容</b>，不改启用位——落盘行为与硬件行为均为零变化。
    /// </para>
    /// </remarks>
    public static FanCurveProfile CreateDefault() => new(
        CurrentVersion,
        FanCurvePresets.Standard.Name,
        FanCurvePresets.Standard.Points,
        FanCurvePresets.Standard.HysteresisC,
        FanCurvePresets.Standard.MinStartupPercent,
        Enabled: false);
}
