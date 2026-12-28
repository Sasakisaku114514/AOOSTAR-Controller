namespace AOOSTAR.Domain;

/// <summary>Physical identities only. Picker preferences must never select a write path.</summary>
public static class FieldMachines
{
    public static MachineModel Product(string? sku)
    {
        if (GemModel(sku) is { } gem) return gem;
        var product = string.Join(' ', (sku ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        foreach (var prefix in new[] { "AOOSTAR ", "TianBei " })
            if (product.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                product = product[prefix.Length..];

        return product.ToUpperInvariant() switch
        {
            "MACO" or "MACO PRO" => MachineModel.Maco,
            "MACO-L" or "MACO L" or "MACO-L BOARD" => MachineModel.MacoL,
            "WORK" or "WORK AI PC" => MachineModel.Work,
            "GT37" or "GT37 AI370" => MachineModel.Gt37,
            "GEM10" => MachineModel.Gem10,
            "G-FLIP" or "G-FLIP-AMD" or "G-FLIP AMD" => MachineModel.AOOSTARAmd,
            "NEX" or "NEX 395" or "NEX AI 395" or "NEX395" => MachineModel.Nex395,
            "NEX 395S" or "NEX AI 395S" or "NEX395S" => MachineModel.Nex395S,
            _ => MachineModel.Auto,
        };
    }

    // Only the complete firmware field is considered. A CPU name containing "PRO" is not a board suffix.
    public static MachineModel? GemModel(string? sku)
    {
        var id = string.Concat((sku ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
        foreach (var brand in new[] { "AOOSTAR", "TIANBEI", "天钡" })
        {
            if (!id.StartsWith(brand, StringComparison.Ordinal)) continue;
            id = id[brand.Length..];
            break;
        }
        return id switch
        {
            "GEM12" => MachineModel.Gem12,
            "GEM12MAX" => MachineModel.Gem12Max,
            "GEM12+" or "GEM12PLUS" => MachineModel.Gem12Plus,
            "GEM12PRO" => MachineModel.Gem12Pro,
            "GEM12+PRO" or "GEM12PLUSPRO" => MachineModel.Gem12PlusPro,
            "GEM12PROMAX" => MachineModel.Gem12ProMax,
            _ => null
        };
    }

    // A retail GEM12+ Pro can report just GEM12 in both SMBIOS product fields.
    // This is a display hint only. The service still verifies the raw board and processor.
    public static string? DisplayProduct(string? product, string? cpuName) =>
        GemModel(product) == MachineModel.Gem12 && Processor(cpuName) == "pro8845hs"
            ? MachineModelResolver.Describe(MachineModel.Gem12PlusPro) : CapabilitySku(product);

    public static string? CapabilitySku(string? product)
    {
        if (GemModel(product) is { } model) return MachineModelResolver.Describe(model);
        return Product(product) == MachineModel.Gem10 ? "GEM10" : product;
    }

    internal static (uint Family, uint[] Models) CpuIds(string token) => token switch
    {
        "6800h" or "6850h" or "6900hx" or "7735u" or "7735h" or "7735hs" => (0x19, [0x44]),
        "7840hs" or "7940hs" => (0x19, [0x74]),
        "8745hs" or "8845hs" or "8945hs" or "pro8845hs" or "pro8945hs" or "h255" => (0x19, [0x74, 0x75]),
        "hx370" or "hx470" => (0x1A, [0x24]),
        "max395" or "max395s" => (0x1A, [0x70]),
        _ => (0, []),
    };

    internal static string Processor(string? cpu)
    {
        var words = " " + string.Join(' ', (cpu ?? "").ToLowerInvariant()
            .Split([' ', '\t', '-', '/'], StringSplitOptions.RemoveEmptyEntries)) + " ";
        // Require complete model fields, including the final S or U suffix.
        words = words.Replace(" hx ", " hx").Replace(" h 255 ", " h255 ")
            .Replace(" max+ ", " max").Replace(" max+", " max").Replace(" max ", " max")
            .Replace(" pro 8845hs ", " pro8845hs ").Replace(" pro 8945hs ", " pro8945hs ");
        var ids = words.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t != MachineCatalog.TokenOther && MachineCatalog.AllCpuTokens.Contains(t)).ToArray();
        return ids.Length == 1 ? ids[0] : "";
    }
}
