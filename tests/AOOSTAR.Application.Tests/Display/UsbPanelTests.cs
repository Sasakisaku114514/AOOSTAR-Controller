using AOOSTAR.Application.Display;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Tests.Display;

public sealed class UsbPanelTests
{
    [Fact]
    public async Task FiveReservationsArePassiveAndIndependentOfDesktopDisplays()
    {
        var profiles = UsbPanelCatalog.Reserved;
        Assert.Equal(5, profiles.Count);
        Assert.Equal(5, profiles.DistinctBy(p => p.ModelToken).Count());
        Assert.Equal(3, profiles.Count(p => p.Family == UsbPanelFamily.Gem12));
        Assert.Equal(2, profiles.Count(p => p.Family == UsbPanelFamily.WtrMax));
        foreach (var profile in profiles)
        {
            Assert.Equal(76.2m, profile.WidthMm);
            Assert.Equal(31.2m, profile.HeightMm);
            var endpoint = Assert.IsType<UsbPanelEndpoint>(UsbPanelEndpoint.Resolve(profile.DisplayName));
            Assert.Same(profile, endpoint.Profile);
            Assert.True(endpoint.IsReserved);
            Assert.Null(await endpoint.TryOpenAsync());
            Assert.False(GFlipTouch.Detected(profile.DisplayName));
            Assert.False(GFlipTouch.IsPanelName(profile.DisplayName));
            Assert.NotEqual(true, MachineCatalog.Devices.BranchFor(profile.ModelToken)?.SupportsPanel);
        }
    }

    [Theory]
    [InlineData("AOOSTAR GEM12 PRO", null, "gem12pro")]
    [InlineData("GEM12 ProMax", null, "gem12promax")]
    [InlineData("TianBei GEM12+ PRO", null, "gem12pluspro")]
    [InlineData("GEM12+Pro", null, "gem12pluspro")]
    [InlineData("天钡 GEM12 Plus Pro", null, "gem12pluspro")]
    [InlineData("NAS WTR Max", "AuthenticAMD", "wtrmaxamd")]
    [InlineData("WTR-MAX", "GenuineIntel", "wtrmaxintel")]
    [InlineData("AOOSTAR WTR MAX AMD", "amd", "wtrmaxamd")]
    [InlineData("WTR Max Intel", "Intel", "wtrmaxintel")]
    public void ResolvesOnlyAnExactVariant(string product, string? vendor, string expected) =>
        Assert.Equal(expected, UsbPanelCatalog.ForProduct(product, vendor)?.ModelToken);

    [Theory]
    [InlineData(null, null)]
    [InlineData("GEM12", null)]
    [InlineData("GEM12+", null)]
    [InlineData("GEM12 Max", null)]
    [InlineData("GEM12 Intel", null)]
    [InlineData("GEM120 Pro", null)]
    [InlineData("GEM12 Pro 8845HS", null)]
    [InlineData("G-FLIP AMD", null)]
    [InlineData("WTR Max", null)]
    [InlineData("WTR Max", "other")]
    [InlineData("WTR Max Intel", "AuthenticAMD")]
    [InlineData("WTR Max AMD", "GenuineIntel")]
    public void NoFallbackForUnknownOrContradictoryIdentity(string? product, string? vendor) =>
        Assert.Null(UsbPanelEndpoint.Resolve(product, vendor));

    [Fact]
    public async Task AnAdapterHasToBeRegisteredPerVariantAndOpenedExplicitly()
    {
        var adapter = new Probe();
        var drivers = new Dictionary<string, IUsbPanelAdapter> { ["wtrmaxamd"] = adapter };
        var intel = UsbPanelEndpoint.Resolve("WTR Max", "Intel", drivers)!;
        var amd = UsbPanelEndpoint.Resolve("WTR Max", "AMD", drivers)!;
        Assert.True(intel.IsReserved);
        Assert.Null(await intel.TryOpenAsync());
        Assert.False(amd.IsReserved);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await amd.TryOpenAsync(new CancellationToken(true)));
        Assert.Empty(adapter.Requests);
        Assert.Null(await amd.TryOpenAsync());
        Assert.Equal(["wtrmaxamd"], adapter.Requests);
    }

    private sealed class Probe : IUsbPanelAdapter
    {
        public List<string> Requests { get; } = [];

        public ValueTask<IUsbPanelSession?> TryOpenAsync(UsbPanelProfile profile, CancellationToken ct)
        {
            Requests.Add(profile.ModelToken);
            return ValueTask.FromResult<IUsbPanelSession?>(null);
        }
    }
}
