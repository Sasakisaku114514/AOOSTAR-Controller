using AOOSTAR.Adapters.Smu;
using AOOSTAR.Adapters.SuperIO;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Power;

namespace AOOSTAR.Guardian.Tests;

public sealed class FieldMachineTests
{
    [Theory]
    [InlineData("GEM12", "GEM12")]
    [InlineData("Tianbei GEM12+PRO", "GEM12+ Pro")]
    [InlineData("AOOSTAR GEM12 Plus Pro", "GEM12+ Pro")]
    [InlineData("天钡 GEM12 + Pro", "GEM12+ Pro")]
    public void Pro8845FirmwarePassesPowerAndFanIdentityChecks(string product, string sku)
    {
        const string name = "AMD Ryzen 7 PRO 8845HS w/ Radeon 780M Graphics";
        var gate = new SmuFamilyGate(() => new("AuthenticAMD", 0x19, 0x75), () => product,
            () => "1.01", SmuFamilyGate.MeasuredBiosVersion, () => name).Evaluate();
        Assert.True(gate.Allowed, gate.Detail);
        Assert.Equal(sku, FieldMachines.CapabilitySku(product));
        Assert.True(PowerDefaults.TryResolve(product, "1.01", 0x19, 0x75, name, out var profile));
        Assert.Equal("shared", profile.PresetTable);
        Assert.Equal(70, profile.HardMaxW);
        Assert.Equal(new double[] { 40, 54, 65 }, profile.Presets.Select(p => p.PptFastW));
        Assert.Single(SuperIoFanChannelMap.ForModel(gate.FanModel, gate.PrimaryOnly));
    }

    [Theory]
    [InlineData("MACO", "AMD Ryzen 7 PRO 6850H with Radeon Graphics", 0x19, 0x44, 65)]
    [InlineData("MACO-L", "AMD Ryzen 7 7735U", 0x19, 0x44, 35)]
    [InlineData("WORK", "AMD Ryzen 7 H 255 w/ Radeon 780M", 0x19, 0x75, 65)]
    [InlineData("WORK", "AMD Ryzen 7 H255", 0x19, 0x74, 65)]
    [InlineData("GEM12", "AMD Ryzen 7 8845HS", 0x19, 0x75, 65)]
    [InlineData("GEM12+ PRO", "AMD Ryzen 7 PRO 8845HS", 0x19, 0x75, 65)]
    [InlineData("GT37", "AMD Ryzen AI 9 HX 370", 0x1A, 0x24, 54)]
    [InlineData("WORK", "HX 470", 0x1A, 0x24, 65)]
    [InlineData("WORK", "7735U", 0x19, 0x44, 35)]
    [InlineData("MACO", "7735U", 0x19, 0x44, 35)]
    [InlineData("GEM12", "6900HX", 0x19, 0x44, 65)]
    public void TrialChecksPhysicalIdentityAndExposesOneLane(string product, string cpu, uint family, uint model, int fast)
    {
        var gate = new SmuFamilyGate(() => new("AuthenticAMD", family, model), () => product,
            () => "1.00", SmuFamilyGate.MeasuredBiosVersion, () => cpu);
        var verdict = gate.Evaluate();
        Assert.True(verdict.Allowed, verdict.Detail);
        Assert.True(PowerDefaults.TryResolve(product, "1.00", family, model, cpu, out var profile));
        Assert.Equal(fast, profile.Presets[2].PptFastW);
        var maps = SuperIoFanChannelMap.ForModel(verdict.FanModel);
        Assert.True(SuperIoFanChannelMap.TryMatch(maps, "ITE IT8613E", out var map));
        Assert.False(map.IsVerified);
        Assert.True(map.IsTrial);
        Assert.Equal(1, Assert.Single(map.ControlToTach).Key);
        Assert.False(map.TryGetTach(2, out _));
        Assert.False(SuperIoFanChannelMap.TryMatch(maps, "unknown", out _));
    }

    [Theory]
    [InlineData("GT37", "HX 3700", 0x1A, 0x24)]
    [InlineData("GT37", "HX 370", 0x19, 0x75)]
    [InlineData("MACO", "7735HS", 0x19, 0x44)]
    [InlineData("WORK", "HX 370", 0x1A, 0x24)]
    [InlineData("GEM120", "PRO 8845HS", 0x19, 0x75)]
    [InlineData("GEM12", "PRO 8845HS", 0x19, 0x44)]
    [InlineData("WTR MAX", "PRO 8845HS", 0x19, 0x75)]
    [InlineData("GEM12", "7735U", 0x19, 0x44)]
    [InlineData("G-FLIP", "7735U", 0x19, 0x44)]
    [InlineData("Unknown", "7735U", 0x19, 0x44)]
    [InlineData("MACO", "6850H 7735U", 0x19, 0x44)]
    [InlineData("GOD Y", "H255", 0x19, 0x75)]
    [InlineData("GOD Z", "6850H", 0x19, 0x44)]
    public void MismatchedProcessorCannotUnlockEitherWrite(string product, string cpu, uint family, uint model)
    {
        var result = new SmuFamilyGate(() => new("AuthenticAMD", family, model), () => product,
            () => "1.00", SmuFamilyGate.MeasuredBiosVersion, () => cpu).Evaluate();
        Assert.False(result.Allowed);
        Assert.Empty(SuperIoFanChannelMap.ForModel(result.FanModel));
    }

    [Theory]
    [InlineData("maco")]
    [InlineData("macol")]
    [InlineData("work")]
    public void OneCpuFanEvenWithUnusedOrStrayTachs(string sku)
    {
        var layout = FanDisplay.ForDevice(sku, "");
        Assert.Equal(FanLayout.CpuOnly, layout);
        Assert.Equal(new FanDisplay(layout, 1350, null), FanDisplay.Resolve(layout, [(2, 1350), (3, 600)]));
        Assert.Equal(new FanDisplay(layout, 815, null), FanDisplay.Resolve(layout, [(2, 0), (1, 815)]));
        Assert.Equal(new FanDisplay(layout, 0, null), FanDisplay.Resolve(layout, [(3, 0)]));
        Assert.False(FanDisplay.Resolve(layout, []).HasSecond);
    }

    [Fact]
    public void MissingFirstTachNeverRenamesSecondFan()
    {
        foreach (var layout in new[] { FanLayout.CpuSsd, FanLayout.Linked })
            Assert.Equal(new FanDisplay(layout, null, 1234), FanDisplay.Resolve(layout, [(3, 1234)]));
        Assert.Equal(FanLayout.CpuSsd, FanDisplay.ForDevice("aoostaramd", "hx370"));
        Assert.Equal(FanLayout.Numbered, FanDisplay.ForDevice("gt37", "hx370"));
        Assert.Equal(FanLayout.Linked, FanDisplay.ForDevice("nex395", "max395"));
        Assert.Equal(FanLayout.Numbered, FanDisplay.ForDevice("aoostaramd", "8745hs"));
    }
}
