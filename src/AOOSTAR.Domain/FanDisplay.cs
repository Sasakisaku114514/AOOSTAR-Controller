namespace AOOSTAR.Domain;

public enum FanLayout { Numbered, CpuOnly, CpuSsd, Linked }

/// <summary>Display slots only. Never use these positions to select a PWM output.</summary>
public readonly record struct FanDisplay(FanLayout Layout, double? Primary, double? Secondary)
{
    public bool HasSecond => Layout is FanLayout.CpuSsd or FanLayout.Linked || Secondary.HasValue;

    public static FanLayout ForDevice(string detected, string cpu) => (detected, cpu) switch
    {
        ("maco" or "macol" or "work", _) => FanLayout.CpuOnly,
        ("aoostaramd", "hx370") => FanLayout.CpuSsd,
        ("nex395", _) => FanLayout.Linked,
        _ => FanLayout.Numbered,
    };

    public static FanDisplay Resolve(FanLayout layout, IEnumerable<(int Index, double? Rpm)> readings)
    {
        var valid = readings.Where(r => r.Rpm is >= 0 && double.IsFinite(r.Rpm.Value))
            .DistinctBy(r => r.Index).OrderBy(r => r.Index).ToArray();
        double? At(int index) => valid.FirstOrDefault(r => r.Index == index).Rpm;
        // Fixed dual-fan wiring. A missing sample must never shift the other fan into its slot.
        if (layout is FanLayout.Linked or FanLayout.CpuSsd)
            return new(layout, At(2), At(3));

        // Ignore unused zero-valued inputs when a live tach exists. A sole stopped fan is still 0 RPM.
        var live = valid.Where(r => r.Rpm > 0).ToArray();
        double? first = live.Length > 0 ? live[0].Rpm : valid.FirstOrDefault().Rpm;
        if (layout == FanLayout.CpuOnly)
            return new(layout, At(2) is > 0 ? At(2) : first, null);
        return new(layout, first, live.Length > 1 ? live[1].Rpm : null);
    }
}
