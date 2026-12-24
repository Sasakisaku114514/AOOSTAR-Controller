using System.Runtime.InteropServices;
using System.Text;

namespace AOOSTAR.Adapters.Lhm;

/// <summary>
/// WDDM 热数据 + NVIDIA NVML 时钟（核心/显存频率）的组合源。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是"组合"而不是新接口</b>：温度/功耗/风扇仍走 <see cref="WddmGpuThermalSource"/>
/// （D3DKMT），NVML 只补时钟。UI 侧只认 <see cref="IGpuThermalSource"/> 这一层，
/// 组合后签名不变，<see cref="SensorMap"/> 的调用点也不用改。
/// </para>
/// <para>
/// <b>为什么用 NVML</b>：204 实测（RTX 3060，USB4 eGPU）<c>nvml.dll</c> 在 System32、驱动自带，
/// <c>nvmlDeviceGetClockInfo(GFX=0)</c>=210 MHz、<c>(MEM=2)</c>=7501 MHz，与 <c>nvidia-smi</c> 完全一致。
/// 它不需要分发额外 DLL；而 ADLX（A 卡）没有 C 导出、核显 D3DKMT node 报 0xC000000D，均不可用。
/// </para>
/// <para>
/// <b>失败形态</b>：没有 N 卡 / 没有 nvml.dll 时 <c>Init</c> 失败，返回空字典，样本原样透传
/// （核心频率为 null，UI 不渲染该行）。不抛异常、不影响温度/功耗。
/// </para>
/// </remarks>
public sealed class NvmlGpuThermalSource : IGpuThermalSource
{
    private const int NvmlClockGraphics = 0;
    private const int NvmlClockMem = 2;
    private const int NvmlSuccess = 0;
    private const int MaxNameChars = 96;

    private readonly IGpuThermalSource _wddm;
    private readonly object _gate = new();

    private Dictionary<string, (double? CoreMhz, double? MemMhz)> _clocks = new(StringComparer.Ordinal);
    private string? _adapterSet;
    internal Func<Dictionary<string, (double? CoreMhz, double? MemMhz)>> Fetch { get; init; } = Build;
    private long _cachedAt = long.MinValue / 2;
    private readonly long _cacheMs;

    /// <summary>构造。</summary>
    /// <param name="wddm">WDDM 基础源；<c>null</c> 用默认实现。</param>
    /// <param name="cacheFor">时钟缓存时长；<c>null</c> 用 1 秒（与 WDDM 源同拍）。</param>
    public NvmlGpuThermalSource(IGpuThermalSource? wddm = null, TimeSpan? cacheFor = null)
    {
        _wddm = wddm ?? new WddmGpuThermalSource();
        _cacheMs = (long)(cacheFor ?? TimeSpan.FromSeconds(1)).TotalMilliseconds;
    }

    /// <inheritdoc />
    public IReadOnlyList<GpuThermalSample> Read()
    {
        var samples = _wddm.Read();
        var nvidia = samples.Where(s => s.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
            .Select(s => Normalize(s.Name)).Order(StringComparer.Ordinal).ToArray();
        if (nvidia.Length == 0)
        {
            lock (_gate) _adapterSet = null;
            return samples;
        }

        var clocks = ReadClocks(string.Join('|', nvidia));
        if (clocks.Count == 0)
        {
            return samples;
        }

        var merged = new List<GpuThermalSample>(samples.Count);
        foreach (var sample in samples)
        {
            var key = Normalize(sample.Name);
            if (key.Length > 0 && nvidia.Count(k => k == key) == 1 && clocks.TryGetValue(key, out var clock))
            {
                merged.Add(sample with
                {
                    CoreClockMhz = clock.CoreMhz,
                    // NVML 的显存时钟是厂商口径（3060 实测 7501 MHz，与 nvidia-smi 一致），
                    // 优先于 D3DKMT 的 MemoryFrequency（同卡实测 3206 MHz，口径不同）。
                    MemoryFrequencyMhz = clock.MemMhz ?? sample.MemoryFrequencyMhz,
                });
            }
            else
            {
                merged.Add(sample);
            }
        }

        return merged;
    }

    private Dictionary<string, (double? CoreMhz, double? MemMhz)> ReadClocks(string adapterSet)
    {
        lock (_gate)
        {
            long now = Environment.TickCount64;
            long retry = _clocks.Count == 0 ? Math.Max(_cacheMs, 5000) : _cacheMs;
            if (_adapterSet == adapterSet && now - _cachedAt < retry) return _clocks;

            _cachedAt = now;
            _adapterSet = adapterSet;
            _clocks = Fetch();
            return _clocks;
        }
    }

    private static Dictionary<string, (double? CoreMhz, double? MemMhz)> Build()
    {
        var result = new Dictionary<string, (double? CoreMhz, double? MemMhz)>(StringComparer.Ordinal);
        try
        {
            if (NvmlInit() != NvmlSuccess)
            {
                return result;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return result;
        }

        try
        {
            if (NvmlDeviceGetCount(out uint count) != NvmlSuccess)
            {
                return result;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (uint i = 0; i < Math.Min(count, 64u); i++)
            {
                if (NvmlDeviceGetHandleByIndex(i, out IntPtr handle) != NvmlSuccess)
                {
                    continue;
                }

                var name = new StringBuilder(MaxNameChars);
                if (NvmlDeviceGetName(handle, name, MaxNameChars) != NvmlSuccess)
                {
                    continue;
                }

                double? core = NvmlDeviceGetClockInfo(handle, NvmlClockGraphics, out uint gfx) == NvmlSuccess && gfx > 0
                    ? gfx
                    : null;
                double? mem = NvmlDeviceGetClockInfo(handle, NvmlClockMem, out uint memMhz) == NvmlSuccess && memMhz > 0
                    ? memMhz
                    : null;

                if (core is null && mem is null)
                {
                    continue;
                }

                var key = Normalize(name.ToString());
                if (key.Length > 0)
                {
                    if (seen.Add(key)) result[key] = (core, mem);
                else result.Remove(key);
                }
            }
        }
        finally
        {
            try { _ = NvmlShutdown(); } catch { /* ignore */ }
        }

        return result;
    }

    private static string Normalize(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        return sb.ToString();
    }

    [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2")]
    private static extern int NvmlInit();

    [DllImport("nvml.dll", EntryPoint = "nvmlShutdown")]
    private static extern int NvmlShutdown();

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetCount_v2")]
    private static extern int NvmlDeviceGetCount(out uint count);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
    private static extern int NvmlDeviceGetHandleByIndex(uint index, out IntPtr handle);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetName", CharSet = CharSet.Ansi)]
    private static extern int NvmlDeviceGetName(IntPtr handle, StringBuilder name, int length);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetClockInfo")]
    private static extern int NvmlDeviceGetClockInfo(IntPtr handle, int clockType, out uint mhz);
}
