using AOOSTAR.Domain;

namespace AOOSTAR.AgentService.Host;

/// <summary>
/// 管道端点槽：持有「当前正在监听的端点」，并负责用新实例替换坏掉的那个。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要这一层</b>：<c>PipeServer</c> 的生命周期是「建实例 → 接受 → 停止」，
/// <b>没有重启语义</b>：<c>StopAsync</c> 之后待用通道已被完成、内部信号源已释放，
/// 再次 <c>StartAsync</c> 只会得到一个「补不出实例」的循环，而那些已在内核里 listen 的实例
/// 会变成「连得上但没人读」的黑洞（M4-B 审核实测过这个形态）。
/// 因此「重启监听」= <b>丢弃旧对象、新建一个</b>，这件事必须由一个持有工厂的对象来做。
/// </para>
/// <para>
/// <b>为什么 <see cref="Fault"/> 要转发而不是让宿主直接读 <c>PipeServer</c></b>：
/// 替换之后宿主持有的是新对象，若宿主自己缓存了旧引用，它读到的是永远不变的旧 Fault。
/// 单一持有者 + 转发消除了这个失效引用。
/// </para>
/// </remarks>
public sealed class IpcEndpointSlot : IAsyncDisposable
{
    private readonly IIpcEndpointFactory _factory;
    private readonly IAuditSink _audit;
    private readonly IHostDiagnostics _diagnostics;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private IIpcEndpoint? _current;
    private string? _lastFailure;
    private bool _disposed;

    /// <summary>创建槽。</summary>
    /// <param name="factory">端点工厂（每次重启都新建一个，见类型注释）。</param>
    /// <param name="audit">审计（重启动作必须留痕，不得静默）。</param>
    /// <param name="diagnostics">诊断。</param>
    /// <param name="time">时钟。</param>
    public IpcEndpointSlot(
        IIpcEndpointFactory factory,
        IAuditSink audit,
        IHostDiagnostics diagnostics,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(time);

        _factory = factory;
        _audit = audit;
        _diagnostics = diagnostics;
        _time = time;
    }

    /// <summary>
    /// 当前端点的致命故障；<c>null</c> = 正常（未启动时也是 <c>null</c>）。
    /// </summary>
    /// <remarks>
    /// <b>重建失败也必须继续"报故障"</b>：<see cref="RestartAsync"/> 失败后槽里没有端点，
    /// 若这里退回 <c>null</c>，宿主 tick 会认为「一切正常」而**再也不重试** ——
    /// 那正是「服务在运行但谁也连不进来」的静默失效形态。因此失败原因被记住，
    /// 直到下一次重建成功才清除。
    /// </remarks>
    public string? Fault => Volatile.Read(ref _current)?.Fault ?? Volatile.Read(ref _lastFailure);

    /// <summary>是否正在监听。</summary>
    public bool IsListening { get; private set; }

    /// <summary>已发生的重启次数（诊断与测试断言用）。</summary>
    public int RestartCount { get; private set; }

    /// <summary>启动：新建并开始监听。重复启动抛 <see cref="InvalidOperationException"/>。</summary>
    public async Task StartAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (Volatile.Read(ref _current) is not null)
            {
                throw new InvalidOperationException("管道端点已启动。");
            }

            var endpoint = _factory.Create();
            try
            {
                await endpoint.StartAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                // 启动失败（名字被抢占等）：把半成品释放掉再让异常穿透 —— 宿主据此拒绝启动。
                await endpoint.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            Volatile.Write(ref _lastFailure, null);
            Volatile.Write(ref _current, endpoint);
            IsListening = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>停止并释放当前端点（幂等）。</summary>
    public async Task StopAsync()
    {
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var endpoint = Interlocked.Exchange(ref _current, null);
            IsListening = false;
            Volatile.Write(ref _lastFailure, null);

            if (endpoint is null)
            {
                return;
            }

            await StopAndDisposeAsync(endpoint).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 用新端点替换当前端点：<b>旧的一定先停干净</b>，新的启动失败则槽保持空
    /// （而不是留一个「看起来在监听」的旧对象）。
    /// </summary>
    /// <exception cref="Exception">新端点启动失败（由调用方退避重试）。</exception>
    public async Task RestartAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var old = Interlocked.Exchange(ref _current, null);
            var previousFault = old?.Fault;
            IsListening = false;
            if (old is not null)
            {
                await StopAndDisposeAsync(old).ConfigureAwait(false);
            }

            var endpoint = _factory.Create();
            try
            {
                await endpoint.StartAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 记住失败原因：槽里此刻没有端点了，若 Fault 退回 null，tick 会以为「已经好了」
                // 而不再重试（见 Fault 的注释）。
                // 优先沿用**原来那个**故障串：同样的故障不该在审计链里被记成两条不同的事。
                Volatile.Write(
                    ref _lastFailure,
                    previousFault ?? ("restart-failed:" + ex.GetType().Name));
                await endpoint.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            Volatile.Write(ref _lastFailure, null);
            Volatile.Write(ref _current, endpoint);
            IsListening = true;
            RestartCount++;

            _audit.TryAppend(
                _time.GetUtcNow(),
                "ipc",
                "listener-restarted:count=" + RestartCount,
                ErrorCode.Ok);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    private async Task StopAndDisposeAsync(IIpcEndpoint endpoint)
    {
        try
        {
            await endpoint.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：停止一个已经坏掉的端点时抛出（例如内部通道已关闭）不该阻止释放，
            // 更不该让「重启监听」这条恢复路径失败。异常仍要可见（诊断），但流程继续。
            _diagnostics.Warn("ipc-stop-fault:" + ex.GetType().Name);
        }

        await endpoint.DisposeAsync().ConfigureAwait(false);
    }
}
