using System.Buffers.Binary;

namespace AOOSTAR.Infrastructure.Heartbeat;

/// <summary>
/// 心跳文件快照（SDS §7）：<c>ts</c>(int64 Unix ms) + <c>seq</c>(uint32) + <c>crc32</c>(uint32)。
/// </summary>
/// <param name="TimestampUnixMs">写入时刻，Unix 毫秒（UTC）。</param>
/// <param name="Sequence">单调自增序号（从 1 开始）。</param>
/// <param name="Checksum">前 12 字节的 CRC32。</param>
/// <remarks>
/// <b>两个判据都挂在这份快照上</b>（SDS §5.5）：存活判定必须「读一次、判两件事」。
/// 若 <see cref="IsFresh"/> 与 <see cref="IsSeqMonotonic"/> 各自重新读盘，
/// 两次读之间插进来的写入就能得出「新鲜但 seq 不递增」这种自相矛盾的结论，
/// Guardian 会据此误判。把方法放在快照上，调用方<b>没有</b>误用的入口。
/// </remarks>
public sealed record HeartbeatSnapshot(long TimestampUnixMs, uint Sequence, uint Checksum)
{
    /// <summary>写入时刻。</summary>
    public DateTimeOffset Timestamp => DateTimeOffset.FromUnixTimeMilliseconds(TimestampUnixMs);

    /// <summary><c>Age = now - ts</c>（可能为负：文件时间戳在未来）。</summary>
    public TimeSpan AgeAt(DateTimeOffset now) => now - Timestamp;

    /// <summary>
    /// 是否新鲜（SDS §5.5 唯一定义）：
    /// <c>Age &lt;= StaleTimeout</c> → 新鲜（<b>等号归新鲜</b>）；
    /// <c>Age &lt; -2 × StaleTimeout</c> → 陈旧（未来时间戳 / 时钟回拨，不得因为「时间在未来」就永远新鲜）。
    /// </summary>
    /// <param name="now">判定时刻（由调用方给出，不读 <see cref="DateTimeOffset.Now"/>）。</param>
    /// <param name="staleTimeout">陈旧阈值。</param>
    /// <remarks>
    /// 边界方向与 §3.5 读数状态机<b>相反</b>（那里等号归陈旧）是有意的：
    /// 读数在边界要保守，存活判定在边界要宽容——2 s 抖动不该把活着的服务判死。
    /// </remarks>
    public bool IsFresh(DateTimeOffset now, TimeSpan staleTimeout)
    {
        var age = AgeAt(now);

        if (age < -(staleTimeout + staleTimeout))
        {
            return false;
        }

        return age <= staleTimeout;
    }

    /// <summary>
    /// seq 是否严格递增（相对上一轮读到的值）。相等或倒退 → false。
    /// </summary>
    /// <param name="previous">上一轮的 seq。</param>
    /// <remarks>
    /// uint 回绕（<see cref="uint.MaxValue"/> → 0）按<b>非递增</b>处理：2 s 一次需要约 272 年才回绕，
    /// 真出现只可能是文件被伪造或服务被替换，这时判死比「贴心地按模运算比较」安全得多。
    /// </remarks>
    public bool IsSeqMonotonic(uint previous) => Sequence > previous;
}

/// <summary>
/// 心跳文件的 16 字节定长布局与编解码（SDS §7）。
/// </summary>
/// <remarks>
/// <para>
/// 布局写死为小端（x64 原生序），<b>不要</b>改成「平台默认」：Guardian 与服务是同一台机器上的
/// 两个进程，但契约按无歧义字节序写更好调试。
/// </para>
/// <para>
/// <b>不依赖文件 mtime（SDS §5.5）</b>：mtime 无法区分「正在写」与「5 分钟前写过一次后挂死」——
/// 前者是健康的，后者正是必须触发回退的场景。只有内部的 <c>ts</c> + 单调 <c>seq</c> 能分辨。
/// </para>
/// </remarks>
public static class HeartbeatFile
{
    /// <summary>文件长度（字节）。</summary>
    public const int Size = 16;

    /// <summary>被 CRC 覆盖的前缀长度（ts + seq）。</summary>
    public const int PayloadSize = 12;

    private const int TimestampOffset = 0;
    private const int SequenceOffset = 8;
    private const int ChecksumOffset = 12;

    /// <summary>编码为 16 字节。</summary>
    /// <param name="timestampUnixMs">Unix 毫秒。</param>
    /// <param name="sequence">序号。</param>
    /// <param name="destination">长度必须为 <see cref="Size"/>。</param>
    public static void Encode(long timestampUnixMs, uint sequence, Span<byte> destination)
    {
        if (destination.Length != Size)
        {
            throw new ArgumentException($"心跳缓冲区必须为 {Size} 字节，实际 {destination.Length}。", nameof(destination));
        }

        BinaryPrimitives.WriteInt64LittleEndian(destination[TimestampOffset..], timestampUnixMs);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[SequenceOffset..], sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(
            destination[ChecksumOffset..],
            Crc32.Compute(destination[..PayloadSize]));
    }

    /// <summary>解析 16 字节；长度不符或 CRC 不符 → false。</summary>
    public static bool TryDecode(ReadOnlySpan<byte> source, out HeartbeatSnapshot snapshot)
    {
        snapshot = null!;
        if (source.Length != Size)
        {
            return false;
        }

        var expected = BinaryPrimitives.ReadUInt32LittleEndian(source[ChecksumOffset..]);
        if (expected != Crc32.Compute(source[..PayloadSize]))
        {
            return false;
        }

        snapshot = new HeartbeatSnapshot(
            BinaryPrimitives.ReadInt64LittleEndian(source[TimestampOffset..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[SequenceOffset..]),
            expected);
        return true;
    }

    /// <summary>
    /// 从磁盘读取一次；文件不存在 / 长度不符 / CRC 不符 → null。
    /// 用 <see cref="FileShare.ReadWrite"/> 打开：写入方可能正在原子替换，读不能锁住它。
    /// </summary>
    public static bool TryRead(string path, out HeartbeatSnapshot snapshot)
    {
        snapshot = null!;
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: Size,
                FileOptions.None);

            if (stream.Length != Size)
            {
                return false;
            }

            Span<byte> buffer = stackalloc byte[Size];
            stream.ReadExactly(buffer);
            return TryDecode(buffer, out snapshot);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            // 读失败与「读不懂」同义：判死方向是安全方向（宁可让 Guardian 多看一眼，不可漏判）。
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
