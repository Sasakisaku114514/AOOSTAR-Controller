using System.Text.Json;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Protocol;

/// <summary>
/// 请求信封（SDS §4.4.3：<c>{ "id":"guid", "op":"…", "auth":"token", "seq":17, "v":1, "args":{ }, "ts":"ISO" }</c>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>字段名与 SDS 逐字一致</b>，序列化由 <see cref="ProtocolJson.Options"/> 统一决定（小驼峰 + 省略 null）。
/// 改动这里的任何一个字段名或顺序都属于协议破坏性变更，必须同步 SDS 与所有客户端。
/// </para>
/// <para>
/// <b>为什么 <see cref="Auth"/> / <see cref="Args"/> / <see cref="Ts"/> 可空</b>：
/// <c>hello</c> 时还没有 <c>auth</c>（会话令牌正是它的响应），<c>args</c> 在无参 op 上可以省略
/// （SDS 里 <c>sense.read</c>/<c>cap.get</c>/<c>state.get</c> 的 args 是"—"），
/// <c>ts</c> 是客户端可选的时间戳。把它们设成"必填非空"会迫使客户端发 <c>"auth":null</c> 这种噪声。
/// </para>
/// <para>
/// <b>缺失的字段拿到的是类型默认值</b>（<c>Id = null!</c>、<c>Seq = 0</c>），这是刻意的：
/// 反序列化器不该替调用方决定"这个字段缺失算不算违规"——那是分派的职责，
/// 且不同 op 的判据不同（<c>seq=0</c> 一律拒绝；<c>args</c> 缺失则大多数 op 合法）。
/// 因此<b>任何消费 <see cref="Id"/> / <see cref="Op"/> 的代码都必须先判空</b>，
/// 判空集中在 <c>RequestDispatcher</c> 的入口，不在各 op 分支里。
/// </para>
/// </remarks>
/// <param name="Id">请求标识，响应原样回填（客户端用它做请求/响应配对）。缺失 → 视为坏信封。</param>
/// <param name="Op">操作名，取值见 <see cref="ProtocolOps"/>。未知 → <see cref="ErrorCode.NotSupported"/>。</param>
/// <param name="Auth"><c>hello</c> 之后的会话令牌；<c>hello</c> 本身没有。</param>
/// <param name="Seq">每连接<b>严格递增</b>的序号（SDS §4.4.3）。回退或重复 → <c>Unauthorized</c> 并立即断连。</param>
/// <param name="V">协议版本；与 <see cref="ProtocolConstants.Version"/> 不符 → <c>ProtocolMismatch</c>。</param>
/// <param name="Args">op 参数。保持为 <see cref="JsonElement"/> 是为了让"字段名写错"变成显式的取参失败，
/// 而不是被某个 DTO 的默认值悄悄吃掉。</param>
/// <param name="Ts">客户端时间戳（可选，仅用于诊断；<b>不参与任何判定</b>——客户端时钟不可信）。</param>
public sealed record ProtocolRequest(
    string Id,
    string Op,
    string? Auth,
    long Seq,
    int V,
    JsonElement? Args,
    DateTimeOffset? Ts);

/// <summary>
/// 响应信封（SDS §4.4.3：<c>{ "id":"guid", "ok":true, "code":0, "data":{ }, "ts":"ISO" }</c>）。
/// </summary>
/// <remarks>
/// <para>
/// <b><see cref="Ok"/> 与 <see cref="Code"/> 必须一致</b>（<c>ok=true</c> ⇔ <c>code=Ok</c>，
/// 见 <see cref="ProtocolErrors.IsConsistent"/>）。允许 <c>ok=true, code=1006</c> 这种组合，
/// 等价于允许客户端与服务端对"成功"的定义不同：UI 只看 <c>ok</c>、Guardian 只看 <c>code</c> 时，
/// 同一个响应会得到两个相反的结论，而两边都不会报错。
/// 因此构造只经 <see cref="Success"/> / <see cref="Failure"/>，二者都不可能产出不一致的组合。
/// </para>
/// <para>
/// <b><see cref="Ts"/> 是服务端时刻</b>（不是回显客户端的）：TUI 用它判"这份状态有多旧"，
/// 回显客户端时间会让这个判断变成"客户端时钟有多快"。
/// </para>
/// </remarks>
/// <param name="Id">回填请求的 <c>id</c>。</param>
/// <param name="Ok">是否成功。<b>唯一</b>的成功标志。</param>
/// <param name="Code">结果码。<c>Ok</c> ⇔ <see cref="Ok"/>。</param>
/// <param name="Data">响应数据；无数据的失败响应为 <c>null</c>（字段被省略）。</param>
/// <param name="Ts">服务端发出时刻（UTC）。</param>
public sealed record ProtocolResponse(
    string Id,
    bool Ok,
    ErrorCode Code,
    JsonElement? Data,
    DateTimeOffset Ts)
{
    /// <summary>成功响应。</summary>
    /// <param name="id">请求 id。</param>
    /// <param name="data">响应 DTO；<c>null</c> 表示无 data 字段。</param>
    /// <param name="ts">服务端时刻。</param>
    public static ProtocolResponse Success(string id, object? data, DateTimeOffset ts) =>
        new(id, true, ErrorCode.Ok, ProtocolJson.ToElement(data), ts);

    /// <summary>失败响应。</summary>
    /// <param name="id">请求 id（坏信封时用空串：没有可回填的值，但客户端仍需要一个可配对的响应）。</param>
    /// <param name="code">错误码，<b>不得</b>为 <see cref="ErrorCode.Ok"/>。</param>
    /// <param name="ts">服务端时刻。</param>
    /// <exception cref="ArgumentException"><paramref name="code"/> 为 <see cref="ErrorCode.Ok"/>。</exception>
    public static ProtocolResponse Failure(string id, ErrorCode code, DateTimeOffset ts)
    {
        if (code == ErrorCode.Ok)
        {
            // 失败响应带 Ok 码是"矛盾响应"，客户端无法判断该不该重试。
            // 这类调用只可能来自实现者的笔误，故在构造点炸掉，而不是让它上线后再排查。
            throw new ArgumentException("失败响应不得使用 ErrorCode.Ok。", nameof(code));
        }

        return new ProtocolResponse(id, false, code, null, ts);
    }

    /// <summary>
    /// 带数据的失败响应（少数 op 的失败结果里仍有可用信息，例如 <c>fan.set</c> 的
    /// <c>applied/readback</c>（尝试值）与 <c>lease.acquire</c> 的 <c>holder/holderSessionId</c>）。
    /// </summary>
    /// <param name="id">请求 id。</param>
    /// <param name="code">错误码，<b>不得</b>为 <see cref="ErrorCode.Ok"/>。</param>
    /// <param name="data">响应 DTO。</param>
    /// <param name="ts">服务端时刻。</param>
    /// <exception cref="ArgumentException"><paramref name="code"/> 为 <see cref="ErrorCode.Ok"/>。</exception>
    public static ProtocolResponse Failure(string id, ErrorCode code, object? data, DateTimeOffset ts)
    {
        if (code == ErrorCode.Ok)
        {
            throw new ArgumentException("失败响应不得使用 ErrorCode.Ok。", nameof(code));
        }

        return new ProtocolResponse(id, false, code, ProtocolJson.ToElement(data), ts);
    }
}
