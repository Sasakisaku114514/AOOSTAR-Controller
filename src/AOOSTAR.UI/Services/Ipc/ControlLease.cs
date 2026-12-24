using System.Text.Json;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;

namespace AOOSTAR.UI.Services.Ipc;

/// <summary>租约丢失事件参数。</summary>
/// <param name="reason">人能读的原因。</param>
public sealed class LeaseLostEventArgs(string reason) : EventArgs
{
    /// <summary>原因（页面直接显示）。</summary>
    public string Reason { get; } = reason;
}

/// <summary>
/// 控制权租约（<c>lease.acquire</c> / <c>lease.renew</c> / <c>lease.release</c>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么 5 s 续租而不是"快到期再续"</b>：TTL 是 15 s，服务端按到期时刻回收。
/// 5 s 一次意味着连续丢两拍才接近边界，而 UI 的 1 s 节拍里丢一拍很常见（页面切换、GC）。
/// 续得太晚就变成"用户停手 10 s，控制权就跑了"，续得太勤只是多一条小报文。
/// </para>
/// <para>
/// <b>为什么续租失败不立刻判"丢失"</b>：传输失败与"服务端说你不是持有者"是两件事。
/// 前者由 TTL 兜底（15 s 内重连成功就还在），后者必须立刻回退——把两者混成一句
/// 会让一次 200 ms 的抖动把用户刚设好的风扇清成"已交还固件"。
/// </para>
/// <para>
/// <b>凭证不出本类</b>：服务端把租约凭证绑在<b>连接</b>上，客户端拿不到也不需要它；
/// 本类只记 TTL 与到期时刻，续租/释放都由同一条连接发出。
/// </para>
/// </remarks>
public sealed class ControlLease : IAsyncDisposable
{
    /// <summary>续租间隔（TTL 15 s 的三分之一）。</summary>
    public static readonly TimeSpan RenewInterval = TimeSpan.FromSeconds(5);

    private readonly IAgentChannel _channel;
    private readonly TimeProvider _time;
    private readonly TimeSpan _renewInterval;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private readonly SemaphoreSlim _changes = new(1, 1);
    private readonly object _state = new();
    private int _generation;
    internal int ConnectionGeneration => Volatile.Read(ref _generation);

    // Invalidate only the rejected grant. A later acquisition must survive a late reply.
    internal void RejectGrant(LeaseDto grant) => Lose("S.Error.LeaseNotHeld", grant);
    private void OnDisconnect(object? sender, AgentDisconnectedEventArgs e)
    {
        Interlocked.Increment(ref _generation);
        Lose("S.Ipc.Disconnected");
    }

    private LeaseDto? _current;
    private CancellationTokenSource? _renewCts;
    private Task? _renewLoop;

    /// <summary>构造。</summary>
    /// <param name="channel">IPC 通道。</param>
    /// <param name="time">时钟。</param>
    /// <param name="renewInterval">续租间隔（测试注入更短的间隔）。</param>
    /// <param name="channel">IPC 通道。</param>
    /// <param name="time">时钟（用例注入）。</param>
    /// <param name="renewInterval">续租间隔。</param>
    public ControlLease(
        IAgentChannel channel,
        TimeProvider? time = null,
        TimeSpan? renewInterval = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _time = time ?? TimeProvider.System;
        _renewInterval = renewInterval ?? RenewInterval;
        _channel.Disconnected += OnDisconnect;
    }

    /// <summary>文案来源（见构造参数说明）。</summary>

    /// <summary>是否持有租约。</summary>
    public bool IsHeld => Volatile.Read(ref _current) is not null;

    /// <summary>当前租约（未持有时为 <c>null</c>）。</summary>
    public LeaseDto? Current => Volatile.Read(ref _current);

    /// <summary>控制权丢失（服务端判定不是持有者 / 被别的窗口抢走）。</summary>
    public event EventHandler<LeaseLostEventArgs>? Lost;

    /// <summary>确保持有租约：没持有就申请（<c>force:false</c>，不抢别人的）。</summary>
    /// <param name="ct">取消。</param>
    public async Task<UiReadResult<LeaseDto>> EnsureAsync(CancellationToken ct)
    {
        await _changes.WaitAsync(ct).ConfigureAwait(false);
        try { return await AcquireCoreAsync(ct).ConfigureAwait(false); }
        finally { _changes.Release(); }
    }

    private async Task<UiReadResult<LeaseDto>> AcquireCoreAsync(CancellationToken ct)
    {
        var generation = Volatile.Read(ref _generation);
        if (Volatile.Read(ref _current) is { } held)
        {
            return UiReadResult<LeaseDto>.Ok(held);
        }

        var args = ProtocolJson.ToElement(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            // 绝不 force：抢别人的控制权必须是用户显式动作，而当前 UI 没有这个入口。
            ["force"] = false,

            // 走到这里说明用户刚点了「接管风扇」或拖动滑块，属于显式确认。
            ["userConfirmed"] = true,
        });

        var response = await _channel.SendAsync(ProtocolOps.LeaseAcquire, args, ct).ConfigureAwait(false);
        if (!response.IsOk)
        {
            return UiReadResult<LeaseDto>.Unavailable(response.Failure);
        }

        var frame = response.Value!;
        if (!frame.Ok)
        {
            return UiReadResult<LeaseDto>.Unavailable(UiFailure.Key(IpcErrorText.KeyFor(frame.Code)));
        }

        LeaseAcquireDto? dto;
        try
        {
            dto = frame.Data?.Deserialize<LeaseAcquireDto>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            return UiReadResult<LeaseDto>.Unavailable(UiFailure.Key("S.Ipc.ParseFailed"));
        }

        if (dto is null)
        {
            return UiReadResult<LeaseDto>.Unavailable(UiFailure.Key("S.Ipc.EmptyPayload"));
        }

        var lease = new LeaseDto(dto.Holder, dto.TtlMs, dto.ExpiresAt, dto.HolderSessionId);
        lock (_state)
        {
            if (generation != Volatile.Read(ref _generation) || !_channel.IsConnected)
                return UiReadResult<LeaseDto>.NotConnected;
            Volatile.Write(ref _current, lease);
            StartRenewal();
        }
        return UiReadResult<LeaseDto>.Ok(lease);
    }

    /// <summary>续租一次。</summary>
    /// <param name="ct">取消。</param>
    /// <remarks>
    /// 只有服务端明确说"你不是持有者"才清掉本地状态；传输失败保留租约，等 TTL 与重连决定。
    /// </remarks>
    public async Task<UiReadResult<LeaseDto>> RenewOnceAsync(CancellationToken ct)
    {
        var previous = Current;
        var response = await _channel.SendAsync(ProtocolOps.LeaseRenew, args: null, ct).ConfigureAwait(false);
        if (!response.IsOk)
        {
            return UiReadResult<LeaseDto>.Unavailable(response.Failure);
        }

        var frame = response.Value!;
        if (!frame.Ok)
        {
            if (frame.Code is ErrorCode.LeaseNotHeld or ErrorCode.LeaseHeldByOther or ErrorCode.Unauthorized)
            {
                Lose(IpcErrorText.KeyFor(frame.Code));
            }

            return UiReadResult<LeaseDto>.Unavailable(UiFailure.Key(IpcErrorText.KeyFor(frame.Code)));
        }

        LeaseRenewDto? dto;
        try
        {
            dto = frame.Data?.Deserialize<LeaseRenewDto>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            return UiReadResult<LeaseDto>.Unavailable(UiFailure.Key("S.Ipc.ParseFailed"));
        }

        if (dto is null)
        {
            return UiReadResult<LeaseDto>.Unavailable(UiFailure.Key("S.Ipc.EmptyPayload"));
        }

        var renewed = new LeaseDto(
            Current?.Holder ?? "self",
            dto.TtlMs,
            dto.ExpiresAt,
            Current?.HolderSessionId ?? 0);

        if (previous == null || !ReferenceEquals(Interlocked.CompareExchange(ref _current, renewed, previous), previous))
            return UiReadResult<LeaseDto>.NotConnected;
        return UiReadResult<LeaseDto>.Ok(renewed);
    }

    /// <summary>主动释放（交还固件 / 关窗）。已释放时是空操作。</summary>
    /// <param name="ct">取消。</param>
    public async Task ReleaseAsync(CancellationToken ct)
    {
        await _changes.WaitAsync(ct).ConfigureAwait(false);
        try { await ReleaseCoreAsync(ct).ConfigureAwait(false); }
        finally { _changes.Release(); }
    }

    private async Task ReleaseCoreAsync(CancellationToken ct)
    {
        await StopRenewalAsync().ConfigureAwait(false);

        if (Interlocked.Exchange(ref _current, null) is null)
        {
            return;
        }

        // 释放失败不再重试：服务端 TTL 15 s 会兜底，重试只会让关窗流程挂住。
        await _channel.SendAsync(ProtocolOps.LeaseRelease, args: null, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        try
        {
            // 关窗路径：给 2 s 上限，绝不让"服务没响应"拖住进程退出。
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await ReleaseAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 超时即放弃，TTL 兜底。
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 关窗路径上的任何异常都不该阻止进程退出。
        }

        _channel.Disconnected -= OnDisconnect;
    }

    private void Lose(string reason, LeaseDto? rejected = null)
    {
        lock (_state)
        {
            if (rejected == null)
            {
                if (Interlocked.Exchange(ref _current, null) is null) return;
            }
            else if (!ReferenceEquals(Interlocked.CompareExchange(ref _current, null, rejected), rejected)) return;
            _ = StopRenewalAsync();
        }
        Lost?.Invoke(this, new LeaseLostEventArgs(reason));
    }

    private void StartRenewal()
    {
        if (_renewLoop is not null)
        {
            return;
        }

        _renewCts = new CancellationTokenSource();
        var token = _renewCts.Token;
        _renewLoop = Task.Run(() => RenewLoopAsync(token), token);
    }

    private async Task StopRenewalAsync()
    {
        var cts = Interlocked.Exchange(ref _renewCts, null);
        var loop = Interlocked.Exchange(ref _renewLoop, null);

        if (cts is null)
        {
            return;
        }

        await cts.CancelAsync().ConfigureAwait(false);

        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常停止。
            }
        }

        cts.Dispose();
    }

    private async Task RenewLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_renewInterval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (!IsHeld)
                {
                    return;
                }

                // 单飞：续租可能与用户的一次写并发，_gate 只保护"同一时刻一条租约请求"。
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await RenewOnceAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    _gate.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 释放/关窗引起的正常退出。
        }
    }
}
