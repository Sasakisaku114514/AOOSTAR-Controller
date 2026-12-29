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
    public async Task CoreSupportsCancellationAndBothJsonModes()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var probe = new Probe(new LinuxFiles(root.FullName), () => new(100, 60, 30));
            var monitor = new LinuxMonitor(probe);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => monitor.ReadAsync(new CancellationToken(true)));
            var s = await monitor.ReadAsync();
            Assert.Equal("0.1.0-preview.2", s.Version);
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
