using System.Text.Json;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.Services.Ipc;

/// <summary>能力清单快照（<c>cap.get</c>）。</summary>
/// <param name="SchemaVersion">配置文档 schema 版本。</param>
/// <param name="Entries">全部能力项。</param>
public sealed record CapabilitySnapshot(int SchemaVersion, IReadOnlyList<CapabilityEntryDto> Entries)
{
    /// <summary>空清单（服务端从未加载配置时）。</summary>
    public static CapabilitySnapshot Empty { get; } = new(0, []);

    /// <summary>按能力 id 查找；缺失返回 <c>null</c>（缺失即"未实测"，按不支持处置）。</summary>
    public CapabilityEntryDto? Find(string featureId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(featureId);

        foreach (var entry in Entries)
        {
            if (string.Equals(entry.FeatureId, featureId, StringComparison.Ordinal))
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>能力是否为 <see cref="CapabilityState.Supported"/>（缺失 = 不支持，fail-closed）。</summary>
    public bool IsSupported(string featureId) => Find(featureId)?.State == CapabilityState.Supported;

    /// <summary>能力不可用时的一句话原因（存键现渲染，切语言后重算；支持态返回 <c>null</c>）。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么返回 <see cref="L10n"/> 而不是渲染好的串</b>：返回值要落进风扇页状态行，而状态行是
    /// push 字段——存渲染结果等于把一种语言钉死在界面上（M11-A2 收尾，A2b）。
    /// </para>
    /// <para>
    /// <b>为什么支持态是 <c>null</c> 而不是占位键</b>：生产路径在调用前已用 <see cref="IsSupported"/>
    /// 提前返回，支持态分支是纯防御。曾试过空串占位键，但 WPF 的 ResourceDictionary 无法表达
    /// 空串资源（<c>&lt;sys:String&gt;&lt;/sys:String&gt;</c> 与自闭合都会在 XAML 装载期抛
    /// NullReferenceException——空内容 = 构造参数 null）。返回 <c>null</c> 正好落进
    /// <c>SetStatus(null)</c> 的"清空整行"语义，与旧契约"可用时为空串"等价；删掉分支落到兜底键
    /// 会输出"本机型不支持该能力"这种错误事实（比空白更糟）；抛异常则变更调用契约，收益不成比例。
    /// </para>
    /// </remarks>
    public L10n? DescribeBlock(string featureId)
    {
        var entry = Find(featureId);
        return entry switch
        {
            null => L10n.Of("S.Capability.NotProvided"),
            { State: CapabilityState.Supported } => null,
            { State: CapabilityState.PendingGate } => L10n.Of("S.Capability.PendingGate"),
            { State: CapabilityState.UnavailableStale } => L10n.Of("S.Capability.Stale"),
            { State: CapabilityState.ControlUnavailable } => L10n.Of("S.Capability.ControlUnavailable"),
            // 配置里的 reason 是服务端事实串（如 "SMU 未验证"）：按 A2 口径属 Raw（原文=数据），
            // 不做键化，作为参数嵌入——与 S.Fan.Status.Unavailable 的 {reason} 同形。
            // 单遍替换保证 reason 里的 "{...}" 字面量不会被二次扫描（A2 审核 Y4）。
            { Reason.Length: > 0 } => L10n.Of("S.Capability.UnsupportedWithReason", ("reason", UiText.Sanitize(entry.Reason))),
            _ => L10n.Of("S.Capability.Unsupported"),
        };
    }
}

/// <summary>能力清单数据源（启动取一次，能力变更时再取）。</summary>
public interface ICapabilitySource
{
    /// <summary>取一份能力清单（三态）。</summary>
    Task<UiReadResult<CapabilitySnapshot>> ReadAsync(CancellationToken ct);
}

/// <summary>真实实现：<c>cap.get</c>。</summary>
public sealed class AgentCapabilitySource(IAgentChannel channel) : ICapabilitySource
{
    private readonly IAgentChannel _channel = channel ?? throw new ArgumentNullException(nameof(channel));

    /// <inheritdoc />
    public async Task<UiReadResult<CapabilitySnapshot>> ReadAsync(CancellationToken ct)
    {
        var response = await _channel.SendAsync(ProtocolOps.CapGet, args: null, ct).ConfigureAwait(false);
        if (!response.IsOk)
        {
            return UiReadResult<CapabilitySnapshot>.Unavailable(response.Failure);
        }

        var frame = response.Value!;
        if (!frame.Ok)
        {
            return UiReadResult<CapabilitySnapshot>.Unavailable(UiFailure.Key(IpcErrorText.KeyFor(frame.Code)));
        }

        if (frame.Data is not { } data)
        {
            return UiReadResult<CapabilitySnapshot>.Unavailable(UiFailure.Key("S.Ipc.MissingData"));
        }

        CapabilityDto? dto;
        try
        {
            dto = data.Deserialize<CapabilityDto>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            return UiReadResult<CapabilitySnapshot>.Unavailable(UiFailure.Key("S.Ipc.ParseFailed"));
        }

        return dto is null
            ? UiReadResult<CapabilitySnapshot>.Unavailable(UiFailure.Key("S.Ipc.EmptyPayload"))
            : UiReadResult<CapabilitySnapshot>.Ok(new CapabilitySnapshot(dto.SchemaVersion, dto.Entries ?? []));
    }
}

/// <summary>"本版本未接入"实现。</summary>
public sealed class NotConnectedCapabilitySource : ICapabilitySource
{
    /// <summary>唯一实例。</summary>
    public static NotConnectedCapabilitySource Instance { get; } = new();

    /// <inheritdoc />
    public Task<UiReadResult<CapabilitySnapshot>> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(UiReadResult<CapabilitySnapshot>.NotConnected);
    }
}
