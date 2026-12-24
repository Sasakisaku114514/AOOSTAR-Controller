using System.Buffers.Binary;

namespace AOOSTAR.Infrastructure.Audit;

/// <summary>
/// 审计头的存储单元：<c>seq</c>(int64 LE) + <c>hash</c>(32 字节 SHA-256) = <b>40 字节</b>，
/// 写成单个 <c>REG_BINARY</c>（SDS §7 规则 3）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么必须是一个值而不是两个值</b>：注册表的两次 <c>SetValue</c> 之间崩溃，
/// 会留下「新 seq + 旧 hash」或「旧 seq + 新 hash」的错配状态 —— 下次启动必然报
/// <see cref="AuditVerificationStatus.HeadMismatch"/>，每次崩溃都要人工介入。
/// 单值写入把「头」变成注册表自己保证的原子单位，读到的要么是旧头、要么是新头。
/// </para>
/// <para>
/// 解码严格：长度不是 40 → <see cref="TryDecode"/> 返回 <c>false</c>（不是"读到半个头"）。
/// 注意调用方的口径（B7）：注册表里读到的 blob 长度不符时，<see cref="RegistryAuditHeadStore"/>
/// <b>不</b>把它当「头不存在」，而是抛 <see cref="AuditUnavailableException"/>——
/// 「头被截断/替换」与「从未写过」必须分开，否则删头即可重写链。旧格式（两个独立值）同理读成坏头。
/// </para>
/// </remarks>
public static class AuditHeadBlob
{
    /// <summary>单元长度：8 + 32。</summary>
    public const int Size = 40;

    /// <summary>hash 字段宽度（SHA-256）。</summary>
    public const int HashByteCount = 32;

    private const int SequenceOffset = 0;
    private const int HashOffset = 8;

    /// <summary>编码为 40 字节。</summary>
    /// <param name="seq">最后一条的 seq。</param>
    /// <param name="lastHash">64 位小写/大写十六进制哈希。</param>
    public static byte[] Encode(long seq, string lastHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lastHash);

        if (lastHash.Length != HashByteCount * 2)
        {
            throw new ArgumentException($"审计头 hash 必须是 64 位十六进制，实际长度 {lastHash.Length}。", nameof(lastHash));
        }

        var blob = new byte[Size];
        BinaryPrimitives.WriteInt64LittleEndian(blob.AsSpan(SequenceOffset), seq);

        byte[] hashBytes;
        try
        {
            hashBytes = Convert.FromHexString(lastHash);
        }
        catch (FormatException exception)
        {
            throw new ArgumentException($"审计头 hash 不是合法十六进制：{exception.Message}", nameof(lastHash), exception);
        }

        hashBytes.CopyTo(blob, HashOffset);
        return blob;
    }

    /// <summary>
    /// 解码；长度不符或内容非法 → <c>false</c>。
    /// </summary>
    /// <remarks>
    /// 调用方口径（B7）：<c>false</c> <b>不是</b>「头不存在」，而是<b>审计不可用</b>——
    /// 必须拒绝写入（fail-closed），不能当成「从未写过」去写 genesis。
    /// </remarks>
    public static bool TryDecode(ReadOnlySpan<byte> blob, out long seq, out string lastHash)
    {
        seq = 0;
        lastHash = string.Empty;

        if (blob.Length != Size)
        {
            return false;
        }

        seq = BinaryPrimitives.ReadInt64LittleEndian(blob[SequenceOffset..]);
        lastHash = Convert.ToHexStringLower(blob.Slice(HashOffset, HashByteCount));
        return true;
    }
}
