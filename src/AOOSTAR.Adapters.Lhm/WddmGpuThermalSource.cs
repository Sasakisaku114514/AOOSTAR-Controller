using AOOSTAR.Infrastructure.Gpu;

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

/// <summary>经 WDDM（D3DKMT）读显卡温度/功耗/风扇。任务管理器的 GPU 温度走的就是这条内核接口。</summary>
public sealed class WddmGpuThermalSource : IGpuThermalSource
{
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
            return GpuAdapterEnumerator.ReadPerformanceData()
                .Select(sample => Parse(sample.Name, sample.Data)).ToArray();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 内核查询失败（旧系统、驱动不支持、权限）都是"这台机器没有这条路"，不是崩溃理由。
            return [];
        }
    }

    private static GpuThermalSample Parse(string name, byte[] buffer)
    {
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
}
