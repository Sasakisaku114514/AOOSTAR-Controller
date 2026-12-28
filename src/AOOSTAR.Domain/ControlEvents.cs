namespace AOOSTAR.Domain;

/// <summary>
/// 控制事件基类。所有事件经 ControlWorker 单线程（<c>Channel&lt;ControlEvent&gt;</c>）
/// 串行消费；禁止 SamplingWorker / PipeServer / SuspendResumeHook 直接改状态。
/// </summary>
public abstract record ControlEvent(DateTimeOffset At);

/// <summary>关键温度失效（含 Stale）。<paramref name="Bad"/> 为失效的传感器集合。</summary>
public sealed record TempInvalidatedEvent(IReadOnlyList<SensorId> Bad, DateTimeOffset At) : ControlEvent(At);

/// <summary>写后读回校验失败（按 3 次/5 min 滑窗聚合后投递）。</summary>
public sealed record WriteFailedEvent(DateTimeOffset At) : ControlEvent(At);

/// <summary>回退执行失败（<c>IFallbackExecutor</c> 回灌）。</summary>
public sealed record FallbackFailedEvent(DateTimeOffset At) : ControlEvent(At);

/// <summary>Guardian 看门狗超时。</summary>
public sealed record WatchdogEvent(DateTimeOffset At) : ControlEvent(At);

/// <summary>租约丢失（被抢占 / 持有者被 Kill）。</summary>
public sealed record LeaseLostEvent(DateTimeOffset At) : ControlEvent(At);

/// <summary>系统挂起后唤醒。</summary>
public sealed record SuspendResumeEvent(DateTimeOffset At) : ControlEvent(At);

/// <summary>固件/其它工具接管了风扇控制权。</summary>
public sealed record FirmwareTakeoverEvent(DateTimeOffset At) : ControlEvent(At);

/// <summary>用户请求进入手动。四项准入见 SDS §3.6。</summary>
public sealed record EnterManualRequest(bool UserConfirmed, DateTimeOffset At) : ControlEvent(At)
{
    /// <summary>空值沿用首个有转速反馈的通道。显式选择必须精确匹配。</summary>
    public int? Channel { get; init; }
}

/// <summary>用户在 Locked 态请求解锁回 Manual。</summary>
public sealed record UnlockRequest(bool UserConfirmed, DateTimeOffset At) : ControlEvent(At)
{
    public int? Channel { get; init; }
}

/// <summary>
/// 系统关机 / 会话结束。M1 裁决 2：必须有此事件，否则 <see cref="FallbackTrigger.Shutdown"/>
/// 是不可达值；行为与 <see cref="SuspendResumeEvent"/> 一致。
/// </summary>
public sealed record ShutdownEvent(DateTimeOffset At) : ControlEvent(At);
