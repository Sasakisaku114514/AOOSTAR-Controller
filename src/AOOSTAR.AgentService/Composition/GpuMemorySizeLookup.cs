using System.Text;
using Microsoft.Win32;

namespace AOOSTAR.AgentService.Composition;

/// <summary>
/// 把"显卡名"映射到显存总量（MB）。来源：注册表 <c>HardwareInformation.qwMemorySize</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不用 DXGI</b>：服务是 LocalSystem、跑在 session 0，没有图形会话。
/// <c>D3DKMTEnumAdapters2</c>/DXGI 在服务进程里会返回一堆空适配器（204 实测 34 个空名），
/// 拿不到 <c>DedicatedVideoMemory</c>。而注册表驱动键在 session 0 可读（204 实测
/// RTX 3060 = 12884901888 字节 = 12288 MB）。
/// </para>
/// <para>
/// <b>为什么按名字归一化匹配</b>：注册表 <c>DriverDesc</c> 是 "NVIDIA GeForce RTX 3060"，
/// 传感器层也是同一串；但仍用"只留字母数字 + 互相包含"兜住标点差异（与 GpuPcieLinkLookup 同口径）。
/// </para>
/// <para>
/// <b>刷新节奏</b>：外接显卡热插，每 60 s 触发一次后台刷新；查不到返回 null（UI 显「—」，不编造）。
/// </para>
/// </remarks>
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

        if (map.TryGetValue(target, out var exact))
        {
            return exact;
        }

        foreach (var pair in map)
        {
            if (pair.Key.Contains(target, StringComparison.Ordinal)
                || target.Contains(pair.Key, StringComparison.Ordinal))
            {
                return pair.Value;
            }
        }

        return null;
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
                    map.TryAdd(normalized, mb);
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            // 读不到注册表不是崩溃理由：返回空表，UI 显「—」。
        }

        return map;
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
}
