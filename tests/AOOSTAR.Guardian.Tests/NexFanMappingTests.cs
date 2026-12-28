using AOOSTAR.Adapters.Smu;
using AOOSTAR.Adapters.SuperIO;
using AOOSTAR.Domain;

namespace AOOSTAR.Guardian.Tests;

public sealed class NexFanMappingTests
{
    private const string Cpu = "AMD RYZEN AI MAX+ 395 w/ Radeon 8060S";

    private static SmuFamilyVerdict Identify(string product, string bios, string name, uint family, uint model) =>
        new SmuFamilyGate(() => new SmuCpuIdentity("AuthenticAMD", family, model),
            () => product, () => bios, SmuFamilyGate.MeasuredBiosVersion, () => name).Evaluate();

    [Fact]
    public void VerifiedNexUsesOnlyTheTwoMeasuredFans()
    {
        var verdict = Identify("NEX", "1.02", Cpu + "  ", 0x1A, 0x70);
        Assert.True(verdict.Allowed);
        Assert.Equal(MachineModel.Nex395, verdict.FanModel);
        var maps = SuperIoFanChannelMap.ForModel(verdict.FanModel);
        Assert.True(SuperIoFanChannelMap.TryMatch(maps, "ITE IT8613E", out var map));
        Assert.Same(SuperIoFanChannelMap.Nex395, map);
        Assert.True(map.IsVerified);
        Assert.Equal(2, map.ControlToTach.Count);
        Assert.False(map.TryGetTach(0, out _));
        Assert.Equal(1, map.ControlToTach[1]);
        Assert.Equal(2, map.ControlToTach[2]);
        Assert.False(map.TryGetTach(3, out _));
        Assert.False(SuperIoFanChannelMap.TryMatch(maps, "ITE IT8688E", out _));
        Assert.Empty(SuperIoFanChannelMap.ForModel(MachineModel.Nex395S));
    }

    [Theory]
    [InlineData("NEX", "1.02", "AMD RYZEN AI MAX+ 395S w/ Radeon 8060S", 0x1A, 0x70)]
    [InlineData("NEX", "1.03", Cpu, 0x1A, 0x70)]
    [InlineData("NEX", "1.02", Cpu, 0x19, 0x75)]
    [InlineData("NEX", "1.02", "", 0x1A, 0x70)]
    [InlineData("NEX", "1.02", Cpu, 0x1A, 0x24)]
    public void OtherBoardsDoNotInheritTheNexMap(string product, string bios, string name, int family, int model)
    {
        var verdict = Identify(product, bios, name, (uint)family, (uint)model);
        Assert.False(verdict.Allowed);
        Assert.Empty(SuperIoFanChannelMap.ForModel(verdict.FanModel));
    }

    [Fact]
    public void Max395Inside395SUsesThePowerTableWithoutInheritingTheSecondFan()
    {
        var verdict = Identify("NEX 395S", "1.02", Cpu, 0x1A, 0x70);
        Assert.True(verdict.Allowed);
        Assert.Equal(MachineModel.Nex395S, verdict.FanModel);
        Assert.True(verdict.PrimaryOnly);
        var map = Assert.Single(SuperIoFanChannelMap.ForModel(verdict.FanModel, verdict.PrimaryOnly));
        Assert.False(map.TryGetTach(2, out _));
        Assert.True(AOOSTAR.Domain.Power.PowerDefaults.TryResolve("NEX 395S", "1.02", 0x1A, 0x70, Cpu, out var profile));
        Assert.True(profile.IsAiMax395);
    }

    [Fact]
    public void SameChipDoesNotReplaceGFlipMapping()
    {
        var verdict = Identify("G-FLIP", "1.28", "HX370", 0x1A, 0x24);
        Assert.Same(SuperIoFanChannelMap.GFliP, Assert.Single(SuperIoFanChannelMap.ForModel(verdict.FanModel)));
    }
}
