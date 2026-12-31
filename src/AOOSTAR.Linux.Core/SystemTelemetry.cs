using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace AOOSTAR.Linux;

public sealed record CpuInfo(double? FrequencyMhz, long? MaxMhz, string? Driver, string? Governor,
    string? Microcode, long? L3KiB)
{
    internal static CpuInfo Read(LinuxFiles files, string? cpu)
    {
        const string root = "sys/devices/system/cpu/cpu0/";
        const string policy = root + "cpufreq/";
        double sum = 0;
        int count = 0;
        string? microcode = null;
        foreach (var line in (cpu ?? "").AsSpan().EnumerateLines())
        {
            int i = line.IndexOf(':');
            if (i < 0) continue;
            var key = line[..i].Trim();
            var value = line[(i + 1)..].Trim();
            if (key.SequenceEqual("microcode") && microcode == null) microcode = value.ToString();
            if (key.SequenceEqual("cpu MHz") && double.TryParse(value, CultureInfo.InvariantCulture, out double mhz)
                && mhz is > 0 and < 20000) { sum += mhz; count++; }
        }
        long? l3 = null;
        foreach (var cache in files.Names(root + "cache", "index*"))
        {
            string dir = root + "cache/" + cache;
            if (files.Read(dir + "/level") == "3" && files.Read(dir + "/size") is { } size &&
                size.EndsWith('K') && long.TryParse(size.AsSpan(0, size.Length - 1), out var kib) && kib > 0)
                l3 = kib;
        }
        var max = files.Number(policy + "cpuinfo_max_freq");
        return new(count == 0 ? null : Math.Round(sum / count, 1), max > 0 ? max / 1000 : null,
            files.Read(policy + "scaling_driver"), files.Read(policy + "scaling_governor"), microcode, l3);
    }
}

internal static class SystemBus
{
    private const string Tool = "/usr/bin/busctl";

    internal static bool Denied(string message) =>
        message.Contains("Access denied", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("Not authorized", StringComparison.OrdinalIgnoreCase);

    public static string? Request(CancellationToken token, params string[] args)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(Tool) || !File.Exists("/run/dbus/system_bus_socket")) return null;
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(Tool)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            ArgumentList = { "--system", "--no-pager", "--json=short", "--timeout=1s",
                "--auto-start=no", "--allow-interactive-authorization=no" }
        };
        start.Environment["LC_ALL"] = "C";
        foreach (string arg in args) start.ArgumentList.Add(arg);
        try
        {
            using var child = Process.Start(start);
            if (child == null) return null;
            var output = child.StandardOutput.ReadToEndAsync();
            var error = child.StandardError.ReadToEndAsync();
            using var registration = token.Register(() =>
            {
                try { child.Kill(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            });
            if (!child.WaitForExit(1500)) { child.Kill(); return null; }
            token.ThrowIfCancellationRequested();
            if (child.ExitCode == 0) return output.GetAwaiter().GetResult();
            if (args[0] == "set-property" && Denied(error.GetAwaiter().GetResult()))
                throw new UnauthorizedAccessException();
            return null;
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        { return null; }
    }

    public static JsonElement[] Properties(CancellationToken token, string service, string path, string iface, params string[] fields)
    {
        var raw = Request(token, ["get-property", service, path, iface, .. fields]);
        if (raw == null) return [];
        try
        {
            return raw.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
            {
                using var doc = JsonDocument.Parse(line);
                return doc.RootElement.GetProperty("data").Clone();
            }).ToArray();
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { return []; }
    }
}

public sealed record SystemProfiles(string Active, string[] Available)
{
    internal const string Service = "org.freedesktop.UPower.PowerProfiles";
    internal const string Path = "/org/freedesktop/UPower/PowerProfiles";
    public static bool Known(string? name) => name is "power-saver" or "balanced" or "performance";

    internal static SystemProfiles? Read(CancellationToken token)
    {
        var fields = SystemBus.Properties(token, Service, Path, Service, "ActiveProfile", "Profiles");
        if (fields.Length != 2) return null;
        try
        {
            var active = fields[0].GetString();
            var options = fields[1].EnumerateArray().Select(item => item.GetProperty("Profile")
                .GetProperty("data").GetString()).OfType<string>().Where(Known).Distinct().ToArray();
            return active != null && options.Contains(active) ? new(active, options) : null;
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException) { return null; }
    }
}

public sealed record Partition(string Device, long SizeBytes, VolumeSpace? Space, bool Root);
public sealed record DiskHealth(long UpdatedUnix, bool Warning, long? PowerOnHours, double? TemperatureC);

public sealed record PhysicalDisk(string Device, string? Model, string? Firmware, string Kind, long SizeBytes,
    string? Link, double? TemperatureC, Partition[] Partitions, DiskHealth? Smart);

internal sealed class DiskMonitor(LinuxFiles files)
{
    private const string Root = "sys/class/block";
    private const string Udisks = "org.freedesktop.UDisks2";
    private readonly Dictionary<string, (long Until, DiskHealth? Value)> cache = [];

    private static string? Link(LinuxFiles files, string path)
    {
        string? gen = files.Read(path + "/current_link_speed")?.Split(' ')[0] switch
        {
            "2.5" => "1.0", "5.0" or "5" => "2.0", "8.0" or "8" => "3.0",
            "16.0" or "16" => "4.0", "32.0" or "32" => "5.0", "64.0" or "64" => "6.0", _ => null
        };
        long? width = files.Number(path + "/current_link_width");
        return gen != null && width is > 0 and <= 32 ? $"PCIe {gen} ×{width}" : null;
    }

    private DiskHealth? Smart(string disk, string key, bool nvme, CancellationToken token)
    {
        if (!files.IsHost) return null;
        if (cache.TryGetValue(key, out var last) && last.Until > Environment.TickCount64) return last.Value;
        var path = "/org/freedesktop/UDisks2/block_devices/" + disk;
        var drive = SystemBus.Properties(token, Udisks, path, Udisks + ".Block", "Drive");
        DiskHealth? health = null;
        if (drive.Length == 1 && drive[0].ValueKind == JsonValueKind.String &&
            drive[0].GetString() is { } target && target.StartsWith("/org/freedesktop/UDisks2/drives/", StringComparison.Ordinal))
        {
            // Only cached properties. Never request SMART refresh, self-test or device wakeup.
            var fields = SystemBus.Properties(token, Udisks, target, Udisks + (nvme ? ".NVMe.Controller" : ".Drive.Ata"),
                "SmartUpdated", nvme ? "SmartCriticalWarning" : "SmartFailing",
                nvme ? "SmartPowerOnHours" : "SmartPowerOnSeconds", "SmartTemperature");
            health = ParseHealth(fields, nvme);
        }
        cache[key] = (Environment.TickCount64 + 30000, health);
        return health;
    }

    internal static DiskHealth? ParseHealth(JsonElement[] fields, bool nvme)
    {
        if (fields.Length != 4 || fields[0].ValueKind != JsonValueKind.Number ||
            !fields[0].TryGetInt64(out long when) || when is <= 0 or > 253402300799) return null;
        var warning = fields[1].ValueKind switch
        {
            JsonValueKind.Array when nvme => fields[1].GetArrayLength() > 0,
            JsonValueKind.True or JsonValueKind.False when !nvme => fields[1].GetBoolean(),
            _ => (bool?)null
        };
        if (!warning.HasValue) return null;
        long? hours = fields[2].ValueKind == JsonValueKind.Number && fields[2].TryGetInt64(out long power) &&
            power >= 0 ? power / (nvme ? 1 : 3600) : null;
        double? temp = fields[3].ValueKind == JsonValueKind.Number && fields[3].TryGetDouble(out var kelvin) &&
            kelvin is > 200 and < 500 ? Math.Round(kelvin - 273.15, 1) : null;
        return new(when, warning.Value, hours, temp);
    }

    private long? Size(string device) => files.Number($"{Root}/{device}/size") is > 0 and <= long.MaxValue / 512 and long sectors
        ? sectors * 512 : null;

    public List<PhysicalDisk> Read(List<Reading> sensors, CancellationToken token)
    {
        var result = new List<PhysicalDisk>();
        var all = files.Names(Root, "*");
        var mounts = new Dictionary<string, string>();
        foreach (var row in (files.Read("proc/self/mountinfo", 262144) ?? "").Split('\n'))
        {
            var parts = row.Split(' ');
            if (parts.Length > 5 && parts[3] == "/" && !parts[4].Contains('\\'))
                mounts.TryAdd(parts[2], parts[4]);
        }
        var keys = new HashSet<string>();
        foreach (string disk in all)
        {
            token.ThrowIfCancellationRequested();
            bool nvme = disk.StartsWith("nvme", StringComparison.Ordinal);
            if (!nvme && !disk.StartsWith("sd", StringComparison.Ordinal) && !disk.StartsWith("vd", StringComparison.Ordinal)
                && !disk.StartsWith("mmcblk", StringComparison.Ordinal)) continue;
            string path = $"{Root}/{disk}";
            if (files.Exists(path + "/partition") || files.Number(path + "/removable") != 0 ||
                !disk.All(char.IsAsciiLetterOrDigit) || Size(disk) is not long size) continue;
            string dev = path + "/device";
            var parts = new List<Partition>();
            foreach (var part in all.Where(p => p == disk || p.StartsWith(disk, StringComparison.Ordinal) &&
                files.Exists($"{path}/{p}/partition")))
            {
                var id = files.Read($"{Root}/{part}/dev");
                string? mount = id != null ? mounts.GetValueOrDefault(id) : null;
                if (part == disk && mount == null || Size(part) is not long capacity) continue;
                parts.Add(new(part, capacity, files.IsHost && mount != null ? VolumeSpace.Read(mount) : null, mount == "/"));
            }
            var hw = files.Names(dev, "hwmon*").FirstOrDefault();
            var temperature = sensors.FirstOrDefault(s => s.Channel == $"{hw}/temp1_input" && s.Unit == "°C")?.Value;
            var key = $"{disk}/{files.Read(path + "/diskseq")}";
            keys.Add(key);
            var smart = Smart(disk, key, nvme, token);
            string kind = nvme ? "NVMe" : files.Number(path + "/queue/rotational") == 1 ? "HDD" : "SSD";
            result.Add(new(disk, files.Read(dev + "/model"), files.Read(dev + (nvme ? "/firmware_rev" : "/rev")),
                kind, size, nvme ? Link(files, dev + "/device") : null, temperature, parts.ToArray(), smart));
        }
        foreach (var key in cache.Keys.Except(keys).ToArray()) cache.Remove(key);
        return result;
    }
}
