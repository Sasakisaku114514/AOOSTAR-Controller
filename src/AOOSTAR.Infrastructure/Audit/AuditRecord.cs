using AOOSTAR.Domain;

namespace AOOSTAR.Infrastructure.Audit;

/// <summary>
/// 一条审计记录（SDS §7）：<c>seq</c> / <c>ts</c> / <c>actor</c> / <c>op</c> / <c>args</c> /
/// <c>result</c> / <c>code</c> / <c>prevHash</c> / <c>hash</c>。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Hash"/> 不在自己的哈希输入里（否则是自指）：参与哈希的是除 <see cref="Hash"/>
/// 之外的八个字段，其中 <see cref="PrevHash"/> <b>要计入</b>——链的强度正来自这里。
/// </para>
/// <para>
/// <b>两条独立链</b>（SDS §7 规则 1）：服务 <c>svc-*</c> 与 Guardian <c>guardian-*</c> 各有
/// 自己的 <c>prevHash</c>，双进程不写同一条链，从根上消除竞争。
/// </para>
/// </remarks>
public sealed record AuditRecord(
    long Seq,
    DateTimeOffset Ts,
    string Actor,
    string Op,
    IReadOnlyDictionary<string, object?> Args,
    string Result,
    ErrorCode Code,
    string PrevHash,
    string Hash)
{
    /// <summary>创世 <c>prevHash</c>：64 个 <c>0</c>（与 SHA-256 十六进制宽度一致）。</summary>
    public const string GenesisPrevHash = "0000000000000000000000000000000000000000000000000000000000000000";

    /// <summary>空参数表（共享只读实例，避免每条记录都分配）。</summary>
    public static IReadOnlyDictionary<string, object?> EmptyArgs { get; } =
        new Dictionary<string, object?>(StringComparer.Ordinal);

    /// <summary>
    /// 参与哈希的字段集合（<b>不含</b> <see cref="Hash"/>）。
    /// 交给 <see cref="CanonicalJson"/> 后即得到规范串。
    /// </summary>
    public IReadOnlyDictionary<string, object?> ToHashPayload() =>
        new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["seq"] = Seq,
            ["ts"] = Ts,
            ["actor"] = Actor,
            ["op"] = Op,
            ["args"] = Args,
            ["result"] = Result,
            ["code"] = Code,
            ["prevHash"] = PrevHash,
        };
}
