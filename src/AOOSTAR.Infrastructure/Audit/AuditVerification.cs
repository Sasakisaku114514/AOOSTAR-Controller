namespace AOOSTAR.Infrastructure.Audit;

/// <summary>哈希链核对结论（SDS §7 规则 3）。</summary>
public enum AuditVerificationStatus
{
    /// <summary>链完整，且与审计头一致。</summary>
    Ok = 0,

    /// <summary>中间整行被删除（seq 出现断号/重号）或 prevHash 不连续。</summary>
    TamperedMiddle = 1,

    /// <summary>某一行内容被改动（重算哈希与记录里的 hash 不符）。</summary>
    TamperedRow = 2,

    /// <summary>尾部被截断（审计头 seq 大于文件最后一条 seq）。</summary>
    TruncatedTail = 3,

    /// <summary>审计头与文件不一致（head 缺失、seq/hash 对不上）。</summary>
    HeadMismatch = 4,

    /// <summary>审计头存在但日志文件不存在。</summary>
    MissingFile = 5,
}

/// <summary>核对结果。</summary>
/// <param name="Status">结论。</param>
/// <param name="FirstBadSeq">第一个出问题的 seq（<see cref="AuditVerificationStatus.Ok"/> 时为 null）。</param>
/// <param name="Detail">人类可读说明，用于审计告警与日志。</param>
/// <param name="Warnings">警告项（不影响 <paramref name="Status"/>）。</param>
/// <remarks>
/// <para>
/// <b>警告必须是独立通道</b>（SDS §7 规则 7）：落卷位置不是完整性不变量——时钟回拨与
/// "人为挪动文件"不可区分，所以「记录 Ts 的 UTC 月份 ≠ 文件名月份」只记警告。
/// 挤进 <see cref="Detail"/> 会让运维只能靠正则猜，宁可单列一个可枚举的列表。
/// </para>
/// <para>
/// 每条警告是固定形状的键值串（便于机器解析），例如：
/// <c>month-mismatch:file=svc-202610.log;tsMonth=202611;firstSeq=3</c>。
/// </para>
/// </remarks>
public sealed record AuditVerification(
    AuditVerificationStatus Status,
    long? FirstBadSeq,
    string Detail,
    IReadOnlyList<string>? Warnings = null)
{
    /// <summary>警告项（恒非 null，无警告时为空列表）。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Warnings ?? Array.Empty<string>();

    /// <summary>是否通过（警告不影响通过与否）。</summary>
    public bool IsOk => Status == AuditVerificationStatus.Ok;
}
