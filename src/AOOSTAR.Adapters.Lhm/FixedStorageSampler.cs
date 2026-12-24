using System.Globalization;
using System.Management;
using AOOSTAR.Infrastructure.Storage;

namespace AOOSTAR.Adapters.Lhm;

// Never wait for storage providers on the fan control or temperature sampling queue.
internal sealed class FixedStorageSampler
{
    private Task<LhmSensorSnapshot[]>? _work;
    private LhmSensorSnapshot[] _last = [];
    private long _next, _validUntil, _nextHealth;
    private Dictionary<int, StorageSmartInfo> _health = [];
    internal IReadOnlyList<LhmSensorSnapshot> Latest()
    {
        lock (this)
        {
            long now = Environment.TickCount64;
            if (_work is { IsCompleted: true })
            {
                _last = _work.IsCompletedSuccessfully ? _work.Result : [];
                _validUntil = _next + 8000;
                _work = null;
            }
            if (_work == null && now >= _next)
            {
                _next = now + 2000;
                _work = Task.Run(Sample);
            }
            return now < _validUntil ? _last : [];
        }
    }

    private LhmSensorSnapshot[] Sample()
    {
        var samples = new List<LhmSensorSnapshot>();
        try
        {
            var drives = FixedDrives.List();
            if (drives.Count == 0) { _health.Clear(); _nextHealth = 0; return []; }
            if (Environment.TickCount64 >= _nextHealth)
            {
                _health = drives.Select(d => StorageSmartProbe.TryRead(d.Number).Info)
                    .OfType<StorageSmartInfo>().ToDictionary(x => x.Index);
                _nextHealth = Environment.TickCount64 + 10000;
            }
            var stats = new Dictionary<int, (string[] Letters, double Read, double Write)>();
            using var query = new ManagementObjectSearcher(
                "SELECT Name, DiskReadBytesPersec, DiskWriteBytesPersec FROM Win32_PerfFormattedData_PerfDisk_PhysicalDisk");
            query.Options.Timeout = TimeSpan.FromSeconds(3);
            using var rows = query.Get();
            foreach (ManagementObject row in rows)
            using (row)
            {
                if (row["Name"] is not string label) continue;
                var parts = label.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0 || !int.TryParse(parts[0], out int disk)) continue;
                stats[disk] = (parts.Skip(1).ToArray(), Convert.ToDouble(row["DiskReadBytesPersec"]),
                    Convert.ToDouble(row["DiskWriteBytesPersec"]));
            }
            foreach (var disk in drives)
            {
                void Add(string type, string name, double value, int index = 0) =>
                    samples.Add(new("Storage", disk.Name, null, type, name, index, value, false, null,
                        "/storage/" + disk.Number.ToString(CultureInfo.InvariantCulture)));
                const double gb = 1024d * 1024 * 1024;
                Add("Data", "Total Space", disk.Size / gb);
                if (_health.TryGetValue(disk.Number, out var health) && health.TemperatureCelsius is { } temp &&
                    string.Equals(health.Model?.Trim(), disk.Name, StringComparison.OrdinalIgnoreCase))
                    Add("Temperature", "Composite", temp);
                if (!stats.TryGetValue(disk.Number, out var perf)) continue;
                Add("Throughput", "Read Rate", perf.Read);
                Add("Throughput", "Write Rate", perf.Write, 1);
                long free = 0;
                bool known = false;
                foreach (string letter in perf.Letters)
                {
                    if (letter.Length != 2 || !char.IsAsciiLetter(letter[0]) || letter[1] != ':') continue;
                    var volume = new DriveInfo(letter);
                    if (volume.DriveType != DriveType.Fixed || !volume.IsReady) continue;
                    free += volume.TotalFreeSpace;
                    known = true;
                }
                if (known) Add("Data", "Free Space", free / gb, 1);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(ex.GetType().Name);
        }
        return samples.ToArray();
    }
}
