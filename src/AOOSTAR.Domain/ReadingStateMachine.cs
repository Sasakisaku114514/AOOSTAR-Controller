namespace AOOSTAR.Domain;

/// <summary>
/// 读数状态机（SDS §3.5）：把「能力配置 + 最后一次读数 + 当前时刻」折算成四态之一。
/// </summary>
/// <remarks>
/// 纯函数、无状态、不读时钟（<c>now</c> 由调用方传入），因此完全可测。
/// <b>任何路径都不会把 <c>null</c>/<c>NaN</c> 折算成 0</b>：无值时结论只能是
/// <see cref="CapabilityState.UnavailableStale"/> 或能力层给出的 <see cref="CapabilityState.Unsupported"/>，
/// 读数对象本身保持原值不动。
/// <para>
/// <b>输出域收严</b>（与 SDS §1.4 一致）：本状态机只输出四个值 ——
/// <see cref="CapabilityState.Supported"/> / <see cref="CapabilityState.Unsupported"/> /
/// <see cref="CapabilityState.UnavailableStale"/> / <see cref="CapabilityState.ControlUnavailable"/>。
/// 输入 <see cref="CapabilityState.PendingGate"/>（开发期状态）一律输出
/// <see cref="CapabilityState.Unsupported"/>，否则 UI 会渲染一张语义未定的卡片。
/// </para>
/// <para>
/// <b>前置约束</b>（SDS §3.5）：<see cref="CapabilityState.PendingGate"/> 的能力项在 G0 前
/// <b>不创建视觉树</b>（ADR-05），因此正常路径不会把 <see cref="CapabilityState.PendingGate"/>
/// 传入本状态机。传入即<b>调用方缺陷</b>：本类按 <see cref="CapabilityState.Unsupported"/> 处理
/// （它无 IO，写不了审计），调用方必须自行写审计
/// <c>capability-pending-leaked-to-reading</c>，不得静默。
/// 状态机<b>不</b>在这里实现审计——它必须保持纯函数、零 IO。
/// </para>
/// </remarks>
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
    /// <remarks>
    /// <para>
    /// <b>时间戳在未来也算陈旧</b>（N33）：<c>age = now - timestamp</c> 为负表示时间戳在未来
    /// （时钟回拨，或对端时钟比本机快）。旧实现只看 <c>age &gt; staleTimeout</c>，
    /// 于是"未来时间戳"永远年轻——服务端时钟被拨快一次，读数就再也不会被判陈旧，
    /// 界面上那个温度会一直挂着，实际可能已经是十分钟前的值。
    /// </para>
    /// <para>
    /// 容忍窗口取<b>一个</b> <paramref name="staleTimeout"/>：几秒的时钟抖动不该把正常读数打成陈旧，
    /// 超过一个窗口仍"来自未来"只能是时钟真的错了。<b>比心跳存活判定更严</b>：这里两个方向都按
    /// <b>1×</b> 判，心跳 <c>HeartbeatSnapshot.IsFresh</c> 的<b>未来</b>容忍是 <b>2×</b>
    /// （过去侧同为 1×）——把存活判死的代价更高：一次误判就触发回退与拉起，
    /// 用户看到的是屏幕黑一下，所以那边宁可多等一拍。
    /// </para>
    /// </remarks>
    public static bool IsStale(DateTimeOffset timestamp, DateTimeOffset now, TimeSpan staleTimeout)
    {
        var age = now - timestamp;
        return age < -staleTimeout || age > staleTimeout;
    }
}
