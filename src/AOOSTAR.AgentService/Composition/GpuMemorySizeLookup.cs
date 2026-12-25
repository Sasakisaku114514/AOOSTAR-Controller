using AOOSTAR.Domain;
using Microsoft.Win32;

namespace AOOSTAR.AgentService.Composition;

/// <summary>把"显卡名"映射到显存总量（MB）。来源：注册表 <c>HardwareInformation.qwMemorySize</c>。</summary>
internal sealed class GpuMemorySizeLookup
{

    private const string ClassKey =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    /// <summary>进程级共享实例。</summary>
    internal static GpuMemorySizeLookup Shared { get; } = new();

    private readonly GpuMetadataCache<double> _cache = new(Build);

    /// <summary>按显卡名取显存总量（MB）；查不到返回 <c>null</c>。</summary>
    internal double? For(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var map = _cache.Snapshot();
        var target = Normalize(name);
        if (target.Length == 0)
        {
            return null;
        }

        return map.TryGetValue(target, out var exact) && exact > 0 ? exact : null;
    }

    private static Dictionary<string, double> Build()
    {
        var map = new Dictionary<string, double>(StringComparer.Ordinal);
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(ClassKey);
            if (root is null)
            {
                return map;
            }

            foreach (var sub in root.GetSubKeyNames())
            {
                using var key = root.OpenSubKey(sub);
                if (key is null)
                {
                    continue;
                }

                if (key.GetValue("DriverDesc") is not string desc || string.IsNullOrWhiteSpace(desc))
                {
                    continue;
                }

                var raw = key.GetValue("HardwareInformation.qwMemorySize");
                if (raw is null)
                {
                    continue;
                }

                double mb;
                try
                {
                    mb = Convert.ToInt64(raw, System.Globalization.CultureInfo.InvariantCulture) / 1048576.0;
                }
                catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
                {
                    continue;
                }

                // 0 或异常大的值视为脏数据（显存不会超过 1 TB）。
                if (mb <= 0 || mb > 1024 * 1024)
                {
                    continue;
                }

                var normalized = Normalize(desc);
                if (normalized.Length > 0)
                {
                    if (!map.TryAdd(normalized, mb)) map[normalized] = 0;
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            // 读不到注册表不是崩溃理由：返回空表，UI 显「—」。
        }

        return map;
    }

    private static string Normalize(string name) => IntegratedGraphics.AdapterKey(name);
}
