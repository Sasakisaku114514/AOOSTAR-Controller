using System.Text.Json;
using AOOSTAR.Application.Protocol;

namespace AOOSTAR.UI.Services.Ipc;

/// <summary>一拍稳态功耗读数。</summary>
/// <param name="Watts">稳态整包功耗（W）；<c>null</c> = 服务端没给出该字段或这一拍读不到（不是 0）。</param>
public sealed record SteadyPowerSample(double? Watts);

/// <summary>
/// CPU 稳态整包功耗数据源（U9：SMU 直读 <c>power.read</c> 的 <c>steadyPackagePowerW</c>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么独立于 1 s 的 sense.read</b>：SMU 直读有自己的节拍（本批约定 5 s 独立请求，
/// 不与传感器快照抢同一条串行读设备链路）。数据源无状态，节拍由窗口的计时器驱动。
/// </para>
/// <para>
/// <b>为什么在 UI 侧直接解析原始 JSON 而不是给 Application 加 DTO</b>：
/// <c>steadyPackagePowerW</c> 由服务端 S 批平行交付，本批只允许改 UI 文件——
/// 手工 <c>TryGetProperty</c> 对"字段尚未出现"（旧服务端）天然容忍，返回 <c>Watts=null</c>，
/// 视图模型据此回退 LHM 读数并标「(估算)」。
/// </para>
/// </remarks>
public interface ISteadyPowerSource
{
    /// <summary>读取一次稳态整包功耗（三态）。</summary>
    Task<UiReadResult<SteadyPowerSample>> ReadAsync(CancellationToken ct);
}

/// <summary>真实实现：<c>power.read</c> → <c>data.steadyPackagePowerW</c>。</summary>
public sealed class AgentSteadyPowerSource(IAgentChannel channel) : ISteadyPowerSource
{
    private readonly IAgentChannel _channel = channel ?? throw new ArgumentNullException(nameof(channel));

    /// <inheritdoc />
    public async Task<UiReadResult<SteadyPowerSample>> ReadAsync(CancellationToken ct)
    {
        var response = await _channel.SendAsync(ProtocolOps.PowerRead, args: null, ct).ConfigureAwait(false);
        if (!response.IsOk)
        {
            return UiReadResult<SteadyPowerSample>.Unavailable(response.Failure);
        }

        var frame = response.Value!;
        if (!frame.Ok)
        {
            return UiReadResult<SteadyPowerSample>.Unavailable(UiFailure.Key(IpcErrorText.KeyFor(frame.Code)));
        }

        if (frame.Data is not { } data)
        {
            return UiReadResult<SteadyPowerSample>.Unavailable(UiFailure.Key("S.Ipc.MissingData"));
        }

        try
        {
            if (data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("steadyPackagePowerW", out var steady)
                && steady.ValueKind == JsonValueKind.Number
                && steady.TryGetDouble(out var watts)
                && double.IsFinite(watts))
            {
                return UiReadResult<SteadyPowerSample>.Ok(new SteadyPowerSample(watts));
            }

            // 字段存在但读不到（null / 非数值）：这是"这一拍没有稳态读数"，不是传输失败。
            return UiReadResult<SteadyPowerSample>.Ok(new SteadyPowerSample(null));
        }
        catch (JsonException)
        {
            return UiReadResult<SteadyPowerSample>.Unavailable(UiFailure.Key("S.Ipc.ParseFailed"));
        }
    }
}

/// <summary>"本版本未接入"实现：恒 <see cref="UiReadStatus.NotConnected"/>。</summary>
public sealed class NotConnectedSteadyPowerSource : ISteadyPowerSource
{
    /// <summary>唯一实例（无状态）。</summary>
    public static NotConnectedSteadyPowerSource Instance { get; } = new();

    /// <inheritdoc />
    public Task<UiReadResult<SteadyPowerSample>> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(UiReadResult<SteadyPowerSample>.NotConnected);
    }
}
