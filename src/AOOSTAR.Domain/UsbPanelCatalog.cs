namespace AOOSTAR.Domain;

public enum UsbPanelFamily { Gem12, WtrMax }

public sealed record UsbPanelProfile(string ModelToken, string DisplayName, UsbPanelFamily Family)
{
    public decimal WidthMm => 76.2m;
    public decimal HeightMm => 31.2m;
}

/// <summary>Display-only reservations. They do not register installer choices or grant control access.</summary>
public static class UsbPanelCatalog
{
    private static readonly UsbPanelProfile Pro = Gem(MachineModel.Gem12Pro);
    private static readonly UsbPanelProfile ProMax = Gem(MachineModel.Gem12ProMax);
    private static readonly UsbPanelProfile PlusPro = Gem(MachineModel.Gem12PlusPro);
    private static readonly UsbPanelProfile WtrAmd = new("wtrmaxamd", "WTR Max AMD", UsbPanelFamily.WtrMax);
    private static readonly UsbPanelProfile WtrIntel = new("wtrmaxintel", "WTR Max Intel", UsbPanelFamily.WtrMax);

    public static IReadOnlyList<UsbPanelProfile> Reserved { get; } =
        Array.AsReadOnly<UsbPanelProfile>([Pro, ProMax, PlusPro, WtrAmd, WtrIntel]);

    private static UsbPanelProfile Gem(MachineModel model) =>
        new(MachineModelTokens.ToToken(model), MachineModelResolver.Describe(model), UsbPanelFamily.Gem12);

    // Use the product field alone. A combined CPU/GPU search string may contain an unrelated "Pro".
    public static UsbPanelProfile? ForProduct(string? product, string? cpuVendor = null)
    {
        var key = DetectionText.Normalize(product?.Replace("+", "plus"));
        foreach (var brand in new[] { "aoostar", "tianbei", "天钡" })
        {
            if (!key.StartsWith(brand, StringComparison.Ordinal)) continue;
            key = key[brand.Length..];
            break;
        }

        return key switch
        {
            "gem12pro" => Pro,
            "gem12promax" => ProMax,
            "gem12pluspro" => PlusPro,
            "wtrmax" or "naswtrmax" => WtrVariant(cpuVendor),
            "wtrmaxamd" or "naswtrmaxamd" => WtrVariant(cpuVendor, WtrAmd),
            "wtrmaxintel" or "naswtrmaxintel" => WtrVariant(cpuVendor, WtrIntel),
            _ => null
        };
    }

    private static UsbPanelProfile? WtrVariant(string? vendor, UsbPanelProfile? variant = null)
    {
        if (string.IsNullOrWhiteSpace(vendor)) return variant;
        var detected = vendor.Trim().ToUpperInvariant() switch
        {
            "AMD" or "AUTHENTICAMD" => WtrAmd,
            "INTEL" or "GENUINEINTEL" => WtrIntel,
            _ => null
        };
        return variant is null || variant == detected ? detected : null;
    }
}
