using System.Text.Json;
using AOOSTAR.Application.Protocol;

namespace AOOSTAR.UI.Services.Ipc;

/// <summary>
/// 失败即结论的 IPC 通道（UI 侧对 <c>AOOSTAR.Agent.v1</c> 的唯一抽象）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是"返回结果"而不是"抛异常"</b>：页面每秒取一拍，连接没起来是<b>稳态</b>而不是异常状态。
/// 让每次轮询都走 <c>try/catch</c>，调用点很容易写成 <c>catch { 当未接入 }</c>——那正是本批要消灭的语义折叠。
/// 返回 <see cref="UiReadResult{T}"/> 逼着调用方按三态分支。
/// </para>
/// <para>
/// <b>业务失败不算传输失败</b>：服务端回了 <c>ok=false</c> 仍然是一条<b>成功收发的响应</b>，
/// 以 <see cref="UiReadStatus.Ok"/> 返回，由调用方看 <c>code</c> 处置（<c>Stale</c> 要重取状态、
/// <c>1012</c> 要提示换人控制）。把它折成 <see cref="UiReadStatus.Unavailable"/> 会丢掉错误码，
/// 于是"状态过期"与"服务没起来"变成同一句话。
/// </para>
/// </remarks>
public interface IAgentChannel
{
    /// <summary>当前是否已握手（有可用的 <c>sessionToken</c>）。</summary>
    bool IsConnected { get; }

    /// <summary>连接断开（读超时 / 写失败 / 寿命到期）。重连由实现自己负责，订阅方只负责改文案。</summary>
    event EventHandler<AgentDisconnectedEventArgs>? Disconnected;

    /// <summary>发一条请求并等响应。</summary>
    /// <param name="op">op 名（<see cref="ProtocolOps"/> 里的常量）。</param>
    /// <param name="args">参数；无参 op 传 <c>null</c>。</param>
    /// <param name="ct">取消（切页 / 关窗）。</param>
    /// <returns>响应（三态）。连接不可用/传输失败一律 <see cref="UiReadStatus.Unavailable"/>，不抛业务异常。</returns>
    Task<UiReadResult<ProtocolResponse>> SendAsync(string op, JsonElement? args, CancellationToken ct);
}

/// <summary>断连事件参数。</summary>
/// <param name="reason">人能读的原因（进状态条，不显示给用户看协议细节）。</param>
public sealed class AgentDisconnectedEventArgs(string reason) : EventArgs
{
    /// <summary>断连原因。</summary>
    public string Reason { get; } = reason;
}
