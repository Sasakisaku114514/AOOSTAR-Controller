using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AOOSTAR.Domain;

namespace AOOSTAR.Linux;

public sealed record Reading(string Chip, string Channel, string? Label, double Value, string Unit);
public sealed record Graphics(string Card, string PciId, long? BusyPercent, long? VramUsedBytes, long? VramTotalBytes);
public sealed record Snapshot(
    string Version, DateTimeOffset SampledUtc, string? Os, string? Kernel, string Architecture,
    bool PveKernel, string Environment, string? Machine, string? BiosDate, string? Processor,
    int? Cores, int? Threads, double? CpuPercent, long? MemoryTotalKiB, long? MemoryAvailableKiB,
    IReadOnlyList<Reading> Sensors, IReadOnlyList<Graphics> Graphics, int? UsbPanelCandidates,
    int UnavailableInputs, VolumeSpace? RootVolume = null, IReadOnlyList<string>? ConnectedDisplays = null)
{
    public bool HardwareWrites => false;
    private static readonly ReportJson Compact = new(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    public string ToJson(bool indented = true) => JsonSerializer.Serialize(this, (indented ? ReportJson.Default : Compact).Snapshot);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(Snapshot))]
internal partial class ReportJson : JsonSerializerContext;

internal sealed class LinuxFiles(string root)
{
    private string Full(string path) => Path.Combine(root, path.TrimStart('/'));

    public bool Exists(string path) => File.Exists(Full(path));

    public string? Read(string path, int max = 512)
    {
        try
        {
            using var file = File.OpenText(Full(path));
            var buffer = new char[Math.Min(max, 4096)];
            var count = file.ReadBlock(buffer, 0, buffer.Length);
            string text;
            if (count == buffer.Length && max > count)
            {
                var content = new StringBuilder(maxCapacity: max, capacity: count);
                content.Append(buffer);
                while (content.Length < max &&
                    (count = file.ReadBlock(buffer, 0, Math.Min(max - content.Length, buffer.Length))) > 0)
                    content.Append(buffer, 0, count);
                text = content.ToString().Trim();
            }
            else text = new string(buffer, 0, count).Trim();
            return text.Length == 0 ? null : text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public string[] Names(string dir, string pattern) => TryNames(dir, pattern) ?? [];

    public string[]? TryNames(string dir, string pattern)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(Full(dir), pattern)
                .Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal).ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public long? Number(string path) =>
        long.TryParse(Read(path), CultureInfo.InvariantCulture, out var value) ? value : null;
}

internal sealed class Probe(LinuxFiles files, Func<VolumeSpace?>? rootVolume = null)
{
    private const string Dmi = "sys/class/dmi/id/";
    private const string Hwmon = "sys/class/hwmon";
    private const string Drm = "sys/class/drm";
    private const string Usb = "sys/bus/usb/devices";
    private long[]? previous;

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : new string(value.Where(c => !char.IsControl(c)).Take(128).ToArray());

    private static string? Field(string? text, string key, char separator = ':')
    {
        if (text == null) return null;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            var i = line.IndexOf(separator);
            if (i >= 0 && line[..i].Trim().SequenceEqual(key))
                return Clean(line[(i + 1)..].Trim().ToString().Trim('"', '\''));
        }
        return null;
    }

    internal static (int? Cores, int? Threads) Topology(string? cpuInfo)
    {
        if (cpuInfo == null) return (null, null);
        var cores = new HashSet<(string, string)>();
        int threads = 0;
        bool complete = true;
        foreach (var block in cpuInfo.ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (Field(block, "processor") is null) continue;
            threads++;
            if (Field(block, "physical id") is { } socket && Field(block, "core id") is { } core)
                cores.Add((socket, core));
            else complete = false;
        }
        return (complete && cores.Count > 0 ? cores.Count : null, threads > 0 ? threads : null);
    }

    private string EnvironmentKind(string? cpu)
    {
        if (files.Exists(".dockerenv") || files.Exists("run/.containerenv") ||
            files.Read("run/systemd/container") != null ||
            files.Read("proc/1/cgroup", 4096)?.Contains("/lxc", StringComparison.OrdinalIgnoreCase) == true)
            return "container";
        var manufacturer = files.Read(Dmi + "sys_vendor");
        var product = files.Read(Dmi + "product_name");
        var dmi = $"{manufacturer} {product}";
        if (cpu?.Split('\n').Any(line => line.StartsWith("flags", StringComparison.Ordinal) &&
                line.Split(' ', '\t').Contains("hypervisor")) == true ||
            new[] { "QEMU", "KVM", "VMware", "VirtualBox", "Virtual Machine", "Xen" }
                .Any(s => dmi.Contains(s, StringComparison.OrdinalIgnoreCase))) return "vm";
        return "unconfirmed";
    }

    private string? Machine(string? vendor, string? processor)
    {
        foreach (var key in new[] { "product_name", "board_name" })
        {
            var product = files.Read(Dmi + key);
            if (string.IsNullOrWhiteSpace(product)) continue;
            var display = FieldMachines.DisplayProduct(product, processor);
            var panel = UsbPanelCatalog.ForProduct(display, vendor);
            if (panel != null) return panel.DisplayName;
            if (UsbPanelCatalog.ForProduct(product) != null) continue;
            var token = MachineCatalog.Devices.Detect($"{display} {processor}");
            var model = MachineCatalog.All.FirstOrDefault(m => m.Token == token);
            if (model != null) return model.DisplayName;
        }
        return null;
    }

    internal double? CpuUsage()
    {
        var row = files.Read("proc/stat", 1024)?.Split('\n')[0].Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var last = previous;
        previous = null;
        if (row == null || row.Length < 5 || row[0] != "cpu") return null;
        // The first eight fields already include guest and guest_nice time.
        var ticks = new long[Math.Min(8, row.Length - 1)];
        for (int i = 0; i < ticks.Length; i++)
            if (!long.TryParse(row[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out ticks[i]))
                return null;

        previous = ticks;
        if (last == null || last.Length != ticks.Length) return null;
        long elapsed = 0, idle = 0;
        for (int i = 0; i < ticks.Length; i++)
        {
            long delta = ticks[i] - last[i];
            // A single field (notably iowait) can fall even if the sum increases.
            if (delta < 0 || delta > long.MaxValue - elapsed) return null;
            elapsed += delta;
            if (i is 3 or 4) idle += delta;
        }
        return elapsed == 0 ? null : Math.Round(100d * (elapsed - idle) / elapsed, 1);
    }

    private static long? KiB(string? text) =>
        text?.EndsWith(" kB", StringComparison.Ordinal) == true &&
        long.TryParse(text.AsSpan(0, text.Length - 3), out var n) && n >= 0 ? n : null;

    private static bool Numbered(string s, string prefix) =>
        s.StartsWith(prefix, StringComparison.Ordinal) && s.Length > prefix.Length &&
        s.AsSpan(prefix.Length).IndexOfAnyExceptInRange('0', '9') < 0;

    private List<Reading> Sensors(out int unavailable, CancellationToken cancellationToken)
    {
        var result = new List<Reading>();
        unavailable = 0;
        foreach (var dir in files.Names(Hwmon, "hwmon*").Where(d => Numbered(d, "hwmon")))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = $"{Hwmon}/{dir}";
            var chip = Clean(files.Read($"{folder}/name")) ?? dir;
            if (chip == "drivetemp") continue;
            var names = files.Names(folder, "*_*");
            var present = names.ToHashSet(StringComparer.Ordinal);
            long? Optional(string name) => present.Contains(name) ? files.Number($"{folder}/{name}") : null;
            foreach (var file in names)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var channel = file[..file.IndexOf('_')];
                var attribute = file[(channel.Length + 1)..];
                if (attribute != "input" && !(attribute == "average" && Numbered(channel, "power"))) continue;
                var unit = Numbered(channel, "temp") ? "°C" : Numbered(channel, "fan") ? "RPM"
                    : Numbered(channel, "power") ? "W" : null;
                if (unit == null) continue;
                if (Optional($"{channel}_fault") == 1 ||
                    Optional($"{channel}_enable") == 0 ||
                    files.Number($"{folder}/{file}") is not long raw ||
                    (unit != "°C" && raw < 0))
                {
                    unavailable++;
                    continue;
                }
                double value = raw / (unit == "°C" ? 1000d : unit == "W" ? 1_000_000d : 1d);
                var label = present.Contains($"{channel}_label") ? Clean(files.Read($"{folder}/{channel}_label")) : null;
                result.Add(new(chip, $"{dir}/{file}", label, value, unit));
            }
        }
        return result;
    }

    private static bool HexId(string? value) =>
        value is { Length: 6 } && value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        && value[2..].All(char.IsAsciiHexDigit);

    private List<Graphics> DisplayCards()
    {
        var cards = new List<Graphics>();
        foreach (var card in files.Names(Drm, "card*").Where(c => Numbered(c, "card")))
        {
            var dev = $"{Drm}/{card}/device";
            var vendor = files.Read($"{dev}/vendor");
            var device = files.Read($"{dev}/device");
            if (!HexId(vendor) || !HexId(device)) continue;
            var busy = files.Number($"{dev}/gpu_busy_percent");
            var total = files.Number($"{dev}/mem_info_vram_total");
            var used = files.Number($"{dev}/mem_info_vram_used");
            cards.Add(new(card, $"{vendor![2..]}:{device![2..]}", busy is >= 0 and <= 100 ? busy : null,
                total > 0 && used >= 0 && used <= total ? used : null, total > 0 ? total : null));
        }
        return cards;
    }

    private string[]? ConnectedDisplays()
    {
        var devices = files.TryNames(Drm, "card*-*");
        if (devices is not { Length: > 0 }) return null;
        bool anyPort = false, incomplete = false;
        var connected = new List<string>();
        foreach (var device in devices)
        {
            if (!Numbered(device.Split('-')[0], "card")) continue;
            anyPort = true;
            var status = files.Read($"{Drm}/{device}/status");
            if (status == "connected") connected.Add(device);
            else if (status != "disconnected") incomplete = true;
        }
        return !anyPort || (incomplete && connected.Count == 0) ? null : connected.ToArray();
    }

    private int? PanelCandidates() => files.TryNames(Usb, "*")?.Count(d =>
        !d.Contains(':') && files.Read($"{Usb}/{d}/idVendor") == "0416" &&
        files.Read($"{Usb}/{d}/idProduct")?.Equals("90a1", StringComparison.OrdinalIgnoreCase) == true);

    public Snapshot Sample(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var os = files.Read("etc/os-release", 16384) ?? files.Read("usr/lib/os-release", 16384);
        var kernel = Clean(files.Read("proc/sys/kernel/osrelease"));
        var cpu = files.Read("proc/cpuinfo", 4 * 1024 * 1024);
        var model = Field(cpu, "model name");
        var (cores, threads) = Topology(cpu);
        var mem = files.Read("proc/meminfo", 8192);
        var total = KiB(Field(mem, "MemTotal"));
        if (total == 0) total = null;
        var available = KiB(Field(mem, "MemAvailable"));
        var bios = files.Read(Dmi + "bios_date");
        var date = DateOnly.TryParseExact(bios, ["M/d/yyyy", "yyyy-MM-dd"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var parsed) ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
        var environment = EnvironmentKind(cpu);
        cancellationToken.ThrowIfCancellationRequested();
        var usage = CpuUsage();
        var timestamp = DateTimeOffset.UtcNow;
        var sensors = Sensors(out int failed, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var graphics = DisplayCards();
        var panels = PanelCandidates();
        var volume = rootVolume?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        var displays = ConnectedDisplays();
        return new(LinuxMonitor.Version, timestamp,
            Field(os, "PRETTY_NAME", '=') ?? Field(os, "ID", '='), kernel, RuntimeInformation.OSArchitecture.ToString(),
            kernel?.EndsWith("-pve", StringComparison.OrdinalIgnoreCase) == true, environment,
            environment == "unconfirmed" ? Machine(Field(cpu, "vendor_id"), model) : null,
            environment == "unconfirmed" ? date : null, model, cores, threads, usage, total,
            total > 0 && available <= total ? available : null, sensors, graphics, panels, failed, volume, displays);
    }
}
