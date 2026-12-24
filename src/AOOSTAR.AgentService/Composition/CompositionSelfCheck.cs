using AOOSTAR.AgentService.Host;

namespace AOOSTAR.AgentService.Composition;

/// <summary>一个「必须接线」的依赖项（名字 + 值）。</summary>
/// <param name="Name">稳定名字（出现在启动失败的文案里，测试按它断言）。</param>
/// <param name="Value">依赖实例；<c>null</c> = 漏接线。</param>
public readonly record struct HostPart(string Name, object? Value);

/// <summary>
/// 装配自检：把「必须接线的东西是否非 null」一次性查完，缺一个就点名。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么值得专门写一个类</b>：M4-A/M4-B 的移交项里有四条是「必须传某个参数，忘了就静默失效」的
/// 形态（<c>ILeaseCredentialSource</c>、宿主时钟、<c>ControlWorker</c> 的审计钩子、
/// 租约视图通知）。它们的共同点是<b>不会崩</b>：忘了接线，服务照常启动、照常响应，
/// 只是在某个安全关键路径上少了一道判据（例如同会话的第二条连接可以写硬件）。
/// 把这类缺陷变成「启动期一条带名字的错误」，比事后从行为猜要便宜得多。
/// </para>
/// <para>
/// <b>为什么不是 <c>FailFast</c> 一处了事</b>：<see cref="Missing"/> 是纯函数，
/// 测试可以对着它注入缺陷；<see cref="VerifyOrFailFast"/> 只在生产入口调用
/// （<c>Program</c>），因为 <see cref="Environment.FailFast(string)"/> 会立刻终止进程 ——
/// 在测试宿主里那就是一次「测试跑着跑着整个进程没了」。
/// </para>
/// </remarks>
public static class CompositionSelfCheck
{
    /// <summary>依赖名的稳定集合（顺序即声明顺序，报错时按此顺序列出）。</summary>
    public static IReadOnlyList<string> RequiredNames { get; } =
    [
        "time",
        "diagnostics",
        "audit",
        "circuit-breaker",
        "capability-bootstrap",
        "driver-probe",
        "device-stack",
        "ipc-endpoint-slot",
        "sampling-loop",
        "control-loop",
        "lease-control",
        "heartbeat",
        "write-failure-tracker",
        "state-store",
        "session-state-marker",
        "live-facts",
        "curve-manual-path",
        "power-apply-gate",
        "power-auto-restore",
    ];

    /// <summary>把 <see cref="HostParts"/> 展开成可检查的清单。</summary>
    public static IReadOnlyList<HostPart> Describe(HostParts parts)
    {
        ArgumentNullException.ThrowIfNull(parts);

        return
        [
            new HostPart("time", parts.Time),
            new HostPart("diagnostics", parts.Diagnostics),
            new HostPart("audit", parts.Audit),
            new HostPart("circuit-breaker", parts.CircuitBreaker),
            new HostPart("capability-bootstrap", parts.Capabilities),
            new HostPart("driver-probe", parts.DriverProbe),
            new HostPart("device-stack", parts.Devices),
            new HostPart("ipc-endpoint-slot", parts.Ipc),
            new HostPart("sampling-loop", parts.Sampling),
            new HostPart("control-loop", parts.Control),
            new HostPart("lease-control", parts.Lease),
            new HostPart("heartbeat", parts.Heartbeat),
            new HostPart("write-failure-tracker", parts.WriteFailures),
            new HostPart("state-store", parts.State),
            new HostPart("session-state-marker", parts.SessionState),
            new HostPart("live-facts", parts.Facts),

            // M7b1 方案 C：点名 curve→manual-path 接线。曲线泵是「虚拟手动源」，
            // 它的写路径（FanCurvePump → ControlWorker.SetManualTargetAsync）与 A-9 守卫
            // 全部在组合根装配；漏装配在这里变成一条带名字的启动错误，
            // 而不是「曲线开着却永远不下发」的静默失效。
            new HostPart("curve-manual-path", parts.FanCurve),

            // P0-R3 #6：停机功耗恢复门。漏接线不会崩——停机时少了功耗基线恢复，
            // 上一次写入就会残留在硬件上，下次启动被误封印。必须可被自检点名。
            new HostPart("power-apply-gate", parts.Power),

            // M10-2（SDS v1.2 §8.6）：开机档位自动恢复。漏接线不会崩——偏好文件在盘上、
            // 硬件却永远不恢复，"持久化"静默变成摆设。必须可被自检点名。
            new HostPart("power-auto-restore", parts.PowerAutoRestore),
        ];
    }

    /// <summary>返回缺失依赖的名字（空集合 = 全部接好）。</summary>
    public static IReadOnlyList<string> Missing(IReadOnlyList<HostPart> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);

        var missing = new List<string>();
        foreach (var part in parts)
        {
            if (part.Value is null)
            {
                missing.Add(part.Name);
            }
        }

        return missing;
    }

    /// <summary>
    /// 生产入口用：缺失即 <see cref="Environment.FailFast(string)"/>。
    /// </summary>
    /// <remarks>
    /// 先写 stderr 再 FailFast：FailFast 不保证刷新托管缓冲，而这段文案是现场唯一能拿到的东西
    /// （SCM 只会记「进程异常退出」）。
    /// </remarks>
    public static void VerifyOrFailFast(IReadOnlyList<HostPart> parts, IHostDiagnostics? diagnostics = null)
    {
        var missing = Missing(parts);
        if (missing.Count == 0)
        {
            return;
        }

        var message = new HostCompositionException(missing).Message;
        Console.Error.WriteLine("AOOSTAR.AgentService: " + message);
        diagnostics?.Error(message, AOOSTAR.Domain.ErrorCode.Internal);

        Environment.FailFast(message);
    }
}
