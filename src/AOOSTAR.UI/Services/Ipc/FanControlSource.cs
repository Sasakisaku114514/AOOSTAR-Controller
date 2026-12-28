using System.Text.Json;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;

using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.Services.Ipc;

/// <summary>写操作的服务端结论。</summary>
public enum FanWriteStatus
{
    /// <summary>成功（<c>ok=true</c>）。</summary>
    Succeeded = 0,

    /// <summary>已生效但未入审计（<c>ok=false, code=1013, effective=true</c>）。<b>不得重发</b>。</summary>
    EffectiveUnverified = 1,

    /// <summary>被拒绝，硬件未改（或无法断言已改）。</summary>
    Rejected = 2,
}

/// <summary>一次风扇写的结果。</summary>
/// <param name="Status">结论。</param>
/// <param name="Applied">实际下发值（被限幅/量化后的值）。</param>
/// <param name="Readback">写后读回；硬件不报值为 <c>null</c>（界面显示 <c>--</c>）。</param>
/// <param name="StateVersion">写完成时刻的状态版本。</param>
/// <param name="Code">错误码（成功为 <see cref="ErrorCode.Ok"/>）。</param>
/// <param name="Reason">人能读的一句话原因（成功时为空串）。</param>
public sealed record FanWriteResult(
    FanWriteStatus Status,
    double? Applied,
    double? Readback,
    long StateVersion,
    ErrorCode Code,
    string Reason)
{
    /// <summary>是否成功。</summary>
    public bool Succeeded => Status == FanWriteStatus.Succeeded;

    /// <summary>是否改变了硬件（含"已生效但未入审计"）。</summary>
    public bool Changed => Status != FanWriteStatus.Rejected;
}

/// <summary>一次三档预设下发的结果（<c>fan.preset</c> 的 <c>data</c>：<c>level, applied, effective</c>）。</summary>
/// <param name="Level">预设档位（服务端回显）。</param>
/// <param name="Applied">实际下发/应用中的占空比；读不到为 <c>null</c>（显示 <c>--</c>）。</param>
/// <param name="Effective">服务端读回的有效占空比；读不到为 <c>null</c>。</param>
public sealed record FanPresetResult(string Level, double? Applied, double? Effective);

/// <summary>一次自定义曲线下发的结果（<c>fan.curve</c> 的 <c>data</c>：<c>applied, effective</c>）。</summary>
/// <param name="Applied">首拍实际下发的占空比；温度无效（求不出首拍档位）为 <c>null</c>（显示 <c>--</c>）。</param>
/// <param name="Effective">首拍写后读回；未写或读不到为 <c>null</c>。</param>
/// <remarks>
/// 与 <see cref="FanPresetResult"/> 同口径但<b>没有 level</b>：自定义曲线没有档位概念，
/// 塞一个恒为空的字段只会给界面多一条永不进入的分支。
/// </remarks>
public sealed record FanCurveResult(double? Applied, double? Effective);

/// <summary>
/// 风扇控制数据源：探测 / 接管 / 曲线 / 三档预设 / 交还。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么接管与下发分成两个方法</b>：接管只改控制状态、下发才碰寄存器，两者失败的处置不同
/// （前者是"状态机不让进手动"，后者是"写不进去"）。合成一个方法会让用户无法区分
/// "先点一下接管"与"风扇坏了"。
/// </para>
/// <para>
/// <b>为什么租约在这一层而不是视图模型</b>：<c>fan.set</c> 要求调用方是<b>这条连接</b>的租约持有者，
/// 而连接只有这里认识。让视图模型去申请租约，等于让它知道"哪条连接持有凭证"——
/// 那是传输层的事实，不是界面的概念。
/// </para>
/// </remarks>
public interface IFanControlSource
{
    /// <summary>探测风扇通道与可写范围（<c>fan.probe</c>）。</summary>
    Task<UiReadResult<FanControlInfoDto>> ProbeAsync(CancellationToken ct);

    /// <summary>请求进入手动控制（<c>fan.takeover</c>；内部先申请租约）。</summary>
    /// <param name="channel">指定通道；<c>null</c> = 由服务端选。</param>
    Task<UiReadResult<FanTakeoverDto>> TakeoverAsync(int? channel, CancellationToken ct, bool unlock = false, long? resumeTemperatureVersion = null);

    /// <summary>下发占空比（<c>fan.set</c>；内部先申请租约并现取 <c>stateVersion</c>）。</summary>
    Task<UiReadResult<FanWriteResult>> SetDutyAsync(int channel, double percent, CancellationToken ct);

    /// <summary>下发自定义曲线（<c>fan.curve</c>；需租约 + 已 Manual）。</summary>
    /// <param name="points">点集（3–8 点、温度严格递增；服务端 fail-closed 校验，非法即拒）。</param>
    Task<UiReadResult<FanCurveResult>> SetCurveAsync(IReadOnlyList<FanCurvePoint> points, CancellationToken ct);

    /// <summary>下发三档预设（<c>fan.preset</c>：silent / balanced / performance；需租约 + 已 Manual）。</summary>
    /// <param name="level">档位（小写词表）。</param>
    Task<UiReadResult<FanPresetResult>> SetPresetAsync(string level, CancellationToken ct);

    /// <summary>交还固件（<c>fan.default</c>；成功后释放租约）。</summary>
    Task<UiReadResult<FanWriteResult>> ReturnToFirmwareAsync(int? channel, CancellationToken ct);

    /// <summary>当前是否持有控制权租约（页面据此判断"手动"是否还成立）。</summary>
    bool IsLeaseHeld { get; }

    /// <summary>控制权丢失（被别的窗口抢走 / 服务端判定失效）。</summary>
    event EventHandler<LeaseLostEventArgs>? LeaseLost;

    /// <summary>主动释放租约（关窗 / 切走控制）。</summary>
    Task ReleaseLeaseAsync(CancellationToken ct);
}

/// <summary>真实实现。</summary>
public sealed class AgentFanControlSource : IFanControlSource, IAsyncDisposable
{
    // fan.preset op 名（S1 契约）。UI 侧常量：S 批在服务端仓库落地同名 op，
    // 本批只允许改 UI 文件，因此不引用 Application 侧尚未存在的 ProtocolOps 常量。
    private const string FanPresetOp = "fan.preset";

    // fan.curve op 名（SDS #111）。
    private const string FanCurveOp = "fan.curve";

    private readonly IAgentChannel _channel;
    private readonly IControlStateSource _states;
    private readonly ControlLease _lease;
    private readonly ILocalizer? _localizer;

    /// <summary>构造。</summary>
    /// <param name="channel">IPC 通道。</param>
    /// <param name="states"><c>state.get</c> 数据源；<c>null</c> = 复用同一条通道。</param>
    /// <param name="lease">
    /// 控制权租约；<c>null</c> = 自建。<b>组合根应注入与功耗控制源共享的同一实例</b>：
    /// 控制权属于连接，风扇页与功耗页各持一套租约状态会让"另一页正在控制"变成不可见事实。
    /// </param>
    /// <param name="localizer">
    /// 文案来源；<c>null</c> = 按宿主解析（有 <c>Application</c> 取字典，否则返回**键名**）。
    /// 这里显式注入的原因：`Reason` 会被直接显示给用户，而"没有宿主时退化成键名"
    /// （`S.Error.LeaseHeldByOther` 上屏）是本类最容易漏的失败形态。A2 会把 `Reason` 改成 code+参数。
    /// </param>
    public AgentFanControlSource(
        IAgentChannel channel,
        IControlStateSource? states = null,
        ControlLease? lease = null,
        ILocalizer? localizer = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _localizer = localizer;
        _states = states ?? new AgentControlStateSource(channel);
        // 自建租约要共用同一个语言服务：租约失败的 Reason 会被原样存进 UiReadResult 显示给用户。
        _lease = lease ?? new ControlLease(channel);
        _lease.Lost += (_, e) => LeaseLost?.Invoke(this, e);
    }

    /// <inheritdoc />
    public event EventHandler<LeaseLostEventArgs>? LeaseLost;

    /// <inheritdoc />
    public bool IsLeaseHeld => _lease.IsHeld;

    /// <inheritdoc />
    public async Task<UiReadResult<FanControlInfoDto>> ProbeAsync(CancellationToken ct)
    {
        var response = await _channel.SendAsync(ProtocolOps.FanProbe, args: null, ct).ConfigureAwait(false);
        if (!response.IsOk)
        {
            return UiReadResult<FanControlInfoDto>.Unavailable(response.Failure);
        }

        return ReadPayload<FanControlInfoDto>(response.Value!);
    }

    /// <inheritdoc />
    public async Task<UiReadResult<FanTakeoverDto>> TakeoverAsync(int? channel, CancellationToken ct, bool unlock = false, long? resumeTemperatureVersion = null)
    {
        var held = _lease.IsHeld;
        try
        {
            return await TakeoverCoreAsync(channel, unlock, resumeTemperatureVersion, ct).ConfigureAwait(false);
        }
        catch
        {
            if (!held && _lease.IsHeld) await _lease.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<UiReadResult<ProtocolResponse>> SendFanAsync(string op, JsonElement? args, CancellationToken ct)
    {
        var first = await _channel.SendAsync(op, args, ct).ConfigureAwait(false);
        if (!first.IsOk || first.Value is not { Ok: false, Code: ErrorCode.DeviceBusy or ErrorCode.RateLimited })
            return first;
        await Task.Delay(400, ct).ConfigureAwait(false);
        if (!_lease.IsHeld || !_channel.IsConnected) return first;
        return await _channel.SendAsync(op, args, ct).ConfigureAwait(false);
    }

    private async Task<UiReadResult<FanTakeoverDto>> TakeoverCoreAsync(int? channel, bool unlock, long? resumeTemperatureVersion, CancellationToken ct)
    {
        // 先拿租约：状态机的准入矩阵把"持租约"列为进手动的条件之一。不先申请的话，
        // 接管会被状态机拒绝，而界面只能显示一句含糊的"控制通道不可用"。
        var lease = await _lease.EnsureAsync(ct).ConfigureAwait(false);
        if (!lease.IsOk)
        {
            return UiReadResult<FanTakeoverDto>.Unavailable(UiFailure.Key("S.Error.LeaseRequestFailed", ("reason", lease.Failure.AsArgument())));
        }

        var fields = new Dictionary<string, object>(StringComparer.Ordinal);
        if (channel is { } value) fields["channel"] = value;
        if (unlock) fields["unlock"] = true;
        if (resumeTemperatureVersion is { } version)
        {
            fields["resumeTemperature"] = true;
            fields["expectedStateVersion"] = version;
        }
        var args = fields.Count == 0 ? null : ProtocolJson.ToElement(fields);
        var response = await SendFanAsync(ProtocolOps.FanTakeover, args, ct).ConfigureAwait(false);
        if (!response.IsOk)
        {
            await _lease.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
            return UiReadResult<FanTakeoverDto>.Unavailable(response.Failure);
        }

        var frame = response.Value!;
        if (!frame.Ok)
        {
            // S2：失败响应的 data.reason 是服务端准入词表（missing:temps 等），
            // 必须原样带给视图模型做人话映射；没有 reason 时退回错误码描述。
            await _lease.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
            return UiReadResult<FanTakeoverDto>.Unavailable(ReadFailureReason(frame));
        }

        var result = ReadPayload<FanTakeoverDto>(frame);
        if (!result.IsOk)
        {
            // 接管失败时把刚申请的租约还回去：留着它会让 15 s 内其它窗口看到"有人持有控制权"。
            await _lease.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>下发自定义曲线（<c>fan.curve</c>，需租约 + 已 Manual）。</summary>
    public async Task<UiReadResult<FanCurveResult>> SetCurveAsync(IReadOnlyList<FanCurvePoint> points, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(points);

        var lease = await _lease.EnsureAsync(ct).ConfigureAwait(false);
        if (!lease.IsOk)
        {
            return UiReadResult<FanCurveResult>.Unavailable(UiFailure.Key("S.Error.LeaseRequestFailed", ("reason", lease.Failure.AsArgument())));
        }

        // 协议字段是 tempC/percent（服务端词表），Domain 的 DutyPercent 不上线——
        // 两边词表分开后，服务端改名不会连带改客户端契约。
        var args = ProtocolJson.ToElement(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["points"] = points
                .Select(point => new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["tempC"] = point.TempC,
                    ["percent"] = point.DutyPercent,
                })
                .ToArray(),
        });

        var response = await SendFanAsync(FanCurveOp, args, ct).ConfigureAwait(false);
        if (!response.IsOk)
        {
            return UiReadResult<FanCurveResult>.Unavailable(response.Failure);
        }

        var frame = response.Value!;
        if (!frame.Ok)
        {
            // 失败时服务端带固定词表 reason（curve:*）：原样上交，由视图模型翻译成人话。
            return UiReadResult<FanCurveResult>.Unavailable(ReadFailureReason(frame));
        }

        if (frame.Data is not { } data)
        {
            return UiReadResult<FanCurveResult>.Unavailable(UiFailure.Key("S.Ipc.MissingData"));
        }

        try
        {
            double? ReadNumber(string name) =>
                data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty(name, out var element)
                && element.ValueKind == JsonValueKind.Number
                && element.TryGetDouble(out var number)
                && double.IsFinite(number)
                    ? number
                    : null;

            return UiReadResult<FanCurveResult>.Ok(new FanCurveResult(
                ReadNumber("applied"),
                ReadNumber("effective")));
        }
        catch (JsonException)
        {
            return UiReadResult<FanCurveResult>.Unavailable(UiFailure.Key("S.Ipc.ParseFailed"));
        }
    }

    /// <summary>下发三档预设（S1：<c>fan.preset</c>，需租约 + 已 Manual）。</summary>
    public async Task<UiReadResult<FanPresetResult>> SetPresetAsync(string level, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(level);

        var lease = await _lease.EnsureAsync(ct).ConfigureAwait(false);
        if (!lease.IsOk)
        {
            return UiReadResult<FanPresetResult>.Unavailable(UiFailure.Key("S.Error.LeaseRequestFailed", ("reason", lease.Failure.AsArgument())));
        }

        var args = ProtocolJson.ToElement(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["level"] = level,
        });

        var response = await SendFanAsync(FanPresetOp, args, ct).ConfigureAwait(false);
        if (!response.IsOk)
        {
            return UiReadResult<FanPresetResult>.Unavailable(response.Failure);
        }

        var frame = response.Value!;
        if (!frame.Ok)
        {
            return UiReadResult<FanPresetResult>.Unavailable(ReadFailureReason(frame));
        }

        if (frame.Data is not { } data)
        {
            return UiReadResult<FanPresetResult>.Unavailable(UiFailure.Key("S.Ipc.MissingData"));
        }

        try
        {
            double? ReadNumber(string name) =>
                data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty(name, out var element)
                && element.ValueKind == JsonValueKind.Number
                && element.TryGetDouble(out var number)
                && double.IsFinite(number)
                    ? number
                    : null;

            return UiReadResult<FanPresetResult>.Ok(new FanPresetResult(
                data.ValueKind == JsonValueKind.Object
                    && data.TryGetProperty("level", out var levelElement)
                    && levelElement.ValueKind == JsonValueKind.String
                    ? levelElement.GetString() ?? level
                    : level,
                ReadNumber("applied"),
                ReadNumber("effective")));
        }
        catch (JsonException)
        {
            return UiReadResult<FanPresetResult>.Unavailable(UiFailure.Key("S.Ipc.ParseFailed"));
        }
    }

    /// <summary>从失败帧取 <c>data.reason</c>（S2 词表）；没有该字段时退回错误码描述。</summary>
    /// <remarks>
    /// 现在返回**事实**（词表串或错误码键），渲染挪到消费点：
    /// 消费方的词表映射（<c>FanReasonText.Keys</c>）要的就是这里的原始串，提前渲染会让映射恒 miss。
    /// </remarks>
    private UiFailure ReadFailureReason(ProtocolResponse frame)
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
                    return UiFailure.Token(text, "S.Fan.Reason.Unknown");
                }
            }
        }
        catch (JsonException)
        {
            // data 不是对象：退回错误码。
        }

        return UiFailure.Key(IpcErrorText.KeyFor(frame.Code));
    }

    /// <inheritdoc />
    public async Task<UiReadResult<FanWriteResult>> SetDutyAsync(int channel, double percent, CancellationToken ct)
    {
        var first = await SetDutyCoreAsync(channel, percent, ct).ConfigureAwait(false);
        if (first.IsOk && first.Value!.Code == ErrorCode.Stale)
        {
            // Stale 是"你在拿旧状态写"。重取一次版本再写是唯一正确的处置；
            // 超过一次就不再重试——连续 Stale 意味着有别的控制方在持续改状态，硬顶只会被反复拒绝。
            return await SetDutyCoreAsync(channel, percent, ct).ConfigureAwait(false);
        }

        return first;
    }

    /// <inheritdoc />
    public async Task<UiReadResult<FanWriteResult>> ReturnToFirmwareAsync(int? channel, CancellationToken ct)
    {
        var lease = await _lease.EnsureAsync(ct).ConfigureAwait(false);
        if (!lease.IsOk)
        {
            return UiReadResult<FanWriteResult>.Unavailable(lease.Failure);
        }

        var args = channel is { } value
            ? ProtocolJson.ToElement(new Dictionary<string, object>(StringComparer.Ordinal) { ["channel"] = value })
            : null;

        var response = await SendFanAsync(ProtocolOps.FanDefault, args, ct).ConfigureAwait(false);
        if (!response.IsOk)
        {
            return UiReadResult<FanWriteResult>.Unavailable(response.Failure);
        }

        var frame = response.Value!;
        WriteAckDto? ack = null;
        try
        {
            ack = frame.Data?.Deserialize<WriteAckDto>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            ack = null;
        }

        var status = frame.Ok
            ? FanWriteStatus.Succeeded
            : ack is { Effective: true }
                ? FanWriteStatus.EffectiveUnverified
                : FanWriteStatus.Rejected;

        // 交还成功后立刻释放：继续持有租约没有意义，且会让下次接管多等一拍。
        if (status != FanWriteStatus.Rejected)
        {
            await _lease.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
        }

        return UiReadResult<FanWriteResult>.Ok(new FanWriteResult(
            status,
            Applied: null,
            Readback: null,
            StateVersion: 0,
            frame.Code,
            frame.Ok ? string.Empty : frame.Code.ToString()));
    }

    /// <inheritdoc />
    public Task ReleaseLeaseAsync(CancellationToken ct) => _lease.ReleaseAsync(ct);

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await _lease.DisposeAsync().ConfigureAwait(false);

    private async Task<UiReadResult<FanWriteResult>> SetDutyCoreAsync(int channel, double percent, CancellationToken ct)
    {
        var lease = await _lease.EnsureAsync(ct).ConfigureAwait(false);
        if (!lease.IsOk)
        {
            return UiReadResult<FanWriteResult>.Unavailable(lease.Failure);
        }

        // 写前必取版本：拿旧版本写会被判 Stale，而用户看到的是"点了没反应"。
        var state = await _states.ReadAsync(ct).ConfigureAwait(false);
        if (!state.IsOk)
        {
            return UiReadResult<FanWriteResult>.Unavailable(state.Failure);
        }

        var stateVersion = state.Value!.StateVersion;
        var args = ProtocolJson.ToElement(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["channel"] = channel,
            ["percent"] = percent,
            ["expectedStateVersion"] = stateVersion,
        });

        var response = await _channel.SendAsync(ProtocolOps.FanSet, args, ct).ConfigureAwait(false);
        if (!response.IsOk)
        {
            return UiReadResult<FanWriteResult>.Unavailable(response.Failure);
        }

        var frame = response.Value!;
        DutyWriteResultDto? dto = null;
        try
        {
            dto = frame.Data?.Deserialize<DutyWriteResultDto>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            dto = null;
        }

        var status = frame.Ok
            ? FanWriteStatus.Succeeded
            : dto is { Effective: true }
                ? FanWriteStatus.EffectiveUnverified
                : FanWriteStatus.Rejected;

        return UiReadResult<FanWriteResult>.Ok(new FanWriteResult(
            status,
            dto?.Applied,
            dto?.Readback,
            dto?.StateVersion ?? stateVersion,
            frame.Code,
            frame.Ok ? string.Empty : frame.Code.ToString()));
    }

    private UiReadResult<T> ReadPayload<T>(ProtocolResponse response)
        where T : class
    {
        if (!response.Ok)
        {
            return UiReadResult<T>.Unavailable(UiFailure.Key(IpcErrorText.KeyFor(response.Code)));
        }

        if (response.Data is not { } data)
        {
            return UiReadResult<T>.Unavailable(UiFailure.Key("S.Ipc.MissingData"));
        }

        try
        {
            var dto = data.Deserialize<T>(ProtocolJson.Options);
            return dto is null
                ? UiReadResult<T>.Unavailable(UiFailure.Key("S.Ipc.EmptyPayload"))
                : UiReadResult<T>.Ok(dto);
        }
        catch (JsonException)
        {
            return UiReadResult<T>.Unavailable(UiFailure.Key("S.Ipc.ParseFailed"));
        }
    }
}

/// <summary>"本版本未接入"实现：所有操作恒 <see cref="UiReadStatus.NotConnected"/>。</summary>
/// <remarks>界面据此整区禁用并给出"本版本尚未连接服务"，而不是把按钮画成可按然后静默失败。</remarks>
public sealed class NotConnectedFanControlSource : IFanControlSource
{
    /// <summary>唯一实例。</summary>
    public static NotConnectedFanControlSource Instance { get; } = new();

    /// <inheritdoc />
    public event EventHandler<LeaseLostEventArgs>? LeaseLost
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public bool IsLeaseHeld => false;

    /// <inheritdoc />
    public Task<UiReadResult<FanControlInfoDto>> ProbeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(UiReadResult<FanControlInfoDto>.NotConnected);
    }

    /// <inheritdoc />
    public Task<UiReadResult<FanTakeoverDto>> TakeoverAsync(int? channel, CancellationToken ct, bool unlock = false, long? resumeTemperatureVersion = null)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(UiReadResult<FanTakeoverDto>.NotConnected);
    }

    /// <inheritdoc />
    public Task<UiReadResult<FanWriteResult>> SetDutyAsync(int channel, double percent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(UiReadResult<FanWriteResult>.NotConnected);
    }

    /// <inheritdoc />
    public Task<UiReadResult<FanCurveResult>> SetCurveAsync(IReadOnlyList<FanCurvePoint> points, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(UiReadResult<FanCurveResult>.NotConnected);
    }

    /// <inheritdoc />
    public Task<UiReadResult<FanPresetResult>> SetPresetAsync(string level, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(UiReadResult<FanPresetResult>.NotConnected);
    }

    /// <inheritdoc />
    public Task<UiReadResult<FanWriteResult>> ReturnToFirmwareAsync(int? channel, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(UiReadResult<FanWriteResult>.NotConnected);
    }

    /// <inheritdoc />
    public Task ReleaseLeaseAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }
}
