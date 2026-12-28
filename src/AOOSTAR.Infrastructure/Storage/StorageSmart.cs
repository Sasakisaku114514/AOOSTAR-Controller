using System.IO;
using AOOSTAR.Application.Protocol;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AOOSTAR.Infrastructure.Storage;

/// <summary>一块物理盘的 SMART 摘要（只读、本地查询，不经过服务端）。</summary>
/// <param name="Index">物理盘序号（<c>\\.\PhysicalDrive&lt;N&gt;</c> 的 N）。</param>
/// <param name="Model">型号（设备描述符里的 ProductId；取不到为 <c>null</c>）。</param>
/// <param name="Firmware">固件版本（描述符里的 ProductRevision；取不到为 <c>null</c>）。</param>
/// <param name="Bus">接口类型。</param>
/// <param name="Health">健康结论。</param>
/// <param name="PercentageUsed">寿命消耗百分比（仅 NVMe 健康日志有；取不到为 <c>null</c>）。</param>
public sealed record StorageSmartInfo(
    int Index,
    string? Model,
    string? Firmware,
    StorageBusKind Bus,
    SmartHealthKind Health,
    int? PercentageUsed,
    double? TemperatureCelsius = null,
    long? PowerOnHours = null,
    long? HostWrittenBytes = null,
    string? SerialNumber = null,
    long? HostReadBytes = null,
    long? PowerCycles = null,
    long? UnsafeShutdowns = null,
    long? MediaErrors = null,
    string? TransferMode = null);

/// <summary>一块盘的探测结局：界面的"为什么读不到"要按它分档（M11 后 SMART 信息批）。</summary>
public enum SmartProbeOutcome
{
    /// <summary>读到了（Info 非 null）。</summary>
    Available,

    /// <summary>权限不足（非提权打不开物理盘句柄）——界面给引导文案，而不是"未读取到"。</summary>
    AccessDenied,

    /// <summary>驱动/协议不支持（ATA 探测与描述符都拿不到）。</summary>
    Unsupported,

    /// <summary>该序号没有这块盘（枚举到空槽位，调用方跳过、不上屏）。</summary>
    NoDrive,
}

/// <summary>
/// <summary>Storage Management 栈的可靠性读数（P-6 回退层：NVMe 日志直查失败时的降级通道）。</summary>
/// <param name="Health">健康结论（MSFT_PhysicalDisk.HealthStatus 映射）。</param>
/// <param name="Wear">磨损百分比（SRC 可读时；370 上 provider 未实现恒 null）。</param>
/// <param name="TemperatureCelsius">温度（SRC 可读时；370 上恒 null，温度走服务端行）。</param>
public sealed record StorageReliabilityInfo(
    SmartHealthKind Health,
    int? Wear,
    double? TemperatureCelsius);

/// <summary>可靠性读数源（可注入：测试用假源，生产走 WMI）。</summary>
public interface IStorageReliabilitySource
{
    /// <summary>读一块盘的可靠性读数；读不到返回 null（WMI 失败/无权限/非物理盘）。</summary>
    StorageReliabilityInfo? Read(int diskNumber);
}

/// <summary>真实实现：WMI MSFT_PhysicalDisk.HealthStatus。</summary>
/// <remarks>
/// <b>粒度降级是裁决接受的</b>（2026-11-20 用户裁决）：拿不到通电次数与主机读写量的
/// 精确值，只有健康结论/磨损/温度。匹配键 = MSFT_PhysicalDisk.DeviceId（即磁盘号）。
/// WMI 查询在 SMART 的 10 s 缓存节拍下每 10 s 至多一次，延迟可接受。
/// </remarks>
public sealed class StorageReliabilityWmiSource : IStorageReliabilitySource
{
    public StorageReliabilityInfo? Read(int diskNumber)
    {
        try
        {
            var scope = new System.Management.ManagementScope(@"root\microsoft\windows\storage");
            using var searcher = new System.Management.ManagementObjectSearcher(
                scope,
                new System.Management.ObjectQuery(
                    "SELECT DeviceId, HealthStatus FROM MSFT_PhysicalDisk WHERE DeviceId = "
                    + diskNumber.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            searcher.Options.Timeout = TimeSpan.FromSeconds(3);
            using var disks = searcher.Get();
            foreach (var disk in disks.Cast<System.Management.ManagementObject>())
            using (disk)
            {
                // HealthStatus：0 Healthy / 1 Warning / 2 Unhealthy（其余视作未知）
                if (disk["HealthStatus"] is not ushort value) return null;
                var health = value switch
                {
                    0 => SmartHealthKind.Ok,
                    1 => SmartHealthKind.Warning,
                    2 => SmartHealthKind.Bad,
                    _ => SmartHealthKind.Unknown,
                };
                if (health == SmartHealthKind.Unknown)
                {
                    return null;
                }

                // 370 实测（2026-11-20）：GetStorageReliabilityCounter 方法 provider 未实现
                //（"此方法未在任何类中实现"），MSFT_StorageReliabilityCounter 关联路径亦无效
                //（"无效的对象路径"）——SRC 通道在该机不可用。健康结论来自 HealthStatus；
                // 磨损/温度保持 null（温度走服务端传感器行，不缺口径），诚实降级。
                return new StorageReliabilityInfo(health, null, null);
            }

            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // WMI 失败（服务未起/权限/域策略）只让回退层失效，绝不抛——与主探测同一纪律。
            _ = ex;
            return null;
        }
    }
}

/// 一块物理盘的探测结果：盘不存在时 Info 为 null，但结局仍要说清楚原因。
/// <paramref name="Detail"/> 是失败阶段的技术标注（诊断/取证用，不上屏）：
/// 2026-11-20 取证发现"描述符成功但健康日志未取到"与"整盘读不到"在界面上无法区分，
/// 下一次取证要靠它分锅（evidence 文档 §新发现 建议 2）。
/// </summary>
public sealed record StorageSmartReport(int Index, StorageSmartInfo? Info, SmartProbeOutcome Outcome, string? Detail = null)
{
    public SmartAttributeDto[] Attributes { get; init; } = [];
}

/// <summary>接口类型（取 Windows <c>STORAGE_BUS_TYPE</c> 的一个子集）。</summary>
public enum StorageBusKind
{
    Unknown = 0,
    Nvme = 1,
    Sata = 2,
    Usb = 3,
    Other = 4,
}

/// <summary>SMART 健康结论。</summary>
public enum SmartHealthKind
{
    Unknown = 0,
    Ok = 1,
    Warning = 2,
    Bad = 3,
}

/// <summary>本地物理盘 SMART 探测（M11-G 之后的存储页补全）。</summary>
/// <remarks>
/// <para>
/// <b>为什么在 UI 侧直接读</b>：SMART 是"这台机器上的盘"的只读属性，不需要服务端协调；
/// 而协议里的读数通道是 <c>double? Value + 单位</c>，型号/固件这类字符串明文规定不进数值通道
/// （见 <c>ReadingsDto.GpuAdapters</c> 的注释）。为三行只读信息扩一套字符串通道，
/// 收益远小于把本地查询留在本地。采样节拍由调用方缓存控制（见 <c>StorageViewModel</c>）。
/// </para>
/// <para>
/// <b>失败一律降级为 Unknown</b>：无权限、非 NVMe、虚拟盘、驱动不支持都只让对应字段显示「未知」，
/// 绝不抛到 UI 线程——存储页不该因为一块读不到 SMART 的盘整页报错。
/// </para>
/// </remarks>
public interface IStorageSmartSource
{
    /// <summary>读一次全部物理盘的 SMART 探测报告（结局 + 可选数据）。</summary>
    IReadOnlyList<StorageSmartReport> ReadAll();
}

/// <summary>真实实现：逐盘 IOCTL（生产路径）。</summary>
public sealed class StorageSmartProbeSource : IStorageSmartSource
{
    public IReadOnlyList<StorageSmartReport> ReadAll() => StorageSmartProbe.ReadAll();
}

/// <summary>SMART 探测的回退源（P-6）：默认 WMI 实现；测试可替换假源。</summary>
public static class StorageSmartProbe
{
    /// <summary>SMART 探测的回退源（P-6）：默认 WMI 实现；测试可替换假源。</summary>
    public static IStorageReliabilitySource ReliabilitySource { get; set; } = new StorageReliabilityWmiSource();
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint IoctlStoragePredictFailure = 0x002D1100;

    private const int PropertyStandardQuery = 0;
    private const int StorageDeviceProperty = 0;
    private const int StorageAdapterProtocolSpecificProperty = 49;
    private const int StorageDeviceProtocolSpecificProperty = 50;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share,
        IntPtr security, uint creation, uint flags, IntPtr template);

    private const int ProtocolTypeNvme = 3;
    private const int NvmeDataTypeLogPage = 2;
    private const byte NvmeHealthLogPage = 0x02;

    /// <summary>
    /// 仅枚举固定磁盘：读到的给数据；权限不足/不支持给结局（界面上屏引导）；
    /// 空槽位跳过（不补空行）。
    /// </summary>
    public static IReadOnlyList<StorageSmartReport> ReadAll()
    {
        var result = new List<StorageSmartReport>();
        foreach (var drive in FixedDrives.List(includeLinks: true))
        {
            var report = TryRead(drive.Number);
            if (report.Info is { Bus: StorageBusKind.Nvme } info && drive.TransferMode is { } link)
                report = report with { Info = info with { TransferMode = link } };
            if (report.Outcome != SmartProbeOutcome.NoDrive)
            {
                result.Add(report);
            }
        }

        return result;
    }

    public static StorageSmartReport TryRead(int index)
    {
        SafeFileHandle? handle = null;
        try
        {
            // Query metadata only. GENERIC_READ on a raw disk requires elevation unnecessarily.
            if (index < 0) return new(index, null, SmartProbeOutcome.NoDrive);
            handle = CreateFileW(@"\\.\PhysicalDrive" + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (handle.IsInvalid)
                return new(index, null, Marshal.GetLastWin32Error() == 5 ? SmartProbeOutcome.AccessDenied :
                    SmartProbeOutcome.NoDrive, "handle-invalid");

            byte[]? descriptor = QueryDeviceDescriptor(handle);
            if (descriptor is null)
            {
                return new StorageSmartReport(index, null, SmartProbeOutcome.Unsupported, "descriptor-query-failed");
            }

            var (productId, productRevision, serial, busType) = DecodeDeviceDescriptor(descriptor);
            var bus = MapBus(busType);

            if (bus == StorageBusKind.Usb || descriptor.Length > 10 && descriptor[10] != 0)
                return new StorageSmartReport(index, null, SmartProbeOutcome.Unsupported, "removable");

            NvmeHealthData nvme = new(SmartHealthKind.Unknown, null, null, null, null);
            var health = SmartHealthKind.Unknown;
            string? detail = null;
            SmartAttributeDto[] attributes = [];

            if (bus == StorageBusKind.Nvme)
            {
                // 健康日志失败重试一次（50 ms）：370 两轮取证连续失败而 11-19 成功，
                // 形态指向"盘空闲低电源状态下首次协议查询失败"的瞬态——只读查询，
                // 一次退避重试无副作用；重试仍失败才落 detail，下一轮取证可分辨。
                var log = QueryNvmeHealthLog(handle);
                if (log is null)
                {
                    System.Threading.Thread.Sleep(50);
                    log = QueryNvmeHealthLog(handle);
                }

                if (log is not { } healthLog)
                {
                    // 描述符成功而日志页失败（含重试）：与"整盘读不到"必须可区分（2026-11-20 取证发现）。
                    // 回退层（P-6 用户裁决）：Storage Management 栈的可靠性读数——健康/磨损/温度可读，
                    // 通电次数与主机读写量拿不到（粒度降级已接受）。
                    var fallback = ReliabilitySource.Read(index);
                    if (fallback is { } fb && fb.Health != SmartHealthKind.Unknown)
                    {
                        health = fb.Health;
                        nvme = nvme with
                        {
                            PercentageUsed = fb.Wear,
                            TemperatureCelsius = fb.TemperatureCelsius,
                        };
                        detail = "fallback=storage-reliability";
                        return new StorageSmartReport(index,
                            new StorageSmartInfo(index, productId, productRevision, bus, health,
                                nvme.PercentageUsed, nvme.TemperatureCelsius, nvme.PowerOnHours, nvme.HostWrittenBytes,
                                serial, nvme.HostReadBytes, nvme.PowerCycles,
                                nvme.UnsafeShutdowns, nvme.MediaErrors),
                            SmartProbeOutcome.Available, detail);
                    }

                    detail = "healthlog-query-failed";
                }
                else
                {
                    attributes = SmartAttributes.Nvme(healthLog);
                    nvme = DecodeNvmeHealth(healthLog);
                    health = nvme.Health;
                    if (health == SmartHealthKind.Unknown)
                    {
                        detail = "healthlog-decode-unknown";
                    }
                }
            }
            else if (QueryPredictFailure(handle, out var page) is { } predicted)
            {
                health = predicted ? SmartHealthKind.Bad : SmartHealthKind.Ok;
                if (busType is 3 or 11)
                {
                    attributes = SmartAttributes.Ata(page);
                    var raw = attributes.FirstOrDefault(a => a.Id == "C2")?.Value;
                    int? temp = raw.HasValue ? (int)(raw.Value & 255) : null;
                    nvme = nvme with {
                        TemperatureCelsius = temp is > 0 and < 125 ? temp : null,
                        PowerCycles = attributes.FirstOrDefault(a => a.Id == "0C")?.Value
                    };
                }
            }
            else
            {
                detail = "predict-failure-query-failed";
            }

            return new StorageSmartReport(index,
                new StorageSmartInfo(index, productId, productRevision, bus, health,
                    nvme.PercentageUsed, nvme.TemperatureCelsius, nvme.PowerOnHours, nvme.HostWrittenBytes,
                    serial, nvme.HostReadBytes, nvme.PowerCycles, nvme.UnsafeShutdowns, nvme.MediaErrors),
                SmartProbeOutcome.Available, detail) { Attributes = attributes };
        }
        catch (UnauthorizedAccessException)
        {
            // 非提权打开 \\.\PhysicalDriveN 的典型失败：界面按它给"需要管理员权限"的引导。
            return new StorageSmartReport(index, null, SmartProbeOutcome.AccessDenied, "handle-access-denied");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 任何一层 Win32 调用失败（不支持/超时/结构不符）都只让这块盘显示"未知"。
            // 兜到 Exception 而不是枚举子集：真实机器上的驱动返回值花样太多，
            // 漏一种类型就会把存储页整页拖崩——那比"少一行 SMART"严重得多。
            // 句柄都没开出来 = 更像"没有这块盘"；开出来了但读不动 = 驱动/协议不支持。
            _ = ex;
            var outcome = handle is null ? SmartProbeOutcome.NoDrive : SmartProbeOutcome.Unsupported;
            return new StorageSmartReport(index, null, outcome, "exception:" + ex.GetType().Name);
        }
        finally
        {
            handle?.Dispose();
        }
    }

    private static byte[]? QueryDeviceDescriptor(SafeFileHandle handle)
    {
        const int capacity = 1024;
        IntPtr buffer = Marshal.AllocHGlobal(capacity);
        try
        {
            // STORAGE_PROPERTY_QUERY { PropertyId, QueryType, AdditionalParameters[1] }
            var query = new byte[12];
            BitConverter.GetBytes(StorageDeviceProperty).CopyTo(query, 0);
            BitConverter.GetBytes(PropertyStandardQuery).CopyTo(query, 4);

            if (!DeviceIoControl(handle, IoctlStorageQueryProperty, query, query.Length,
                    buffer, capacity, out int returned, IntPtr.Zero) || returned is < 36 or > capacity)
            {
                return null;
            }

            var data = new byte[returned];
            Marshal.Copy(buffer, data, 0, returned);
            return data;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>解码 <c>STORAGE_DEVICE_DESCRIPTOR</c>（纯函数，可单测）。</summary>
    public static (string? ProductId, string? ProductRevision, string? SerialNumber, int BusType)
        DecodeDeviceDescriptor(byte[] data)
    {
        if (data.Length < 36)
        {
            return (null, null, null, 0);
        }

        int productIdOffset = BitConverter.ToInt32(data, 16);
        int productRevisionOffset = BitConverter.ToInt32(data, 20);
        // STORAGE_DEVICE_DESCRIPTOR 的布局（winioctl.h）：ProductIdOffset(16) /
        // ProductRevisionOffset(20) / SerialNumberOffset(24) / BusType(28)。
        int serialOffset = BitConverter.ToInt32(data, 24);
        int busType = BitConverter.ToInt32(data, 28);

        return (ReadAnsi(data, productIdOffset), ReadAnsi(data, productRevisionOffset),
                ReadAnsi(data, serialOffset), busType);
    }

    private static string? ReadAnsi(byte[] data, int offset)
    {
        if (offset <= 0 || offset >= data.Length)
        {
            return null;
        }

        int end = offset;
        while (end < data.Length && data[end] != 0)
        {
            end++;
        }

        return end > offset
            ? System.Text.Encoding.ASCII.GetString(data, offset, end - offset).Trim()
            : null;
    }

    private static StorageBusKind MapBus(int busType) => busType switch
    {
        0x11 => StorageBusKind.Nvme,   // BusTypeNvme
        0x0B => StorageBusKind.Sata,   // BusTypeSata
        0x07 => StorageBusKind.Usb,    // BusTypeUsb
        0 => StorageBusKind.Unknown,
        _ => StorageBusKind.Other,
    };

    /// <summary>取 NVMe 健康日志页（0x02）的原始负载；不支持/失败返回 <c>null</c>。</summary>
    public static byte[]? QueryNvmeHealthLog(SafeFileHandle handle) =>
        QueryNvmeLog(handle, StorageAdapterProtocolSpecificProperty) ?? QueryNvmeLog(handle, StorageDeviceProtocolSpecificProperty);

    private static byte[]? QueryNvmeLog(SafeFileHandle handle, int property)
    {
        // STORAGE_PROPERTY_QUERY + STORAGE_PROTOCOL_SPECIFIC_DATA（后者从 AdditionalParameters 偏移 8 开始）
        const int protocolDataLength = 512;
        var query = new byte[48 + protocolDataLength];
        BitConverter.GetBytes(property).CopyTo(query, 0);
        BitConverter.GetBytes(PropertyStandardQuery).CopyTo(query, 4);
        BitConverter.GetBytes(ProtocolTypeNvme).CopyTo(query, 8);
        BitConverter.GetBytes(NvmeDataTypeLogPage).CopyTo(query, 12);
        BitConverter.GetBytes((int)NvmeHealthLogPage).CopyTo(query, 16);
        BitConverter.GetBytes(40).CopyTo(query, 24);
        BitConverter.GetBytes(protocolDataLength).CopyTo(query, 28);

        const int capacity = 1024;
        IntPtr buffer = Marshal.AllocHGlobal(capacity);
        try
        {
            if (!DeviceIoControl(handle, IoctlStorageQueryProperty, query, query.Length,
                    buffer, capacity, out int returned, IntPtr.Zero) || returned < 48 || returned > capacity)
            {
                return null;
            }

            var data = new byte[returned];
            Marshal.Copy(buffer, data, 0, returned);

            // STORAGE_PROTOCOL_DATA_DESCRIPTOR: Version(0) Size(4) + STORAGE_PROTOCOL_SPECIFIC_DATA(8..)
            if (returned < 48 || BitConverter.ToInt32(data, 0) != 48 || BitConverter.ToInt32(data, 4) != 48) return null;
            int offset = BitConverter.ToInt32(data, 24);
            int length = BitConverter.ToInt32(data, 28);
            if (offset < 40 || offset > returned - 8 || length != protocolDataLength || length > returned - 8 - offset)
                return null;
            int start = 8 + offset;

            var payload = new byte[length];
            Array.Copy(data, start, payload, 0, length);
            // Several bridges acknowledge unsupported pages with an empty buffer.
            return payload.AsSpan().IndexOfAnyExcept((byte)0) < 0 ||
                payload.AsSpan().IndexOfAnyExcept((byte)255) < 0 ? null : payload;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>NVMe 健康日志的解码结果（0x02 页，NVMe 1.4 Figure 205）。</summary>
    /// <param name="TemperatureCelsius">复合温度（℃）；盘不上报（0 K）或字段缺失为 null。</param>
    /// <param name="PowerOnHours">通电时间（小时）；字段缺失为 null，0 是合法值（新盘）。</param>
    /// <param name="HostWrittenBytes">主机累计写入量（字节）；字段缺失为 null。</param>
    public sealed record NvmeHealthData(
        SmartHealthKind Health,
        int? PercentageUsed,
        double? TemperatureCelsius,
        long? PowerOnHours,
        long? HostWrittenBytes,
        long? HostReadBytes = null,
        long? PowerCycles = null,
        long? UnsafeShutdowns = null,
        long? MediaErrors = null);

    /// <summary>解码 NVMe 健康日志页（纯函数，可单测）。</summary>
    /// <remarks>
    /// 布局（NVMe 1.4 Figure 205）：byte0 严重警告位图、byte1–2 复合温度（开尔文）、
    /// byte3 可用备用块、byte4 备用块阈值、byte5 已用寿命百分比、
    /// 0x30 Data Units Written（16 字节小端）、0x80 Power On Hours（16 字节小端）。
    /// 严重警告非零即「警告」；温度/寿命/写入量只作辅助信息，不参与结论。
    /// <b>Data Unit = 512,000 字节（1000 × 512 B，NVMe 1.4 §4.3）</b>——不是 512 KiB 的
    /// 二进制口径，换算错一个数量级写入量就差 1000 倍（SDS R2 专钉这一条）。
    /// </remarks>
    public static NvmeHealthData DecodeNvmeHealth(byte[] log)
    {
        if (log is null || log.Length < 6)
        {
            return new NvmeHealthData(SmartHealthKind.Unknown, null, null, null, null);
        }

        byte criticalWarning = log[0];
        int used = log[5];
        // 0x04 可靠性降级 / 0x08 只读模式 / 0x10 易失备份失败 = 不可继续信任；其余位只算警告。
        const int fatalMask = 0x04 | 0x08 | 0x10;
        var health = criticalWarning == 0
            ? SmartHealthKind.Ok
            : ((criticalWarning & fatalMask) != 0 ? SmartHealthKind.Bad : SmartHealthKind.Warning);

        // 温度：开尔文 → 摄氏。0 = 盘不上报；>1000 K 视为解析噪声，不上屏。
        double? temperature = null;
        int kelvin = log[1] | (log[2] << 8);
        if (kelvin is > 0 and <= 1000)
        {
            temperature = kelvin - 273.15;
        }

        return new NvmeHealthData(health, used, temperature, Counter(0x80), Counter(0x30, 512_000),
            Counter(0x20, 512_000), Counter(0x70), Counter(0x90), Counter(0xA0));

        long? Counter(int offset, long scale = 1)
        {
            if (log.Length < offset + 16) return null;
            var raw = System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(log.AsSpan(offset, 16));
            return raw <= (UInt128)(long.MaxValue / scale) ? (long)raw * scale : null;
        }
    }

    private static bool? QueryPredictFailure(SafeFileHandle handle, out byte[] vendor)
    {
        vendor = [];
        const int capacity = 516;
        IntPtr buffer = Marshal.AllocHGlobal(capacity);
        try
        {
            if (!DeviceIoControlNoInput(handle, IoctlStoragePredictFailure, IntPtr.Zero, 0,
                    buffer, capacity, out int returned, IntPtr.Zero) || returned < capacity)
            {
                return null;
            }

            // STORAGE_PREDICT_FAILURE { DWORD PredictFailure; BYTE VendorSpecific[512]; }
            vendor = new byte[512];
            Marshal.Copy(buffer + 4, vendor, 0, vendor.Length);
            return Marshal.ReadInt32(buffer, 0) != 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint ioControlCode,
        byte[] inBuffer,
        int inBufferSize,
        IntPtr outBuffer,
        int outBufferSize,
        out int bytesReturned,
        IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "DeviceIoControl")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlNoInput(
        SafeFileHandle device,
        uint ioControlCode,
        IntPtr inBuffer,
        int inBufferSize,
        IntPtr outBuffer,
        int outBufferSize,
        out int bytesReturned,
        IntPtr overlapped);
}
