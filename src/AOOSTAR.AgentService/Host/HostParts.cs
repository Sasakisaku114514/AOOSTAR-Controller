using AOOSTAR.Adapters.SuperIO;
using AOOSTAR.AgentService.Safety;
using AOOSTAR.Application.Control;
using AOOSTAR.Application.Power;
using AOOSTAR.Application.Safety;
using AOOSTAR.Application.State;
using AOOSTAR.Domain;
namespace AOOSTAR.AgentService.Host;

/// <summary>
/// 宿主装配件（<b>全部非空</b>；「有没有接线」由 <c>CompositionSelfCheck</c> 单独回答）。
/// </summary>
/// <remarks>
/// <para>
/// 之所以把十几个依赖打包成一个 record 而不是构造函数的十几个参数：装配顺序与「谁依赖谁」
/// 是本子阶段的核心内容，散在参数表里没法被逐个点名检查。打包之后，
/// <c>ServiceComposition</c> 可以对着它做一次「必须接线的东西是否非 null」的清单核对，
/// 缺一个就报出具体的名字。
/// </para>
/// <para>
/// 每个成员都是接口（除 <see cref="State"/> / <see cref="WriteFailures"/> 这两个无 IO 的
/// 应用层对象）：宿主是唯一需要「用假件跑顺序」的地方，把 IO 面收窄成接口是让这件事成立的前提。
/// </para>
/// </remarks>
public sealed record HostParts
{
    /// <summary>宿主时钟（<b>与所有组件同源</b>，M4-B 移交项：<c>PipeServer</c> 的 <c>time:</c> 也用它）。</summary>
    public required TimeProvider Time { get; init; }

    /// <summary>诊断/指标通道。</summary>
    public required IHostDiagnostics Diagnostics { get; init; }

    /// <summary>审计链门面（服务链 <c>svc</c>）。</summary>
    public required IAuditSink Audit { get; init; }

    /// <summary>崩溃熔断。</summary>
    public required CrashCircuitBreaker CircuitBreaker { get; init; }

    /// <summary>能力配置加载（SDS §6.1 第 2 步）。</summary>
    public required ICapabilityBootstrapper Capabilities { get; init; }

    /// <summary>驱动可用性探测（SDS §6.1 第 3 步）。</summary>
    public required IDriverProbe DriverProbe { get; init; }

    /// <summary>设备栈（provider 生命周期，SDS §6.1 第 4–5 步）。</summary>
    public required IDeviceStack Devices { get; init; }

    public Func<CancellationToken, Task<StartupFanState>>? InspectStartupFan { get; init; }

    /// <summary>管道端点槽（可整体替换，见 <see cref="IpcEndpointSlot"/>）。</summary>
    public required IpcEndpointSlot Ipc { get; init; }

    /// <summary>1 s 采样循环。</summary>
    public required ISamplingLoop Sampling { get; init; }

    /// <summary>单线程控制循环。</summary>
    public required IControlLoop Control { get; init; }

    /// <summary>租约的宿主侧视角（到期检测 / 释放）。</summary>
    public required ILeaseControl Lease { get; init; }

    /// <summary>心跳（每 2 s，SDS §5.4）。</summary>
    public required IHeartbeatSink Heartbeat { get; init; }

    /// <summary>写失败滑窗（<c>UnattributedFailures</c> 是 M4-A 移交项的唯一来源）。</summary>
    public required WriteFailureTracker WriteFailures { get; init; }

    /// <summary>可观测状态快照（<c>state.get</c> 的数据源）。</summary>
    public required StateStore State { get; init; }

    /// <summary>上次会话状态标记（SDS §6.1 第 5 步）。</summary>
    public required ISessionStateMarker SessionState { get; init; }

    /// <summary>只读事实回填（<c>sense.read</c> / <c>cap.get</c>）。</summary>
    public required ILiveFactsSink Facts { get; init; }

    /// <summary>
    /// 曲线泵（M7b1 方案 C）。生命周期随采样启停（见 <c>TelemetrySamplingLoop</c>）：
    /// 曲线只消费采样帧，采样停则曲线停，帧通道自然断流——单独的启停点只会制造
    /// 「采样停了曲线还在写」的交错窗口。此成员是装配自检点名 curve→manual-path 接线的
    /// 身份引用（<c>CompositionSelfCheck</c> 的 <c>curve-manual-path</c> 项）；
    /// 组合根漏建它 = 编译期失败（required 成员），比运行期自检更强。
    /// </summary>
    public required IFanCurveLoop FanCurve { get; init; }

    /// <summary>
    /// Guardian 存活探测：每拍调用，true = <c>Global\AOOSTAR.Guardian.Alive</c> 存在。
    /// <c>null</c> = 未接线（测试夹具），此时 tick 跳过检测、不更新信号、不告警——
    /// 探测缺失必须等价于「不产生任何副作用」，而不是「当作缺席」。
    /// </summary>
    public Func<bool>? GuardianPresenceProbe { get; init; }

    /// <summary>
    /// 功耗写入门（P0-R3 #6 缺项：停机功耗恢复）。宿主在停机路径调
    /// <see cref="IPowerApplyGate.RestoreAsync"/> 回启动基线——必须经门而不是裸 provider：
    /// 恢复同样是写硬件，厂商工具互斥锁的语义对它同样生效。
    /// </summary>
    public required IPowerApplyGate Power { get; init; }

    /// <summary>
    /// 档位自动恢复。宿主在启动步骤 4（provider 就绪）之后、
    /// IPC 开始监听之前调用一次 <see cref="IPowerPresetAutoRestore.RunAsync"/>——
    /// 放在监听之前，用户点不到、不会与写路径撞车；safe-mode 在步骤 1 已提前返回，不会走到这里。
    /// </summary>
    public required IPowerPresetAutoRestore PowerAutoRestore { get; init; }
}

/// <summary>心跳写入的窄接口（失败以返回值表达，不抛 —— 见 <c>HeartbeatWriter</c> 的注释）。</summary>
public interface IHeartbeatSink
{
    /// <summary>写一次心跳。</summary>
    bool TryWrite(DateTimeOffset now, out string? failureReason);
}

/// <summary>把首次采样与能力配置回填给协议层的只读事实。</summary>
public interface ILiveFactsSink
{
    /// <summary>更新最近一帧读数。</summary>
    void UpdateReadings(IReadOnlyList<SensorReading> readings);

    /// <summary>更新能力目录（启动期一次）。</summary>
    void UpdateCapability(AOOSTAR.Infrastructure.Capability.CapabilityCatalog catalog);

    /// <summary>更新 Guardian 在场信号（每拍；M5 的 guardian-presence，M6 UI 消费为「保护降级」标记）。</summary>
    void UpdateGuardianPresence(bool present);
}

/// <summary>宿主的可调参数（默认值即 SDS 的量级，测试可覆盖）。</summary>
public sealed record AgentHostOptions
{
    /// <summary>默认参数。</summary>
    public static AgentHostOptions Default { get; } = new();

    /// <summary>停止时等待控制队列排空的上界（含 <c>ShutdownEvent</c> 的回退）。</summary>
    public TimeSpan StopGrace { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>关机前（<c>PRESHUTDOWN</c>）等待回退完成的上界。</summary>
    public TimeSpan PreShutdownGrace { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>挂起/唤醒事件等待回退完成的上界。</summary>
    public TimeSpan PowerEventGrace { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 停机路径功耗恢复（<c>RestoreAsync</c>）的时间预算。默认 5 s：
    /// SMU 邮箱一次写事务是百毫秒级往返，正常路径远用不满；
    /// 预算存在的意义是「恢复失败时停机必须继续」（PRESHUTDOWN 窗口只有约 10 s，
    /// 恢复吃掉整个窗口 = 风扇回退之外的步骤全部超时），超时记审计、不停死。
    /// </summary>
    public TimeSpan PowerRestoreTimeout { get; init; } = TimeSpan.FromSeconds(5);
}
