using System.Text.Json;

namespace AOOSTAR.Linux.Tests;

public sealed class ProbeTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("aoostar-probe-");
    private Probe Create() => new(new LinuxFiles(root.FullName));
    private const string Dmi = "sys/class/dmi/id/";
    private const string Chip = "sys/class/hwmon/hwmon2/";
    private const string Usb = "sys/bus/usb/devices/";

    private void Write(string path, string value)
    {
        var file = Path.Combine(root.FullName, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, value);
    }

    public void Dispose() => root.Delete(recursive: true);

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
