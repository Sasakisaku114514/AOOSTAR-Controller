using System.Runtime.InteropServices;
using AOOSTAR.Application.Protocol;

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
    long DedicatedVideoMemoryBytes = 0);

/// <summary>
/// GPU 适配器枚举器（SDS #110）：D3DKMT 枚举全部适配器，DXGI 补软件标志与主显归属。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么两个枚举源配合</b>：<c>D3DKMTEnumAdapters2</c> 是无 COM 的平面 C API，
/// 给出<b>全部</b>适配器（含只有内核对象的虚拟适配器）与注册表名/驱动版本；
/// 但它没有"软件适配器"标志，也没有"主显"概念。<c>DXGI_ADAPTER_DESC1.Flags</c> 的
/// <c>DXGI_ADAPTER_FLAG_SOFTWARE</c> 是 WARP 等软件渲染器的<b>权威</b>判据（计划 §1 S4 的两个
/// 候选判据中选它：D3DKMT_ADAPTERINFO 没有可靠对应属性）；主显判据用"主监视器设备名
/// ↔ 适配器输出设备名"配对，不猜"第一个适配器就是主显"。两源按 LUID 配对。
/// </para>
/// <para>
/// <b>虚拟适配器判据（SDS #110 定稿）</b>：<c>HasSoftwareFlag</c> ∨ 适配器名含
/// <c>virtual</c>（OrdinalIgnoreCase）。后者是补丁：间接显示驱动（IDD，真机证据
/// <c>GameViewer Virtual Display Adapter</c>）是有真实内核驱动的适配器，不带 Software 标志，
/// 只有名称能把它认出来。判据放 <see cref="Map"/>（纯函数），可离线测试。
/// </para>
/// <para>
/// <b>失败语义</b>：枚举在任何一步失败都收敛为<b>空列表</b>（抛异常会把 IPC 线程打成 500）；
/// 调用方（LiveFacts）把空列表当作"本次不可用"，保留上一次的结果。单个适配器的
/// 名称/版本查询失败只降级该字段（版本 0 = 未知，SDS 已注明口径），不丢弃整块适配器。
/// </para>
/// </remarks>
public sealed class GpuAdapterEnumerator
{
    /// <summary>D3DKMT <c>KMTQAITYPE_ADAPTERREGISTRYINFO</c>（d3dkmthk.h 的枚举值）。</summary>
    private const int KMTQAITypeAdapterRegistryInfo = 8;

    /// <summary>D3DKMT <c>KMTQAITYPE_DRIVERVERSION</c>。</summary>
    private const int KMTQAITypeDriverVersion = 9;

    /// <summary>DXGI_ADAPTER_FLAG_SOFTWARE（dxgi.h）。</summary>
    private const uint DXGIAdapterFlagSoftware = 2;

    private const int MonitorDefaultToPrimary = 1;
    private static readonly int D3DKMTAdapterRegistryInfoBytes = sizeof(char) * 260 * 5;

    /// <summary>枚举全部适配器。任何失败收敛为空列表（见类型注释的失败语义）。</summary>
    public IReadOnlyList<GpuAdapterInfo> Enumerate()
    {
        try
        {
            return EnumerateCore();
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
    internal static IReadOnlyList<GpuAdapterInfo> Map(IReadOnlyList<RawGpuAdapter> raw)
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
                // 2026-12-03：显存总量来自 DXGI DedicatedVideoMemory（字节 → MB）。0 = 未知，不编造。
                MemoryTotalMb: adapter.DedicatedVideoMemoryBytes > 0
                    ? adapter.DedicatedVideoMemoryBytes / 1048576.0
                    : null));
        }

        return result;
    }

    private static IReadOnlyList<GpuAdapterInfo> EnumerateCore()
    {
        var kmt = EnumerateD3DKMT();
        if (kmt.Count == 0)
        {
            return Array.Empty<GpuAdapterInfo>();
        }

        var dxgiFacts = QueryDxgiFactsByLuid();
        var primaryLuid = QueryPrimaryLuid();

        var raw = new List<RawGpuAdapter>(kmt.Count);
        foreach (var adapter in kmt)
        {
            var hasFact = dxgiFacts.TryGetValue(adapter.Luid, out var fact);
            raw.Add(new RawGpuAdapter(
                adapter.Name,
                adapter.DriverVersion,
                adapter.Luid,
                hasFact && fact.IsSoftware,
                adapter.Luid == primaryLuid,
                hasFact ? fact.DedicatedBytes : 0));
        }

        return Map(raw);
    }

    // ── D3DKMT（gdi32，平面 API）：枚举 + 名称 + 驱动版本 ─────────────────────────────

    private sealed record KmtAdapter(string Name, int DriverVersion, long Luid);

    private static List<KmtAdapter> EnumerateD3DKMT()
    {
        // 第一次调用只取数量（pAdapters 为空），第二次带缓冲取全量——文档化的两段式。
        var count = new D3DKMT_ENUMADAPTERS2 { NumAdapters = 0, pAdapters = IntPtr.Zero };
        if (D3DKMTEnumAdapters2(ref count) < 0 || count.NumAdapters == 0)
        {
            return [];
        }

        var infos = new D3DKMT_ADAPTERINFO[count.NumAdapters];
        var size = Marshal.SizeOf<D3DKMT_ADAPTERINFO>();
        var buffer = Marshal.AllocHGlobal(size * infos.Length);
        try
        {
            var request = new D3DKMT_ENUMADAPTERS2
            {
                NumAdapters = (uint)infos.Length,
                pAdapters = buffer,
            };

            if (D3DKMTEnumAdapters2(ref request) < 0)
            {
                return [];
            }

            var result = new List<KmtAdapter>(infos.Length);
            for (var i = 0; i < infos.Length; i++)
            {
                var info = Marshal.PtrToStructure<D3DKMT_ADAPTERINFO>(buffer + size * i);
                try
                {
                    result.Add(new KmtAdapter(
                        QueryAdapterName(info.hAdapter, out var name) ? name : string.Empty,
                        QueryDriverVersion(info.hAdapter),
                        ToLuidKey(info.AdapterLuid.LowPart, info.AdapterLuid.HighPart)));
                }
                finally
                {
                    // 枚举返回的 hAdapter 是借出的内核句柄，用完必须归还——每 10 s 一次的
                    // 刷新若泄漏句柄，长时运行的服务会把手柄表慢慢吃穿。
                    var close = new D3DKMT_CLOSEADAPTER { hAdapter = info.hAdapter };
                    D3DKMTCloseAdapter(ref close);
                }
            }

            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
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

    /// <summary>DXGI 适配器的 (LUID → Software 标志 + DedicatedVideoMemory) 映射；DXGI 不可用时为空。</summary>
    private static Dictionary<long, (bool IsSoftware, long DedicatedBytes)> QueryDxgiFactsByLuid()
    {
        var result = new Dictionary<long, (bool IsSoftware, long DedicatedBytes)>();

        // 每次枚举都新建工厂：DXGI 工厂不观察适配器热插拔，重建是唯一可靠的刷新方式
        // （eGPU 插拔场景 U6 依赖这一点）。
        var iid = typeof(IDXGIFactory1).GUID;
        var hr = CreateDXGIFactory1(in iid, out var factoryPtr);
        if (hr < 0 || factoryPtr == IntPtr.Zero)
        {
            return result;
        }

        try
        {
            var factory = (IDXGIFactory1)Marshal.GetObjectForIUnknown(factoryPtr);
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
                            ((desc.Flags & DXGIAdapterFlagSoftware) != 0, (long)desc.DedicatedVideoMemory.ToUInt64());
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

        try
        {
            var factory = (IDXGIFactory1)Marshal.GetObjectForIUnknown(factoryPtr);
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
    [Guid("770AAE78-F26F-4DBA-A829-E25E7A8396F3")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        // IDXGIObject
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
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
    [Guid("290462F0-781D-464B-B2AF-E104D9F6BA07")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        // IDXGIObject
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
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
    [Guid("AE02EEB4-6E5C-49B2-9C31-0B7D0B0A6E26")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIOutput
    {
        // IDXGIOutput
        [PreserveSig] int GetDesc(out DXGI_OUTPUT_DESC desc);
        [PreserveSig] int GetDisplayModeList();
        [PreserveSig] int FindClosestMatchingMode();
        [PreserveSig] int WaitForVBlank();
        [PreserveSig] int TakeOwnership();
        [PreserveSig] int ReleaseOwnership();
        [PreserveSig] int GetDisplaySurfaceData();
        [PreserveSig] int QueryResourceResidency();
    }
}
