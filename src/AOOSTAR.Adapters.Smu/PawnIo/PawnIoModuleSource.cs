using System.Security.Cryptography;

namespace AOOSTAR.Adapters.Smu.PawnIo;

/// <summary>模块加载结果。<see cref="Blob"/> 仅在校验通过时非空。</summary>
/// <param name="Ok">是否可用于后续加载。</param>
/// <param name="Blob">38036 字节的 RyzenSMU 模块。</param>
/// <param name="Sha256Hex">实际哈希（大写十六进制）；无可读流时为 <c>null</c>。</param>
/// <param name="Detail">诊断串（固定词表，不含路径/用户输入）。</param>
public readonly record struct PawnIoModuleLoadResult(bool Ok, byte[]? Blob, string? Sha256Hex, string Detail);

/// <summary>
/// RyzenSMU 模块来源（SDS v1.1 §18.1 / §18.4 G1 哈希校验）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么从已引用程序集的内嵌资源读，而不是复制/落盘</b>：计划 v0.4 Q3 裁决为
/// "运行时从本仓 LHM DLL 内嵌资源加载（不复制不再分发）"。一旦落盘，就多出一份不受
/// 程序集签名/哈希约束的 blob，任何能改那个文件的人都能换掉我们要加载的驱动模块；
/// <c>Assembly.LoadFrom</c> 还会在进程里制造第二份程序集副本与第二个 PawnIO 句柄。
/// </para>
/// <para>
/// <b>为什么哈希不符必须 No-Go 而不是"尽力而为"</b>：blob 决定 SMU 写命令的寄存器偏移。
/// 版本不符时最坏情况不是"写失败"，而是写到另一个寄存器上——那是一次没有任何回滚路径的
/// 硬件写。宁可不提供该功能，也不加载未知 blob。
/// </para>
/// </remarks>
public sealed class PawnIoModuleSource
{
    /// <summary>LHM 程序集里的资源名（实测存在，见计划 v0.4 F3）。</summary>
    public const string ResourceName = "LibreHardwareMonitor.Resources.PawnIo.RyzenSMU.bin";

    /// <summary>锁定大小（字节）。</summary>
    public const int ExpectedSize = 38036;

    /// <summary>锁定 SHA-256 前 12 个十六进制字符。</summary>
    public const string ExpectedSha256Prefix = "0CF0FE1296C5";

    private const int Sha256PrefixLength = 12;

    private readonly Func<Stream?> _openResource;

    /// <summary>生产实现：从 <see cref="LibreHardwareMonitor.Hardware.Computer"/> 所在程序集取流。</summary>
    public PawnIoModuleSource()
        : this(() => typeof(LibreHardwareMonitor.Hardware.Computer).Assembly
            .GetManifestResourceStream(ResourceName))
    {
    }

    /// <summary>测试注入：允许提供任意流以验证"大小/哈希不符即拒绝"。</summary>
    /// <param name="openResource">返回内嵌资源流；<c>null</c> = 资源缺失。</param>
    /// <exception cref="ArgumentNullException">委托为 null。</exception>
    public PawnIoModuleSource(Func<Stream?> openResource)
    {
        ArgumentNullException.ThrowIfNull(openResource);
        _openResource = openResource;
    }

    /// <summary>读取并校验模块。每次调用都重新读流：模块很小（38 KB），缓存反而掩盖"资源被换掉"。</summary>
    public PawnIoModuleLoadResult Load()
    {
        Stream? stream;
        try
        {
            stream = _openResource();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new PawnIoModuleLoadResult(false, null, null, "resource-read-failed:" + ex.GetType().Name);
        }
        catch (TypeInitializationException ex)
        {
            return new PawnIoModuleLoadResult(false, null, null, "resource-type-init:" + ex.GetType().Name);
        }

        if (stream is null)
        {
            return new PawnIoModuleLoadResult(false, null, null, "resource-missing");
        }

        using (stream)
        {
            // 缓冲必须是精确大小：多读的 1 字节会进入哈希输入，得到"大小对、哈希错"的假阴性
            // （本轮返工 P0-1 的根因）。资源来自发布物，仍按不可信长度处理，读满即检查 EOF。
            var buffer = new byte[ExpectedSize];
            var total = 0;
            int read;
            while (total < buffer.Length && (read = stream.Read(buffer, total, buffer.Length - total)) > 0)
            {
                total += read;
            }

            if (total != ExpectedSize)
            {
                return new PawnIoModuleLoadResult(false, null, null, "size-mismatch:" + total);
            }

            // 多出任何字节都视为大小不符：否则"38037 字节的伪 blob"会被当成 38036 接受。
            if (stream.ReadByte() != -1)
            {
                return new PawnIoModuleLoadResult(false, null, null, "size-mismatch:>" + ExpectedSize);
            }

            // 哈希只覆盖实际读到的 38036 字节（buffer 已经是精确长度，Span 仍显式限定 total）。
            var hash = Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, total)));
            if (!hash.StartsWith(ExpectedSha256Prefix, StringComparison.Ordinal))
            {
                return new PawnIoModuleLoadResult(false, null, hash, "sha256-mismatch:" + hash[..Sha256PrefixLength]);
            }

            return new PawnIoModuleLoadResult(true, buffer, hash, "ok");
        }
    }

    /// <summary>
    /// 从 6 个 64 位输出单元里按小端拼回 PM table 字节（仅供诊断/测试）。
    /// </summary>
    internal static byte[] ToLittleEndianBytes(ReadOnlySpan<ulong> cells, int byteCount)
    {
        var bytes = new byte[byteCount];
        for (var i = 0; i < cells.Length; i++)
        {
            var offset = i * sizeof(ulong);
            if (offset >= byteCount)
            {
                break;
            }

            // 表长 0xD54 不是 8 的整数倍：最后一个单元只有前 4 字节属于表，按字节逐个写。
            var value = cells[i];
            var count = Math.Min(sizeof(ulong), byteCount - offset);
            for (var b = 0; b < count; b++)
            {
                bytes[offset + b] = (byte)(value >> (8 * b));
            }
        }

        return bytes;
    }
}
