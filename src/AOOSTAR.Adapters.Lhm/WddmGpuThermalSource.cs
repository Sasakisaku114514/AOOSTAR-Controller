using System.Runtime.InteropServices;

namespace AOOSTAR.Adapters.Lhm;

/// <summary>一张显卡的"系统层"热数据（来自 WDDM，不经过厂商 SDK）。</summary>
/// <param name="Name">适配器型号（<c>DXGK_ADAPTER_REGISTRYINFO.AdapterString</c>，与 LHM 的硬件名同源）。</param>
/// <param name="TemperatureC">主温度传感器读数（℃）；驱动不提供时为 <c>null</c>。</param>
/// <param name="PowerPercent">功耗占额定的百分比（0–100）；驱动不提供时为 <c>null</c>。</param>
/// <param name="FanRpm">主风扇转速；驱动不提供时为 <c>null</c>。</param>
public readonly record struct GpuThermalSample(
    string Name,
    double? TemperatureC,
    double? PowerPercent,
    uint? FanRpm,
    // 2026-12-03：显存频率（MHz，来自 ADAPTERPERFDATA MemoryFrequency@8，原始单位 Hz）。
    // 0/读不到 → null，不编造。
    double? MemoryFrequencyMhz = null,
    // 2026-12-03：核心/图形频率（MHz）。仅 NVIDIA NVML 提供；A 卡无来源 → null。
    double? CoreClockMhz = null);

/// <summary>系统层显卡热数据来源（可替换，便于单测与未来换实现）。</summary>
public interface IGpuThermalSource
{
    /// <summary>读一次全部适配器。<b>绝不抛异常</b>：没有数据是正常形态，返回空列表。</summary>
    IReadOnlyList<GpuThermalSample> Read();
}

/// <summary>
/// 经 WDDM（D3DKMT）读显卡温度/功耗/风扇。任务管理器的 GPU 温度走的就是这条内核接口。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不用 ADL / ADLX</b>（370 实测）：<c>atiadlxx.dll</c> 能枚举 10 个适配器，但
/// Overdrive5/6 的温度、功耗、风扇接口在这台机器上对两张 AMD 卡一律返回"不支持"；
/// OD 接口本来就是超频通道，移动/核显上常年关闭。ADLX 是 COM 接口，没有 C 导出，
/// 从 C# 调用要手写 vtable 且随驱动版本漂移，作为产品依赖太重。
/// </para>
/// <para>
/// <b>为什么不用 LHM</b>：LHM 0.9.6 对这两张卡不产出 Temperature/Power（它内部也是 ADL）。
/// 这是"这条通道在 LHM 里没接上"，不等于系统不可读——本类补的就是这个缺口。
/// </para>
/// <para>
/// <b>为什么不用 ACPI 热区 / WMI</b>：<c>MSAcpi_ThermalZoneTemperature</c> 在 370 上返回空集
/// （该机型不向 ACPI 暴露 GPU 热区）；WMI 的 <c>Win32_VideoController</c> 也没有温度字段。
/// </para>
/// <para>
/// <b>接口细节（370 实测确定，不要凭头文件猜）</b>：
/// <list type="bullet">
/// <item><c>KMTQAITYPE_ADAPTERREGISTRYINFO</c> = 8，缓冲区必须<b>正好 2080 字节</b>
///   （4 个 260 WCHAR 字段）；传 2600/1560/1040 都回 <c>0xC000000D</c>。
///   第 0 个字段是 <c>AdapterString</c>，即显卡型号（"AMD Radeon RX 7600M"）。</item>
/// <item><c>KMTQAITYPE_ADAPTERPERFDATA</c> = 62，缓冲区必须<b>正好 64 字节</b>。
///   结构是 <c>D3DKMT_ADAPTER_PERFDATA</c>（比公开文档的 DXGK 版本多一个前导 <c>hAdapter</c>）：
///   hAdapter@0、MemoryFrequency@8、…、PCIEBandwidth@40、FanRPM@48、Power@52、Temperature@56、
///   PowerStateOverride@60。Temperature 单位 0.1 ℃，Power 单位 0.1 %。</item>
/// <item>读数可能全 0（虚拟适配器/驱动不填）：0 视为"没有传感器"，不产出。</item>
/// </list>
/// </para>
/// <para>
/// <b>节流</b>：采样是 1 Hz，这里再按 1 s 缓存一次——同一拍里 UI 的多次 sense.read 不会重复打内核。
/// </para>
/// </remarks>
public sealed class WddmGpuThermalSource : IGpuThermalSource
{
    private const int QueryTypeAdapterRegistryInfo = 8;
    private const int QueryTypeAdapterPerfData = 62;
    private const int RegistryInfoSize = 2080; // 4 × 260 WCHAR，多一字节都回 0xC000000D
    private const int PerfDataSize = 64;       // D3DKMT_ADAPTER_PERFDATA（含 hAdapter）
    private const int MaxAdapters = 32;
    private const int NameChars = 260;
    private const int TemperatureOffset = 56;
    private const int PowerOffset = 52;
    private const int FanOffset = 48;
    private const int MemoryFrequencyOffset = 8; // 单位 Hz（2026-12-03 204 实测：780M 1.0/2.8 GHz）

    private readonly TimeSpan _cacheFor;
    private readonly object _gate = new();
    private IReadOnlyList<GpuThermalSample> _cached = [];
    private long _cachedAt = long.MinValue / 2;

    /// <summary>构造。</summary>
    /// <param name="cacheFor">缓存时长；<c>null</c> 用 1 秒。</param>
    public WddmGpuThermalSource(TimeSpan? cacheFor = null)
    {
        _cacheFor = cacheFor ?? TimeSpan.FromSeconds(1);
    }

    /// <inheritdoc />
    public IReadOnlyList<GpuThermalSample> Read()
    {
        lock (_gate)
        {
            long now = Environment.TickCount64;
            if (now - _cachedAt < _cacheFor.TotalMilliseconds)
            {
                return _cached;
            }

            _cached = ReadCore();
            _cachedAt = now;
            return _cached;
        }
    }

    private static IReadOnlyList<GpuThermalSample> ReadCore()
    {
        try
        {
            var count = new D3DKMT_ENUMADAPTERS2 { NumAdapters = 0, pAdapters = IntPtr.Zero };
            if (D3DKMTEnumAdapters2(ref count) < 0 || count.NumAdapters == 0)
            {
                return [];
            }

            int stride = Marshal.SizeOf<D3DKMT_ADAPTERINFO>();
            int take = (int)Math.Min(count.NumAdapters, MaxAdapters);
            IntPtr buffer = Marshal.AllocHGlobal(stride * take);
            try
            {
                var request = new D3DKMT_ENUMADAPTERS2 { NumAdapters = (uint)take, pAdapters = buffer };
                if (D3DKMTEnumAdapters2(ref request) < 0)
                {
                    return [];
                }

                var samples = new List<GpuThermalSample>(take);
                for (int i = 0; i < take; i++)
                {
                    var info = Marshal.PtrToStructure<D3DKMT_ADAPTERINFO>(buffer + (stride * i));
                    if (info.hAdapter == 0)
                    {
                        continue;
                    }

                    string name = QueryName(info.hAdapter);
                    if (name.Length == 0)
                    {
                        // 虚拟/软件适配器没有型号字符串：它们的温度对用户没有意义。
                        continue;
                    }

                    var sample = QueryPerf(info.hAdapter, name);
                    if (sample is { } value)
                    {
                        samples.Add(value);
                    }
                }

                return samples;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 内核查询失败（旧系统、驱动不支持、权限）都是"这台机器没有这条路"，不是崩溃理由。
            return [];
        }
    }

    private static string QueryName(uint hAdapter)
    {
        var buffer = new byte[RegistryInfoSize];
        if (Query(hAdapter, QueryTypeAdapterRegistryInfo, buffer) < 0)
        {
            return string.Empty;
        }

        string text = System.Text.Encoding.Unicode.GetString(buffer, 0, NameChars * 2);
        int nul = text.IndexOf('\0');
        return (nul < 0 ? text : text[..nul]).Trim();
    }

    private static GpuThermalSample? QueryPerf(uint hAdapter, string name)
    {
        var buffer = new byte[PerfDataSize];
        if (Query(hAdapter, QueryTypeAdapterPerfData, buffer) < 0)
        {
            return null;
        }

        uint fan = BitConverter.ToUInt32(buffer, FanOffset);
        uint power = BitConverter.ToUInt32(buffer, PowerOffset);
        uint temperature = BitConverter.ToUInt32(buffer, TemperatureOffset);
        uint memFreqHz = BitConverter.ToUInt32(buffer, MemoryFrequencyOffset);

        // 0 = 驱动没填（虚拟适配器、或该卡不支持），不是"0 ℃"。
        double? tempC = temperature is > 0 and < 1500 ? temperature / 10.0 : null;
        double? powerPercent = power is > 0 and <= 1000 ? power / 10.0 : null;
        uint? fanRpm = fan > 0 ? fan : null;
        // 显存频率：Hz → MHz；上限 4 GHz（uint 内）防脏值，0 = 缺席。
        double? memMhz = memFreqHz is > 0 and < 4_000_000_000u ? memFreqHz / 1_000_000.0 : null;

        return new GpuThermalSample(name, tempC, powerPercent, fanRpm, memMhz);
    }

    private static int Query(uint hAdapter, int type, byte[] buffer)
    {
        GCHandle pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            var request = new D3DKMT_QUERYADAPTERINFO
            {
                hAdapter = hAdapter,
                Type = type,
                pPrivateDriverData = pinned.AddrOfPinnedObject(),
                PrivateDriverDataSize = (uint)buffer.Length,
            };
            return D3DKMTQueryAdapterInfo(ref request);
        }
        finally
        {
            pinned.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_ADAPTERINFO
    {
        public uint hAdapter;
        public Luid AdapterLuid;
        public uint NumOfSources;
        public int PrecisePresentRegionsPreferred;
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

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTEnumAdapters2(ref D3DKMT_ENUMADAPTERS2 adapters);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTQueryAdapterInfo(ref D3DKMT_QUERYADAPTERINFO request);
}
