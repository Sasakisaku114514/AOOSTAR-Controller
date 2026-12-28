using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Domain.Power;

public sealed record PowerReduction(bool Quiet, bool Balanced, bool Performance, int? MaxWatts)
{
    public static bool Valid(PowerLimitTriple t) =>
        double.IsFinite(t.StapmW) && double.IsFinite(t.SlowW) && double.IsFinite(t.FastW) &&
        t.StapmW > 0 && t.StapmW <= t.SlowW && t.SlowW <= t.FastW;

    public static bool Allows(PowerLimitTriple from, PowerLimitTarget target)
    {
        if (!Valid(from) || target is not { StapmW: double a, PptSlowW: double b, PptFastW: double c })
            return false;
        var to = new PowerLimitTriple(a, c, b);
        return Valid(to) && a <= from.StapmW && b <= from.SlowW && c <= from.FastW && to != from;
    }

    public static PowerReduction? Options(PowerDefaults profile, PowerLimitSnapshot snapshot)
    {
        if (snapshot is not { StapmW: double a, PptSlowW: double b, PptFastW: double c }) return null;
        var from = new PowerLimitTriple(a, c, b);
        if (!Valid(from)) return null;
        bool Permit(PowerModeKind kind) => profile.Presets.Any(p => p.Kind == kind && Allows(from, p.ToTarget()));
        int? max = null;
        for (var w = (int)profile.HardMaxW; w >= profile.HardMinW; w--)
        {
            if (!Allows(from, profile.ResolveCustomTarget(new PowerLimitTarget(w, w, w)))) continue;
            max = w;
            break;
        }
        return new(Permit(PowerModeKind.Quiet), Permit(PowerModeKind.Balanced), Permit(PowerModeKind.Performance), max);
    }
}

public enum PowerWriteCondition { Normal, ReductionOnly, Blocked }
