namespace AOOSTAR.Domain;

/// <summary>
/// 风扇限值（SDS §3.4）。构造期校验不变量；违反即 <see cref="ArgumentException"/>——
/// 这是配置/装配期错误，不属于安全通道上的运行时路径，允许快速失败。
/// </summary>
public sealed record FanLimits
{
    /// <summary>
    /// 占空比下限的绝对下界（1 %）——0 % 永不下发（停转 = 散热失效态）。
    /// 本机型（IT8613E）实测地板转速 ≈314 rpm，对应 duty ≤ 15 %（1–15 % 同速）：
    /// <b>不重写时数秒内被 EC 固件夺回</b>（此时读到的 ≈1500 rpm 为固件态），
    /// <b>1 Hz 持续重写才稳定维持 314 rpm</b>。设计不含停转功能，低 duty 不归零是预期行为，
    /// 不判故障（详见 <see cref="FanCurveEvaluator.MinDutyPercent"/>）。
    /// </summary>
    public const double MinAllowedPercent = 1.0;

    /// <summary>
    /// 占空比上限的绝对上界（100 %）。超过它 <see cref="Clamp"/> 会把越界值夹回 100，
    /// 但"限值本身就写着 120"意味着上游的换算错了（例如把 0–255 的原始值当百分比传进来），
    /// 那种错误不该被夹紧掩盖——夹紧后风扇会长期贴着满转，用户只看到"很吵"。
    /// </summary>
    public const double MaxAllowedPercent = 100.0;

    /// <summary>创建限值并校验不变量。</summary>
    /// <exception cref="ArgumentException">不变量被违反。</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxPercent"/> 超过 <see cref="MaxAllowedPercent"/>（N31）。
    /// </exception>
    public FanLimits(double minPercent, double maxPercent, double maxStepPerSecond, TimeSpan staleTimeout)
    {
        // 用「取反的比较」写法，NaN 会自然落入失败分支（NaN 参与比较恒为 false）。
        if (!(minPercent >= MinAllowedPercent))
        {
            throw new ArgumentException($"MinPercent 必须 >= {MinAllowedPercent}，实际 {minPercent}", nameof(minPercent));
        }

        if (!(minPercent < maxPercent))
        {
            throw new ArgumentException($"MinPercent({minPercent}) 必须严格小于 MaxPercent({maxPercent})", nameof(maxPercent));
        }

        // 同一条取反写法兜住 NaN：!(NaN <= 100) 为真，NaN 上限同样被拒。
        if (!(maxPercent <= MaxAllowedPercent))
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxPercent),
                maxPercent,
                $"MaxPercent 必须 <= {MaxAllowedPercent}（百分比），实际 {maxPercent}");
        }

        if (!(maxStepPerSecond > 0.0))
        {
            throw new ArgumentException($"MaxStepPerSecond 必须 > 0，实际 {maxStepPerSecond}", nameof(maxStepPerSecond));
        }

        MinPercent = minPercent;
        MaxPercent = maxPercent;
        MaxStepPerSecond = maxStepPerSecond;
        StaleTimeout = staleTimeout;
    }

    /// <summary>占空比下限（百分点）。</summary>
    public double MinPercent { get; }

    /// <summary>占空比上限（百分点）。</summary>
    public double MaxPercent { get; }

    /// <summary>每秒允许的最大占空比变化（百分点/秒）。</summary>
    public double MaxStepPerSecond { get; }

    /// <summary>限值自身的陈旧阈值（限值快照多久刷新一次算失效）。</summary>
    public TimeSpan StaleTimeout { get; }

    /// <summary>
    /// 把目标占空比夹到 <c>[MinPercent, MaxPercent]</c>。
    /// </summary>
    /// <remarks>
    /// <b>NaN / ±Infinity 一律落到 <see cref="MaxPercent"/></b>（散热优先：宁可吵，不可过热）。
    /// 不能直接用 <see cref="Math.Clamp(double, double, double)"/>：它对 NaN 原样返回 NaN，
    /// NaN 会顺着「曲线 → 限斜率 → 写入」一路直达硬件（SDS §3.3 规则 4）。
    /// 因此这里先用取反比较把非法输入挡掉，再夹取。
    /// </remarks>
    public double Clamp(double dutyPercent)
    {
        if (!IsValidInput(dutyPercent))
        {
            return MaxPercent;
        }

        if (!(dutyPercent >= MinPercent))
        {
            return MinPercent;
        }

        if (!(dutyPercent <= MaxPercent))
        {
            return MaxPercent;
        }

        return dutyPercent;
    }

    /// <summary>输入是否可参与运算（非 NaN 且有限）。写入前必须先过这一关。</summary>
    public static bool IsValidInput(double value) => double.IsFinite(value);
}
