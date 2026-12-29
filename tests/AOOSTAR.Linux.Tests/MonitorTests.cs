using System.Text.Json;

namespace AOOSTAR.Linux.Tests;

public sealed class MonitorTests
{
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
