namespace AOOSTAR.Domain;

/// <summary>Identify test units by firmware and processor, never by the user's picker choice.</summary>
public static class FieldMachines
{
    public static MachineModel Product(string? sku) => sku?.Trim().ToUpperInvariant() switch
    {
        "MACO" or "MACO PRO" => MachineModel.Maco,
        "MACO-L" or "MACO L" or "MACO-L BOARD" => MachineModel.MacoL,
        "WORK" or "WORK AI PC" => MachineModel.Work,
        "GT37" or "GT37 AI370" => MachineModel.Gt37,
        "GEM12" => MachineModel.Gem12,
        "GEM12+" or "GEM12+ PRO" or "GEM12+PRO" or "GEM12 PLUS PRO" => MachineModel.Gem12PlusPro,
        _ => MachineModel.Auto,
    };

    public static bool Matches(MachineModel board, uint family, uint model, string? cpu)
    {
        // Match whole CPU fields. In particular, HX 3700 must never select GT37.
        string words = " " + string.Join(' ', (cpu ?? "").ToUpperInvariant()
            .Split([' ', '\t', '-', '/'], StringSplitOptions.RemoveEmptyEntries)) + " ";
        bool Has(string part) => words.Contains(" " + part + " ", StringComparison.Ordinal);
        return (board, family, model) switch
        {
            (MachineModel.Maco or MachineModel.MacoL, 0x19, 0x44) => Has("6850H") || Has("7735U"),
            (MachineModel.Work, 0x19, 0x74 or 0x75) => Has("H 255") || Has("H255"),
            (MachineModel.Gem12 or MachineModel.Gem12PlusPro, 0x19, 0x74 or 0x75) =>
                Has("8845HS") || Has("PRO8845HS"),
            (MachineModel.Gt37, 0x1A, 0x24) => Has("HX 370") || Has("HX370"),
            _ => false,
        };
    }
}
