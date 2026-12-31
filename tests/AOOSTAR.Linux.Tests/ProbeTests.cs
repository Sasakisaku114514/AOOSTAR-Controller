using System.Buffers.Binary;
using System.Text.Json;

namespace AOOSTAR.Linux.Tests;

public sealed class ProbeTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("aoostar-probe-");
    private Probe Create() => new(new LinuxFiles(root.FullName));
    private const string Dmi = "sys/class/dmi/id/";
    private const string Chip = "sys/class/hwmon/hwmon2/";
    private const string Gpu = "sys/class/drm/card3/device/";
    private const string Usb = "sys/bus/usb/devices/";

    private void Write(string path, string value)
    {
        var file = Path.Combine(root.FullName, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, value);
    }

    public void Dispose() => root.Delete(recursive: true);

    [Fact]
    public void DeviceCopyAndReportsOmitSerialNumbersAndDoNotOverwrite()
    {
        Write(Dmi + "bios_version", "1.03");
        Write(Dmi + "bios_date", "01/31/2025");
        Write(Dmi + "product_serial", "my-personal-serial");
        var s = Create().Sample();
        var text = Desktop.DeviceText(s, "NEX");
        Assert.Contains("1.03", text);
        Assert.Contains("2025-01-31", text);
        Assert.DoesNotContain("my-personal-serial", text);
        var path = Desktop.ExportSnapshot(s, true, root.FullName);
        Assert.NotEqual(path, Desktop.ExportSnapshot(s, true, root.FullName));
        Assert.DoesNotContain("my-personal-serial", File.ReadAllText(path));
        if (OperatingSystem.IsLinux())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public void PhysicalDisksKeepPartitionAndRootSeparateAndNeverReadSerials()
    {
        const string disk = "sys/class/block/nvme0n1";
        Write(disk + "/removable", "0");
        Write(disk + "/size", "20000");
        Write(disk + "/device/model", "Sample SSD");
        Write(disk + "/device/serial", "personal-data");
        Write(disk + "/device/device/current_link_speed", "16.0 GT/s PCIe");
        Write(disk + "/device/device/current_link_width", "4");
        Write(disk + "/nvme0n1p1/partition", "1");
        Write(disk + "p1/partition", "1");
        Write(disk + "p1/size", "19000");
        Write(disk + "p1/dev", "259:1");
        Write("proc/self/mountinfo", "100 1 259:1 / / rw - ext4 /dev/nvme0n1p1 rw");
        Write("sys/class/block/sda/removable", "1");
        Write("sys/class/block/sda/size", "8000");
        var sample = Create().Sample();
        var d = Assert.Single(sample.Disks);
        Assert.Equal("PCIe 4.0 ×4", d.Link);
        Assert.Equal(20000 * 512, d.SizeBytes);
        Assert.Null(d.Smart);
        var partition = Assert.Single(d.Partitions);
        Assert.True(partition.Root);
        Assert.Equal(19000 * 512, partition.SizeBytes);
        Assert.Null(partition.Space);
        Assert.DoesNotContain("personal-data", sample.ToJson());
        Assert.Contains("暂无数据", Report.Text(sample, true));
        Assert.Contains("nvme0n1p1", Report.Html(sample, false));
        Assert.Contains("nvme0n1p1", Report.Text(sample, true));
        Write(disk + "/device/device/current_link_width", "0");
        Assert.Null(Assert.Single(Create().Sample().Disks).Link);
    }

    [Theory]
    [InlineData("[1798621294,[],12650,308]", true, false, 12650)]
    [InlineData("[1798621294,[\"reliability\"],1,308]", true, true, 1)]
    [InlineData("[1798621294,true,10800,308]", false, true, 3)]
    public void CachedHealthUsesCorrectTimeUnits(string data, bool nvme, bool warning, long hours)
    {
        using var parsed = JsonDocument.Parse(data);
        var health = DiskMonitor.ParseHealth(parsed.RootElement.EnumerateArray().ToArray(), nvme);
        Assert.NotNull(health);
        Assert.Equal(warning, health.Warning);
        Assert.Equal(hours, health.PowerOnHours);
        Assert.Equal(34.9, health.TemperatureC);
    }

    [Theory]
    [InlineData("[0,[],0,0]")]
    [InlineData("[1798621294,null,0,0]")]
    [InlineData("[]")]
    public void MissingSmartIsNotHealthy(string data)
    {
        using var parsed = JsonDocument.Parse(data);
        Assert.Null(DiskMonitor.ParseHealth(parsed.RootElement.EnumerateArray().ToArray(), true));
    }

    [Fact]
    public void CpuFrequencyRejectsInvalidReadings()
    {
        Write("proc/cpuinfo", "cpu MHz : 1800.5\ncpu MHz : NaN\ncpu MHz : 0\ncpu MHz : 2999.5\nmicrocode : 0xa");
        var cpu = Create().Sample().Cpu;
        Assert.Equal(2400, cpu?.FrequencyMhz);
        Assert.Equal("0xa", cpu?.Microcode);
    }

    [Theory]
    [InlineData("Debian GNU/Linux 13", "6.14.8-2-pve", true)]
    [InlineData("Ubuntu 24.04 LTS", "6.8.0-31-generic", false)]
    [InlineData("fnOS", "6.12.0-vendor", false)]
    [InlineData("geakOS", "6.6-custom", false)]
    public void KernelAndOperatingSystemAreIndependent(string os, string kernel, bool pve)
    {
        Write("etc/os-release", $"ID=test\nPRETTY_NAME=\"{os}\"\n");
        Write("proc/sys/kernel/osrelease", kernel);
        var s = Create().Sample();
        Assert.Equal(os, s.Os);
        Assert.Equal(kernel, s.Kernel);
        Assert.Equal(pve, s.PveKernel);
        Assert.Equal("unconfirmed", s.Environment);
    }

    [Fact]
    public void ReadsWithoutSysfsAndWithoutEtc()
    {
        Write("usr/lib/os-release", "ID=debian");
        var s = Create().Sample();
        Assert.Equal("debian", s.Os);
        Assert.Null(s.CpuPercent);
        Assert.Null(s.Machine);
        Assert.Null(s.UsbPanelCandidates);
        Assert.Empty(s.Sensors);
        Assert.Empty(s.Graphics);
        Assert.Contains("未发现可用", Report.Html(s, true));
        Assert.Contains("—", Report.Text(s, false));
    }

    [Theory]
    [InlineData("GEM12", "AuthenticAMD", "AMD Ryzen 7 PRO 8845HS", "GEM12+ Pro")]
    [InlineData("AOOSTAR GEM12 Pro", "AuthenticAMD", "AMD Ryzen 7 PRO 8845HS", "GEM12 Pro")]
    [InlineData("WTR Max", "GenuineIntel", "Intel Core i5-1235U", "WTR Max Intel")]
    [InlineData("WTR Max", "AuthenticAMD", "AMD Ryzen 7 8845HS", "WTR Max AMD")]
    [InlineData("WTR Max Intel", "AuthenticAMD", "AMD Ryzen 7 8845HS", null)]
    [InlineData("MACO", "AuthenticAMD", "AMD Ryzen 7 PRO 6850H", "MACO")]
    [InlineData("Default string", "AuthenticAMD", "AMD Ryzen 7 PRO 6850H", null)]
    public void MatchesBoardAndProcessorOnlyAsDisplayHints(string board, string vendor, string cpu, string? expected)
    {
        Write(Dmi + "board_name", board);
        Write(Dmi + "bios_date", "04/30/2026");
        Write("proc/cpuinfo", $"vendor_id\t: {vendor}\nmodel name\t: {cpu}");
        var s = Create().Sample();
        Assert.Equal(expected, s.Machine);
        Assert.Equal("2026-04-30", s.BiosDate);
        Assert.False(s.HardwareWrites);
    }

    [Theory]
    [InlineData("TianBei", "HCAIMAX-MI2", "395", "NEX 395")]
    [InlineData("TianBei", "HCAIMAX-MI2", "395S", null)]
    [InlineData("TianBei", "HCAIMAX-MI2", "3950", null)]
    [InlineData("TianBei", "HCAIMAX-MI2 Pro", "395", null)]
    [InlineData("Other", "HCAIMAX-MI2", "395", null)]
    public void Nex395FirmwareAliasIsDisplayOnly(string maker, string product, string sku, string? expected)
    {
        Write(Dmi + "sys_vendor", maker);
        Write(Dmi + "product_name", product);
        Write(Dmi + "board_name", product);
        Write("proc/cpuinfo", $"vendor_id : AuthenticAMD\nmodel name : AMD RYZEN AI MAX+ {sku} w/ Radeon 8060S");
        var sample = Create().Sample();
        Assert.Equal(expected, sample.Machine);
        Assert.False(sample.HardwareWrites);
    }

    [Theory]
    [InlineData(".dockerenv", "", "container")]
    [InlineData("run/systemd/container", "lxc", "container")]
    [InlineData("proc/1/cgroup", "0::/lxc/100", "container")]
    [InlineData("sys/class/dmi/id/sys_vendor", "QEMU", "vm")]
    [InlineData("proc/cpuinfo", "flags\t: sse avx2 hypervisor", "vm")]
    public void GuestDoesNotReportHostIdentity(string path, string marker, string expected)
    {
        Write(Dmi + "product_name", "GEM12 Pro");
        Write(Dmi + "bios_date", "2026-01-02");
        Write(path, marker);
        var s = Create().Sample();
        Assert.Equal(expected, s.Environment);
        Assert.Null(s.Machine);
        Assert.Null(s.BiosDate);
    }

    [Fact]
    public void CountsSocketsAndThreadsWithoutGuessingMissingCoreIds()
    {
        var cpu = string.Join("\r\n\r\n", Enumerable.Range(0, 4).Select(i =>
            $"processor : {i}\r\nphysical id : {i / 2}\r\ncore id : 0\r\nflags : {new string('x', 1500)}"));
        Write("proc/cpuinfo", cpu);
        var s = Create().Sample();
        Assert.Equal(2, s.Cores);
        Assert.Equal(4, s.Threads);
        Assert.Null(Probe.Topology(cpu + "\n\nprocessor : 4").Cores);
    }

    [Fact]
    public void DoesNotDoubleCountGuestTimeAndRejectsCounterReset()
    {
        var probe = Create();
        Write("proc/stat", "cpu  10 0 10 80 0 0 0 0 2 0\ncpu0 10");
        Assert.Null(probe.CpuUsage());
        Write("proc/stat", "cpu  30 0 15 150 5 0 0 0 12 0");
        Assert.Equal(25d, probe.CpuUsage());
        Write("proc/stat", "cpu 1 2 3 4");
        Assert.Null(probe.CpuUsage());
    }

    [Fact]
    public void KeepsKernelMemoryUnitsAndRejectsInconsistentSamples()
    {
        Write("proc/meminfo", "MemTotal:  1048576 kB\nMemAvailable:  524288 kB\n");
        var s = Create().Sample();
        Assert.Equal(524288, s.MemoryAvailableKiB);
        Assert.Contains("0.5 GiB", Report.Text(s, false));
        Write("proc/meminfo", "MemTotal: 1 kB\nMemAvailable: 2 kB");
        Assert.Null(Create().Sample().MemoryAvailableKiB);
    }

    [Fact]
    public void ConvertsOnlyReadableInputsAndPreservesZeroRpm()
    {
        Write(Chip + "name", "k10temp");
        Write(Chip + "temp1_input", "42625");
        Write(Chip + "temp1_label", "Tctl");
        Write(Chip + "temp2_input", "110000");
        Write(Chip + "temp2_fault", "1");
        Write(Chip + "fan1_input", "0");
        Write(Chip + "fan2_input", "1200");
        Write(Chip + "fan2_enable", "0");
        Write(Chip + "fan3_input", "N/A");
        Write(Chip + "power1_average", "12800000");
        Write(Chip + "power2_input", "5000000");
        Write(Chip + "pwm1", "129");
        Write(Chip + "temp1_max", "93000");
        var s = Create().Sample();
        Assert.Equal(4, s.Sensors.Count);
        Assert.Equal(3, s.UnavailableInputs);
        Assert.Contains(s.Sensors, r => r is { Unit: "°C", Label: "Tctl", Value: 42.625 });
        Assert.Contains(s.Sensors, r => r is { Unit: "RPM", Value: 0 });
        Assert.Contains(s.Sensors, r => r is { Unit: "W", Value: 12.8 });
        Assert.Contains(s.Sensors, r => r is { Unit: "W", Value: 5 });
        Assert.Equal("129", File.ReadAllText(Path.Combine(root.FullName, Chip + "pwm1")));
    }

    [Fact]
    public void ExcludesConnectorsAndInvalidVram()
    {
        foreach (var name in new[] { "card0", "card0-HDMI-A-1" })
        {
            var dir = $"sys/class/drm/{name}/device/";
            Write(dir + "vendor", "0x1002");
            Write(dir + "device", "0x15bf");
            Write(dir + "gpu_busy_percent", "0");
            Write(dir + "mem_info_vram_used", "4096");
            Write(dir + "mem_info_vram_total", "2048");
        }
        var card = Assert.Single(Create().Sample().Graphics);
        Assert.Equal("1002:15bf", card.PciId);
        Assert.Equal(0, card.BusyPercent);
        Assert.Null(card.VramUsedBytes);
        Assert.Equal(2048, card.VramTotalBytes);
    }

    private byte[] ApuMetrics()
    {
        Write("proc/cpuinfo", "vendor_id : AuthenticAMD\nmodel name : AMD RYZEN AI MAX+ 395 w/ Radeon 8060S");
        Write(Gpu + "vendor", "0x1002");
        Write(Gpu + "device", "0x1586");
        var bytes = new byte[264];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, 264);
        bytes[2] = 3;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(120), 12512);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(124), 23);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(132), 741);
        return bytes;
    }

    private void SaveMetrics(byte[] data) => File.WriteAllBytes(Path.Combine(root.FullName, Gpu, "gpu_metrics"), data);

    [Fact]
    public void SeparatesSharedMemoryAndApuDomainsFromVramAndOtherCards()
    {
        SaveMetrics(ApuMetrics());
        Write(Gpu + "mem_info_vram_total", "536870912");
        Write(Gpu + "mem_info_vram_used", "268435456");
        Write(Gpu + "mem_info_gtt_total", "51539607552");
        Write(Gpu + "mem_info_gtt_used", "0");
        Write(Gpu + "hwmon/hwmon2/name", "amdgpu");
        foreach (var chip in new[] { Chip, "sys/class/hwmon/hwmon0/" })
        {
            Write(chip + "name", "amdgpu");
            Write(chip + "power1_label", "PPT");
            Write(chip + "power1_input", "17500000");
        }
        Write(Chip + "power1_average", "13560000");
        var s = Create().Sample();
        var gpu = Assert.Single(s.Graphics);
        Assert.Equal("Radeon 8060S", gpu.Model);
        Assert.Equal(0, gpu.GttUsedBytes);
        Assert.Equal(51539607552L, gpu.GttTotalBytes);
        Assert.Equal(536870912L, gpu.VramTotalBytes);
        Assert.Equal(4, s.Sensors.Count);
        Assert.Contains(s.Sensors, r => r is { Channel: "hwmon0/power1_input", Domain: null });
        Assert.Contains(s.Sensors, r => r is { Domain: PowerDomain.IntegratedGraphics, Value: 0.023 });
        Assert.Contains(s.Sensors, r => r is { Domain: PowerDomain.CpuCores, Value: 0.741 });
        Assert.True(Report.PrimaryPower(s.Sensors) is { Domain: PowerDomain.Apu, Value: 13.56 });
        Assert.Contains("共享内存 (GTT) 0 MiB / 48 GiB", Report.Text(s, true));
        Assert.Contains("VRAM 256 MiB / 512 MiB", Report.Html(s, false));
        Assert.Contains("APU power (PPT)", Report.Html(s, false));
        Assert.Contains("核显功耗", Report.Text(s, true));
        Assert.Contains("\"domain\":\"CpuCores\"", s.ToJson(false));
        Assert.Contains("\"gttTotalBytes\":51539607552", s.ToJson(false));
    }

    [Fact]
    public void SkipsUnknownFormatsSuspendedDevicesAndInvalidGtt()
    {
        var bytes = ApuMetrics();
        Write(Gpu + "mem_info_gtt_total", "1");
        Write(Gpu + "mem_info_gtt_used", "2");
        SaveMetrics(bytes[..200]);
        var sample = Create().Sample();
        Assert.Null(Assert.Single(sample.Graphics).GttUsedBytes);
        Assert.Empty(sample.Sensors);
        bytes[3] = 1;
        SaveMetrics(bytes);
        Assert.Empty(Create().Sample().Sensors);
        bytes[3] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(124), uint.MaxValue);
        SaveMetrics(bytes);
        var sensors = Create().Sample().Sensors;
        Assert.Equal(2, sensors.Count);
        Assert.Contains(sensors, r => r is { Domain: PowerDomain.Apu, Value: 12.512 });
        Write(Gpu + "power/runtime_status", "suspended");
        Assert.Empty(Create().Sample().Sensors);
        Write(Gpu + "power/runtime_status", "active");
        Write(Gpu + "device", "0x15bf");
        var other = Create().Sample();
        Assert.Null(Assert.Single(other.Graphics).Model);
        Assert.Empty(other.Sensors);
    }

    private sealed class TestClock : TimeProvider
    {
        public long Milliseconds { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    [Fact]
    public void RaplUsesElapsedTimeAndNeverBridgesPausesOrUnreadableCounters()
    {
        if (OperatingSystem.IsWindows()) return; // The kernel zone name contains a colon.
        const string path = "sys/class/powercap/intel-rapl:0/";
        Write(path + "name", "package-0");
        Write(path + "max_energy_range_uj", "100000000");
        Write(path + "energy_uj", "69000000");
        var clock = new TestClock();
        var probe = new Probe(new LinuxFiles(root.FullName), clock: clock);
        probe.StartInterval();
        Reading? Read(long delay, string value)
        {
            clock.Milliseconds += delay;
            Write(path + "energy_uj", value);
            return Report.PrimaryPower(probe.Sample().Sensors);
        }
        Assert.True(Read(2000, "95000000") is { Domain: PowerDomain.CpuPackage, Value: 13 });
        Assert.Equal(14, Read(500, "2000000")?.Value);
        Assert.Null(Read(500, "0"));
        Assert.Null(Read(500, ""));
        Assert.Null(Read(500, "4000000"));
        Assert.Null(Read(20000, "5000000"));
        clock.Milliseconds += 3000;
        Write(path + "energy_uj", "50000000");
        probe.StartInterval();
        Assert.Equal(15, Read(1000, "65000000")?.Value);
    }

    [Fact]
    public void CountsOnlyMatchingUsbDevicesOnce()
    {
        foreach (var device in new[] { "1-1", "1-1:1.0", "2-1" }.Where(d =>
                     !OperatingSystem.IsWindows() || !d.Contains(':')))
        {
            Write(Usb + device + "/idVendor", "0416");
            Write(Usb + device + "/idProduct", device == "2-1" ? "90a0" : "90A1");
        }
        Assert.Equal(1, Create().Sample().UsbPanelCandidates);
    }

    [Fact]
    public void EscapesUntrustedLabelsAndOmitsSerialNumbers()
    {
        Write("etc/os-release", "PRETTY_NAME=<script>alert(1)</script>");
        Write(Chip + "temp1_input", "50000");
        Write(Chip + "temp1_label", "<img onerror=fail>");
        Write(Dmi + "product_serial", "PRIVATE_SERIAL");
        Write("etc/machine-id", "PRIVATE_ID");
        var s = Create().Sample();
        var html = Report.Html(s, true);
        Assert.DoesNotContain("<script>", html);
        Assert.DoesNotContain("<img", html);
        Assert.Contains("&lt;img", html);
        var json = JsonSerializer.Serialize(s, ReportJson.Default.Snapshot);
        Assert.DoesNotContain("PRIVATE", json);
        Assert.Contains("\"hardwareWrites\": false", json);
        Assert.Contains("\"cpuPercent\": null", json);
    }

    [Fact]
    public void MissingCpuTicksDoNotBridgeTwoSamplingIntervals()
    {
        var probe = Create();
        Write("proc/stat", "cpu 20 0 0 80");
        Assert.Null(probe.CpuUsage());
        Write("proc/stat", "cpu 100 ? 0 100");
        Assert.Null(probe.CpuUsage());
        Write("proc/stat", "cpu 200 0 0 100");
        Assert.Null(probe.CpuUsage());
        Write("proc/stat", "cpu 202 0 0 108");
        Assert.Equal(20, probe.CpuUsage());
    }

    [Fact]
    public void FallingWaitCounterInvalidatesOnlyTheAffectedInterval()
    {
        var probe = Create();
        Write("proc/stat", "cpu 50 0 0 40 10 0 0 0");
        Assert.Null(probe.CpuUsage());
        Write("proc/stat", "cpu 60 0 0 52 8 0 0 0");
        Assert.Null(probe.CpuUsage());
        Write("proc/stat", "cpu 70 0 0 62 8 0 0 0");
        Assert.Equal(50, probe.CpuUsage());
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("")]
    public void UnreadableOutputDoesNotBecomeDisconnected(string status)
    {
        Write("sys/class/drm/card0-DP-1/status", "disconnected");
        Write("sys/class/drm/card0-HDMI-A-1/status", status);
        var s = Create().Sample();
        Assert.Null(s.ConnectedDisplays);
        Assert.Contains("无法读取显示状态", Report.Text(s, true));
    }

    [Fact]
    public void ConnectedOutputsAreIncludedInBothReports()
    {
        Write("sys/class/drm/card0-HDMI-A-1/status", "connected");
        Write("sys/class/drm/card1-DP-1/status", "disconnected");
        var s = Create().Sample();
        Assert.Contains("card0-HDMI-A-1", Report.Text(s, true));
        Assert.Contains("card0-HDMI-A-1", Report.Html(s, false));
        Assert.DoesNotContain("card1-DP-1", Report.Html(s, false));
        Assert.Contains("&lt;test&gt;", Report.Html(s with { ConnectedDisplays = ["<test>"] }, true));
    }

    [Fact]
    public async Task CancellationDuringReadCannotPublishAStaleSample()
    {
        using var stop = new CancellationTokenSource();
        var monitor = new LinuxMonitor(new Probe(new LinuxFiles(root.FullName), () =>
        {
            stop.Cancel();
            return null;
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => monitor.ReadAsync(stop.Token));
    }
}
