using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using AOOSTAR.Application.Protocol;
using AOOSTAR.UI.Services.Localization;
using Microsoft.Win32.SafeHandles;

namespace AOOSTAR.UI.Services.Ipc;

/// <summary>
/// <c>AOOSTAR.Agent.v1</c> 的客户端：连接 → <c>hello</c> → 带 <c>auth</c>/<c>seq</c> 收发 → 断线重连。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么客户端要负责 <c>seq</c></b>：服务端把"序号回退或重复"直接判成 <c>Unauthorized</c> 并断连
/// （SDS §4.4.3）。序号是<b>每连接</b>的，重连后必须从 1 重新开始——所以序号只能和流放在同一个对象里，
/// 分成两个类就一定会出现"换了流但序号还在涨"这种只在重连后才炸的故障。
/// </para>
/// <para>
/// <b>为什么单请求串行</b>：一条管道连接上，响应按请求顺序回；并发写会让两条响应交错到两个等待者手里。
/// 用一把信号量把"写一帧 + 读一帧"做成一个临界区，比给每个请求配一个分发器简单得多，
/// 而本 UI 的并发度本来就只有"1 Hz 采样 + 用户点一下"。
/// </para>
/// <para>
/// <b>为什么重连是后台循环而不是"下次发送时再连"</b>：下次发送才知道要连，意味着用户点「接管风扇」时
/// 先等 10 s 握手，而这一秒之前的每一次轮询都白读。<b>有界退避</b>（200/400/800/1600/3200 ms，
/// 之后每 5 s）保证服务启动后 UI 自己会恢复，不需要用户重启界面。
/// </para>
/// <para>
/// <b>连接寿命 30 min</b>：服务端按连接计时，到点会主动断。客户端先自我了断再重连，
/// 避免"正在写风扇时被服务端掐断"落在用户的点击上。
/// </para>
/// </remarks>
public sealed class AgentIpcClient : IAgentChannel, IAsyncDisposable
{
    /// <summary>单帧读超时（SDS §4.4.5）。</summary>
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 功耗写入类操作的响应超时。
    /// </summary>
    /// <remarks>
    /// <b>为什么单独放宽到 90 s</b>：<c>power.apply</c> / <c>power.preset</c> 的服务端链路是
    /// 温度采样 → 双通道写入 → <b>60 s 稳定性读回窗口</b>，实测 370 上从 attempt 到 done 恰好 61 s。
    /// 用统一的 5 s 单帧超时会得到"等待服务端响应超时"——界面显示失败，而硬件其实已经改完，
    /// 用户于是重复点击或以为设备坏了（2026-11-05 体检发现：probe 与 UI 都会踩）。
    /// 90 s 留出余量又不至于让真正的卡死等太久。
    /// </remarks>
    public static readonly TimeSpan PowerWriteTimeout = ProtocolOps.PowerWriteLeaseCeiling;

    /// <summary>预认证阶段（连接 + <c>hello</c>）的总上限。</summary>
    public static readonly TimeSpan PreAuthTimeout = TimeSpan.FromSeconds(10);

    /// <summary>连接寿命：到点主动重连（服务端同样按此计时）。</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    /// <summary>有界退避（毫秒）；用尽后固定每 5 s 重试。</summary>
    internal static readonly int[] ReconnectBackoffMs = [200, 400, 800, 1600, 3200];

    /// <summary>退避用尽后的固定重试间隔。</summary>
    internal static readonly TimeSpan ReconnectRetryInterval = TimeSpan.FromSeconds(5);

    private readonly Func<CancellationToken, Task<Stream>> _openStream;
    private readonly IAgentServerIdentityValidator? _serverIdentityValidator;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();

    private Stream? _stream;
    private string? _sessionToken;
    private long _seq;
    private DateTimeOffset _connectedAt;
    private string? _lastFailure;
    private string? _lastFailureCode;
    private Task? _reconnectLoop;
    private volatile bool _disposed;
    private readonly SemaphoreSlim _connecting = new(1, 1);
    private readonly object _lifecycle = new();

    /// <summary>生产构造：连 <c>\\.\pipe\AOOSTAR.Agent.v1</c>。</summary>
    public AgentIpcClient()
        : this(pipeName: "AOOSTAR.Agent.v1", time: null)
    {
    }

    /// <summary>指定管道名（与 <see cref="ProtocolConstants.PipeName"/> 去掉前缀后一致）。</summary>
    /// <param name="pipeName">管道名（不带 <c>\\.\pipe\</c> 前缀）。</param>
    /// <param name="time">时钟（测试注入）。</param>
    public AgentIpcClient(string pipeName, TimeProvider? time)
        : this(
            ct => OpenNamedPipeAsync(pipeName ?? throw new ArgumentNullException(nameof(pipeName)), ct),
            time ?? TimeProvider.System,
            new WindowsNamedPipeServerIdentityValidator())
    {
    }

    /// <summary>测试专用：自定义"打开一条已连接双向流"的工厂。</summary>
    /// <remarks>
    /// 单测不连真管道：一台机器上只允许 4 个实例，用例连一次就把现场额度占掉一个，
    /// 而且失败原因会混进"服务没装"。工厂返回的内存流足以验证帧、<c>hello</c>、序号与重连。
    /// 内存流没有可查询的管道服务进程，因此默认不做进程身份验证；需要验证握手拒绝路径时，
    /// 通过 <paramref name="serverIdentityValidator"/> 注入可断言的验证器。
    /// </remarks>
    internal AgentIpcClient(
        Func<CancellationToken, Task<Stream>> openStream,
        TimeProvider time,
        IAgentServerIdentityValidator? serverIdentityValidator = null)
    {
        _openStream = openStream ?? throw new ArgumentNullException(nameof(openStream));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _serverIdentityValidator = serverIdentityValidator;
    }

    /// <inheritdoc />
    public bool IsConnected => Volatile.Read(ref _stream) is not null;

    /// <summary>最近一次断连/连接失败的原因（诊断与状态条用）。</summary>
    public string? LastFailure => Volatile.Read(ref _lastFailure);

    /// <summary>最近一次失败的结构化错误码；不随界面语言变化。</summary>
    public string? LastFailureCode => Volatile.Read(ref _lastFailureCode);
    // Keep the last operation and error code across a successful reconnect. No payloads.
    internal string? LastFaultOperation { get; private set; }
    internal string? LastFaultCode { get; private set; }

    private void NoteFault(string operation, string code)
    {
        LastFaultOperation = operation;
        LastFaultCode = code;
        Diagnostics.UiLog.Write("ipc.failure", operation + " " + code);
    }

    /// <inheritdoc />
    public event EventHandler<AgentDisconnectedEventArgs>? Disconnected;

    /// <summary>启动后台连接与重连循环（幂等）。</summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var stop = _disposeCts.Token;
            _reconnectLoop ??= Task.Run(() => MaintainAsync(stop));
        }
    }

    /// <summary>
    /// 只做一次"连接 + 握手"（测试与诊断用）。成功返回 <c>true</c>。
    /// </summary>
    /// <param name="ct">取消。</param>
    public async Task<bool> ConnectOnceAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _connecting.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return false;
            if (IsConnected) return true;
            return await OpenAndHandshakeAsync(ct).ConfigureAwait(false);
        }
        finally { _connecting.Release(); }
    }

    private async Task<bool> OpenAndHandshakeAsync(CancellationToken ct)
    {
        Stream stream;
        try
        {
            // 预认证的整体上限：连接 + hello 共用 10 s（SDS §4.4.5）。
            using var preAuth = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
            preAuth.CancelAfter(PreAuthTimeout);
            stream = await _openStream(preAuth.Token).ConfigureAwait(false);
            return await HandshakeAsync(stream, preAuth.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SetFailure(LocalizedText.Format("S.Ipc.ConnectFailed", ("detail", ex.Message)), "S.Ipc.ConnectFailed");
            return false;
        }
    }

    /// <inheritdoc />
    /// <summary>
    /// 按操作选择单帧读超时：功耗写入有 60 s 稳定性窗口，<c>smart.detail</c> 要等一个
    /// 最长 8 s 的子进程，其余仍是 5 s。
    /// </summary>
    /// <remarks>
    /// <b>为什么 <c>smart.detail</c> 单独放宽</b>：服务端跑内置 CrystalDiskInfo 的预算就是 8 s
    /// （<see cref="ProtocolOps.SmartDetailServerTimeout"/>），用统一 5 s 单帧超时会让客户端
    /// 先判超时——用户看到"读取失败"，而服务端其实还在解析（SDS §3.1 要求两侧共享常量）。
    /// </remarks>
    internal static TimeSpan TimeoutFor(string op) =>
        op switch
        {
            ProtocolOps.PowerApply or ProtocolOps.PowerPreset => PowerWriteTimeout,
            // A hardware read/probe may wait on the provider. Leave time for the actual read
            // after its five-second contention window without extending the write lease.
            ProtocolOps.PowerRead or ProtocolOps.PowerProbe => TimeSpan.FromSeconds(12),
            ProtocolOps.FanTakeover or ProtocolOps.FanDefault or ProtocolOps.FanCurve or ProtocolOps.FanPreset or ProtocolOps.FanSet => TimeSpan.FromSeconds(10),
            ProtocolOps.SmartDetail => ProtocolOps.SmartDetailClientTimeout,
            _ => ReadTimeout,
        };

    public async Task<UiReadResult<ProtocolResponse>> SendAsync(string op, JsonElement? args, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(op);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var stream = Volatile.Read(ref _stream);
        if (stream is null)
        {
            // 未连接 = 运行期失败（不是"本版本没有客户端"），因此是 Unavailable。
            return UiReadResult<ProtocolResponse>.Unavailable(
                LastFailure is { } notReady ? UiFailure.Raw(notReady) : UiFailure.Key("S.Ipc.NotConnected"));
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            // The command queued under an earlier handshake must never use a replacement pipe.
            if (!ReferenceEquals(stream, Volatile.Read(ref _stream)))
            {
                return UiReadResult<ProtocolResponse>.Unavailable(
                LastFailure is { } lost ? UiFailure.Raw(lost) : UiFailure.Key("S.Ipc.Disconnected"));
            }

            var request = new ProtocolRequest(
                Guid.NewGuid().ToString("N"),
                op,
                _sessionToken,
                ++_seq,
                ProtocolConstants.Version,
                args,
                _time.GetUtcNow());

            var payload = ProtocolJson.SerializeToUtf8Bytes(request);
            // Once a request is on the wire, consume its response even if navigation cancels.
            using var wire = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            wire.CancelAfter(TimeoutFor(op) + TimeSpan.FromSeconds(2));
            var written = await AgentFrames.WriteAsync(stream, payload, wire.Token).ConfigureAwait(false);
            if (!written.Ok)
            {
                NoteFault(op, written.Reason.Value);
                await FailAsync(written.Reason).ConfigureAwait(false);
                return UiReadResult<ProtocolResponse>.Unavailable(written.Reason);
            }

            var frame = await AgentFrames.ReadAsync(stream, TimeoutFor(op), wire.Token).ConfigureAwait(false);
            if (!frame.Ok)
            {
                NoteFault(op, frame.Reason.Value);
                await FailAsync(frame.Reason).ConfigureAwait(false);
                return UiReadResult<ProtocolResponse>.Unavailable(frame.Reason);
            }

            ProtocolResponse? response;
            try
            {
                response = JsonSerializer.Deserialize<ProtocolResponse>(frame.Payload, ProtocolJson.Options);
            }
            catch (JsonException)
            {
                // 帧边界已经可信但内容解析不了：继续用这条流等于在猜，断掉重连。
                var failure = UiFailure.Key("S.Ipc.ResponseUnparsable");
                await FailAsync(failure).ConfigureAwait(false);
                return UiReadResult<ProtocolResponse>.Unavailable(failure);
            }

            if (response is null || !string.Equals(response.Id, request.Id, StringComparison.Ordinal))
            {
                // 响应不配对意味着这条连接上已有另一条请求的响应在路上，序号语义不再可信。
                var failure = UiFailure.Key("S.Ipc.ResponseMismatch");
                await FailAsync(failure).ConfigureAwait(false);
                return UiReadResult<ProtocolResponse>.Unavailable(failure);
            }

            if (op is ProtocolOps.SenseRead or ProtocolOps.PowerRead or ProtocolOps.SmartDetail)
                ct.ThrowIfCancellationRequested();
            return UiReadResult<ProtocolResponse>.Ok(response);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var failure = UiFailure.Key("S.Ipc.CommFailed", ("detail", UiText.Sanitize(ex.Message)));
            NoteFault(op, ex.GetType().Name);
            await FailAsync(failure).ConfigureAwait(false);
            return UiReadResult<ProtocolResponse>.Unavailable(failure);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        lock (_lifecycle)
        {
            if (_disposed) return;
            _disposed = true;
        }
        await _disposeCts.CancelAsync().ConfigureAwait(false);

        var loop = _reconnectLoop;
        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 停机路径的正常退出。
            }
        }

        await _connecting.WaitAsync().ConfigureAwait(false);
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try { await DropStreamAsync("客户端关闭").ConfigureAwait(false); }
            finally { _gate.Release(); }
            _disposeCts.Dispose();
        }
        finally { _connecting.Release(); }
    }

    /// <summary>握手：发 <c>hello</c>（<c>seq=1</c>、<b>无</b> <c>auth</c>）并取出会话令牌。</summary>
    private async Task<bool> HandshakeAsync(Stream stream, CancellationToken ct)
    {
        var accepted = false;
        var gateAcquired = false;
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            gateAcquired = true;
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(ProtocolConstants.ClientNonceBytes));
            var args = ProtocolJson.ToElement(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["clientNonce"] = nonce,

                // 会话号取<b>本进程</b>的会话：服务端会拿内核事实交叉校验，
                // 传别的值只会得到一个不回显原因的 Unauthorized。
                ["sessionId"] = Process.GetCurrentProcess().SessionId,
            });

            var request = new ProtocolRequest(
                Guid.NewGuid().ToString("N"),
                ProtocolOps.Hello,
                Auth: null,
                Seq: 1,
                ProtocolConstants.Version,
                args,
                _time.GetUtcNow());

            var written = await AgentFrames
                .WriteAsync(stream, ProtocolJson.SerializeToUtf8Bytes(request), ct)
                .ConfigureAwait(false);
            if (!written.Ok)
            {
                SetFailure(written.Reason.LogText, written.Reason.Value);
                return false;
            }

            var frame = await AgentFrames.ReadAsync(stream, PreAuthTimeout, ct).ConfigureAwait(false);
            if (!frame.Ok)
            {
                SetFailure(frame.Reason.LogText, frame.Reason.Value);
                return false;
            }

            ProtocolResponse? response;
            try
            {
                response = JsonSerializer.Deserialize<ProtocolResponse>(frame.Payload, ProtocolJson.Options);
            }
            catch (JsonException)
            {
                SetFailure(LocalizedText.Format("S.Ipc.HandshakeUnparsable"), "S.Ipc.HandshakeUnparsable");
                return false;
            }

            // hello 也必须在同一条连接上与本次请求配对。否则迟到/注入的响应可能携带
            // 另一条连接的 token；把它装进 _stream 等于认证失败却没有断连。
            if (response is null || !string.Equals(response.Id, request.Id, StringComparison.Ordinal))
            {
                SetFailure(LocalizedText.Format(
                    "S.Ipc.HandshakeRejected",
                    ("detail", "S.Ipc.ResponseMismatch")), "S.Ipc.HandshakeRejected");
                return false;
            }

            if (!response.Ok || response.Data is not { } data)
            {
                SetFailure(LocalizedText.Format("S.Ipc.HandshakeRejected", ("detail", DescribeCode(response))), "S.Ipc.HandshakeRejected");
                return false;
            }

            HelloDto? hello;
            try
            {
                hello = data.Deserialize<HelloDto>(ProtocolJson.Options);
            }
            catch (JsonException)
            {
                hello = null;
            }

            if (hello is null || string.IsNullOrEmpty(hello.SessionToken))
            {
                SetFailure(LocalizedText.Format("S.Ipc.HandshakeNoToken"), "S.Ipc.HandshakeNoToken");
                return false;
            }

            // 协议版本不符时不该继续：后续每个 op 都会被服务端判 ProtocolMismatch，而界面只会显示"读不到"。
            if (hello.ProtocolVersion != ProtocolConstants.Version)
            {
                SetFailure(LocalizedText.Format("S.Ipc.ProtocolMismatch", ("version", hello.ProtocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture))), "S.Ipc.ProtocolMismatch");
                return false;
            }

            if (_serverIdentityValidator is not null)
            {
                var valid = false;
                var reason = "server-identity-validation-fault";
                try
                {
                    valid = _serverIdentityValidator.TryValidate(stream, hello, out reason);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // 验证器缺陷必须等价于拒绝，不能因为"查不到"就静默放行。
                    reason = "server-identity-validation-fault:" + ex.GetType().Name;
                }

                if (!valid)
                {
                    SetFailure(LocalizedText.Format(
                        "S.Ipc.HandshakeRejected",
                        ("detail", string.IsNullOrWhiteSpace(reason) ? "server-identity-invalid" : reason)), "S.Ipc.HandshakeRejected");
                    return false;
                }
            }

            // 只有全部认证判据通过后才发布连接；任何失败都由 finally 关闭流。
            if (_disposed) return false;
            Volatile.Write(ref _sessionToken, hello.SessionToken);
            _seq = 1;
            _connectedAt = _time.GetUtcNow();
            Volatile.Write(ref _stream, stream);
            Volatile.Write(ref _lastFailure, null);
            Volatile.Write(ref _lastFailureCode, null);
            Diagnostics.UiLog.Write("ipc.connect", "ready");
            accepted = true;
            return true;
        }
        finally
        {
            if (!accepted)
            {
                try
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // 关闭失败不掩盖原始握手失败；连接尚未发布，后续重连会重新打开。
                }
            }

            if (gateAcquired)
            {
                _gate.Release();
            }
        }
    }

    /// <summary>后台维持连接（首次立即尝试，失败按退避重试）。</summary>
    private async Task MaintainAsync(CancellationToken ct)
    {
        var attempt = 0;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                // 每轮都重新看一次连接状态：流可能因为一次写失败被 SendAsync 丢掉，
                // 那时循环手里的局部变量仍是"已连接"，会一直空转到下一次发送才被发现。
                if (IsConnected)
                {
                    attempt = 0;

                    // 到寿命就主动换一条连接：服务端到点会断，被动挨断会落在用户的写操作上。
                    if (_time.GetUtcNow() - _connectedAt >= Lifetime)
                    {
                        await _gate.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            if (IsConnected && _time.GetUtcNow() - _connectedAt >= Lifetime)
                                await FailAsync(UiFailure.Key("S.Ipc.Disconnected")).ConfigureAwait(false);
                        }
                        finally { _gate.Release(); }
                        continue;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(1), _time, ct).ConfigureAwait(false);
                    continue;
                }

                // 未连接：首次立即尝试；失败后按 200/400/800/1600/3200 ms，用尽后固定每 5 s。
                if (attempt > 0)
                {
                    var delay = attempt <= ReconnectBackoffMs.Length
                        ? TimeSpan.FromMilliseconds(ReconnectBackoffMs[attempt - 1])
                        : ReconnectRetryInterval;

                    await Task.Delay(delay, _time, ct).ConfigureAwait(false);
                }

                attempt++;
                await TryConnectAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // 循环本身不能死：它死了就再也没人重连，界面会永久停在"读不到"。
                SetFailure(LocalizedText.Format("S.Ipc.ReconnectLoopFailed", ("detail", ex.Message)), "S.Ipc.ReconnectLoopFailed");
                await Task.Delay(TimeSpan.FromSeconds(1), _time, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> TryConnectAsync(CancellationToken ct)
    {
        try
        {
            return await ConnectOnceAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SetFailure(LocalizedText.Format("S.Ipc.ConnectFailed", ("detail", ex.Message)), "S.Ipc.ConnectFailed");
            return false;
        }
    }

    /// <summary>传输层失败：丢掉流（重连循环会在下一轮接上）并通知订阅方。</summary>
    private async Task FailAsync(UiFailure failure)
    {
        var reason = failure.LogText;
        SetFailure(reason, failure.Value);
        await DropStreamAsync(reason, recordFailure: false).ConfigureAwait(false);
        Disconnected?.Invoke(this, new AgentDisconnectedEventArgs(reason));
    }

    private async Task DropStreamAsync(string reason, bool recordFailure = true)
    {
        var stream = Interlocked.Exchange(ref _stream, null);
        Volatile.Write(ref _sessionToken, null);

        if (stream is null)
        {
            return;
        }

        try
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (IOException)
        {
            // 已经断了的流再关一次会抛：这不是新信息，也不该影响重连。
        }

        if (recordFailure)
        {
            SetFailure(reason);
        }
    }

    private void SetFailure(string reason, string? code = null)
    {
        if (code is not null) Diagnostics.UiLog.Write("ipc.status", code);
        Volatile.Write(ref _lastFailureCode, code);
        Volatile.Write(ref _lastFailure, reason);
    }

    private static async Task<Stream> OpenNamedPipeAsync(string pipeName, CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            // 只等预认证窗口的一部分：连接本身卡满 10 s 时，hello 就没时间了。
            await pipe.ConnectAsync((int)(PreAuthTimeout.TotalMilliseconds / 2), ct).ConfigureAwait(false);
            return pipe;
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static string DescribeCode(ProtocolResponse? response) =>
        response is null ? "S.Ipc.NoResponse" : IpcErrorText.KeyFor(response.Code);
}

/// <summary>
/// hello 的服务端身份验证器。生产路径只对 Windows 命名管道启用；测试可注入替代实现。
/// </summary>
internal interface IAgentServerIdentityValidator
{
    bool TryValidate(Stream stream, HelloDto hello, out string reason);
}

/// <summary>
/// 用管道内核事实验证 hello：服务进程 PID、创建时间、Session 0 与 LocalSystem 身份必须同时匹配，
/// 防止普通用户用同名管道伪装服务，以及 PID 回收后冒充原服务（SDS §4.4.5）。
/// </summary>
internal sealed class WindowsNamedPipeServerIdentityValidator : IAgentServerIdentityValidator
{
    private readonly IServerProcessSecurityProbe _securityProbe;
    private readonly IPipeServerSessionProbe _sessionProbe;

    public WindowsNamedPipeServerIdentityValidator()
        : this(new WindowsServerProcessSecurityProbe(), new WindowsPipeServerSessionProbe())
    {
    }

    internal WindowsNamedPipeServerIdentityValidator(IServerProcessSecurityProbe securityProbe)
        : this(securityProbe, new WindowsPipeServerSessionProbe())
    {
    }

    internal WindowsNamedPipeServerIdentityValidator(
        IServerProcessSecurityProbe securityProbe,
        IPipeServerSessionProbe sessionProbe)
    {
        _securityProbe = securityProbe;
        _sessionProbe = sessionProbe;
    }

    internal bool TryValidateServerSecurity(Process process, out string reason) =>
        _securityProbe.TryValidate(process, out reason);

    public bool TryValidate(Stream stream, HelloDto hello, out string reason)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(hello);

        if (!OperatingSystem.IsWindows())
        {
            reason = "server-identity-platform-unsupported";
            return false;
        }

        if (stream is not NamedPipeClientStream pipe)
        {
            reason = "server-pipe-stream-required";
            return false;
        }

        try
        {
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverPid) || serverPid == 0)
            {
                var error = Marshal.GetLastPInvokeError();
                reason = "server-process-id-unavailable:" + error;
                return false;
            }

            if (hello.ServerPid <= 0 || serverPid != (uint)hello.ServerPid)
            {
                reason = "server-process-id-mismatch";
                return false;
            }

            // 会话闸（非提权也查得到的内核事实）：AOOSTARController 服务是 LocalSystem / session 0，
            // 而普通用户无法在 session 0 创建进程。这一条足以排除"同一用户用同名管道伪装服务"
            // 这个真正的威胁模型；剩下的伪造者只有管理员/SYSTEM，那已经超出本校验能防的边界。
            if (!_sessionProbe.TryGetSessionId(pipe, out var serverSessionId))
            {
                reason = "server-session-unavailable";
                return false;
            }

            if (serverSessionId != 0)
            {
                reason = "server-session-not-zero";
                return false;
            }

            // 以下是加强证据（PID 复用、SYSTEM 令牌）：需要打开目标进程句柄，非提权 UI 通常被拒。
            // 读不到不代表可疑——会话闸已经立住，这里只是"能查就再查一层"。
            try
            {
                using var process = Process.GetProcessById(checked((int)serverPid));
                var actualStartTime = process.StartTime.ToUniversalTime();
                if (actualStartTime != hello.ServerStartTime)
                {
                    reason = "server-start-time-mismatch";
                    return false;
                }

                if (!TryValidateServerSecurity(process, out reason))
                {
                    return false;
                }

                reason = string.Empty;
                return true;
            }
            catch (Exception ex) when (IsAccessDenied(ex))
            {
                // 非提权 UI 的标准路径：StartTime / 令牌查询被拒（Win32Exception 5）。
                // 记录降级原因便于排障，但仍然接受——否则"双击快捷方式启动"会永远连不上服务。
                reason = "ok:session0-only:" + ex.GetType().Name;
                return true;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 查询失败（管道已断、进程退出、权限不足等）一律按认证失败处理。
            reason = "server-identity-query-failed:" + ex.GetType().Name;
            return false;
        }
    }

    /// <summary>是否为"权限不足"类失败（区别于进程已退出等真实异常）。</summary>
    /// <remarks>
    /// <b>为什么只有这一类可以降级</b>：权限不足是"我们查不到"，不是"对方不可信"；
    /// 而 <see cref="ArgumentException"/>（进程已退出）、<see cref="InvalidOperationException"/>
    /// 等说明服务端真的换了或死了，必须照旧拒绝。
    /// </remarks>
    internal static bool IsAccessDenied(Exception ex) =>
        ex is UnauthorizedAccessException
        || (ex is System.ComponentModel.Win32Exception w && (w.NativeErrorCode == 5 || w.NativeErrorCode == 2));

    [DllImport("kernel32.dll", EntryPoint = "GetNamedPipeServerProcessId", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
}

/// <summary>
/// 管道**服务端**所在会话的探测器（内核事实，普通用户可查）。
/// </summary>
/// <remarks>
/// <b>为什么要单独一个端口</b>：<c>GetNamedPipeServerSessionId</c> 需要真实管道句柄，
/// 单测里造不出来；把它抽出来才能对"会话必须为 0"这条判据做确定性断言。
/// </remarks>
internal interface IPipeServerSessionProbe
{
    /// <summary>查询服务端进程所在会话；失败返回 <c>false</c>（调用方按认证失败处理）。</summary>
    bool TryGetSessionId(Stream stream, out uint sessionId);
}

/// <summary>生产实现：<c>GetNamedPipeServerSessionId</c>。</summary>
internal sealed class WindowsPipeServerSessionProbe : IPipeServerSessionProbe
{
    public bool TryGetSessionId(Stream stream, out uint sessionId)
    {
        sessionId = 0;
        if (stream is not NamedPipeClientStream pipe)
        {
            return false;
        }

        return GetNamedPipeServerSessionId(pipe.SafePipeHandle, out sessionId) && true;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetNamedPipeServerSessionId", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint serverSessionId);
}

internal interface IServerProcessSecurityProbe
{
    bool TryValidate(Process process, out string reason);
}

internal sealed class WindowsServerProcessSecurityProbe : IServerProcessSecurityProbe
{
    private static readonly SecurityIdentifier LocalSystemSid = new("S-1-5-18");

    public bool TryValidate(Process process, out string reason)
    {
        if (process.SessionId != 0)
        {
            reason = "server-session-not-zero";
            return false;
        }

        var buffer = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(process.SafeHandle, TokenAccessLevels.Query, out var token))
            {
                reason = "server-token-unavailable:" + Marshal.GetLastWin32Error();
                return false;
            }

            using (token)
            {
                _ = GetTokenInformation(token.DangerousGetHandle(), TokenInformationClass.TokenUser,
                    IntPtr.Zero, 0, out var size);
                if (size == 0)
                {
                    reason = "server-token-size-unavailable:" + Marshal.GetLastWin32Error();
                    return false;
                }

                buffer = Marshal.AllocHGlobal(checked((int)size));
                if (!GetTokenInformation(token.DangerousGetHandle(), TokenInformationClass.TokenUser,
                        buffer, checked((int)size), out _))
                {
                    reason = "server-token-query-failed:" + Marshal.GetLastWin32Error();
                    return false;
                }

                var userSid = Marshal.ReadIntPtr(buffer);
                if (userSid == IntPtr.Zero)
                {
                    reason = "server-token-user-unavailable";
                    return false;
                }

                var user = new SecurityIdentifier(userSid);
                if (!user.Equals(LocalSystemSid))
                {
                    reason = "server-user-not-system";
                    return false;
                }
            }

            reason = string.Empty;
            return true;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(
        SafeProcessHandle processHandle,
        TokenAccessLevels desiredAccess,
        out SafeAccessTokenHandle tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        TokenInformationClass tokenInformationClass,
        IntPtr tokenInformation,
        int tokenInformationLength,
        out int returnLength);

    private enum TokenInformationClass
    {
        TokenUser = 1,
    }
}

/// <summary>
/// 帧编解码：<c>4 B 小端 int32 长度 + UTF-8 JSON</c>。
/// <remarks>
/// <para>
/// <b>为什么长度先判上限再读正文</b>：先按声明分配 2 GB 再发现太长，等于让一条坏报文决定内存用量。
/// 这里是客户端，服务端同样会这么做，两边判据一致才不会出现"我发的你能读、你发的我读不了"。
/// </para>
/// <para>
/// <b>为什么读超时返回结果而不是抛</b>：超时是<b>预期内</b>的（服务在重启）。让它抛会把
/// "这一拍没读到"变成调用点的异常分支，而异常分支最容易被写成"当没接入"。
/// </para>
/// </remarks>
internal static class AgentFrames
{
    /// <summary>写一帧。</summary>
    /// <param name="stream">已连接的流。</param>
    /// <param name="payload">JSON 正文（不含长度前缀）。</param>
    /// <param name="ct">取消。</param>
    internal static async Task<(bool Ok, UiFailure Reason)> WriteAsync(
        Stream stream,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct)
    {
        if (payload.IsEmpty || payload.Length > ProtocolConstants.MaxMessageBytes)
        {
            return (false, UiFailure.Key("S.Ipc.FrameTooLarge", ("size", payload.Length)));
        }

        var header = new byte[ProtocolConstants.FrameHeaderBytes];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);

        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
        return (true, UiFailure.Empty);
    }

    /// <summary>读一帧（带读超时）。</summary>
    /// <param name="stream">已连接的流。</param>
    /// <param name="timeout">单帧上限。</param>
    /// <param name="ct">取消。</param>
    internal static async Task<(bool Ok, byte[] Payload, UiFailure Reason)> ReadAsync(
        Stream stream,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);

        var header = new byte[ProtocolConstants.FrameHeaderBytes];
        try
        {
            await stream.ReadExactlyAsync(header, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, [], UiFailure.Key("S.Ipc.ReadTimeout"));
        }
        catch (EndOfStreamException)
        {
            return (false, [], UiFailure.Key("S.Ipc.ServerClosed"));
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > ProtocolConstants.MaxMessageBytes)
        {
            return (false, [], UiFailure.Key("S.Ipc.FrameLengthInvalid", ("size", length)));
        }

        var payload = new byte[length];
        try
        {
            await stream.ReadExactlyAsync(payload, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, [], UiFailure.Key("S.Ipc.BodyTimeout"));
        }
        catch (EndOfStreamException)
        {
            return (false, [], UiFailure.Key("S.Ipc.BodyTruncated"));
        }

        return (true, payload, UiFailure.Empty);
    }
}
