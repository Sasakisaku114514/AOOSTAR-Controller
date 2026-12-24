namespace AOOSTAR.Domain;

/// <summary>
/// 温升速率急停策略（SDS §3.4）：在 <see cref="Window"/> 内温升速率大于
/// <see cref="DegreesPerSecond"/> → 无视曲线，直接把占空比抬到 <see cref="EscalateToPercent"/>
/// （仍受 <see cref="FanLimits.MaxStepPerSecond"/> 限斜率约束）。
/// </summary>
public sealed record MaxDutyDeltaC(TimeSpan Window, double DegreesPerSecond, double EscalateToPercent)
{
    /// <summary>
    /// 是否应触发急停抬升。窗口非法（&lt;= 0）或输入为 NaN 时返回 false——
    /// 急停策略不能因为坏输入而自己变成故障源。
    /// </summary>
    public bool ShouldEscalate(double tempAtWindowStartC, double currentTempC)
    {
        if (!(Window > TimeSpan.Zero) || double.IsNaN(tempAtWindowStartC) || double.IsNaN(currentTempC))
        {
            return false;
        }

        var risePerSecond = (currentTempC - tempAtWindowStartC) / Window.TotalSeconds;
        return risePerSecond > DegreesPerSecond;
    }

    /// <summary>急停后的目标占空比：不低于当前候选值（只抬不降）。</summary>
    public double EscalatedTarget(double candidateDutyPercent) =>
        Math.Max(candidateDutyPercent, EscalateToPercent);
}
