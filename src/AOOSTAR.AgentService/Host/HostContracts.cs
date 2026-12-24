using AOOSTAR.AgentService.ServiceControl;
using AOOSTAR.Application.Control;
using AOOSTAR.Application.Lease;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Infrastructure.Capability;

namespace AOOSTAR.AgentService.Host;

/// <summary>电源事件（SDS §5.4 / §6.4 只关心这两个）。</summary>
public enum PowerEventKind
{
    /// <summary><c>PBT_APMSUSPEND</c>(0x0004)：先进 Manual 回退，再让系统睡。</summary>
    Suspend = 0,

    /// <summary><c>PBT_APMRESUMEAUTOMATIC</c>(0x0012)：重建 provider 与基线。</summary>
    Resume = 1,
}

/// <summary>
/// 诊断/日志/指标通道（<b>不是</b>审计链）。
/// </summary>
/// <remarks>
/// <para>
/// 与 <see cref="IAuditSink"/> 分开是刻意的：审计是防篡改哈希链（写类 op 对它 fail-closed），
/// 而诊断是给人看的、可丢的。把它们合成一个接口，就会出现「为了记一条 perf 指标
/// 而让整个写路径失败」或者反过来「审计不可用时指标一起哑掉」。
/// </para>
/// <para>
/// <c>Metric</c> 专门承载 M4-A 的移交项：<c>write-unattributed</c> 的累计值只能进这里。
/// 若它进了审计链，一次正常的温度回退能在持久链上刷出几十条，把这个指标从
/// 「有人误映射了失败」退化成「系统有多忙」。
/// </para>
/// </remarks>
public interface IHostDiagnostics
{
    /// <summary>常规信息。</summary>
    void Info(string message);

    /// <summary>可恢复的异常情况。</summary>
    void Warn(string message);

    /// <summary>错误（<b>必带错误码</b>，SDS §10）。</summary>
    void Error(string message, ErrorCode code);

    /// <summary>指标（数值型、可聚合、不进审计链）。</summary>
    void Metric(string name, double value, string? note = null);
}

/// <summary>审计链的宿主侧门面：<b>失败不抛</b>，以返回值表达。</summary>
/// <remarks>
/// <see cref="AOOSTAR.Infrastructure.Audit.AuditWriter.Append"/> 以
/// <see cref="AOOSTAR.Infrastructure.Audit.AuditUnavailableException"/> 表达 fail-closed，
/// 而那条例外是给「写类 op 的协议层」用的。宿主自己的审计（启动/停止/熔断/管道故障）
/// 没有「拒绝执行」这个选项 —— 事件已经发生，记不上只能留诊断。因此这里收敛成 bool，
/// 让调用点不必各写一遍 try/catch（那正是最容易写错的地方）。
/// </remarks>
public interface IAuditSink
{
    /// <summary>追加一条审计；返回是否真的落盘。</summary>
    bool TryAppend(DateTimeOffset now, string op, string result, ErrorCode code);
}

/// <summary>能力配置加载结果。</summary>
/// <param name="Catalog">能力目录（失败时是全部 <c>Unsupported</c> 的目录，绝不抛）。</param>
/// <param name="Diagnostics">加载过程中的全部诊断（必须进审计/日志，SDS §4.5）。</param>
/// <param name="TrustAnchorMissing">注册表锚是否缺失（= 未安装，UI 要显示「未安装」）。</param>
public sealed record CapabilityBootResult(
    CapabilityCatalog Catalog,
    IReadOnlyList<CapabilityDiagnostic> Diagnostics,
    bool TrustAnchorMissing);

/// <summary>能力配置加载（SDS §6.1 第 2 步）。实现必须**不抛**：加载失败 → 全部 Unsupported。</summary>
public interface ICapabilityBootstrapper
{
    /// <summary>读配置 + 验签 + 锚交叉校验 + 匹配。</summary>
    CapabilityBootResult Load();
}

/// <summary>驱动（PawnIO / LHM）可用性探测结果。</summary>
/// <param name="Availability">是否可用。</param>
/// <param name="Detail">判定依据（进审计与 UI 横幅，例如 <c>Computer.Open 超预算</c>）。</param>
public sealed record DriverProbeResult(DriverAvailability Availability, string Detail)
{
    /// <summary>可用。</summary>
    public static DriverProbeResult Available(string detail) => new(DriverAvailability.Available, detail);

    /// <summary>不可用（→ 只读降级 <c>DriverUnavailable</c>）。</summary>
    public static DriverProbeResult Unavailable(string detail) => new(DriverAvailability.Unavailable, detail);
}

/// <summary>驱动可用性。</summary>
public enum DriverAvailability
{
    /// <summary>可以打开设备（SDS §6.1「可用 → 初始化 provider」）。</summary>
    Available = 0,

    /// <summary>打不开（未装 PawnIO / HVCI 拒绝 / 超预算）。</summary>
    Unavailable = 1,
}

/// <summary>驱动探测（SDS §6.1 第 3 步）。</summary>
public interface IDriverProbe
{
    /// <summary>探测；<b>不得抛</b>（不可用是部署形态，不是异常）。</summary>
    Task<DriverProbeResult> ProbeAsync(CancellationToken ct);
}

/// <summary>
/// 设备栈（provider 的初始化/采样/回退/重建/关闭，SDS §6.1 第 4–5 步）。
/// </summary>
/// <remarks>
/// 把「provider 的生命周期」压成一个接口，是为了让 <see cref="AgentHost"/> 的<b>顺序</b>
/// 可以被测试钉死：启动顺序错了（例如先建管道再恢复上次的手动设置）在真机上表现为
/// 「状态不一致」，而这种缺陷无法靠读代码发现 —— 只有把调用序列记录下来断言才可靠。
/// </remarks>
public interface IDeviceStack : IAsyncDisposable
{
    /// <summary>provider 是否已打开。</summary>
    bool IsOpen { get; }

    /// <summary>初始化 provider（<c>Computer.Open()</c> 等，可能耗时 10 s 量级）。</summary>
    Task OpenAsync(CancellationToken ct);

    /// <summary>首次采样（SDS §6.1 的「首次采样」，在 provider 初始化之后）。</summary>
    Task<IReadOnlyList<SensorReading>> SampleOnceAsync(CancellationToken ct);

    /// <summary>
    /// 全部通道交还固件 + 读回校验（SDS §6.1 第 5 步、§6.3、§6.4）。
    /// 判据与回退一致：<c>Written &amp;&amp; Verified</c>。
    /// </summary>
    Task<FallbackOutcome> RestoreToFirmwareAsync(CancellationToken ct);

    /// <summary>唤醒/驱动恢复后重建句柄与基线（SDS §6.4）。</summary>
    Task ReinitializeAsync(CancellationToken ct);

    /// <summary>关闭 provider（含 <c>Computer.Close()</c> 预算）。</summary>
    Task CloseAsync(CancellationToken ct);
}

/// <summary>采样循环（<c>TelemetryPump</c> 的窄接口）。</summary>
public interface ISamplingLoop
{
    /// <summary>启动 1 s 采样。</summary>
    Task StartAsync(CancellationToken ct);

    /// <summary>停止（幂等）。</summary>
    Task StopAsync();
}

/// <summary>控制循环（<c>ControlWorker</c> 的窄接口）。</summary>
public interface IControlLoop
{
    void CheckTemperature() { }
    void SetSuspended(bool suspended) { }
    /// <summary>启动单线程消费循环。</summary>
    Task StartAsync(CancellationToken ct);

    /// <summary>停止（幂等）。</summary>
    Task StopAsync();

    /// <summary>投递事件（<b>不阻塞</b>，结果见 <see cref="ControlPostResult"/>）。</summary>
    ValueTask<ControlPostResult> PostAsync(ControlEvent e, CancellationToken ct);

    /// <summary>等待队列排空（停机路径用它确保 <c>ShutdownEvent</c> 被处理完）。</summary>
    Task DrainAsync(TimeSpan timeout, CancellationToken ct);
}

/// <summary>
/// 租约的宿主侧视角（M4-A 移交项：1 s tick 必须调 <c>EvaluateExpiry</c> 并消费 <c>TryConsumeLost</c>）。
/// </summary>
/// <remarks>
/// 不直接用 <c>LeaseService</c>：<see cref="ILeaseService"/> 的契约里没有这两个方法
/// （它们是 M4-A 审核后补的实现细节），而宿主需要它<b>可被假件替换</b>才能断言
/// 「5 拍里恰好投一次 <c>LeaseLostEvent</c>」。
/// </remarks>
public interface ILeaseControl
{
    /// <summary>把「静默到期」折算成一次可消费的丢租信号。</summary>
    bool EvaluateExpiry();

    /// <summary>消费式读取丢租事实（同一轮只会返回一次 <see langword="true"/>）。</summary>
    bool TryConsumeLost();

    /// <summary>释放当前登记（停机/关机路径；无登记时幂等成功）。</summary>
    Task ReleaseCurrentAsync(ReleaseReason reason, CancellationToken ct);
}

/// <summary>管道监听端（<c>PipeServer</c> 的窄接口；<b>不可重启</b>，重启 = 新建实例）。</summary>
public interface IIpcEndpoint : IAsyncDisposable
{
    /// <summary>致命故障（<c>null</c> = 正常）。宿主必须审计并尝试重建。</summary>
    string? Fault { get; }

    /// <summary>创建全部实例并开始接受连接；名字被抢占会抛出。</summary>
    Task StartAsync(CancellationToken ct);

    /// <summary>停止接受新连接并释放待用实例。</summary>
    Task StopAsync();
}

/// <summary>
/// 管道端点工厂。
/// </summary>
/// <remarks>
/// <b>为什么是工厂而不是一个可重启的端点</b>：<c>PipeServer.StopAsync</c> 会完成待用通道并
/// 释放内部信号源，之后 <c>StartAsync</c> 无法再补实例（<c>TryWrite</c> 恒失败 → 实例泄漏 →
/// 「连上但没人读」的黑洞）。因此「重启监听」唯一的正确形态是<b>丢弃旧实例、新建一个</b>，
/// 工厂把这个事实写进类型里。
/// </remarks>
public interface IIpcEndpointFactory
{
    /// <summary>新建一个端点（未启动）。</summary>
    IIpcEndpoint Create();
}

/// <summary>
/// 上一次会话的控制状态标记（SDS §6.1「若审计/心跳显示上次为 Manual → RestoreAllAsync」）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要一个标记文件而不是读审计</b>：M4-B 交付的 <c>AuditWriter</c> 只提供
/// <c>Append</c> 与 <c>Verify</c>，<b>没有「按 op 查询最后一条」的接口</b>；而
/// <c>heartbeat.bin</c> 按 SDS §7 只关心跳（<c>ts/seq/crc32</c>），里面没有控制状态。
/// 因此在 M4-C 里落地这条规格只有两条路：解析审计分卷（依赖日期文件名 + 哈希链格式，
/// 而且审计不可用时彻底失效），或者写一个 16 字节的标记。选后者。
/// </para>
/// <para>
/// <b>读不出来时按「需要恢复」处理</b>：<c>SetDefault</c> 是幂等的（SDS §3.6 裁决 25），
/// 多写一次没有副作用；而「该恢复却没恢复」会让用户上次的手动占空比残留在硬件上。
/// 这是唯一一个可以放心 fail-safe 的方向。
/// </para>
/// </remarks>
public interface ISessionStateMarker
{
    /// <summary>上次会话结束时的控制状态；<c>null</c> = 未知（按需要恢复处理）。</summary>
    ControlState? PreviousState { get; }

    /// <summary>记录当前状态（每次状态迁移与停机时调用；不得抛）。</summary>
    void Record(ControlState state);
}

/// <summary>
/// 宿主对 SCM 薄壳暴露的生命周期（<see cref="AgentHost"/> 是唯一实现）。
/// </summary>
public interface IAgentHost : IAsyncDisposable
{
    /// <summary>当前生命周期状态。</summary>
    HostState State { get; }

    /// <summary>
    /// 停机进度通知（稳定串，例如 <c>drain-complete</c> / <c>devices-closed</c>）。
    /// </summary>
    /// <remarks>
    /// SCM 薄壳在关键节点重报 STOP_PENDING + checkPoint++（B2）：停机最坏 ≈ 26 s，
    /// 只报一次 STOP_PENDING（waitHint 窗口）会让 SCM 在窗口尾部强杀进程，
    /// 而那时租约释放与审计尾可能还没落盘。
    /// </remarks>
    event Action<string>? StopProgress;

    /// <summary>启动到就绪；返回进程退出码（0 正常 / 1 配置或装配失败 / 2 只读安全模式）。</summary>
    Task<int> StartAsync(CancellationToken ct);

    /// <summary>优雅停止。</summary>
    Task StopAsync(TimeSpan grace, CancellationToken ct);

    /// <summary>
    /// <c>SERVICE_CONTROL_PRESHUTDOWN</c>：回退 → 释放租约 → 审计尾（SDS §6.4）。
    /// </summary>
    Task PreShutdownAsync(TimeSpan grace, CancellationToken ct);

    /// <summary>电源事件（挂起/唤醒）。</summary>
    Task OnPowerEventAsync(PowerEventKind kind, CancellationToken ct);
}
