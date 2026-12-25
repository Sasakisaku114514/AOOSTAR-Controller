using AOOSTAR.Adapters.Lhm;
using AOOSTAR.AgentService.Composition;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;

namespace AOOSTAR.Guardian.Tests;

public sealed class IntegratedGraphicsTests
{
    private const string Name = "AMD Radeon(TM) 8060S Graphics";

    [Fact]
    public void EveryKnownCpuHasAnExplicitGraphicsChoice()
    {
        foreach (var cpu in MachineCatalog.All.SelectMany(m => m.Cpus))
        {
            if (cpu.Token is "7435hs" or MachineCatalog.TokenOther)
                Assert.Null(cpu.IntegratedGpu);
            else
            {
                Assert.False(string.IsNullOrWhiteSpace(cpu.IntegratedGpu), cpu.Token);
                Assert.Contains(cpu.IntegratedGpu, cpu.HardwareLabel);
            }
        }

        Assert.Equal(["nex395", "nex395s"], MachineCatalog.All.Where(m => m.Matches("8060S")).Select(m => m.Token));
        Assert.Contains(MachineCatalog.All, m => m.Token == "maco" && m.Matches("6850H 680M"));
    }

    [Theory]
    [InlineData("6850h", "AMD Radeon(TM) 680M Graphics")]
    [InlineData("7735u", "AMD Radeon(TM) Graphics")]
    [InlineData("7940hx", "Radeon 610M")]
    [InlineData("h255", "AMD Radeon 780M")]
    [InlineData("hx470", "AMD Radeon™ 890M Graphics")]
    [InlineData("max395", Name)]
    [InlineData("max395s", "AMD Radeon 8060s")]
    [InlineData("125h", "Intel(R) Arc(TM) Graphics")]
    [InlineData("155h", "Intel(R) Arc(TM) Graphics (8-Cores)")]
    [InlineData("12900hk", "Intel(R) Iris(R) Xe Graphics")]
    [InlineData("13900h", "Intel(R) UHD Graphics")]
    [InlineData("n100", "Intel UHD Graphics")]
    [InlineData("n150", "Intel(R) Graphics")]
    public void MatchesRealDriverNames(string cpu, string name) =>
        Assert.True(IntegratedGraphics.IsIntegratedGpu(name, cpu));

    [Theory]
    [InlineData("AMD Radeon RX 7600M")]
    [InlineData("NVIDIA GeForce GTX 780M")]
    [InlineData("Intel(R) Arc(TM) A770 Graphics")]
    [InlineData("AMD Radeon 8060S Virtual Display")]
    [InlineData("AMD Radeon 8060SX")]
    [InlineData("GameViewer Virtual Display Adapter")]
    [InlineData("AMD Radeon(TM) Graphics")]
    public void DoesNotGuess(string name) => Assert.False(IntegratedGraphics.IsIntegratedGpu(name, "7435hs"));

    private static LhmSensorSnapshot S(string type, string label, double? value, string instance = "0") =>
        new("GpuAmd", Name, null, type, label, 0, value, false, null, instance);

    [Fact]
    public void NEX395ReportsTheActualGpuAndDoesNotMixPowerOrMemoryDomains()
    {
        var frame = new SensorMap().Map([
            S("Temperature", "GPU VR SoC", 43), S("Power", "GPU Package", 75),
            S("Power", "GPU Core", 2), S("Clock", "GPU Core", 1200),
            S("SmallData", "GPU Memory Total", 16384), S("SmallData", "D3D Dedicated Memory Total", 16208),
            S("SmallData", "D3D Shared Memory Used", 204), S("SmallData", "GPU Memory Used", 4608),
            S("Load", "D3D 3D", 0)
        ], DateTimeOffset.UtcNow, [new(Name, 39, 8, null)]);
        using var facts = new LiveFacts(null, () => [new GpuAdapterInfo(Name, 3200, true, false, PciId: "1002:1586")], "max395");
        facts.UpdateGpuAdapters(frame);
        var gpu = Assert.Single(facts.GpuAdapters!);
        Assert.True(gpu.IsIntegrated);
        Assert.Equal("1002:1586", gpu.PciId);
        Assert.Equal(16384, gpu.MemoryTotalMb);
        double? Read(string id) => frame.Single(r => r.Id.Canonical == $"gpu.{gpu.Id}.{id}").Value;
        Assert.Equal(0, Read("load"));
        Assert.Equal(2, Read("power"));
        Assert.Equal(39, Read("temperature"));
        Assert.Equal(1200, Read("clock.core"));
        Assert.Equal(4608, Read("memory.used"));
        Assert.Equal(204, Read("shared.used"));
    }

    [Fact]
    public void AmbiguousAdaptersAndMissingSensorsDoNotInheritOtherReadings()
    {
        var frame = new SensorMap().Map([
            S("Temperature", "GPU VR SoC", 43), S("Power", "GPU Package", 75), S("Power", "GPU Core", double.NaN),
            S("Load", "D3D 3D", 2), S("Load", "D3D 3D", 12, "1")
        ], DateTimeOffset.UtcNow, [new(Name, 39, 10, null)]);
        Assert.DoesNotContain(frame, v => v.Kind is SensorKind.Temperature or SensorKind.Power);
        using var facts = new LiveFacts(null, () => [new GpuAdapterInfo(Name, 3200, true, false, PciId: "1002:1586")]);
        facts.UpdateGpuAdapters(frame);
        Assert.Equal(2, facts.GpuAdapters!.Count);
        Assert.All(facts.GpuAdapters!, g => Assert.Null(g.PciId));
    }

    [Fact]
    public void WddmTemperatureAloneDoesNotManufactureWatts()
    {
        var readings = new SensorMap().Map([], DateTimeOffset.UtcNow, [new("Intel(R) Arc(TM) Graphics", 47, 15, null)]);
        var sample = Assert.Single(readings);
        Assert.Equal(SensorKind.Temperature, sample.Kind);
        Assert.Equal(47, sample.Value);
    }
}
