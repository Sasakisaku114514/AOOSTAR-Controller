using System.Text.Json;
using AOOSTAR.Application.Protocol;

namespace AOOSTAR.UI.Services.Ipc;

/// <summary>
/// 控制状态数据源（<c>state.get</c>）。
/// </summary>
/// <remarks>
/// <b>写前必取</b>：<c>fan.set</c> 的 <c>expectedStateVersion</c> 只能来自这里（或 <c>fan.set</c> 的响应）。
/// 拿旧版本硬写会被判 <c>Stale</c>，而用户看到的是"点了没反应"——所以版本号必须由写路径现取，
/// 不能由页面缓存。
/// </remarks>
public interface IControlStateSource
{
    /// <summary>取一份状态快照（三态）。</summary>
    Task<UiReadResult<StateDto>> ReadAsync(CancellationToken ct);
}

/// <summary>真实实现：<c>state.get</c>。</summary>
public sealed class AgentControlStateSource(IAgentChannel channel) : IControlStateSource
{
    private readonly IAgentChannel _channel = channel ?? throw new ArgumentNullException(nameof(channel));

    /// <inheritdoc />
    public async Task<UiReadResult<StateDto>> ReadAsync(CancellationToken ct)
    {
        var response = await _channel.SendAsync(ProtocolOps.StateGet, args: null, ct).ConfigureAwait(false);
        if (!response.IsOk)
        {
            return UiReadResult<StateDto>.Unavailable(response.Failure);
        }

        var frame = response.Value!;
        if (!frame.Ok)
        {
            return UiReadResult<StateDto>.Unavailable(UiFailure.Key(IpcErrorText.KeyFor(frame.Code)));
        }

        if (frame.Data is not { } data)
        {
            return UiReadResult<StateDto>.Unavailable(UiFailure.Key("S.Ipc.MissingData"));
        }

        StateDto? dto;
        try
        {
            dto = data.Deserialize<StateDto>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            // 状态报文坏了不能猜：猜测"大概是 Auto"会让界面把手动控制画成固件控制。
            return UiReadResult<StateDto>.Unavailable(UiFailure.Key("S.Ipc.ParseFailed"));
        }

        return dto is null
            ? UiReadResult<StateDto>.Unavailable(UiFailure.Key("S.Ipc.EmptyPayload"))
            : UiReadResult<StateDto>.Ok(dto);
    }
}

/// <summary>"本版本未接入"实现。</summary>
public sealed class NotConnectedControlStateSource : IControlStateSource
{
    /// <summary>唯一实例。</summary>
    public static NotConnectedControlStateSource Instance { get; } = new();

    /// <inheritdoc />
    public Task<UiReadResult<StateDto>> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(UiReadResult<StateDto>.NotConnected);
    }
}
