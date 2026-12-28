using System.Text.Json;
using AOOSTAR.Application.Power;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;
using AOOSTAR.UI.Services.Diagnostics;

namespace AOOSTAR.UI.Services.Ipc;

/// <summary>一次功耗写操作（<c>power.preset</c>）的服务端结论。</summary>
public enum PowerWriteStatus
{
    /// <summary>成功（<c>ok=true</c>）：档位已写入，或偏好已更新（settings-only）。</summary>
    Succeeded = 0,

    /// <summary>被拒绝（门禁 / 门闸 / 参数），硬件未改。</summary>
    /// <remarks>拒绝原因在 <see cref="PowerPresetResult.Reason"/>（服务端词表或错误码描述），
    /// 视图模型据它区分"该弹确认框"（<c>confirmation-required</c）与"温度提示"（<c>temperature-gate*</c>）。</remarks>
    Rejected = 1,
}

/// <summary>一次功耗档位下发 / 偏好更新的结果。</summary>
/// <param name="Status">结论。</param>
/// <param name="Code">错误码（成功为 <see cref="ErrorCode.Ok"/>）。</param>
/// <param name="Reason">
/// 失败原因：服务端 <c>data.reason</c> 词表（<c>confirmation-required</c> / <c>temperature-gate</c> /
/// <c>temperature-gate:unavailable</c> / <c>unknown-preset</c> 等），没有 reason 时是错误码描述；成功时为空串。
/// </param>
/// <param name="Readback1s">写入后约 1 s 的读回（W）；settings-only 成功或读不到为 <c>null</c>。</param>
public sealed record PowerPresetResult(
    PowerWriteStatus Status,
    ErrorCode Code,
    string Reason,
    double? Readback1s)
{
    public Guid? VerificationId { get; init; }

    /// <summary>是否成功。</summary>
    public bool Succeeded => Status == PowerWriteStatus.Succeeded;

    /// <summary>是否被门禁拒绝（硬件未改，可以按 reason 决定下一步交互）。</summary>
    public bool Rejected => Status == PowerWriteStatus.Rejected;
}

/// <summary>功耗控制数据源：三档预设下发 / 自动恢复偏好（<c>power.preset</c>）。</summary>
/// <remarks>
/// <para>
/// <b>为什么租约在这一层而不是视图模型</b>：与 <see cref="IFanControlSource"/> 同一条理由——
/// <c>power.preset</c> 是写类 op，要求调用方是<b>这条连接</b>的租约持有者，而连接只有这里认识。
/// </para>
/// <para>
/// <b>为什么租约必须由构造注入且与风扇页共享同一实例</b>（M10-3 计划审核 P1）：控制权属于连接、
/// 不属于页面。若功耗页自建第二个 <see cref="ControlLease"/>，两页的租约状态互不知晓——
/// 用户在风扇页持有的控制权，功耗页看不见；功耗页重新申请，又可能把风扇页的续租顶掉。
/// 同一条连接、同一份租约状态，才谈得上"控制权属于连接"在 UI 层成立。
/// </para>
/// </remarks>
public interface IPowerControlSource
{
    /// <summary>
    /// 下发三档预设 / 改自动恢复偏好（<c>power.preset</c>；内部先申请租约并现取 <c>stateVersion</c>）。
    /// </summary>
    /// <param name="kind">档位（<c>quiet</c> / <c>balanced</c> / <c>performance</c>）。</param>
    /// <param name="userConfirmed">用户是否已确认上浮（确认框路径）。</param>
    /// <param name="autoApplyOnBoot">开机自动恢复偏好；<c>null</c> = 不改。</param>
    Task<UiReadResult<PowerPresetResult>> ApplyPresetAsync(string kind, bool userConfirmed, bool? autoApplyOnBoot, CancellationToken ct, bool reductionOnly = false);

    /// <summary>
    /// 下发自定义上限（<c>power.apply</c>，stapm = slow = fast = 瓦数；M10-4 自定义输入）。
    /// </summary>
    /// <param name="watts">目标瓦数（30–70；越界由视图模型先拦，这里只做通道）。</param>
    /// <param name="userConfirmed">用户是否已确认上浮（确认框路径）。</param>
    Task<UiReadResult<PowerPresetResult>> ApplyCustomWattsAsync(double watts, bool userConfirmed, CancellationToken ct, bool reductionOnly = false);

    /// <summary>只改"开机自动恢复"偏好，不碰硬件（settings-only：省略 preset）。</summary>
    Task<UiReadResult<PowerPresetResult>> SetAutoApplyOnBootAsync(bool enabled, CancellationToken ct);

    /// <summary>探测本机真实可写功率区间（<c>power.probe</c>，只读；B3a-1）。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么必须单独探一次</b>：功率页的滑块范围要按"本机真实可写区间"画，而区间只在服务端
    /// 探针里——它<b>不得缓存</b>（随 BIOS / 驱动 / 安全启动变化），因此不能挂在 1 Hz 的
    /// <see cref="IPowerReadSource"/> 上每秒探。页面在进页 / 连接建立 / 应用后各调一次。
    /// </para>
    /// <para>
    /// <b>三态的含义</b>：<see cref="UiReadStatus.NotConnected"/> = 服务不在（页面说"服务未连接"）；
    /// <see cref="UiReadStatus.Unavailable"/> = 探测这一拍失败（页面说"探测失败"并可重试，<b>不得</b>
    /// 回退到写死区间）；<see cref="UiReadStatus.Ok"/> 且 <c>IsWritable=false</c> = 本机确实不可写
    /// （页面说"本机暂不支持功率区间"）。三种原因三句话，不能合并。
    /// </para>
    /// <para>
    /// <b>只读、不申请租约</b>：本方法不碰 <see cref="ControlLease"/>——探针不改变现场，
    /// 打开功率页不该抢走风扇页的控制权。
    /// </para>
    /// </remarks>
    Task<UiReadResult<PowerProbeDto>> ProbeAsync(CancellationToken ct);

    /// <summary>当前是否持有控制权租约（页面据此判断"控制中"是否还成立）。</summary>
    bool IsLeaseHeld { get; }

    /// <summary>控制权丢失（被别的窗口抢走 / 服务端判定失效）。</summary>
    event EventHandler<LeaseLostEventArgs>? LeaseLost;

    /// <summary>主动释放租约（关窗）。</summary>
    Task ReleaseLeaseAsync(CancellationToken ct);
}

/// <summary>真实实现。</summary>
public sealed class AgentPowerControlSource : IPowerControlSource, IAsyncDisposable
{
    /// <summary>重连后重发前的短等待：给服务端把上一次事务收尾（回滚/封印）的时间。</summary>
    private const int RetryDelayMs = 400;

    private readonly IAgentChannel _channel;
    private readonly IControlStateSource _states;
    private readonly ControlLease _lease;

    /// <summary>构造。</summary>
    /// <param name="channel">IPC 通道。</param>
    /// <param name="lease">
    /// 控制权租约。<b>必须与风扇控制源共享同一实例</b>（见 <see cref="IPowerControlSource"/> 的 remarks）。
    /// </param>
    /// <param name="states"><c>state.get</c> 数据源；<c>null</c> = 复用同一条通道。</param>
    public AgentPowerControlSource(IAgentChannel channel, ControlLease lease, IControlStateSource? states = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _lease = lease ?? throw new ArgumentNullException(nameof(lease));
        _states = states ?? new AgentControlStateSource(channel);
        _lease.Lost += (_, e) => LeaseLost?.Invoke(this, e);
    }

    /// <inheritdoc />
    public event EventHandler<LeaseLostEventArgs>? LeaseLost;

    /// <inheritdoc />
    public bool IsLeaseHeld => _lease.IsHeld;

    /// <inheritdoc />
    public Task<UiReadResult<PowerPresetResult>> ApplyPresetAsync(string kind, bool userConfirmed, bool? autoApplyOnBoot, CancellationToken ct, bool reductionOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        return SendWhenConnectedAsync(() => reductionOnly
            ? SendPresetCoreAsync(_lease.ConnectionGeneration, kind, userConfirmed, null, ct, true)
            : WithSilentRetryAsync(epoch => SendPresetCoreAsync(epoch, kind, userConfirmed, autoApplyOnBoot, ct), ct));
    }

    /// <inheritdoc />
    public Task<UiReadResult<PowerPresetResult>> ApplyCustomWattsAsync(double watts, bool userConfirmed, CancellationToken ct, bool reductionOnly = false) =>
        SendWhenConnectedAsync(() => reductionOnly
            ? SendApplyCustomCoreAsync(_lease.ConnectionGeneration, watts, userConfirmed, ct, true)
            : WithSilentRetryAsync(epoch => SendApplyCustomCoreAsync(epoch, watts, userConfirmed, ct), ct));

    /// <summary>通道自报未连接时直接给 <see cref="UiReadStatus.NotConnected"/>，连租约都不申请。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么要这一层</b>（B3）：断连时申请租约只会换回一句"租约申请失败：…"的
    /// <see cref="UiReadStatus.Unavailable"/>，页面据此分不清"服务不在"和"这一拍失败了"，
    /// 也就无法把写入入口灰掉并说明原因。
    /// </para>
    /// <para>
    /// <b>这不是把异常折成 NotConnected</b>：判据是通道的连接状态（运行期的确定事实），
    /// 而 <c>SendAsync</c> 返回的失败、租约失败、状态读取失败仍然是 <see cref="UiReadStatus.Unavailable"/>。
    /// </para>
    /// </remarks>
    private Task<UiReadResult<PowerPresetResult>> SendWhenConnectedAsync(Func<Task<UiReadResult<PowerPresetResult>>> send) =>
        _channel.IsConnected ? send() : Task.FromResult(UiReadResult<PowerPresetResult>.NotConnected);
    // One shared retry budget. Never retry a transport failure or cross a handshake.
    private async Task<UiReadResult<PowerPresetResult>> WithSilentRetryAsync(
        Func<int, Task<UiReadResult<PowerPresetResult>>> once, CancellationToken ct)
    {
        int epoch = _lease.ConnectionGeneration;
        var first = await once(epoch).ConfigureAwait(false);
        if (!IsRetryable(first) || ct.IsCancellationRequested || !_channel.IsConnected) return first;
        UiLog.Write("power.retry", first.Value!.Code.ToString());
        await Task.Delay(RetryDelayMs, ct).ConfigureAwait(false);
        if (epoch != _lease.ConnectionGeneration || !_channel.IsConnected)
            return UiReadResult<PowerPresetResult>.NotConnected;
        return await once(epoch).ConfigureAwait(false);
    }

    private static bool IsRetryable(UiReadResult<PowerPresetResult> result)
    {
        if (!result.IsOk)
        {
            return false;
        }

        var outcome = result.Value!;
        if (outcome.Succeeded || outcome.Code is ErrorCode.Unauthorized or ErrorCode.NotSupported or ErrorCode.LeaseHeldByOther)
        {
            return false;
        }

        return outcome.Code is (ErrorCode.DeviceBusy or ErrorCode.RateLimited or ErrorCode.Stale
            or ErrorCode.LeaseNotHeld or ErrorCode.ReadbackMismatch)
            && outcome.Reason is not (
            PowerLimitService.ReasonTemperatureGate
            or PowerLimitService.ReasonTemperatureGateUnavailable
            or PowerLimitService.ReasonUnknownPreset
            or PowerLimitService.ReasonInvalidArgument
            or PowerLimitService.ReasonConfirmationRequired);
    }

    /// <inheritdoc />
    public Task<UiReadResult<PowerPresetResult>> SetAutoApplyOnBootAsync(bool enabled, CancellationToken ct) =>
        SendWhenConnectedAsync(() => WithSilentRetryAsync(epoch => SendPresetCoreAsync(epoch, null, null, enabled, ct), ct));

    /// <inheritdoc />
    public async Task<UiReadResult<PowerProbeDto>> ProbeAsync(CancellationToken ct)
    {
        // 断连时直接给 NotConnected（与写路径同一条判据）：探针是页面进页的第一件事，
        // 把"服务不在"折成"探测失败"会让用户去查硬件，而真正缺的是服务进程。
        if (!_channel.IsConnected)
        {
            return UiReadResult<PowerProbeDto>.NotConnected;
        }

        var response = await _channel.SendAsync(ProtocolOps.PowerProbe, args: null, ct).ConfigureAwait(false);
        if (!response.IsOk)
        {
            return UiReadResult<PowerProbeDto>.Unavailable(response.Failure);
        }

        var frame = response.Value!;
        if (!frame.Ok)
        {
            // 服务端把"探针运行期失败"报成 Internal，而不是 IsWritable=false——
            // 这里必须如实当失败上交，页面才不会把一次故障说成"本机不支持"。
            return UiReadResult<PowerProbeDto>.Unavailable(UiFailure.Key(IpcErrorText.KeyFor(frame.Code)));
        }

        if (frame.Data is not { } data)
        {
            return UiReadResult<PowerProbeDto>.Unavailable(UiFailure.Key("S.Ipc.MissingData"));
        }

        try
        {
            var dto = data.Deserialize<PowerProbeDto>(ProtocolJson.Options);
            return dto is null
                ? UiReadResult<PowerProbeDto>.Unavailable(UiFailure.Key("S.Ipc.ParseFailed"))
                : UiReadResult<PowerProbeDto>.Ok(dto);
        }
        catch (JsonException)
        {
            // 报文坏了不猜区间：猜一个范围会让界面画出用不了的滑块。
            return UiReadResult<PowerProbeDto>.Unavailable(UiFailure.Key("S.Ipc.ParseFailed"));
        }
    }

    /// <inheritdoc />
    public Task ReleaseLeaseAsync(CancellationToken ct) => _lease.ReleaseAsync(ct);

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await _lease.DisposeAsync().ConfigureAwait(false);

    /// <summary>
    /// 发 <c>power.preset</c>（档位与偏好至少给一个，由调用方保证；两个都空是线路错误）。
    /// </summary>
    /// <remarks>
    /// Stale 的处置与 <see cref="AgentFanControlSource.SetDutyAsync"/> 完全同语义：
    /// 重取一次版本再发一次；超过一次就不再重试——连续 Stale 意味着有别的控制方在持续改状态，
    /// 硬顶只会被反复拒绝。确认重发逢版本变更走的也是这条路径（"先试后弹"的两次请求各自现取版本）。
    /// </remarks>
    private async Task<UiReadResult<PowerPresetResult>> SendPresetCoreAsync(int epoch, string? preset, bool? userConfirmed, bool? autoApplyOnBoot, CancellationToken ct, bool reductionOnly = false)
    {
        if (epoch != _lease.ConnectionGeneration) return UiReadResult<PowerPresetResult>.NotConnected;
        var lease = await _lease.EnsureAsync(ct).ConfigureAwait(false);
        if (!lease.IsOk)
        {
            return UiReadResult<PowerPresetResult>.Unavailable(UiFailure.Key("S.Error.LeaseRequestFailed", ("reason", lease.Failure.AsArgument())));
        }

        // 写前必取版本：拿旧版本写会被判 Stale（与 fan 相同的理由，不再展开）。
        var state = await _states.ReadAsync(ct).ConfigureAwait(false);
        if (!state.IsOk)
        {
            return UiReadResult<PowerPresetResult>.Unavailable(state.Failure);
        }

        var args = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["expectedStateVersion"] = state.Value!.StateVersion,
        };

        if (preset is not null)
        {
            args["preset"] = preset;
            args["userConfirmed"] = userConfirmed ?? false;
        }

        if (reductionOnly) args["reductionOnly"] = true;
        else if (autoApplyOnBoot is { } preference)
        {
            args["autoApplyOnBoot"] = preference;
        }

        if (epoch != _lease.ConnectionGeneration || !_channel.IsConnected)
            return UiReadResult<PowerPresetResult>.NotConnected;
        var response = await _channel.SendAsync(ProtocolOps.PowerPreset, ProtocolJson.ToElement(args), ct).ConfigureAwait(false);
        if (!response.IsOk)
        {
            return UiReadResult<PowerPresetResult>.Unavailable(response.Failure);
        }

        if (response.Value is { Ok: false, Code: ErrorCode.LeaseNotHeld })
            _lease.RejectGrant(lease.Value!);
        return UiReadResult<PowerPresetResult>.Ok(ToControlResult(response.Value!, settingsOnly: preset is null));
    }

    /// <summary>
    /// 发 <c>power.apply</c>（stapm = slow = fast = 瓦数）。Stale 处置与 preset 同语义：重取一次再发一次。
    /// </summary>
    private async Task<UiReadResult<PowerPresetResult>> SendApplyCustomCoreAsync(int epoch, double watts, bool userConfirmed, CancellationToken ct, bool reductionOnly = false)
    {
        if (epoch != _lease.ConnectionGeneration) return UiReadResult<PowerPresetResult>.NotConnected;
        var lease = await _lease.EnsureAsync(ct).ConfigureAwait(false);
        if (!lease.IsOk)
        {
            return UiReadResult<PowerPresetResult>.Unavailable(UiFailure.Key("S.Error.LeaseRequestFailed", ("reason", lease.Failure.AsArgument())));
        }

        var state = await _states.ReadAsync(ct).ConfigureAwait(false);
        if (!state.IsOk)
        {
            return UiReadResult<PowerPresetResult>.Unavailable(state.Failure);
        }

        var args = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["stapmW"] = watts,
            ["pptSlowW"] = watts,
            ["pptFastW"] = watts,
            ["userConfirmed"] = userConfirmed,
            ["expectedStateVersion"] = state.Value!.StateVersion,
        };

        if (epoch != _lease.ConnectionGeneration || !_channel.IsConnected)
            return UiReadResult<PowerPresetResult>.NotConnected;
        if (reductionOnly) args["reductionOnly"] = true;
        var response = await _channel.SendAsync(ProtocolOps.PowerApply, ProtocolJson.ToElement(args), ct).ConfigureAwait(false);
        if (!response.IsOk)
        {
            return UiReadResult<PowerPresetResult>.Unavailable(response.Failure);
        }

        if (response.Value is { Ok: false, Code: ErrorCode.LeaseNotHeld })
            _lease.RejectGrant(lease.Value!);
        return UiReadResult<PowerPresetResult>.Ok(ToControlResult(response.Value!));
    }

    /// <summary>把协议响应帧折成控制结论：拒绝带 data.reason（门禁词表），成功带 readback1s。</summary>
    private static PowerPresetResult ToControlResult(ProtocolResponse frame, bool settingsOnly = false)
    {
        if (!frame.Ok)
        {
            // 拒绝：data.reason 是服务端门禁词表（confirmation-required 等），原样上交，
            // 由视图模型翻译成人话并决定"弹确认框"还是"提示温度"。
            return new PowerPresetResult(
                PowerWriteStatus.Rejected,
                frame.Code,
                ReadFailureReason(frame),
                Readback1s: null);
        }

        PowerApplyDto? dto = null;
        try
        {
            dto = frame.Data?.Deserialize<PowerApplyDto>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            dto = null;
        }

        if (!settingsOnly && dto is not { Effective: true })
            return new PowerPresetResult(PowerWriteStatus.Rejected, ErrorCode.ReadbackMismatch, string.Empty, null);

        return new PowerPresetResult(
            PowerWriteStatus.Succeeded,
            ErrorCode.Ok,
            string.Empty,
            dto?.Readback1s) { VerificationId = dto?.VerificationId };
    }

    /// <summary>从失败帧取 <c>data.reason</c>；没有该字段时退回错误码描述。</summary>
    private static string ReadFailureReason(ProtocolResponse frame)
    {
        try
        {
            if (frame.Data is { } data
                && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("reason", out var reason)
                && reason.ValueKind == JsonValueKind.String)
            {
                var text = reason.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }
        catch (JsonException)
        {
            // data 不是对象：退回错误码描述。
        }

        return frame.Code.ToString();
    }
}

/// <summary>"本版本未接入"实现：所有操作恒 <see cref="UiReadStatus.NotConnected"/>。</summary>
public sealed class NotConnectedPowerControlSource : IPowerControlSource
{
    /// <summary>唯一实例。</summary>
    public static NotConnectedPowerControlSource Instance { get; } = new();

    /// <inheritdoc />
    public event EventHandler<LeaseLostEventArgs>? LeaseLost
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public bool IsLeaseHeld => false;

    /// <inheritdoc />
    public Task<UiReadResult<PowerPresetResult>> ApplyPresetAsync(string kind, bool userConfirmed, bool? autoApplyOnBoot, CancellationToken ct, bool reductionOnly = false)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(UiReadResult<PowerPresetResult>.NotConnected);
    }

    /// <inheritdoc />
    public Task<UiReadResult<PowerPresetResult>> ApplyCustomWattsAsync(double watts, bool userConfirmed, CancellationToken ct, bool reductionOnly = false)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(UiReadResult<PowerPresetResult>.NotConnected);
    }

    /// <inheritdoc />
    public Task<UiReadResult<PowerPresetResult>> SetAutoApplyOnBootAsync(bool enabled, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(UiReadResult<PowerPresetResult>.NotConnected);
    }

    /// <inheritdoc />
    public Task<UiReadResult<PowerProbeDto>> ProbeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(UiReadResult<PowerProbeDto>.NotConnected);
    }

    /// <inheritdoc />
    public Task ReleaseLeaseAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }
}
