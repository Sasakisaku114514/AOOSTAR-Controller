namespace AOOSTAR.Infrastructure.Heartbeat;

/// <summary>
/// CRC32（IEEE 802.3，多项式 0xEDB88320 反射形式），查表实现。
/// </summary>
/// <remarks>
/// 自己实现而不引包：心跳文件格式是 <b>协议的持久化契约</b>，Guardian 判定服务存活全靠它；
/// 一个 16 字节结构不应该因此多一个第三方依赖及其版本面。
/// 标准校验值：<c>"123456789"</c> → <c>0xCBF43926</c>（测试里钉死）。
/// </remarks>
public static class Crc32
{
    private static readonly uint[] Table = BuildTable();

    /// <summary>计算 <paramref name="data"/> 的 CRC32。</summary>
    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
    }

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            var c = i;
            for (var bit = 0; bit < 8; bit++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[i] = c;
        }

        return table;
    }
}
