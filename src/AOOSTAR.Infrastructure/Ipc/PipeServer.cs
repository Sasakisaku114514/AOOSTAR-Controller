using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Threading.Channels;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Audit;
using AOOSTAR.Infrastructure.Logging;

namespace AOOSTAR.Infrastructure.Ipc;

/// <summary>
/// 管道服务端配置。
/// </summary>
public sealed record PipeServerOptions
{
    /// <summary>管道名（默认 SDS §4.4.1 的名字）。测试用唯一名字避免互相干扰。</summary>
    public string? PipeName { get; init; }

    /// <summary>并发实例上限（同时是并发连接上限）。</summary>
    public int MaxInstances { get; init; } = ProtocolConstants.MaxInstances;

    /// <summary>in/out 缓冲字节数。</summary>
    public int BufferBytes { get; init; } = ProtocolConstants.BufferBytes;

    /// <summary>单条消息上限，超限立即断连。</summary>
    public int MaxMessageBytes { get; init; } = ProtocolConstants.MaxMessageBytes;

    /// <summary>管道 DACL（SDDL）。</summary>
    public string Sddl { get; init; } = ProtocolConstants.Sddl;

    /// <summary>
    /// 单条请求的读超时（5 s）。不设超时时，一个连上却不发数据的客户端会永久占住一个实例。
    /// </summary>
    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>写响应的超时（对端不读时 <c>WriteAsync</c> 会一直挂）。</summary>
    public TimeSpan WriteTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 单条连接的<b>最长存活时间</b>（默认 30 min，M4-B 修订 A4）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么必须有上界</b>：本服务的实例模型是"4 个实例不排队"（第 5 个连接立刻失败）。
    /// 那个承诺只有在"占位者有寿命上界"时才成立——否则一个连上就不放手的客户端可以永久
    /// 占住一个实例，4 个这样的客户端就等于"服务在运行，但谁也连不进来"。
    /// </para>
    /// <para>
    /// 30 min 的取值理由：UI 正常一天要连几个小时，但<b>没有任何一条连接需要活过半小时</b>——
    /// 租约每 5 s 续一次、状态每拍都在刷新，真正需要的只是"重连一次"。定得太短会让长时间
    /// 挂着的 UI 每几分钟断一次（能重连，但每次都要重放 hello + 重新申请租约）。
    /// </para>
    /// </remarks>
    public TimeSpan MaxConnectionLifetime { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// 从建连到 <c>hello</c> 完成的最长时间（默认 10 s，M4-B 修订 A4）。
    /// </summary>
    /// <remarks>
    /// <b>为什么不能只靠读超时</b>：读超时按"一条帧"计（5 s），一个每 4.9 s 说一句话的
    /// 未认证连接永不超时。A3 的"未知 op 必须断连"挡住了最常见的那条路，但"合法形态但
    /// 迟迟不握手"（只发 <c>state.get</c> 之外的东西、或反复发坏 <c>hello</c>）仍要一个硬上界。
    /// 10 s 是 hello 实际耗时（毫秒级）的一千倍，正常客户端不可能撞上。
    /// </remarks>
    public TimeSpan MaxPreAuthDuration { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>连接级违规审计的主体名。</summary>
    public string AuditActor { get; init; } = "service";

    /// <summary>日志脱敏上下文。</summary>
    public SanitizerContext Sanitizer { get; init; } = SanitizerContext.Empty;
}

/// <summary>
/// 命名管道服务端（SDS §4.4.1 / §4.4.3）：接受连接 → 每连接一个会话 → 长度前缀分帧 →
/// 分派 → 写响应。
/// </summary>
/// <remarks>
/// <para>
/// <b>实例模型（决定"第 5 个连接"的行为）</b>：进程内始终保持
/// <see cref="PipeServerOptions.MaxInstances"/> 个"活着"的服务端实例，连接占用其中一个，
/// 断开后才补一个新的。因此 4 个连接并发时<b>没有任何空闲实例</b>，第 5 个客户端的
/// <c>CreateFile</c> 会立刻拿到 <c>ERROR_PIPE_BUSY</c>（而不是排队挂住）。
/// 代价是没有排队能力：客户端要自己重试，而它本来就要重试。
/// </para>
/// <para>
/// <b>分帧为什么自己实现</b>：管道是消息模式（SDS §4.4.1 要求），但消息模式<b>不保证</b>
/// "一次 <c>Read</c> 一条完整帧"：对端可以先写 4 字节头、再写正文（两条消息），
/// 也可能在一个 <c>Write</c> 里塞两条帧。因此必须有"已积累字节 + 期望长度"的组装器。
/// 反过来，长度前缀让"超长消息"可以在<b>读到头部</b>时就被拒绝——正文一个字节都不进内存。
/// </para>
/// <para>
/// <b>不要对消息模式管道做"小缓冲读"</b>：读缓冲小于一条消息时
/// <c>ReadFile</c> 会以 <c>ERROR_MORE_DATA</c> 失败（.NET 包装成 <see cref="IOException"/>），
/// 而"半条消息"的位移语义在各版本上并不一致。所以本类只用<b>一个足够大的连续缓冲</b>
/// （<c>MaxMessageBytes + 4</c>）读，绝不做"先读 4 字节再读正文"的两次小读。
/// </para>
/// <para>
/// <b>读超时按"一条请求"计</b>：从帧的第一个字节开始算 5 s，读完一整帧才重置。
/// 若按"每次 Read"计时，一个每 4 s 发一个字节的客户端可以永远不触发超时，却同样占着实例。
/// </para>
/// <para>
/// <b>断开清理必须彻底</b>：连接结束（正常关闭、超时、违规）时统一走
/// <see cref="RequestDispatcher.SessionEndedAsync"/> → 立即 <c>ReleaseAsync(PipeBroken)</c>
/// （SDS §4.6：<b>不等 TTL</b>）。漏掉这一步的表现是"关掉 UI 再打开，提示别人正在控制风扇，
/// 15 s 后才恢复"。
/// </para>
/// </remarks>
public sealed class PipeServer : IAsyncDisposable
{
    private readonly PipeServerOptions _options;
    private readonly RequestDispatcher _dispatcher;
    private readonly AuditWriter _audit;
    private readonly TimeProvider _time;
    private readonly IPipeInstanceFactory _instances;
    private readonly Channel<NamedPipeInstance> _pending;

    /// <summary>置 Fault 时用它打断"正卡在 WaitForConnection 里的那个实例"。</summary>
    private readonly CancellationTokenSource _faultSignal = new();

    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private string? _fault;
    private int _activeConnections;
    private int _disposed;

    /// <summary>创建服务端。</summary>
    /// <param name="options">配置。</param>
    /// <param name="dispatcher">分派器。</param>
    /// <param name="audit">审计（连接级事件用它留痕）。</param>
    /// <param name="time">时钟。</param>
    /// <param name="instances">
    /// 实例来源；<c>null</c> = 自建 <see cref="NamedPipeListener"/>。
    /// 只有测试注入（见 <see cref="IPipeInstanceFactory"/> 的注释），生产装配不传。
    /// </param>
    public PipeServer(
        PipeServerOptions options,
        RequestDispatcher dispatcher,
        AuditWriter audit,
        TimeProvider? time = null,
        IPipeInstanceFactory? instances = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(audit);

        _options = options;
        _dispatcher = dispatcher;
        _audit = audit;
        _time = time ?? TimeProvider.System;

        _instances = instances
            ?? new NamedPipeListener(options.PipeName, options.MaxInstances, options.BufferBytes, options.Sddl);

        // SingleReader = false：Fault / Stop 的排空<b>不是</b>接受循环做的（见 SetFault），
        // 因此存在两个读者。4 个实例的规模下多读者带来的锁开销可以忽略，
        // 而"因为优化掉了锁、于是排空漏了一半实例"会直接变成客户端连上没人读。
        _pending = Channel.CreateUnbounded<NamedPipeInstance>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
    }

    /// <summary>管道名。</summary>
    public string PipeName => _instances.PipeName;

    /// <summary>当前活跃连接数（诊断/测试）。</summary>
    public int ActiveConnections => Volatile.Read(ref _activeConnections);

    /// <summary>
    /// 当前<b>通道里</b>尚未被接受循环取走的实例数（诊断/测试）。
    /// </summary>
    /// <remarks>
    /// 它是"还剩多少余量"的直接度量：4 个实例建好后循环会立刻取走一个去等连接，
    /// 因此稳态值是 <c>MaxInstances - 1</c>（连接占用期间更小）。
    /// A2 的缺陷形态正是"Fault 之后这里仍然 &gt; 0"——那些实例在内核里还 listen，
    /// 客户端连得上但没人读。
    /// </remarks>
    public int PendingInstances => _pending.Reader.Count;

    /// <summary>致命故障（例如断连补实例时发现名字被抢占）。<c>null</c> = 正常。</summary>
    public string? Fault => Volatile.Read(ref _fault);

    /// <summary>
    /// 启动：<b>同步</b>创建全部实例，因此"管道名被抢占"会在这里直接抛出
    /// （宿主据此拒绝启动，而不是先起来再慢慢失败）。
    /// </summary>
    /// <exception cref="PipeNameSquattedException">管道名已被占用。</exception>
    public Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (_cts is not null)
        {
            throw new InvalidOperationException("管道服务端已启动。");
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var created = new List<NamedPipeInstance>(_options.MaxInstances);
        try
        {
            for (var i = 0; i < _options.MaxInstances; i++)
            {
                // 第 0 个带 FILE_FLAG_FIRST_PIPE_INSTANCE（见 NamedPipeListener）：
                // 抢占在这里失败 → 异常穿到宿主 → 拒绝启动。
                var instance = _instances.CreateInstance();
                created.Add(instance);
                _pending.Writer.TryWrite(instance);
            }
        }
        catch
        {
            // 部分实例已创建：必须回收，否则下次启动会因为"名字已被自己占用"而失败。
            foreach (var instance in created)
            {
                instance.Dispose();
            }

            _cts.Dispose();
            _cts = null;
            throw;
        }

        _acceptLoop = AcceptLoopAsync(_cts.Token);
        return Task.CompletedTask;
    }

    /// <summary>停止：停接受循环，释放待用实例。</summary>
    public async Task StopAsync()
    {
        var cts = _cts;
        if (cts is null)
        {
            return;
        }

        _cts = null;
        await cts.CancelAsync().ConfigureAwait(false);

        // **先关通道，再排空**（顺序就是判据）：反过来的话，两条正在收尾的连接会在这段窗口里
        // 补出实例并 TryWrite 成功——那些实例已经在内核里 listen，却不在排空范围内，
        // 于是"停机"之后仍有客户端能连上、而没有任何人在读。
        // TryComplete 只拒收新元素，已排队的不受影响，所以下面的排空照常有效。
        _pending.Writer.TryComplete();

        // 待用实例没有连接，不会被会话清理回收，必须显式释放。
        while (_pending.Reader.TryRead(out var instance))
        {
            instance.Dispose();
        }

        var loop = _acceptLoop;
        _acceptLoop = null;
        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 收敛理由：本类自己发起的取消，是 StopAsync 的正常出口。
            }
        }

        cts.Dispose();

        // 接受循环已经退出，此刻释放信号源是安全的（SetFault 也捕获了 ObjectDisposedException）。
        _faultSignal.Dispose();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);

        // 未启动过（StopAsync 早退）时也要释放；CTS.Dispose 是幂等的。
        _faultSignal.Dispose();

        await _dispatcher.DisposeAsync().ConfigureAwait(false);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        // 接受循环的"等待连接"必须能被 Fault 打断：否则置 Fault 时它正卡在
        // WaitForConnectionAsync 上，手里那个实例会一直监听（客户端连上后由谁服务取决于运气）。
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, _faultSignal.Token);

        while (!ct.IsCancellationRequested)
        {
            NamedPipeInstance instance;
            try
            {
                instance = await _pending.Reader.ReadAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ChannelClosedException)
            {
                return;
            }

            try
            {
                await instance.Stream.WaitForConnectionAsync(waiting.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                instance.Dispose();
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // 收敛理由：单个实例的连接等待失败（例如对端在建连瞬间断开）不该让整个
                // 监听循环退出——那会把"一个客户端行为古怪"升级成"服务不再接受连接"。
                // 丢掉该实例并补一个；补不出来才算致命（Fault）。
                AuditConnectionEvent(null, "accept-failed:" + ex.GetType().Name, ErrorCode.Internal);
                instance.Dispose();
                if (!Replenish())
                {
                    return;
                }

                continue;
            }

            Interlocked.Increment(ref _activeConnections);

            // 不 await：每个连接独立会话，互相之间不能串行（否则 4 个连接等于 1 个）。
            _ = ServeAsync(instance, ct);
        }
    }

    private async Task ServeAsync(NamedPipeInstance instance, CancellationToken ct)
    {
        var stream = instance.Stream;
        var connection = new IpcConnection(Guid.NewGuid().ToString("N"), stream.SafePipeHandle, _time.GetUtcNow());
        var reader = new FrameReader(_options.MaxMessageBytes, ArrayPool<byte>.Shared.Rent(_options.MaxMessageBytes + ProtocolConstants.FrameHeaderBytes));

        try
        {
            await ReadLoopAsync(connection, stream, reader, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 停机路径：正常退出。
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：一个连接上的任何传输层异常都只能影响这个连接。
            // 让它穿透会变成未观测的 Task 异常（可能直接终止进程），
            // 而"某个客户端断开方式古怪"绝不该杀掉服务。
            AuditConnectionEvent(connection, "transport-fault:" + ex.GetType().Name, ErrorCode.Internal);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(reader.Buffer);

            // B8：清理必须<b>不依赖</b>前一个 await 不抛。SessionEndedAsync 今天吸收了全部
            // 非 OOM 异常，但"后续清理依赖前一个 await 的行为"是脆弱形态——某天它多抛一种异常，
            // 这里就会漏掉 instance.Dispose()（实例泄漏）与 Replenish（实例不再补回）。
            try
            {
                // 断连即释放租约（SDS §4.6：不等 TTL）。必须在归还实例之前做：
                // 反过来会让"新连接已经进来、旧租约还挂着"这个窗口存在。
                await _dispatcher.SessionEndedAsync(connection, ct).ConfigureAwait(false);
            }
            finally
            {
                instance.Dispose();
                Interlocked.Decrement(ref _activeConnections);
                _ = Replenish();
            }
        }
    }

    private async Task ReadLoopAsync(
        IpcConnection connection,
        NamedPipeServerStream stream,
        FrameReader reader,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (!EnforceLifetime(connection))
            {
                return;
            }

            var budget = connection.HelloCompleted && _options.ReadTimeout == TimeSpan.FromSeconds(5)
                ? TimeSpan.FromSeconds(15) : _options.ReadTimeout;
            var frame = await reader.ReadFrameAsync(stream, budget, ct).ConfigureAwait(false);

            switch (frame.Status)
            {
                case FrameStatus.PeerClosed:
                    return;

                case FrameStatus.Timeout:
                    // 半条消息/不说话：占着实例不放，必须断。
                    AuditConnectionEvent(connection, "read-timeout", ErrorCode.ProtocolMismatch);
                    return;

                case FrameStatus.TooLarge:
                    // 只读到头就拒绝：正文一个字节都不进内存（否则一条 2 GB 的声明就是 OOM）。
                    AuditConnectionEvent(connection, $"frame-too-large:{frame.Length}", ErrorCode.ProtocolMismatch);
                    return;

                case FrameStatus.Truncated:
                    AuditConnectionEvent(connection, "frame-truncated", ErrorCode.ProtocolMismatch);
                    return;
            }

            if (!ProtocolJson.TryParseRequest(frame.Payload.Span, out var request, out var parseError) || request is null)
            {
                // 坏报文：回一条 ProtocolMismatch 再断。断连是因为帧边界已不可信，继续读等于在猜。
                AuditConnectionEvent(connection, "malformed:" + parseError, ErrorCode.ProtocolMismatch);

                var rejection = ProtocolResponse.Failure(string.Empty, ErrorCode.ProtocolMismatch, _time.GetUtcNow());
                _ = await TryWriteResponseAsync(stream, rejection, ct).ConfigureAwait(false);
                return;
            }

            DispatchOutcome outcome;
            try
            {
                outcome = await _dispatcher.DispatchAsync(connection, request, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // 收敛理由：分派器内部对每个 op 都做了收敛，这里是最后一道。
                // 回 Internal（而不是断开）：客户端拿到的是一条可配对的失败响应，
                // 服务端继续服务其它连接。
                AuditConnectionEvent(connection, "dispatch-fault:" + ex.GetType().Name, ErrorCode.Internal);
                outcome = new DispatchOutcome(
                    ProtocolResponse.Failure(request.Id, ErrorCode.Internal, _time.GetUtcNow()),
                    Disconnect: false);
            }

            if (!await TryWriteResponseAsync(stream, outcome.Response, ct).ConfigureAwait(false))
            {
                return;
            }

            if (outcome.Disconnect)
            {
                return;
            }
        }
    }

    /// <summary>
    /// 连接寿命的两个硬上界（M4-B 修订 A4）：总存活与"建连到 hello 完成"。
    /// </summary>
    /// <returns><see langword="false"/> = 已审计，调用方必须断连。</returns>
    /// <remarks>
    /// <b>为什么在"读下一帧之前"检查</b>：读超时按帧计（5 s），一个每 4.9 s 说一句话的连接
    /// 永远不会触发它。检查点放在循环顶端意味着上界的<b>实际</b>延迟最多是一条帧的读超时，
    /// 而这已经足以让"占位者"没法无限期占着实例。
    /// </remarks>
    private bool EnforceLifetime(IpcConnection connection)
    {
        var elapsed = _time.GetUtcNow() - connection.ConnectedAt;

        if (elapsed > _options.MaxConnectionLifetime)
        {
            AuditConnectionEvent(connection, "conn-lifetime-exceeded", ErrorCode.ProtocolMismatch);
            return false;
        }

        if (!connection.HelloCompleted && elapsed > _options.MaxPreAuthDuration)
        {
            AuditConnectionEvent(connection, "pre-auth-timeout", ErrorCode.Unauthorized);
            return false;
        }

        return true;
    }

    /// <summary>写一条响应（带超时）。返回是否写成功。</summary>
    private async Task<bool> TryWriteResponseAsync(NamedPipeServerStream stream, ProtocolResponse response, CancellationToken ct)
    {
        byte[] payload;
        try
        {
            payload = ProtocolJson.SerializeToUtf8Bytes(response);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：序列化失败只可能是 DTO 里塞了不可序列化的值（程序缺陷）。
            // 记一条审计后按"写失败"断连，不让它把连接循环打成 fault。
            AuditConnectionEvent(null, "response-serialize-fault:" + ex.GetType().Name, ErrorCode.Internal);
            return false;
        }

        if (payload.Length > _options.MaxMessageBytes)
        {
            // 自己产出的响应超过上限：说明某个 op 把不受限的数据塞进了 data。
            // 断连比"发一半"好，且必须留痕。
            AuditConnectionEvent(null, $"response-too-large:{payload.Length}", ErrorCode.Internal);
            return false;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(ProtocolConstants.FrameHeaderBytes + payload.Length);
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer, payload.Length);
            payload.CopyTo(buffer.AsSpan(ProtocolConstants.FrameHeaderBytes));

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(_options.WriteTimeout);

            // 一次 Write 把头和体一起发出去：消息模式下这就是一条完整消息。
            await stream
                .WriteAsync(buffer.AsMemory(0, ProtocolConstants.FrameHeaderBytes + payload.Length), deadline.Token)
                .ConfigureAwait(false);
            await stream.FlushAsync(deadline.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 背压：对端不读，写会一直挂。超时即断——挂着的写同样占着实例。
            AuditConnectionEvent(null, "write-timeout", ErrorCode.ProtocolMismatch);
            return false;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 收敛理由：对端在读之前就关掉了管道（正常的客户端退出）。不是故障，只是结束。
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// 补一个待用实例。返回 <see langword="false"/> 表示监听已无法继续（已置 <see cref="Fault"/>）。
    /// </summary>
    /// <remarks>
    /// <b>它会被多条连接同时调用</b>（每条连接收尾各补一个），因此必须假设"多线程进
    /// <see cref="IPipeInstanceFactory.CreateInstance"/> 是常态"——这正是 A1 修复的起因。
    /// </remarks>
    private bool Replenish()
    {
        if (_cts is null || _cts.IsCancellationRequested)
        {
            return false;
        }

        try
        {
            var next = _instances.CreateInstance();

            // 通道已结束（Fault / 停机）：这个实例已经在内核里 listen，却不会再被任何人取走。
            // 不释放 = 客户端连得上但没人读，比"连不上"更糟（与 A2 同一类黑洞，只是发生在写入侧）。
            if (!_pending.Writer.TryWrite(next))
            {
                next.Dispose();
                return false;
            }

            return true;
        }
        catch (PipeNameSquattedException ex)
        {
            // 断连补实例时发现名字被抢：说明在"零实例"的那一瞬间有人插进来了。
            // 处置是停止接受新连接 + 大声留痕，<b>不重试</b>（重试等于接受被抢占的名字）。
            SetFault("pipe-name-squatted-on-replenish:" + ex.Win32Error);
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SetFault("pipe-create-failed:" + ex.GetType().Name);
            return false;
        }
    }

    /// <summary>记录致命故障并停止接受连接（fail-closed）。</summary>
    /// <remarks>
    /// <para>
    /// <b>A2：置 Fault 必须把已排队的实例一并释放</b>。只关通道是不够的——那些实例<b>已经在
    /// 内核里注册并处于 listen</b>，客户端照样能连上，但没有任何人在接受循环里把它们交给会话，
    /// 于是"连上之后没人读"：UI 卡在"连接中"，而服务端日志里只有一条 fault。
    /// 这比"连不上"更糟：连不上会重试，连上了不动会一直等。
    /// 关闭通道 + 打断等待 + 排空，三者一起才让"不接受连接"表现为客户端拿到<b>明确错误</b>
    /// （<c>ERROR_PIPE_BUSY</c> / 找不到管道）。
    /// </para>
    /// <para>
    /// <b>为什么排空可以在这里做（不在接受循环里）</b>：Fault 由<b>任意</b>连接线程触发，
    /// 而接受循环此刻可能正卡在 <c>WaitForConnectionAsync</c>。因此通道配置为多读者
    /// （见构造函数），并用 <c>_faultSignal</c> 打断那次等待。
    /// </para>
    /// </remarks>
    private void SetFault(string reason)
    {
        if (Interlocked.CompareExchange(ref _fault, reason, null) is null)
        {
            AuditConnectionEvent(null, "fault:" + reason, ErrorCode.Internal);
        }

        // ① 关掉待用通道：接受循环会因 ChannelClosedException 退出，不再服务新连接。
        _pending.Writer.TryComplete();

        // ② 打断也可能卡在 WaitForConnectionAsync 的那个实例（它会被 Dispose）。
        try
        {
            _faultSignal.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 收敛理由：停机路径已经释放了信号源。这一句只是"尽量打断"，不影响后续排空。
        }

        // ③ 排空：这些实例已在内核注册，留着就是"能连上但没人读"的黑洞。
        while (_pending.Reader.TryRead(out var instance))
        {
            instance.Dispose();
        }
    }

    private void AuditConnectionEvent(IpcConnection? connection, string result, ErrorCode code)
    {
        try
        {
            _audit.Append(
                _time.GetUtcNow(),
                _options.AuditActor,
                "ipc",
                LogSanitizer.Sanitize(
                    connection is null ? result : result + ":conn=" + connection.Id,
                    _options.Sanitizer),
                code,
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["pipe"] = _instances.PipeName,
                    ["pid"] = connection?.Identity?.ProcessId,
                });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：连接级审计失败（例如 HKLM 不可写）不能让管道停止工作——
            // 连接层没有"拒绝写入"这个选项（被拒的应该是 op，不是连接）。
            // 写类 op 的 fail-closed 由分派器保证，不依赖这里。
        }
    }

    private enum FrameStatus
    {
        /// <summary>读到一条完整帧。</summary>
        Ok = 0,

        /// <summary>对端正常关闭。</summary>
        PeerClosed = 1,

        /// <summary>读超时（半条消息 / 不说话）。</summary>
        Timeout = 2,

        /// <summary>声明长度超限、非正，或一条消息本身超过缓冲。</summary>
        TooLarge = 3,

        /// <summary>字节数不足（对端在帧中间关闭，或声明长度与实发不一致）。</summary>
        Truncated = 4,
    }

    private readonly record struct FrameRead(FrameStatus Status, ReadOnlyMemory<byte> Payload, int Length)
    {
        internal static FrameRead Ok(ReadOnlyMemory<byte> payload) => new(FrameStatus.Ok, payload, payload.Length);

        internal static FrameRead PeerClosed() => new(FrameStatus.PeerClosed, default, 0);

        internal static FrameRead Timeout() => new(FrameStatus.Timeout, default, 0);

        internal static FrameRead TooLarge(int length) => new(FrameStatus.TooLarge, default, length);

        internal static FrameRead Truncated() => new(FrameStatus.Truncated, default, 0);
    }

    /// <summary>
    /// 帧组装器：把消息模式下"任意切分"的字节重新变成帧。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么需要一个有状态的组装器</b>：消息模式保证"一次读 = 一条消息"，不保证
    /// "一条消息 = 一条帧"。客户端可以先发 4 字节长度、再发正文；也可以把两条帧塞进一次写。
    /// 两种都必须正确处理，而"看到 4 字节就当成帧"的写法在第二种情况下会丢帧。
    /// </para>
    /// <para>
    /// <b>缓冲必须一次容纳最大帧</b>：见 <see cref="PipeServer"/> 的注释——消息模式下的
    /// 小缓冲读会以 <c>ERROR_MORE_DATA</c> 失败，所以这里只有一块 <c>MaxMessageBytes + 4</c>
    /// 的连续缓冲，读满即压缩，压缩后仍放不下就是"声明与实发不符"（Truncated）。
    /// </para>
    /// </remarks>
    private sealed class FrameReader
    {
        private readonly int _maxMessageBytes;
        private int _start;
        private int _length;

        internal FrameReader(int maxMessageBytes, byte[] buffer)
        {
            _maxMessageBytes = maxMessageBytes;
            Buffer = buffer;
        }

        /// <summary>底层缓冲（由调用方归还给 <see cref="ArrayPool{T}"/>）。</summary>
        internal byte[] Buffer { get; }

        internal int Capacity => _maxMessageBytes + ProtocolConstants.FrameHeaderBytes;

        internal async Task<FrameRead> ReadFrameAsync(NamedPipeServerStream stream, TimeSpan timeout, CancellationToken ct)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);

            try
            {
                while (true)
                {
                    if (_length >= ProtocolConstants.FrameHeaderBytes)
                    {
                        var length = BinaryPrimitives.ReadInt32LittleEndian(Buffer.AsSpan(_start, ProtocolConstants.FrameHeaderBytes));

                        // 先判上限再读正文：这是"不把超大消息读进内存"的唯一落点。
                        if (length <= 0 || length > _maxMessageBytes)
                        {
                            Reset();
                            return FrameRead.TooLarge(length);
                        }

                        if (_length >= ProtocolConstants.FrameHeaderBytes + length)
                        {
                            var payload = Buffer.AsMemory(_start + ProtocolConstants.FrameHeaderBytes, length);
                            _start += ProtocolConstants.FrameHeaderBytes + length;
                            _length -= ProtocolConstants.FrameHeaderBytes + length;

                            if (_length == 0)
                            {
                                _start = 0;
                            }

                            return FrameRead.Ok(payload);
                        }
                    }

                    // 需要更多字节：先保证尾部有连续空间（不够就把剩余字节搬到头部）。
                    var tail = _start + _length;
                    if (tail == Capacity)
                    {
                        if (_start == 0)
                        {
                            // 缓冲已满仍组不出帧 → 声明长度与实发字节不符。
                            Reset();
                            return FrameRead.Truncated();
                        }

                        Buffer.AsSpan(_start, _length).CopyTo(Buffer);
                        _start = 0;
                        tail = _length;
                    }

                    var read = await stream.ReadAsync(Buffer.AsMemory(tail), deadline.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        var hadPartialFrame = _length > 0;
                        Reset();
                        return hadPartialFrame ? FrameRead.Truncated() : FrameRead.PeerClosed();
                    }

                    _length += read;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 内部超时（不是外部取消）→ 交给调用方审计并断开。
                Reset();
                return FrameRead.Timeout();
            }
            catch (IOException ex) when (IsMessageTooLong(ex))
            {
                // 一条消息比整块缓冲还大：Win32 层面是 ERROR_MORE_DATA(234)。
                // 归到"超限"而不是"传输故障"，审计里才能看出是被大消息打的。
                Reset();
                return FrameRead.TooLarge(-1);
            }
        }

        private void Reset()
        {
            _start = 0;
            _length = 0;
        }

        /// <summary><c>IOException</c> 是否由 <c>ERROR_MORE_DATA</c> 引起（消息比缓冲大）。</summary>
        private static bool IsMessageTooLong(IOException ex) => (ex.HResult & 0xFFFF) == 234;
    }
}
