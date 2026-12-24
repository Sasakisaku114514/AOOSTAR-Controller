using System.Text;
using Microsoft.Win32;

namespace AOOSTAR.AgentService.Composition;

/// <summary>
/// 把"显卡名"映射到它的 PCIe 链路文本（<c>PCIe 4.0 x16</c> / <c>PCIe 4.0 x8 @ x16 4.0</c>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么要一张表</b>：传感器层的显卡是"名字"，而 PnP 属性要"设备实例 ID"。枚举一次
/// <c>HKLM\SYSTEM\CurrentControlSet\Enum\PCI</c> 里显示类的设备、把 FriendlyName 归一化后建表，
/// 采样线程只做一次字典查询——不能每帧读注册表。
/// </para>
/// <para>
/// <b>为什么按名字模糊匹配</b>：传感器给的是 "AMD Radeon 780M Graphics"，PnP 给的是
/// "AMD Radeon(TM) 780M Graphics"——标点与 (TM) 会让精确比较失败。归一化只保留字母数字，
/// 再按"互相包含"匹配；同名双卡时取第一个（链路速率对同型号是一致的）。
/// </para>
/// <para>
/// <b>刷新节奏</b>：外接显卡是热插的，所以每 60 s 触发一次后台刷新；查不到就返回 null（UI 显「—」）。
/// </para>
/// </remarks>
internal sealed class GpuPcieLinkLookup
{
    /// <summary>进程级共享实例（组合根与采样线程共用，避免各自枚举）。</summary>
    internal static GpuPcieLinkLookup Shared { get; } = new();

    /// <summary>最近一次建表的计数（诊断用：定位是枚举不到、还是探测全失败）。</summary>
    internal static string LastStats { get; private set; } = "n/a";

    private readonly GpuMetadataCache<string> _cache = new(() =>
    {
        var map = Build(out var seen, out var classMatched, out var named, out var probed);
        LastStats = $"devices={seen} class={classMatched} named={named} probed={probed}";
        return map;
    });

    internal string? For(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var map = _cache.Snapshot();
        var target = Normalize(name);
        return Resolve(map, target);
    }

    private string? Resolve(Dictionary<string, string> map, string target)
    {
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

    private static Dictionary<string, string> Build(
        out int seen, out int classMatched, out int named, out int probed)
    {
        seen = classMatched = named = probed = 0;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        try
        {
            // 显示类：{4d36e968-e325-11ce-bfc1-08002be10318}
            using var pci = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\PCI");
            if (pci is null)
            {
                return map;
            }

            foreach (var deviceKeyName in pci.GetSubKeyNames())
            {
                seen++;
                using var device = pci.OpenSubKey(deviceKeyName);
                if (device is null)
                {
                    continue;
                }

                foreach (var instanceName in device.GetSubKeyNames())
                {
                    using var instance = device.OpenSubKey(instanceName);
                    if (instance is null)
                    {
                        continue;
                    }

                    if (instance.GetValue("ClassGUID") is not string classGuid
                        || !classGuid.Contains("4d36e968", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    classMatched++;

                    // 2026-12-02 真机（204）：/FriendlyName/ 存在但值为空串，`as string ?? ...`
                    // 不会回落到 DeviceDesc，于是这张卡根本没进表 → GPU 详情「接口」行消失。
                    // 必须按"空也算没有"处理。
                    var friendly = instance.GetValue("FriendlyName") as string;
                    if (string.IsNullOrWhiteSpace(friendly))
                    {
                        friendly = instance.GetValue("DeviceDesc") as string;
                    }

                    if (string.IsNullOrWhiteSpace(friendly))
                    {
                        continue;
                    }

                    // LocalizedString 可能带 "@oem.inf,%name%;实际名字" 的形态，取分号后那段。
                    var display = friendly.Contains(';') ? friendly[(friendly.LastIndexOf(';') + 1)..] : friendly;
                    var key = Normalize(display);
                    if (key.Length == 0)
                    {
                        continue;
                    }

                    named++;

                    var text = GpuPcieLinkProbe.TryRead(@"PCI\" + deviceKeyName + @"\" + instanceName).ToText();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        probed++;
                        map[key] = text!;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 探测失败不打断采样：返回空表，UI 显「—」。
            _ = ex;
        }

        // 部分集显没有独立 PCIe 链路，保留缺测，不在服务中启动外部进程探测。
        return map;
    }

    /// <summary>归一化：只留字母与数字并转小写（"AMD Radeon(TM) 780M" → "amdraedon780m"）。</summary>
    private static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(char.ToLowerInvariant(ch));
            }
        }

        return builder.ToString();
    }
}
