using System.Runtime.InteropServices;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;

namespace AOOSTAR.Infrastructure.Gpu;

/// <summary>
/// 一块适配器的<b>原始枚举事实</b>（interop 层产出，尚未做"虚拟"分类）。
/// </summary>
/// <param name="Name">适配器名（D3DKMT 注册表名优先，回退 DXGI 描述）。</param>
/// <param name="DriverVersion">WDDM/驱动模型版本号（D3DKMT <c>KMTQAITYPE_DRIVERVERSION</c>）；查询失败为 0。</param>
/// <param name="Luid">适配器 LUID（D3DKMT 与 DXGI 两个枚举源的配对键）。</param>
/// <param name="HasSoftwareFlag">DXGI <c>DXGI_ADAPTER_FLAG_SOFTWARE</c> 是否置位（WARP 等软件渲染器）。</param>
/// <param name="IsPrimary">是否拥有主显示器输出（主监视器的 <c>\.\DISPLAYn</c> 所在的适配器）。</param>
internal readonly record struct RawGpuAdapter(
    string Name,
    int DriverVersion,
    long Luid,
    bool HasSoftwareFlag,
    bool IsPrimary,
    // 2026-12-03：DXGI DedicatedVideoMemory（字节）。0 = 取不到（虚拟/软件适配器）。
    long DedicatedVideoMemoryBytes = 0,
    string? PciId = null);

/// <summary>GPU 适配器枚举器：D3DKMT 枚举全部适配器，DXGI 补软件标志与主显归属。</summary>
public sealed class GpuAdapterEnumerator
{
    /// <summary>D3DKMT <c>KMTQAITYPE_ADAPTERREGISTRYINFO</c>（d3dkmthk.h 的枚举值）。</summary>
    private const int KMTQAITypeAdapterRegistryInfo = 8;

    /// <summary>D3DKMT <c>KMTQAITYPE_DRIVERVERSION</c>。</summary>
    private const int KMTQAITypeDriverVersion = 13;

    /// <summary>DXGI_ADAPTER_FLAG_SOFTWARE（dxgi.h）。</summary>
    private const uint DXGIAdapterFlagSoftware = 2;

    private const int MonitorDefaultToPrimary = 1;
    private const int D3DKMTAdapterRegistryInfoBytes = sizeof(char) * 260 * 4;

    /// <summary>枚举全部适配器。任何失败收敛为空列表（见类型注释的失败语义）。</summary>
    public IReadOnlyList<GpuAdapterInfo> Enumerate(string? detectedCpu = null)
    {
        try
        {
            return EnumerateCore(detectedCpu);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：适配器枚举是"环境事实"的采集，任何一个 interop 环节失败（驱动不认识
            // 某个查询、DXGI 不可用）都不该把调用方打挂；空列表 = "这一轮没枚举到"。
            return Array.Empty<GpuAdapterInfo>();
        }
    }

    /// <summary>
    /// 把原始事实分类成协议形状（<b>纯函数</b>，虚拟判据在这里，可离线测试）。
    /// </summary>
    internal static IReadOnlyList<GpuAdapterInfo> Map(IReadOnlyList<RawGpuAdapter> raw, string? detectedCpu = null)
    {
        var result = new List<GpuAdapterInfo>(raw.Count);
        foreach (var adapter in raw)
        {
            // "virtual" 名称兜底的原因见类型注释：IDD 虚拟适配器不带 DXGI Software 标志。
            var isVirtual = adapter.HasSoftwareFlag ||
                adapter.Name.Contains("virtual", StringComparison.OrdinalIgnoreCase);

            result.Add(new GpuAdapterInfo(
                adapter.Name,
                adapter.DriverVersion,
                adapter.IsPrimary,
                isVirtual,
                IsIntegrated: !isVirtual && IntegratedGraphics.IsIntegratedGpu(adapter.Name, detectedCpu),
                // 2026-12-03：显存总量来自 DXGI DedicatedVideoMemory（字节 → MB）。0 = 未知，不编造。
                MemoryTotalMb: adapter.DedicatedVideoMemoryBytes > 0
                    ? adapter.DedicatedVideoMemoryBytes / 1048576.0
                    : null,
                PciId: isVirtual ? null : adapter.PciId));
        }

        return result;
    }

    private static IReadOnlyList<GpuAdapterInfo> EnumerateCore(string? detectedCpu)
    {
        var kmt = new List<KmtAdapter>();
        VisitAdapters((handle, luid, name) =>
        {
            // D3DKMT_ADAPTERTYPE 的软件、间接显示、半虚拟化与纯计算标志。
            const uint nonPhysical = (1u << 2) | (1u << 6) | (1u << 7) | (1u << 11);
            var type = new byte[sizeof(uint)];
            if (QueryAdapterInfo(handle, 15, type) && (BitConverter.ToUInt32(type) & nonPhysical) != 0) return;
            kmt.Add(new(name, QueryDriverVersion(handle), luid, QueryPciId(handle)));
        });
        if (kmt.Count == 0)
        {
            return Array.Empty<GpuAdapterInfo>();
        }

        var dxgiFacts = QueryDxgiFactsByLuid();
        var primaryLuid = QueryPrimaryLuid();

        var raw = new List<RawGpuAdapter>(kmt.Count);
        foreach (var adapter in kmt.DistinctBy(a => a.Luid))
        {
            var hasFact = dxgiFacts.TryGetValue(adapter.Luid, out var fact);
            var name = string.IsNullOrWhiteSpace(adapter.Name) ? fact.Description : adapter.Name;
            if (string.IsNullOrWhiteSpace(name)) continue;
            raw.Add(new RawGpuAdapter(
                name,
                adapter.DriverVersion,
                adapter.Luid,
                hasFact && fact.IsSoftware,
                adapter.Luid == primaryLuid,
                hasFact ? fact.DedicatedBytes : 0,
                adapter.PciId ?? fact.PciId));
        }

        return Map(raw, detectedCpu);
    }

    // ── D3DKMT（gdi32，平面 API）：枚举 + 名称 + 驱动版本 ─────────────────────────────

    private sealed record KmtAdapter(string Name, int DriverVersion, long Luid, string? PciId);

    private static string? FormatPciId(uint vendor, uint device) =>
        vendor is > 0 and < 0xffff && device is > 0 and < 0xffff ? $"{vendor:X4}:{device:X4}" : null;

    private static string? QueryPciId(uint handle)
    {
        // D3DKMT_QUERY_DEVICE_IDS，首个 DWORD 是物理适配器索引。
        var count = new byte[sizeof(uint)];
        var ids = new byte[7 * sizeof(uint)];
        if (!QueryAdapterInfo(handle, 30, count) || BitConverter.ToUInt32(count) != 1 ||
            !QueryAdapterInfo(handle, 31, ids)) return null;
        return FormatPciId(BitConverter.ToUInt32(ids, 4), BitConverter.ToUInt32(ids, 8));
    }

    public static IReadOnlyList<(string Name, byte[] Data)> ReadPerformanceData()
    {
        var samples = new List<(string, byte[])>();
        VisitAdapters((handle, _, name) =>
        {
            if (name.Length == 0) return;
            var data = new byte[64];
            if (QueryAdapterInfo(handle, 62, data)) samples.Add((name, data));
        });
        return samples;
    }

    private static void VisitAdapters(Action<uint, long, string> visit)
    {
        var request = new D3DKMT_ENUMADAPTERS2();
        if (D3DKMTEnumAdapters2(ref request) < 0 || request.NumAdapters is 0 or > 256) return;

        // 第一次调用可能返回容量。只处理第二次实际返回的句柄，读完即释放。
        var infos = new D3DKMT_ADAPTERINFO[request.NumAdapters];
        var pinned = GCHandle.Alloc(infos, GCHandleType.Pinned);
        try
        {
            request.pAdapters = pinned.AddrOfPinnedObject();
            if (D3DKMTEnumAdapters2(ref request) < 0) return;
            for (var i = 0; i < Math.Min(request.NumAdapters, infos.Length); i++)
            {
                var info = infos[i];
                if (info.hAdapter == 0) continue;
                QueryAdapterName(info.hAdapter, out var name);
                visit(info.hAdapter, ToLuidKey(info.AdapterLuid.LowPart, info.AdapterLuid.HighPart), name.Trim());
            }
        }
        finally
        {
            pinned.Free();
            foreach (var info in infos)
            {
                if (info.hAdapter == 0) continue;
                var close = new D3DKMT_CLOSEADAPTER { hAdapter = info.hAdapter };
                D3DKMTCloseAdapter(ref close);
            }
        }
    }

    private static bool QueryAdapterName(uint hAdapter, out string name)
    {
        name = string.Empty;
        var buffer = new byte[D3DKMTAdapterRegistryInfoBytes];
        if (!QueryAdapterInfo(hAdapter, KMTQAITypeAdapterRegistryInfo, buffer))
        {
            return false;
        }

        // 结构首字段是 AdapterString[260]：取前 260 个 WCHAR，截到第一个 '\0'。
        var text = System.Text.Encoding.Unicode.GetString(buffer, 0, 260 * 2);
        var nul = text.IndexOf('\0');
        name = nul < 0 ? text : text[..nul];
        return name.Length > 0;
    }

    private static int QueryDriverVersion(uint hAdapter)
    {
        var buffer = new byte[4];
        return QueryAdapterInfo(hAdapter, KMTQAITypeDriverVersion, buffer)
            ? (int)BitConverter.ToUInt32(buffer)
            : 0;
    }

    private static bool QueryAdapterInfo(uint hAdapter, int type, byte[] buffer)
    {
        var pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            var request = new D3DKMT_QUERYADAPTERINFO
            {
                hAdapter = hAdapter,
                Type = type,
                pPrivateDriverData = pinned.AddrOfPinnedObject(),
                PrivateDriverDataSize = (uint)buffer.Length,
            };

            return D3DKMTQueryAdapterInfo(ref request) >= 0;
        }
        finally
        {
            pinned.Free();
        }
    }

    // ── DXGI（dxgi.dll，COM）：软件标志 + 主显 LUID ─────────────────────────────────────

    private readonly record struct DxgiFacts(bool IsSoftware, long DedicatedBytes, string Description, string? PciId);

    private static Dictionary<long, DxgiFacts> QueryDxgiFactsByLuid()
    {
        var result = new Dictionary<long, DxgiFacts>();

        // 每次枚举都新建工厂：DXGI 工厂不观察适配器热插拔，重建是唯一可靠的刷新方式
        // （eGPU 插拔场景 U6 依赖这一点）。
        var iid = typeof(IDXGIFactory1).GUID;
        var hr = CreateDXGIFactory1(in iid, out var factoryPtr);
        if (hr < 0 || factoryPtr == IntPtr.Zero)
        {
            return result;
        }

        IDXGIFactory1? factory = null;
        try
        {
            factory = (IDXGIFactory1)Marshal.GetObjectForIUnknown(factoryPtr);
            for (var index = 0u; ; index++)
            {
                if (factory.EnumAdapters1(index, out var adapter) < 0)
                {
                    break;
                }

                try
                {
                    if (adapter.GetDesc1(out var desc) >= 0)
                    {
                        result[ToLuidKey(desc.AdapterLuid.LowPart, desc.AdapterLuid.HighPart)] =
                            new((desc.Flags & DXGIAdapterFlagSoftware) != 0, (long)desc.DedicatedVideoMemory.ToUInt64(),
                                desc.Description, FormatPciId(desc.VendorId, desc.DeviceId));
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(adapter);
                }
            }
        }
        finally
        {
            if (factory is not null) Marshal.ReleaseComObject(factory);
            Marshal.Release(factoryPtr);
        }

        return result;
    }

    /// <summary>
    /// 主显示器所在适配器的 LUID；取不到（无桌面/无监视器）返回 <c>null</c>——
    /// 此时全部适配器如实报告 <c>IsPrimary=false</c>，不猜"第一个就是主显"。
    /// </summary>
    private static long? QueryPrimaryLuid()
    {
        var monitor = MonitorFromPoint(default, MonitorDefaultToPrimary);
        if (monitor == IntPtr.Zero)
        {
            return null;
        }

        var info = MONITORINFOEXW.Create();
        if (!GetMonitorInfoW(monitor, ref info))
        {
            return null;
        }

        var iid = typeof(IDXGIFactory1).GUID;
        var hr = CreateDXGIFactory1(in iid, out var factoryPtr);
        if (hr < 0 || factoryPtr == IntPtr.Zero)
        {
            return null;
        }

        IDXGIFactory1? factory = null;
        try
        {
            factory = (IDXGIFactory1)Marshal.GetObjectForIUnknown(factoryPtr);
            for (var index = 0u; ; index++)
            {
                if (factory.EnumAdapters1(index, out var adapter) < 0)
                {
                    break;
                }

                try
                {
                    for (var output = 0u; ; output++)
                    {
                        if (adapter.EnumOutputs(output, out var dxgiOutput) < 0)
                        {
                            break;
                        }

                        try
                        {
                            if (dxgiOutput.GetDesc(out var desc) >= 0 &&
                                string.Equals(desc.DeviceName, info.szDevice, StringComparison.OrdinalIgnoreCase))
                            {
                                if (adapter.GetDesc1(out var adapterDesc) >= 0)
                                {
                                    return ToLuidKey(adapterDesc.AdapterLuid.LowPart, adapterDesc.AdapterLuid.HighPart);
                                }
                            }
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(dxgiOutput);
                        }
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(adapter);
                }
            }
        }
        finally
        {
            if (factory is not null) Marshal.ReleaseComObject(factory);
            Marshal.Release(factoryPtr);
        }

        return null;
    }

    private static long ToLuidKey(uint lowPart, int highPart) => ((long)highPart << 32) | lowPart;

    // ── interop 声明 ────────────────────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_ADAPTERINFO
    {
        public uint hAdapter;
        public LUID AdapterLuid;
        public uint NumOfSources;
        public int bPreciseMultimediaSupport;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_ENUMADAPTERS2
    {
        public uint NumAdapters;
        public IntPtr pAdapters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_QUERYADAPTERINFO
    {
        public uint hAdapter;
        public int Type;
        public IntPtr pPrivateDriverData;
        public uint PrivateDriverDataSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;

        public static MONITORINFOEXW Create() => new() { cbSize = (uint)Marshal.SizeOf<MONITORINFOEXW>() };
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;

        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public LUID AdapterLuid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_OUTPUT_DESC
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;

        public RECT DesktopCoordinates;
        public int AttachedToDesktop;
        public int Rotation;
        public IntPtr MonitorHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTEnumAdapters2(ref D3DKMT_ENUMADAPTERS2 adapters);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTQueryAdapterInfo(ref D3DKMT_QUERYADAPTERINFO request);

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_CLOSEADAPTER
    {
        public uint hAdapter;
    }

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTCloseAdapter(ref D3DKMT_CLOSEADAPTER adapter);

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(in Guid iid, out IntPtr factory);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT point, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFOEXW info);

    /// <summary>占位签名只要 vtable 槽位数正确（这些槽位不被调用）。</summary>
    [ComImport]
    [Guid("770AAE78-F26F-4DBA-A829-253C83D1B387")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        // IDXGIObject
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
        [PreserveSig] int GetParent(ref Guid iid, out IntPtr parent);

        // IDXGIFactory
        [PreserveSig] int EnumAdapters(uint index, out IntPtr adapter);
        [PreserveSig] int MakeWindowAssociation(IntPtr window, uint flags);
        [PreserveSig] int GetWindowAssociation(out IntPtr window);
        [PreserveSig] int CreateSwapChain(IntPtr device, IntPtr desc, out IntPtr swapChain);
        [PreserveSig] int CreateSoftwareAdapter(ref Guid iid, out IntPtr swAdapter);

        // IDXGIFactory1
        [PreserveSig] int EnumAdapters1(uint index, [MarshalAs(UnmanagedType.Interface)] out IDXGIAdapter1 adapter);
        [PreserveSig] int IsCurrent();
    }

    [ComImport]
    [Guid("29038F61-3839-4626-91FD-086879011A05")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        // IDXGIObject
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
        [PreserveSig] int GetParent(ref Guid iid, out IntPtr parent);

        // IDXGIAdapter
        [PreserveSig] int EnumOutputs(uint index, [MarshalAs(UnmanagedType.Interface)] out IDXGIOutput output);
        [PreserveSig] int GetDesc(IntPtr desc);
        [PreserveSig] int CheckInterfaceSupport(ref Guid iid, out long umdVersion);

        // IDXGIAdapter1
        [PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 desc);
    }

    [ComImport]
    [Guid("AE02EEDB-C735-4690-8D52-5A8DC20213AA")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIOutput
    {
        // IDXGIObject
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
        [PreserveSig] int GetParent(ref Guid iid, out IntPtr parent);
        [PreserveSig] int GetDesc(out DXGI_OUTPUT_DESC desc);
    }
}
