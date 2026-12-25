namespace AOOSTAR.Domain;

/// <summary>读数状态机：把「能力配置 + 最后一次读数 + 当前时刻」折算成四态之一。</summary>
public static class ReadingStateMachine
{
    /// <summary>
    /// 计算读数的当前状态。
    /// </summary>
    /// <param name="last">最后一次读数；null 表示从未成功读取。</param>
    /// <param name="capability">
    /// 能力配置给出的当前能力状态。<b>它是权威来源</b>：<paramref name="last"/> 里的
    /// <see cref="SensorReading.State"/> 只是历史快照，不参与判定。
    /// </param>
    /// <param name="now">当前时刻（UTC）。</param>
    /// <param name="staleTimeout">陈旧阈值（通常取 <see cref="SafetyPolicy.StaleTimeout"/>）。</param>
    public static CapabilityState Evaluate(
        SensorReading? last,
        CapabilityState capability,
        DateTimeOffset now,
        TimeSpan staleTimeout)
    {
        if (capability == CapabilityState.ControlUnavailable)
        {
            return CapabilityState.ControlUnavailable;
        }

        // Unsupported / PendingGate / 未知枚举值一律归 Unsupported，保证输出域只有四个值。
        // PendingGate 正常路径不会到这里（G0 前不建视觉树）：走到这里说明调用方漏了前置过滤，
        // 按 Unsupported 处理后，调用方必须补写审计 capability-pending-leaked-to-reading。
        if (capability != CapabilityState.Supported)
        {
            return CapabilityState.Unsupported;
        }

        // NaN 与 null 同义（SDS §3.3 规则 4）：都不得折算成 0，也不能宣称 Supported。
        // ±Infinity 同样不是可运算的读数，按无效处理（与 FanLimits.IsValidInput 保持一致）。
        if (last is null || last.Value is null || !double.IsFinite(last.Value.Value))
        {
            return CapabilityState.UnavailableStale;
        }

        return IsStale(last.Timestamp, now, staleTimeout)
            ? CapabilityState.UnavailableStale
            : CapabilityState.Supported;
    }

    /// <summary>
    /// 是否陈旧。恰好等于阈值<b>不算</b>陈旧（严格大于才判），
    /// 这样 <c>StaleTimeout = 5 s</c> 时 5 s 整的读数仍可用，避免边界抖动。
    /// </summary>
    public static bool IsStale(DateTimeOffset timestamp, DateTimeOffset now, TimeSpan staleTimeout)
    {
        var age = now - timestamp;
        return age < -staleTimeout || age > staleTimeout;
    }
}
