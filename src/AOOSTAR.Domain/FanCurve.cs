namespace AOOSTAR.Domain;

/// <summary>曲线上的一个点（温度 → 占空比）。</summary>
public sealed record FanCurvePoint(double TempC, double DutyPercent);

/// <summary>
/// 风扇曲线（SDS §3.4）。插值方式为<b>阶梯保持 + 变化沿限斜率</b>，不做线性插值：
/// 线性插值会产生未经验证的中间占空比（P0-R1 只验证 20/50/80/100 % 四点）。
/// </summary>
/// <remarks>
/// v3.1 起「构造即可信」：结构不变量（点数、温度严格递增、占空比 ∈ [0,100]、无 NaN）
/// 在构造期校验，违反即抛 <see cref="ArgumentException"/>——与 <see cref="FanLimits"/> 同一
/// 定位，配置期错误应尽早炸。与机器限值相关的校验无法凭空引用 limits，必须显式传入
/// <see cref="Validate"/>；需要一步到位时用 <see cref="TryCreate"/>。
/// </remarks>
public sealed record FanCurve
{
    /// <summary>最少点数。</summary>
    public const int MinPoints = 3;

    /// <summary>最多点数。</summary>
    public const int MaxPoints = 8;

    /// <summary>构造并校验结构不变量（不涉及机器限值）。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="points"/> 为 null。</exception>
    /// <exception cref="ArgumentException">点数越界、含 null 点、含 NaN、温度未严格递增或占空比越界。</exception>
    public FanCurve(IReadOnlyList<FanCurvePoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);

        if (points.Count < MinPoints || points.Count > MaxPoints)
        {
            throw new ArgumentException(
                $"曲线点数必须在 {MinPoints}..{MaxPoints}，实际 {points.Count}",
                nameof(points));
        }

        for (var i = 0; i < points.Count; i++)
        {
            var point = points[i];
            if (point is null)
            {
                throw new ArgumentException($"第 {i} 个曲线点为 null", nameof(points));
            }

            if (!double.IsFinite(point.TempC) || !double.IsFinite(point.DutyPercent))
            {
                throw new ArgumentException(
                    $"第 {i} 点含 NaN/Inf（TempC={point.TempC}, Duty={point.DutyPercent}）",
                    nameof(points));
            }

            if (point.DutyPercent < 0.0 || point.DutyPercent > 100.0)
            {
                throw new ArgumentException(
                    $"第 {i} 点占空比 {point.DutyPercent} 超出 0..100",
                    nameof(points));
            }

            if (i == 0)
            {
                continue;
            }

            if (!(point.TempC > points[i - 1].TempC))
            {
                throw new ArgumentException(
                    $"第 {i} 点温度 {point.TempC} 未严格大于前一点 {points[i - 1].TempC}",
                    nameof(points));
            }
        }

        Points = points;
    }

    /// <summary>曲线点，按 <see cref="FanCurvePoint.TempC"/> 严格升序（已由构造期保证）。</summary>
    public IReadOnlyList<FanCurvePoint> Points { get; }

    /// <summary>
    /// 校验与「机器限值」相关的两项：占空比 ∈ <c>[limits.MinPercent, limits.MaxPercent]</c>、
    /// 相邻 <c>|ΔDuty/ΔTemp| &lt;= maxSlopePerDegree</c>。
    /// 结构不变量已在构造期校验，这里不重复。
    /// </summary>
    /// <param name="limits">机器限值（显式传入，构造函数不引用 limits）。</param>
    /// <param name="maxSlopePerDegree">允许的最大斜率（百分点/℃）。</param>
    public ValidationResult Validate(FanLimits limits, double maxSlopePerDegree)
    {
        var errors = new List<string>();

        if (limits is null)
        {
            errors.Add("limits 不能为 null");
            return ValidationResult.Fail(errors.ToArray());
        }

        if (!(maxSlopePerDegree > 0.0))
        {
            errors.Add($"maxSlopePerDegree 必须 > 0，实际 {maxSlopePerDegree}");
        }

        for (var i = 0; i < Points.Count; i++)
        {
            var point = Points[i];

            if (point.DutyPercent < limits.MinPercent || point.DutyPercent > limits.MaxPercent)
            {
                errors.Add(
                    $"第 {i} 点占空比 {point.DutyPercent} 超出限值范围 [{limits.MinPercent}, {limits.MaxPercent}]");
            }

            if (i == 0 || !(maxSlopePerDegree > 0.0))
            {
                continue;
            }

            var previous = Points[i - 1];
            var slope = Math.Abs(point.DutyPercent - previous.DutyPercent) / (point.TempC - previous.TempC);
            if (slope > maxSlopePerDegree)
            {
                errors.Add($"第 {i - 1}→{i} 点斜率 |{slope:F3}| 超过上限 {maxSlopePerDegree}");
            }
        }

        return errors.Count == 0 ? ValidationResult.Ok : ValidationResult.Fail(errors.ToArray());
    }

    /// <summary>
    /// 「构造 + 限值校验」一体的唯一可信入口：成功时 <paramref name="curve"/> 可直接用于下发，
    /// 失败时 <paramref name="errors"/> 给出全部原因（结构错误也会被折算成错误文本，不抛）。
    /// </summary>
    public static bool TryCreate(
        FanLimits limits,
        double maxSlopePerDegree,
        IReadOnlyList<FanCurvePoint> points,
        out FanCurve? curve,
        out IReadOnlyList<string> errors)
    {
        var problems = new List<string>();
        FanCurve? candidate = null;

        try
        {
            candidate = new FanCurve(points);
        }
        catch (ArgumentException ex)
        {
            // ArgumentNullException 也派生自 ArgumentException，一并收敛为错误文本。
            problems.Add(ex.Message);
        }

        if (candidate is not null)
        {
            var result = candidate.Validate(limits, maxSlopePerDegree);
            if (!result.IsValid)
            {
                problems.AddRange(result.Errors);
            }
        }

        if (problems.Count == 0)
        {
            curve = candidate;
            errors = Array.Empty<string>();
            return true;
        }

        curve = null;
        errors = problems.ToArray();
        return false;
    }
}
