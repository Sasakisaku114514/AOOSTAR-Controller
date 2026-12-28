using AOOSTAR.Domain.Ports;
using AOOSTAR.Domain.Power;

namespace AOOSTAR.Domain.Tests.Power;

public sealed class PowerReductionTests
{
    [Fact]
    public void EveryCatalogRowUsesItsActualPresetTriples()
    {
        foreach (var profile in PowerDefaults.Catalog)
        foreach (var row in profile.Presets)
        {
            var t = row.ToTarget();
            var read = new PowerLimitSnapshot(t.StapmW, t.PptFastW, t.PptSlowW, DateTimeOffset.UtcNow);
            var options = PowerReduction.Options(profile, read);
            Assert.NotNull(options);
            foreach (var preset in profile.Presets)
            {
                var candidate = preset.ToTarget();
                var allowed = candidate.StapmW <= t.StapmW && candidate.PptFastW <= t.PptFastW &&
                    candidate.PptSlowW <= t.PptSlowW && candidate != t;
                Assert.Equal(allowed, preset.Kind switch
                {
                    PowerModeKind.Quiet => options.Quiet,
                    PowerModeKind.Balanced => options.Balanced,
                    PowerModeKind.Performance => options.Performance,
                    _ => throw new InvalidOperationException()
                });
            }
        }
    }

    [Theory]
    [InlineData("NEX", 120, 140, 120, 139)]
    [InlineData("MACO", 30, 40, 35, 30)]
    [InlineData("MACO", 30, 30, 30, null)]
    [InlineData("GT37", 54, 54, 54, 53)]
    [InlineData("GT37", 70, 70, 70, 54)]
    public void CustomCeilingFollowsModel(string sku, int a, int f, int s, int? cap)
    {
        var profile = PowerDefaults.Catalog.First(p => p.SkuPattern == sku && (sku != "MACO" || p.CpuNamePattern == "6850H"));
        var options = PowerReduction.Options(profile, new(a, f, s, DateTimeOffset.UtcNow));
        Assert.NotNull(options);
        Assert.Equal(cap, options.MaxWatts);
    }

    [Fact]
    public void IncompleteOrInconsistentTriplesNeverEnableReduction()
    {
        var profile = PowerDefaults.Catalog.First();
        foreach (var value in new double?[] { null, 0, double.NaN, double.PositiveInfinity, 65 })
            Assert.Null(PowerReduction.Options(profile, new(value, 54, 45, DateTimeOffset.UtcNow)));
        Assert.False(PowerReduction.Allows(new(35, 54, 45), new(30, null, 35)));
        Assert.False(PowerReduction.Allows(new(35, 54, 45), new(30, 33, 35)));
    }
}
