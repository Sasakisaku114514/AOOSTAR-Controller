using System.Text.Json;
using AOOSTAR.Application.Protocol;

namespace AOOSTAR.UI.Services.Ipc;

/// <summary>
/// 详情卡的完整 SMART 数据源（<c>smart.detail</c>，SDS 2026-11-23-cdi-embed-sds_v0.3 §3.1）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么在 UI 侧再包一层而不是让视图模型直接发 <c>SendAsync</c></b>：视图模型不持有 IPC 通道
/// （只有 <c>MainWindow</c> 有），而"SMART 详情"是详情卡独有的只读查询。把"发什么、怎么解包、
/// 失败怎么翻译成字典键"收在一个数据源里，视图模型只消费三态结论——与
/// <c>ICapabilitySource</c> / <c>IStorageReliabilitySource</c> 同一形状。
/// </para>
/// <para>
/// <b>为什么返回 <see cref="UiReadResult{T}"/> 而不是 <c>(data, ErrorCode)</c></b>：协议失败
/// （<c>CdiMissing</c> / <c>CdiTimeout</c> / …）有 <see cref="AOOSTAR.Domain.ErrorCode"/> 可回，
/// 而"服务没连上 / 帧读超时 / 解析失败"<b>根本没有错误码</b>——它们不该被硬塞进某个枚举值
/// （例如 <c>Internal</c> 会被显示成"服务端内部错误"，与真相相反）。
/// <see cref="UiReadResult{T}"/> 正好把这两种失败分开口，且携带已解析好的字典键。
/// </para>
/// </remarks>
public interface ISmartDetailClient
{
    /// <summary>读一块盘的完整 SMART 明细。</summary>
    /// <param name="serial">序列号（首选身份；未知传 <c>null</c>）。</param>
    /// <param name="model">型号（SN 不可得时的次选身份；未知传 <c>null</c>）。</param>
    /// <param name="ct">取消。</param>
    /// <returns>三态结论；失败时 <c>Failure</c> 是可直接渲染的字典键事实。</returns>
    /// <remarks>
    /// <b>至少要给一个身份</b>：服务端对"serial 与 model 都为空"的请求直接判 <c>Malformed</c>
    /// （它没有任何依据可以选盘）。调用方应在本方法之外挡住这种请求。
    /// </remarks>
    Task<UiReadResult<SmartDetailData>> ReadAsync(string? serial, string? model, CancellationToken ct);
}

/// <summary>真实实现：<c>smart.detail</c>（一次一进程，服务端不缓存，SDS §3.2）。</summary>
public sealed class AgentSmartDetailClient(IAgentChannel channel) : ISmartDetailClient
{
    private readonly IAgentChannel _channel = channel ?? throw new ArgumentNullException(nameof(channel));

    /// <inheritdoc />
    public async Task<UiReadResult<SmartDetailData>> ReadAsync(string? serial, string? model, CancellationToken ct)
    {
        // args 走同一条信封（小驼峰、大小写敏感）：两条身份都给上，服务端按"SN 优先 → Model"分级匹配。
        // 空值不放进去（null 字段与缺失字段语义相同，但少一个字段就少一次"这算不算身份"的歧义）。
        var args = new Dictionary<string, object>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(serial))
        {
            args["serial"] = serial;
        }

        if (!string.IsNullOrWhiteSpace(model))
        {
            args["model"] = model;
        }

        var response = await _channel
            .SendAsync(ProtocolOps.SmartDetail, ProtocolJson.ToElement(args), ct)
            .ConfigureAwait(false);

        // 通道层失败（未连接 / 帧超时 / 响应不配对）：没有错误码可归属，键已经是人话。
        if (!response.IsOk)
        {
            return UiReadResult<SmartDetailData>.Unavailable(response.Failure);
        }

        var frame = response.Value!;

        // 协议层失败：失败码原样上抛（CdiMissing / CdiTimeout / CdiParseEmpty / CdiNoMatch / DeviceBusy），
        // 五种处置各不相同（装包 / 稍后重试 / 看日志 / 换盘），折成一句会毁掉排障方向。
        if (!frame.Ok)
        {
            return UiReadResult<SmartDetailData>.Unavailable(UiFailure.Key(IpcErrorText.KeyFor(frame.Code)));
        }

        if (frame.Data is not { } data)
        {
            return UiReadResult<SmartDetailData>.Unavailable(UiFailure.Key("S.Ipc.MissingData"));
        }

        // SerialMatched 是服务端已经完成盘身份判定的必填事实；缺它时 bool 的默认值 false
        // 会把“响应形状损坏”伪装成“按型号匹配”。其余可空字段仍允许缺失，正常空数据兼容。
        if (data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("serialMatched", out var serialMatched)
            || serialMatched.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return UiReadResult<SmartDetailData>.Unavailable(UiFailure.Key("S.Ipc.EmptyPayload"));
        }

        SmartDetailData? detail;
        try
        {
            detail = data.Deserialize<SmartDetailData>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            detail = null;
        }

        return detail is null
            ? UiReadResult<SmartDetailData>.Unavailable(UiFailure.Key("S.Ipc.EmptyPayload"))
            : UiReadResult<SmartDetailData>.Ok(detail);
    }
}

/// <summary>"本版本未接入"实现：恒定 <see cref="UiReadStatus.NotConnected"/>，不碰管道。</summary>
public sealed class NotConnectedSmartDetailClient : ISmartDetailClient
{
    /// <summary>唯一实例。</summary>
    public static NotConnectedSmartDetailClient Instance { get; } = new();

    /// <inheritdoc />
    public Task<UiReadResult<SmartDetailData>> ReadAsync(string? serial, string? model, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(UiReadResult<SmartDetailData>.NotConnected);
    }
}
