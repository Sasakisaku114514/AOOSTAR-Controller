using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace AOOSTAR.Linux.Tests;

public sealed class MonitorTests
{
    [Theory]
    [InlineData("Failed to set property ActiveProfile: Access denied", true)]
    [InlineData("Not authorized to perform operation", true)]
    [InlineData("Connection timed out", false)]
    public void DesktopSeparatesPolicyDenialFromServiceFailure(string message, bool expected) =>
        Assert.Equal(expected, SystemBus.Denied(message));

    [Fact]
    public void LoginToggleRoundTripsAndLeavesExternalFilesUntouched()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(dir.FullName, "monitor.desktop");
            var entry = new LoginEntry(path, "aoostar-linux --desktop");
            Assert.False(entry.State());
            Assert.True(entry.Set(true));
            Assert.True(entry.State());
            Assert.True(entry.Set(false));
            Assert.False(File.Exists(path));
            File.WriteAllText(path, "existing desktop file");
            Assert.Null(entry.State());
            Assert.False(entry.Set(false));
            Assert.False(entry.Set(true));
            Assert.Equal("existing desktop file", File.ReadAllText(path));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void SystemProfilesRequireListedModeAndSuccessfulReadback()
    {
        SystemProfiles current = new("balanced", ["balanced", "performance", "unsupported"]);
        Assert.False(Desktop.ApplyProfile("unsupported", () => current, _ => throw new Exception()));
        Assert.False(Desktop.ApplyProfile("power-saver", () => current, _ => throw new Exception()));
        Assert.True(Desktop.ApplyProfile("balanced", () => current, _ => throw new Exception()));
        Assert.False(Desktop.ApplyProfile("performance", () => current, _ => false));
        Assert.False(Desktop.ApplyProfile("performance", () => current, _ => true));
        Assert.True(Desktop.ApplyProfile("performance", () => current, mode =>
        {
            current = current with { Active = mode };
            return true;
        }));
    }

    [Fact]
    public void SettingsPersistAndFallBackWhenCorrupt()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string file = Path.Combine(dir.FullName, "desktop.json");
            new Preferences { Interval = 500, Language = "de", Model = "nex", KeepAbove = true }.Save(file);
            var p = Preferences.Load(file);
            Assert.Equal("de", p.Language);
            Assert.True(p.KeepAbove);
            Assert.Equal("nex", p.Model);
            Assert.Equal(500, p.Interval);
            p.Interval = -1;
            p.Save(file);
            Assert.Equal(2000, Preferences.Load(file).Interval);
            File.WriteAllText(file, "{");
            Assert.True(Preferences.Load(file).ConfirmExit);
            Assert.Single(dir.GetFiles());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void DesktopLanguagesIncludeTranslatedLabelsAndModePrompt()
    {
        Assert.Equal(7, DesktopLanguage.Choices.Distinct().Count());
        foreach (var lang in Enumerable.Range(0, DesktopLanguage.Choices.Length))
        {
            var label = DesktopLanguage.Translate(lang, "Settings", "设置中心");
            Assert.NotEmpty(label);
            if (DesktopLanguage.Choices[lang].Code != "en") Assert.NotEqual("Settings", label);
            var format = DesktopLanguage.Translate(lang, "Switch to {0}?", "切换至 {0}？这会影响所有应用，不会改写瓦数上限或风扇设置。");
            Assert.Contains("balanced", string.Format(format, "balanced"));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("v2 package-0 13500\n")]
    [InlineData("v1 core 13500\n")]
    [InlineData("v1 package-0 13500")]
    [InlineData("v1 package-0 -123\n")]
    [InlineData("v1 package-0 1000001\n")]
    [InlineData("v1 package-0 1\n2\n")]
    public void RejectsInvalidPackageMessages(string line) =>
        Assert.Null(PackagePowerSocket.Parse(Encoding.ASCII.GetBytes(line)));

    [Fact]
    public void PackagePrecedesPptAndZeroIsPreserved()
    {
        var apu = new Reading("amdgpu", "hwmon4/power1_average", "PPT", 13, "W") { Domain = PowerDomain.Apu };
        var package = PackagePowerSocket.Parse("v1 package-0 0\n"u8);
        Assert.NotNull(package);
        Assert.Equal(0, package.Value);
        Assert.Same(package, Report.PrimaryPower([apu, package]));
        Assert.Same(apu, Report.PrimaryPower([apu]));
    }

    [Fact]
    public async Task PackageSampleSupportsPartialFramesCancellationAndDisconnect()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("rapl-");
        try
        {
            var path = Path.Combine(root.FullName, "power");
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var ct = stop.Token;
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen(4);
            var monitor = new LinuxMonitor(new Probe(new LinuxFiles(root.FullName)), path);
            var task = monitor.ReadAsync(ct);
            using (var peer = await listener.AcceptAsync(ct))
            {
                await peer.SendAsync("v1 package-"u8.ToArray(), SocketFlags.None, ct);
                await peer.SendAsync("0 11760\n"u8.ToArray(), SocketFlags.None, ct);
            }
            var sample = await task;
            Assert.True(Assert.Single(sample.Sensors) is { Domain: PowerDomain.CpuPackage, Value: 11.76 });
            Assert.Contains("CPU 封装功耗", Report.Html(sample, true));
            Assert.Contains("CPU package", Report.Text(sample, false));
            using var pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var read = PackagePowerSocket.ReadAsync(path, pending.Token);
            using (var peer = await listener.AcceptAsync(ct))
            {
                pending.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
            }
            listener.Dispose();
            Assert.Empty((await monitor.ReadAsync(ct)).Sensors);
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(100, 40, 41)]
    [InlineData(0, 0, 0)]
    [InlineData(100, 101, 40)]
    [InlineData(100, 60, -1)]
    public void RejectsInvalidSpaceCounters(long total, long free, long available) =>
        Assert.Null(VolumeSpace.FromCounters(total, free, available));

    [Fact]
    public void ReservedSpaceDoesNotBecomeUsedSpace()
    {
        var disk = VolumeSpace.FromCounters(100, 40, 30);
        Assert.Equal(new VolumeSpace(100, 60, 30), disk);
        Assert.Equal(new VolumeSpace(100, 100, 0), VolumeSpace.FromCounters(100, 0, 0));
    }

    [Fact]
    public void OnlyConnectedOutputsAppearAndUnreadableIsNotDisconnected()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var probe = new Probe(new LinuxFiles(root.FullName));
            Assert.Null(probe.Sample().ConnectedDisplays);
            void Port(string name, string status)
            {
                var port = root.CreateSubdirectory("sys/class/drm/" + name);
                File.WriteAllText(Path.Combine(port.FullName, "status"), status);
            }
            Port("card0-DP-1", "unknown");
            Assert.Null(probe.Sample().ConnectedDisplays);
            Port("card0-DP-1", "disconnected");
            Assert.Empty(probe.Sample().ConnectedDisplays!);
            Port("card0-HDMI-A-1", "connected\n");
            Port("card1-eDP-1", "connected");
            Port("cardx-HDMI-A-1", "connected");
            Assert.Equal(["card0-HDMI-A-1", "card1-eDP-1"], probe.Sample().ConnectedDisplays);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task CoreSupportsCancellationAndBothJsonModes()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var probe = new Probe(new LinuxFiles(root.FullName), () => new(100, 60, 30));
            var monitor = new LinuxMonitor(probe);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => monitor.ReadAsync(new CancellationToken(true)));
            var s = await monitor.ReadAsync();
            Assert.Equal("0.1.0-preview.4", s.Version);
            var line = s.ToJson(indented: false);
            Assert.DoesNotContain("\n", line);
            using var compact = JsonDocument.Parse(line);
            using var pretty = JsonDocument.Parse(s.ToJson());
            Assert.True(JsonElement.DeepEquals(pretty.RootElement, compact.RootElement));
            Assert.Equal(30, compact.RootElement.GetProperty("rootVolume").GetProperty("availableBytes").GetInt64());
            Assert.False(compact.RootElement.GetProperty("hardwareWrites").GetBoolean());
            Assert.Contains("根分区总容量", Report.Html(s, true));
            Assert.Contains("Available space", Report.Text(s, false));
        }
        finally { root.Delete(); }
    }
}
