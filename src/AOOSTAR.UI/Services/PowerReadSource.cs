using System.Text.Json;
using AOOSTAR.Application.Protocol;
using AOOSTAR.UI.Services.Ipc;

namespace AOOSTAR.UI.Services;

/// <summary>
/// 一次功耗读取的<b>三态</b>结论（SDS v1.2.9 #108，返工 P0-1）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么必须是三态而不是 <c>PowerReadDto?</c></b>：把"本版本没有接入服务"与"接入了但这拍读不到"
/// 折叠成一个 <c>null</c>，页面只能统一渲染成"读不到"——用户会把它读成硬件故障（SMU 挂了 / 通道坏了），
/// 而真相往往是"这个版本根本没有客户端"。这是本仓库明令禁止的语义折叠：
/// <b>两种完全不同的原因，不能共享同一句话</b>。
/// </para>
/// </remarks>
public enum PowerReadState
{
    /// <summary>本版本尚未连接服务（UI 侧签名客户端未交付），或通道自报已断开。<b>不是</b>硬件故障。</summary>
    NotConnected = 0,

    /// <summary>已接入通道，但这一拍没读到（超时 / 服务暂不可用 / 适配器返回空快照）。</summary>
    Unavailable = 1,

    /// <summary>读到了（DTO 内各分量仍可能为 <c>null</c>，那是"某个分量读不到"，由档位推断负责）。</summary>
    Ok = 2,
}

/// <summary>
/// 功耗读取结果：状态 + 可选快照。
/// </summary>
/// <remarks>
/// <b><see cref="Dto"/> 只在 <see cref="PowerReadState.Ok"/> 时非空</b>：
/// 未接入/没读到都必须不带数据，否则页面很容易把上一帧或占位值当成本拍读数。
/// 两种非法组合（Ok 无数据、非 Ok 带数据）在构造时拒绝，而不是留给调用方"记得判"。
/// </remarks>
public sealed record PowerReadResult
{
    private PowerReadResult(PowerReadState state, PowerReadDto? dto)
    {
        State = state;
        Dto = dto;
    }

    /// <summary>三态结论。</summary>
    public PowerReadState State { get; }

    /// <summary>本拍快照；仅 <see cref="PowerReadState.Ok"/> 时非空。</summary>
    public PowerReadDto? Dto { get; }

    /// <summary>本版本未接入服务。</summary>
    public static PowerReadResult NotConnected { get; } = new(PowerReadState.NotConnected, null);

    /// <summary>已接入但这一拍没读到。</summary>
    public static PowerReadResult Unavailable { get; } = new(PowerReadState.Unavailable, null);

    /// <summary>读到了。</summary>
    /// <param name="dto">本拍快照（不得为 null）。</param>
    /// <exception cref="ArgumentNullException"><paramref name="dto"/> 为 null。</exception>
    public static PowerReadResult Ok(PowerReadDto dto) =>
        new(PowerReadState.Ok, dto ?? throw new ArgumentNullException(nameof(dto)));
}

/// <summary>
/// 功耗只读数据源（<c>power.read</c> 在 UI 侧的客户端形状，SDS v1.2.9 #108）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是接口而不是直接调管道</b>：页面只关心"这一拍是什么结论"，
/// 连接、握手、序号、重连都属于传输层；把这些塞进视图模型之后，任何一条用例都得起一条真管道。
/// </para>
/// <para>
/// <b>实现不得把异常折成 <see cref="PowerReadResult.NotConnected"/></b>：两者含义相反——
/// 一个是"没有客户端"，一个是"客户端在工作但这一拍失败"。传输层异常应折成
/// <see cref="PowerReadResult.Unavailable"/>。
/// </para>
/// <para>
/// <b>唯一例外是"通道自报未连接"</b>（B3）：那不是一个异常，而是传送层给出的确定事实——
/// 服务不在，"这一拍失败"与"没有服务"对用户是同一件事，页面要据此禁用写入入口。
/// 判据必须来自 <c>IAgentChannel.IsConnected</c> 这类状态，而不是 <c>catch</c> 到的任何东西。
/// </para>
/// </remarks>
public interface IPowerReadSource
{
    /// <summary>读取一次当前功耗限制（三态；不抛业务异常）。</summary>
    /// <param name="ct">取消（切页 / 关窗）。</param>
    Task<PowerReadResult> ReadAsync(CancellationToken ct);
}

/// <summary>
/// "本版本未接入服务"实现：恒返回 <see cref="PowerReadResult.NotConnected"/>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么保留这个实现而不是让视图模型直接判空</b>：本轮 M7b2 的交付物是<b>只读呈现页</b>与
/// 服务端 <c>power.read</c>；UI 侧的签名 IPC 客户端（<c>hello</c> 验签链）<b>从建仓起就没有</b>，
/// 已立为独立批次 <c>UI-CLIENT</c>。没有客户端时，本类让页面如实显示"未接入"，
/// <b>而不是伪造读数，也不是假装"读不到"</b>——后者会把产品缺件说成硬件故障。
/// </para>
/// <para>
/// 客户端交付后只需替换装配点（<see cref="App"/>），视图模型与页面零改动。
/// </para>
/// </remarks>
public sealed class NotConnectedPowerReadSource : IPowerReadSource
{
    /// <summary>唯一实例（无状态）。</summary>
    public static NotConnectedPowerReadSource Instance { get; } = new();

    /// <inheritdoc />
    public Task<PowerReadResult> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(PowerReadResult.NotConnected);
    }
}

/// <summary>真实实现：<c>power.read</c>（M10-3 起功耗页进入导航，页面驱动的一拍读）。</summary>
/// <remarks>
/// <para>
/// <b>与 <see cref="AOOSTAR.UI.Services.Ipc.ISteadyPowerSource"/> 并存</b>：后者只取
/// <c>steadyPackagePowerW</c> 一个字段（CPU 页 5 s 独立节拍），本类取整份 DTO
/// （三元组 + 封印位 + 自动恢复偏好，功耗页 1 s 节拍）。两条通路各按各的节拍读，
/// 不共用缓存——同一拍里页面要的是"现在的完整快照"，不是 CPU 页上一拍剩下的边角。
/// </para>
/// <para>
/// <b>autoApplyOnBoot 为 null 的语义原样保留</b>：无偏好记录（未知）不许在客户端折成 false。
/// </para>
/// </remarks>
public sealed class AgentPowerReadSource(IAgentChannel channel) : IPowerReadSource
{
    private readonly IAgentChannel _channel = channel ?? throw new ArgumentNullException(nameof(channel));

    /// <inheritdoc />
    public async Task<PowerReadResult> ReadAsync(CancellationToken ct)
    {
        // 通道自报未连接 = "服务不在"这个确定结论：页面据此禁用写入入口并说明原因（B3）。
        // 这不是把异常折成 NotConnected——判据是通道的连接状态；真正的传输异常仍折 Unavailable，
        // 否则一次超时就会被说成"本版本没接线"（见 IPowerReadSource 的 remarks）。
        if (!_channel.IsConnected)
        {
            return PowerReadResult.NotConnected;
        }

        var response = await _channel.SendAsync(ProtocolOps.PowerRead, args: null, ct).ConfigureAwait(false);
        if (!response.IsOk)
        {
            return PowerReadResult.Unavailable;
        }

        var frame = response.Value!;
        if (!frame.Ok)
        {
            return PowerReadResult.Unavailable;
        }

        if (frame.Data is not { } data)
        {
            return PowerReadResult.Unavailable;
        }

        PowerReadDto? dto;
        try
        {
            dto = data.Deserialize<PowerReadDto>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            // 报文坏了不能猜：猜测"大概没封印"会让写入入口在封印期保持可点。
            return PowerReadResult.Unavailable;
        }

        return dto is null ? PowerReadResult.Unavailable : PowerReadResult.Ok(dto);
    }
}
