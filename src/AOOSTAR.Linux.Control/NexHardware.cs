using System.Text.Json;
using System.Text.Json.Serialization;

namespace AOOSTAR.Linux.Control;

internal sealed record Original(int[] Start, int[] Curve, Limits? Power);
[JsonSerializable(typeof(Original))]
internal partial class RecoveryJson : JsonSerializerContext;

internal sealed class NexHardware : IHardware
{
    private const string Data = "/run/aoostar-control/original.json";
    private readonly ISmu smu;
    private readonly string fans, cpu;
    private Original? original;
    public bool HasChanges => original != null;
    private bool manual;
    private static readonly int[] Pair = [2, 3];

    internal NexHardware(ISmu smu)
    {
        static string Dmi(string name) => File.ReadAllText("/sys/class/dmi/id/" + name).Trim();
        if (Dmi("board_name") != "HCAIMAX-MI2" || Dmi("product_name") != "HCAIMAX-MI2" ||
            Dmi("bios_version") != "1.03" || !File.ReadLines("/proc/cpuinfo").Any(line =>
                line.StartsWith("model name", StringComparison.Ordinal) &&
                line.Split(':').Last().Trim().Equals("AMD RYZEN AI MAX+ 395 w/ Radeon 8060S", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Unverified hardware");
        this.smu = smu;
        string[] hw = Directory.GetDirectories("/sys/class/hwmon", "hwmon*");
        string Chip(string name) => hw.Single(dir => File.ReadAllText(dir + "/name").Trim() == name);
        fans = Chip("it8613");
        cpu = Chip("k10temp");
        if (new DirectoryInfo(fans).ResolveLinkTarget(true) is not DirectoryInfo resolved ||
            resolved.Parent?.Parent?.FullName != "/sys/devices/platform/it87.2608")
            throw new IOException("Unexpected fan device");
        if (File.Exists(Data))
            original = JsonSerializer.Deserialize(File.ReadAllText(Data), RecoveryJson.Default.Original)
                ?? throw new IOException("Missing restore data");
    }

    private int Get(string key)
    {
        if (!int.TryParse(File.ReadAllText(fans + "/" + key), out int value)) throw new IOException("Bad hwmon data");
        return value;
    }
    private void Put(string key, int value)
    {
        if (File.ReadAllText(fans + "/name").Trim() != "it8613") throw new IOException("Fan device changed");
        File.WriteAllText(fans + "/" + key, value + "\n");
    }
    private int[] Settings() => Pair.SelectMany(n =>
        new[] { "channels_temp", "point1_temp", "point1_temp_hyst", "point2_temp", "point3_temp", "slope" }
        .Select(field => Get($"pwm{n}_auto_{field}"))).ToArray();

    private void Save(Original data)
    {
        File.WriteAllText(Data + ".tmp", JsonSerializer.Serialize(data, RecoveryJson.Default.Original));
        File.Move(Data + ".tmp", Data, true);
        original = data;
    }

    internal void CheckAutomatic()
    {
        if (Pair.Any(n => Get($"pwm{n}_enable") != 2 || Get($"pwm{n}_auto_start") is < 30 or > 255) ||
            !Settings().Chunk(6).All(c => c[1] <= c[3] && c[3] <= c[4]))
            throw new IOException("Original fan control is not automatic");
    }

    private void Capture()
    {
        if (original != null) return;
        CheckAutomatic();
        Save(new(Pair.Select(n => Get($"pwm{n}_auto_start")).ToArray(), Settings(), null));
    }

    public double Temperature()
    {
        if (File.ReadAllText(cpu + "/name").Trim() != "k10temp" ||
            !int.TryParse(File.ReadAllText(cpu + "/temp1_input"), out int temp) || temp is <= 0 or >= 125000)
            throw new IOException("No CPU temperature");
        return temp / 1000d;
    }

    public bool Spinning() => Pair.All(n => Get($"fan{n}_input") is > 0 and < 12000);

    // The IT8613E driver also reports manual duty 255 as full-speed mode 0.
    internal static bool Matches(int mode, int pwm, int target) =>
        pwm == target && (mode == 1 || mode == 0 && target == 255);

    public void SetFans(int duty)
    {
        if (duty is < 30 or > 100) throw new ArgumentException();
        Capture();
        int value = (duty * 255 + 50) / 100;
        IOException? fault = null;
        foreach (int n in Pair)
        {
            try
            {
                string pwm = $"pwm{n}";
                int mode = Get(pwm + "_enable");
                if (manual && Matches(mode, Get(pwm), value)) continue;
                if (!manual || mode != 1) Put(pwm + "_enable", 1);
                Put(pwm, value);
                if (!Matches(Get(pwm + "_enable"), Get(pwm), value))
                    throw new IOException("Fan write failed");
            }
            catch (IOException e) { fault = e; }
        }
        if (fault != null) throw fault;
        manual = true;
    }

    public Limits ReadPower() => smu.Read();

    public void SetPower(Limits old, Limits target)
    {
        Capture();
        if (original!.Power == null) Save(original with { Power = old });
        PowerWrite.Apply(smu, old, target);
    }

    public void Restore()
    {
        if (original == null) return;
        Limits? deferred = null;
        try
        {
            if (original.Power is { } restore)
            {
                var current = smu.Read();
                if (restore.Within(current))
                {
                    PowerWrite.Apply(smu, current, restore);
                    Save(original with { Power = null });
                }
                else deferred = restore;
            }
        }
        finally
        {
            ReturnToAutomatic();
        }
        // Verify both original fan curves before returning to a higher power ceiling.
        if (deferred != null) PowerWrite.Apply(smu, smu.Read(), deferred);
        File.Delete(Data);
        original = null;
    }

    public void RestoreFans()
    {
        if (original == null) return;
        ReturnToAutomatic();
        if (original.Power == null)
        {
            File.Delete(Data);
            original = null;
        }
    }

    private void ReturnToAutomatic()
    {
        if (original == null) return;
        // On IT8613E the manual duty and automatic start share one register.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            foreach (int n in Pair)
            {
                string pwm = $"pwm{n}";
                int start = original.Start[n - 2];
                try
                {
                    if (Get(pwm + "_enable") != 2)
                    {
                        try { Put(pwm, start); }
                        finally { Put(pwm + "_enable", 2); }
                    }
                    if (Get(pwm + "_enable") == 2 && Get(pwm + "_auto_start") != start)
                        Put(pwm + "_auto_start", start);
                }
                catch (IOException)
                {
                    try { if (Get(pwm + "_enable") != 2) Put(pwm, 255); } catch (IOException) { }
                }
            }
            Thread.Sleep(1700);
            if (Pair.All(n => Get($"pwm{n}_enable") == 2 && Get($"pwm{n}_auto_start") == original.Start[n - 2])
                && original.Curve.SequenceEqual(Settings())) break;
            if (attempt == 2) throw new IOException("Firmware curve restoration not confirmed");
        }
        manual = false;
    }
}
