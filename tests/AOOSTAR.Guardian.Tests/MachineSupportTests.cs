using AOOSTAR.Adapters.Smu;
using AOOSTAR.Adapters.SuperIO;
using AOOSTAR.Application.Power;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Power;

namespace AOOSTAR.Guardian.Tests;

public sealed class MachineSupportTests
{
    public static IEnumerable<object[]> Machines() =>
        from machine in MachineCatalog.All
        from cpu in machine.Cpus
        where cpu.Token != MachineCatalog.TokenOther
        select new object[] { machine.Token, machine.DisplayName, cpu.Token, cpu.DisplayName };

    [Theory]
    [MemberData(nameof(Machines))]
    public void CatalogResolvesOnlyItsOwnPhysicalTable(string key, string product, string token, string name)
    {
        var board = MachineModelTokens.FromToken(key);
        Assert.NotEqual(MachineModel.Auto, board);
        Assert.Equal(key, MachineModelTokens.ToToken(board));
        Assert.Equal(key, MachineCatalog.Devices.Detect(product));
        Assert.Equal(token, MachineCatalog.DetectCpu(name));
        bool viewOnly = key is "gody" or "godz" or "gem12intel" or "aoostarintel" or
            "wtrmaxamd" or "wtrmaxintel" or "g5";
        Assert.Equal(viewOnly, MachineCatalog.ViewOnly(key));
        bool intel = token is "n100" or "n150" or "1235u" or "125h" or "155h" or "12900hk" or "13900h";
        Assert.Equal(viewOnly || intel || token == "5825u", MachineCatalog.ViewOnly(key, token));
        if (viewOnly || intel || token == "5825u")
        {
            var verdict = new SmuFamilyGate(() => new(intel ? "GenuineIntel" : "AuthenticAMD", 0x19, 0x75),
                () => product, () => "1.00", SmuFamilyGate.MeasuredBiosVersion, () => name).Evaluate();
            Assert.False(verdict.Allowed);
            Assert.Empty(SuperIoFanChannelMap.ForModel(verdict.FanModel));
            Assert.DoesNotContain(PowerDefaults.Catalog, p => p.Board == board &&
                p.CpuNamePattern.Equals(token, StringComparison.OrdinalIgnoreCase));
            Assert.False(PowerDefaults.TryResolve(product, "1.00", 0x19, 0x75, name, out _));
            if (viewOnly) Assert.Empty(SuperIoFanChannelMap.ForModel(board));
            return;
        }

        var (family, model) = token switch
        {
            "max395" or "max395s" => (0x1Au, 0x70u),
            "hx370" or "hx470" => (0x1Au, 0x24u),
            "6800h" or "6850h" or "6900hx" or "7735u" or "7735h" or "7735hs" => (0x19u, 0x44u),
            "7840hs" or "7940hs" => (0x19u, 0x74u),
            _ => (0x19u, 0x75u)
        };
        string bios = key == "nex395" ? "1.02" : "1.28";
        string cpuName = token switch
        {
            "max395" => "AMD RYZEN AI MAX+ 395 w/ Radeon 8060S",
            "max395s" => "AMD RYZEN AI MAX+ 395S w/ Radeon 8060S",
            _ => "AMD Ryzen " + name
        };
        var gate = new SmuFamilyGate(() => new("AuthenticAMD", family, model), () => product,
            () => bios, SmuFamilyGate.MeasuredBiosVersion, () => cpuName).Evaluate();
        Assert.True(gate.Allowed, gate.Detail);
        Assert.Equal(board, gate.FanModel);
        var mapping = Assert.Single(SuperIoFanChannelMap.ForModel(board, gate.PrimaryOnly));
        bool dual = key == "nex395" || (key == "aoostaramd" && token == "hx370");
        Assert.Equal(dual ? 2 : 1, mapping.ControlToTach.Count);
        Assert.Equal(!dual, mapping.IsTrial);
        Assert.True(PowerDefaults.TryResolve(product, bios, family, model, cpuName, out var actual));
        var (table, watts) = (key, token) switch
        {
            ("maco" or "macol" or "work", "7735u") => ("7735u", new double[] { 15,20,25, 20,25,28, 25,28,35 }),
            ("gt37", "hx370") => ("gt37", new double[] { 35,35,35, 45,45,45, 54,54,54 }),
            ("nex395", "max395") or ("nex395s", "max395s") => ("nex395", new double[] { 55,65,80, 85,95,110, 120,120,140 }),
            _ => ("shared", new double[] { 30,35,40, 40,45,54, 45,54,65 })
        };
        Assert.Equal(table, actual.PresetTable);
        Assert.Equal(watts, actual.Presets.SelectMany(p => new[] { p.StapmW, p.PptSlowW, p.PptFastW }));
        PowerTierKind[] tiers = [PowerTierKind.Silent, PowerTierKind.Balanced, PowerTierKind.Performance];
        for (int i = 0; i < tiers.Length; i++)
        {
            var read = new PowerReadDto(watts[3*i], watts[3*i+1], watts[3*i+2], "smu", false, DateTimeOffset.UtcNow)
                { PresetTable = actual.PresetTable };
            Assert.Equal(tiers[i], PowerTier.Infer(read).Kind);
        }
    }

    [Theory]
    [InlineData("GEM12 Plus Pro 8845HS", "gem12pluspro")]
    [InlineData("GEM12 Plus i9-13900H", "gem12intel")]
    [InlineData("GEM12+ i9-12900HK", "gem12intel")]
    [InlineData("AOOSTAR WTR MAX AMD Ryzen 7 PRO 8845HS", "wtrmaxamd")]
    [InlineData("NAS WTR MAX Intel Core i5-1235U", "wtrmaxintel")]
    [InlineData("AOOSTAR G5 5825U", "g5")]
    [InlineData("AMD R7 5825U", "auto")]
    [InlineData("R7 7840HS", "auto")]
    [InlineData("WTR MAX", "auto")]
    [InlineData("MACO-L 470", "macol")]
    [InlineData("GODY 7940HX / 7600XT", "gody")]
    [InlineData("GODZ 7435H", "godz")]
    public void DownloadCenterLabelsIdentifyProductsWithoutGuessingFromProcessor(string name, string token) =>
        Assert.Equal(token, MachineCatalog.Devices.Detect(name));

    [Fact]
    public void PickerKeepsEachSeriesTogetherEvenWhenAModelIsDetected()
    {
        var models = MachineCatalog.ForPicker("gem12pluspro").ToArray();
        Assert.Equal(21, models.Length);
        var families = models.GroupBy(m => m.Series).ToArray();
        Assert.Equal(models, families.SelectMany(g => g));
        Assert.Equal(["MACO", "GEM12", "WORK", "WTR", "G-FLIP", "NEX", "GT37", "GEM10", "GOD", "G5"],
            families.Select(g => g.Key));
        Assert.Equal(["wtrmaxamd", "wtrmaxintel"], models.Where(m => m.Series == "WTR").Select(m => m.Token));
        Assert.Equal(7, models.Count(m => m.Series == "GEM12"));
    }

    [Theory]
    [InlineData("god77", "GOD77 7735HS")]
    [InlineData("god78", "GOD78 7840HS")]
    [InlineData("god88", "GOD88 8845HS")]
    [InlineData("r1", "R1 N100")]
    [InlineData("r7", "R7 5825U")]
    [InlineData("wtrpro", "N150 WTR PRO")]
    [InlineData("mn58", "MN58 5800U")]
    [InlineData("ta95x3d", "TA95X3D 9955HX3D")]
    public void RetiredModelsAreNotSelectableOrInferred(string token, string product)
    {
        Assert.DoesNotContain(MachineCatalog.All, m => m.Token == token);
        Assert.Equal(MachineModel.Auto, MachineModelTokens.FromToken(token));
        Assert.Equal("auto", MachineCatalog.Devices.Detect(product));
    }

    [Fact]
    public void MixedGem10KeepsAmdControlAndMarksOnlyTheIntelOption()
    {
        var gem10 = MachineCatalog.All.Single(m => m.Token == "gem10");
        Assert.Equal("N100", Assert.Single(gem10.MonitorOnlyCpus));
        Assert.False(MachineCatalog.ViewOnly("gem10", "7840hs"));
        Assert.True(MachineCatalog.ViewOnly("gem10", MachineCatalog.DetectCpu("Intel(R) N100")));
        Assert.True(MachineCatalog.ViewOnly("maco", "155h"));
        Assert.True(MachineCatalog.ViewOnly("auto", "7435hs"));
    }

    [Fact]
    public void RetiredProfileCannotBeSelectedAndGenericDoesNotInheritSpecialTiers()
    {
        Assert.Equal(MachineModel.Auto, MachineModelTokens.FromToken("n1pro"));
        Assert.Equal(MachineCatalog.TokenAuto, MachineCatalog.Devices.Detect("N1 Pro"));
        var read = new PowerReadDto(25, 28, 35, "smu", false, DateTimeOffset.UtcNow) { PresetTable = "shared" };
        Assert.Equal(PowerTierKind.Indeterminate, PowerTier.Infer(read).Kind);
        Assert.Equal(PowerTierKind.Performance, PowerTier.Infer(read with { PresetTable = "7735u" }).Kind);
    }
}
