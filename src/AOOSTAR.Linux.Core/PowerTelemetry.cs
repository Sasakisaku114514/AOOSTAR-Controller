using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;

namespace AOOSTAR.Linux;

internal static class PackagePowerSocket
{
    internal const string Path = "/run/aoostar-rapl.sock";

    internal static Reading? Parse(ReadOnlySpan<byte> frame)
    {
        ReadOnlySpan<byte> prefix = "v1 package-0 "u8;
        if (!frame.StartsWith(prefix) || frame[^1] != '\n') return null;
        var digits = frame[prefix.Length..^1];
        if (digits.Length is < 1 or > 7 || digits.IndexOfAnyExceptInRange((byte)'0', (byte)'9') >= 0 ||
            !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int mw) || mw > 1_000_000)
            return null;
        return new Reading("powercap", "aoostar-rapl/package-0/average_mw", "package-0", mw / 1000d, "W")
            { Domain = PowerDomain.CpuPackage };
    }

    internal static async Task<Reading?> ReadAsync(string path, CancellationToken token)
    {
        if (!File.Exists(path)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        // Cold activation needs a full one-second energy interval.
        timeout.CancelAfter(1900);
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), timeout.Token).ConfigureAwait(false);
            var buffer = new byte[24];
            int length = 0;
            while (length < buffer.Length)
            {
                int count = await socket.ReceiveAsync(buffer.AsMemory(length), SocketFlags.None, timeout.Token)
                    .ConfigureAwait(false);
                if (count == 0) return Parse(buffer.AsSpan(0, length));
                length += count;
            }
        }
        catch (SocketException) { }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        return null;
    }
}

internal static class AmdApuPower
{
    public static void Collect(LinuxFiles files, string card, string device, List<Reading> sensors)
    {
        // Match hwmon to this DRM device. A second Radeon may expose its own PPT.
        bool havePpt = false;
        foreach (var hw in files.Names($"{device}/hwmon", "hwmon*"))
        {
            int Find(string suffix) => sensors.FindIndex(r => r.Chip == "amdgpu" && r.Unit == "W" &&
                r.Label == "PPT" && r.Channel == $"{hw}/power1_{suffix}");
            var avg = Find("average");
            var input = Find("input");
            int index = avg >= 0 ? avg : input;
            if (index < 0) continue;
            sensors[index] = sensors[index] with { Domain = PowerDomain.Apu };
            if (avg >= 0 && input >= 0) sensors.RemoveAt(input);
            havePpt = true;
        }

        if (files.Read($"{device}/power/runtime_status") is "suspended" or "suspending") return;
        // Linux kgd_pp_interface.h, gpu_metrics_v3_0. All three fields are u32 milliwatts.
        Span<byte> data = stackalloc byte[264];
        if (!files.ReadExact($"{device}/gpu_metrics", data) ||
            BinaryPrimitives.ReadUInt16LittleEndian(data) != data.Length || data[2] != 3 || data[3] != 0)
            return;

        void Add(uint mw, string field, PowerDomain domain)
        {
            if (mw == uint.MaxValue) return;
            sensors.Add(new Reading("amdgpu", $"{card}/gpu_metrics/{field}", field, mw / 1000d, "W")
                { Domain = domain });
        }

        if (!havePpt)
            Add(BinaryPrimitives.ReadUInt32LittleEndian(data[120..]), "average_apu_power", PowerDomain.Apu);
        Add(BinaryPrimitives.ReadUInt32LittleEndian(data[132..]), "average_all_core_power", PowerDomain.CpuCores);
        Add(BinaryPrimitives.ReadUInt32LittleEndian(data[124..]), "average_gfx_power", PowerDomain.IntegratedGraphics);
    }
}

internal sealed class PackageEnergy(TimeProvider clock)
{
    private readonly record struct Counter(string Name, long Time, long Microjoules, long Range);
    private Dictionary<string, Counter> previous = [];
    public bool HasCounter => previous.Count > 0;

    public void Sample(LinuxFiles files, List<Reading>? readings)
    {
        const string root = "sys/class/powercap";
        var current = new Dictionary<string, Counter>();
        foreach (var zone in files.Names(root, "*-rapl*"))
        {
            var parts = zone.Split(':');
            if (parts.Length != 2 || parts[0] is not ("intel-rapl" or "amd-rapl") ||
                !uint.TryParse(parts[1], out _)) continue;
            string path = $"{root}/{zone}";
            var name = files.Read($"{path}/name");
            if (name == null || !name.StartsWith("package-", StringComparison.Ordinal) ||
                !uint.TryParse(name.AsSpan(8), out _) ||
                files.Number($"{path}/energy_uj") is not long energy || energy < 0 ||
                files.Number($"{path}/max_energy_range_uj") is not long range || range <= 0 || energy > range)
                continue;

            var next = new Counter(name, clock.GetTimestamp(), energy, range);
            current[zone] = next;
            if (readings == null || !previous.TryGetValue(zone, out var last) ||
                last.Name != name || last.Range != range) continue;
            double seconds = clock.GetElapsedTime(last.Time, next.Time).TotalSeconds;
            if (seconds is < 0.05 or > 10) continue;
            long delta = energy - last.Microjoules;
            if (delta < 0)
            {
                // Discard a reset unless the two reads straddle the counter boundary.
                if (last.Microjoules < range - range / 10 || energy > range / 10) continue;
                delta += range;
            }
            readings.Add(new Reading("powercap", $"{zone}/energy_uj", name, delta / 1_000_000d / seconds, "W")
                { Domain = PowerDomain.CpuPackage });
        }
        previous = current;
    }
}
