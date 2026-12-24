using AOOSTAR.AgentService.Host;
using AOOSTAR.Application.Control;
using AOOSTAR.Application.Lease;
using AOOSTAR.Application.Telemetry;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Ipc;

namespace AOOSTAR.AgentService.Composition;

/// <summary>采样循环的适配：把 <see cref="TelemetryPump"/> 收窄成 <see cref="ISamplingLoop"/>。</summary>
/// <remarks>
/// 只有几行转发：存在的意义是让宿主测试不必构造一个真的采样泵（它需要 provider + 监视器 + 回调）。
/// </remarks>
public sealed class TelemetrySamplingLoop : ISamplingLoop
{
    private readonly TelemetryPump _pump;
    private readonly FanCurvePump _curvePump;
    private readonly FanTakeoverMonitor _takeoverMonitor;

    /// <summary>按采样泵、曲线泵与固件接管检测器创建。</summary>
    /// <remarks>
    /// <b>曲线泵为什么随采样启停</b>：曲线只消费采样帧——采样停则帧通道断流、曲线停，
    /// 两条生命线绑在一起才不会出现「采样停了曲线还在按旧温度写硬件」的交错窗口
    /// （停机顺序里采样先停、回退后行，曲线必须在那之前就闭嘴）。
    /// <para>
    /// <b>接管检测器为什么也挂在这里</b>（F-4，SDS #107）：它读的是「我们是否还在 Manual」
    /// 与硬件模式，采样停了就没有新证据；更关键的是停机顺序——检测器会在 Manual 期间投递
    /// <c>FirmwareTakeoverEvent</c>，必须先于「回退」把它停掉，否则一次探针抖动就能在
    /// 停机窗口里制造一条假接管审计。
    /// </para>
    /// </remarks>
    public TelemetrySamplingLoop(TelemetryPump pump, FanCurvePump curvePump, FanTakeoverMonitor takeoverMonitor)
    {
        ArgumentNullException.ThrowIfNull(pump);
        ArgumentNullException.ThrowIfNull(curvePump);
        ArgumentNullException.ThrowIfNull(takeoverMonitor);
        _pump = pump;
        _curvePump = curvePump;
        _takeoverMonitor = takeoverMonitor;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken ct)
    {
        // 曲线泵先起：它起手只会空转（还没有帧、四道门里有 lease/Manual 闸），
        // 先起保证第一帧到达时它已经在消费。检测器后起：它只看状态，晚一拍没有代价。
        var curveStart = _curvePump.StartAsync(ct);
        var monitorStart = _takeoverMonitor.StartAsync(ct);
        _pump.StartAsync(ct);
        return Task.WhenAll(curveStart, monitorStart);
    }

    /// <inheritdoc />
    public async Task StopAsync()
    {
        // 检测器先停（最先闭嘴，理由见构造函数注释），再停曲线泵，最后停采样。
        await _takeoverMonitor.StopAsync().ConfigureAwait(false);
        await _curvePump.StopAsync().ConfigureAwait(false);
        await _pump.StopAsync().ConfigureAwait(false);
    }
}

/// <summary>控制循环的适配：把 <see cref="ControlWorker"/> 收窄成 <see cref="IControlLoop"/>。</summary>
public sealed class ControlWorkerLoop : IControlLoop
{
    private readonly ControlWorker _worker;

    /// <summary>按控制编排者创建。</summary>
    public ControlWorkerLoop(ControlWorker worker)
    {
        ArgumentNullException.ThrowIfNull(worker);
        _worker = worker;
    }

    /// <inheritdoc />
    public void CheckTemperature() => _worker.CheckTemperature();
    public void SetSuspended(bool suspended) => _worker.SetSuspended(suspended);

    public Task StartAsync(CancellationToken ct) => _worker.StartAsync(ct);

    /// <inheritdoc />
    public Task StopAsync() => _worker.StopAsync();

    /// <inheritdoc />
    public ValueTask<ControlPostResult> PostAsync(ControlEvent e, CancellationToken ct) =>
        _worker.PostAsync(e, ct);

    /// <inheritdoc />
    public Task DrainAsync(TimeSpan timeout, CancellationToken ct) => _worker.DrainAsync(timeout, ct);
}

/// <summary>租约的宿主侧适配（到期检测 + 释放当前登记）。</summary>
public sealed class LeaseServiceControl : ILeaseControl
{
    private readonly LeaseService _leases;

    /// <summary>按租约服务创建。</summary>
    public LeaseServiceControl(LeaseService leases)
    {
        ArgumentNullException.ThrowIfNull(leases);
        _leases = leases;
    }

    /// <inheritdoc />
    public bool EvaluateExpiry() => _leases.EvaluateExpiry();

    /// <inheritdoc />
    public bool TryConsumeLost() => _leases.TryConsumeLost();

    /// <inheritdoc />
    public async Task ReleaseCurrentAsync(ReleaseReason reason, CancellationToken ct)
    {
        // 服务端内部的当前凭证（不得外发，见 LeaseService.CurrentToken 的注释）。
        if (_leases.CurrentToken is not { } token)
        {
            return;
        }

        await _leases.ReleaseAsync(token, reason, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// 管道端点的适配：<see cref="PipeServer"/> → <see cref="IIpcEndpoint"/>。
/// </summary>
/// <remarks>
/// <b>为什么必须让「分派器每个端点私有」</b>：<c>PipeServer.DisposeAsync</c> 会顺带释放注入的
/// 分派器（进而是写队列）。而端点的生命周期是「坏了就换一个」—— 若分派器跨端点共享，
/// 一次「重启监听」就会把写队列一起释放掉，此后所有 <c>fan.set</c> 都会失败且没有任何线索
/// （M4-B 的 <c>PipeServer</c> 把分派器的生命周期收进了自己的 Dispose）。
/// 组合根因此为每个端点新建分派器（见 <see cref="PipeEndpointFactory"/>），
/// 本类的 <see cref="DisposeAsync"/> 才可以放心地「先停再释放」。
/// </remarks>
public sealed class PipeServerEndpoint : IIpcEndpoint
{
    private readonly PipeServer _server;

    /// <summary>按管道服务端创建。</summary>
    public PipeServerEndpoint(PipeServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        _server = server;
    }

    /// <inheritdoc />
    public string? Fault => _server.Fault;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken ct) => _server.StartAsync(ct);

    /// <inheritdoc />
    public Task StopAsync() => _server.StopAsync();

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _server.DisposeAsync();
}

/// <summary>端点工厂：每次 <see cref="Create"/> 都新建分派器 + 管道服务端。</summary>
/// <remarks>
/// <b>为什么分派器也要新建</b>：见 <see cref="PipeServerEndpoint"/> 的注释 ——
/// <c>PipeServer.DisposeAsync</c> 会释放注入的分派器，共享一个分派器的话，
/// 「重启监听」会顺手把写队列一起释放掉，之后的 <c>fan.set</c> 全部失败且毫无线索。
/// 分派器本身几乎无状态（校验顺序、审计门面、写队列），重建的代价可以忽略。
/// </remarks>
public sealed class PipeEndpointFactory : IIpcEndpointFactory
{
    private readonly Func<RequestDispatcher> _dispatcherFactory;
    private readonly Func<PipeServerOptions> _optionsFactory;
    private readonly AOOSTAR.Infrastructure.Audit.AuditWriter _audit;
    private readonly TimeProvider _time;

    /// <summary>按工厂与配置创建。</summary>
    /// <param name="dispatcherFactory">每次调用都返回一个<b>新的</b>分派器。</param>
    /// <param name="optionsFactory">管道配置（测试可换名字）。</param>
    /// <param name="audit">审计（连接级事件写这里，跨端点共享）。</param>
    /// <param name="time">宿主时钟。</param>
    public PipeEndpointFactory(
        Func<RequestDispatcher> dispatcherFactory,
        Func<PipeServerOptions> optionsFactory,
        AOOSTAR.Infrastructure.Audit.AuditWriter audit,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(dispatcherFactory);
        ArgumentNullException.ThrowIfNull(optionsFactory);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(time);

        _dispatcherFactory = dispatcherFactory;
        _optionsFactory = optionsFactory;
        _audit = audit;
        _time = time;
    }

    /// <inheritdoc />
    public IIpcEndpoint Create() => new PipeServerEndpoint(new PipeServer(_optionsFactory(), _dispatcherFactory(), _audit, _time));
}
