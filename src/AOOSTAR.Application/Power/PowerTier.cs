using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain.Power;

namespace AOOSTAR.Application.Power;

public enum PowerTierKind
{
    Unknown = 0,
    Silent = 1,
    Balanced = 2,
    Performance = 3,
    Indeterminate = 4,
    Custom = 5,
}

public sealed record PowerTierResult(PowerTierKind Kind)
{
    /// <summary>是否得到了一个确定的档位（安静 / 平衡 / 性能）。</summary>
    public bool IsDetermined => Kind is PowerTierKind.Silent or PowerTierKind.Balanced or PowerTierKind.Performance;
}

public static class PowerTier
{
    public const bool IsCalibrated = false;

    /// <summary>Match all three limits against the device profile. Only a matching custom write can break a tie.</summary>
    public static PowerTierResult Infer(PowerReadDto read, bool gt37 = false, double? appliedCustomWatts = null)
    {
        ArgumentNullException.ThrowIfNull(read);

        if (read.StapmW is not { } stapm || read.PptSlowW is not { } slow || read.PptFastW is not { } fast ||
            !double.IsFinite(stapm) || !double.IsFinite(slow) || !double.IsFinite(fast))
            return new(PowerTierKind.Unknown);

        // Older services omitted the table and only supported band-based detection.
        if (read.PresetTable is null && !gt37)
            return new(TierOf(stapm, fast) ?? PowerTierKind.Indeterminate);
        var table = read.PresetTable ?? "gt37";
        var profile = PowerDefaults.Catalog.FirstOrDefault(row => row.PresetTable == table);
        if (profile is null) return new(PowerTierKind.Indeterminate);

        bool MatchesCustom(double watts)
        {
            if (watts < profile.HardMinW || watts > profile.HardMaxW) return false;
            var limits = profile.ResolveCustomTarget(new(watts, watts, watts));
            return Math.Abs(stapm - limits.StapmW!.Value) <= 0.5 &&
                   Math.Abs(slow - limits.PptSlowW!.Value) <= 0.5 && Math.Abs(fast - watts) <= 0.5;
        }

        // GT37 and AI Max can reach the same limits through either entry point.
        if (appliedCustomWatts is double requested && MatchesCustom(requested)) return new(PowerTierKind.Custom);
        foreach (var preset in profile.Presets)
        {
            if (Math.Abs(stapm - preset.StapmW) <= 0.5 && Math.Abs(fast - preset.PptFastW) <= 0.5 &&
                Math.Abs(slow - preset.PptSlowW) <= 0.5)
                return new PowerTierResult(preset.Kind switch
                {
                    PowerModeKind.Quiet => PowerTierKind.Silent,
                    PowerModeKind.Balanced => PowerTierKind.Balanced,
                    PowerModeKind.Performance => PowerTierKind.Performance,
                    _ => PowerTierKind.Indeterminate
                });
        }
        return new(MatchesCustom(Math.Round(fast)) ? PowerTierKind.Custom : PowerTierKind.Indeterminate);
    }

    /// <summary>
    /// STAPM 候选集与 Fast 印证的交集；恰一档时返回该档，多档或零档返回 <c>null</c>（无法判定）。
    /// </summary>
    /// <remarks>
    /// 带交叠（28–42 / 38–56 / 43–70）后"首中即返"失效——stapm 40 会先中安静带，
    /// 而 fast 54 根本不在安静带里，误判"无法判定"。候选集 + 交集是交叠带下唯一诚实的定位法。
    /// </remarks>
    private static PowerTierKind? TierOf(double stapm, double fast)
    {
        var confirmed = default(PowerTierKind?);
        foreach (var tier in new[] { PowerTierKind.Silent, PowerTierKind.Balanced, PowerTierKind.Performance })
        {
            // 候选 = STAPM 落带的档；再用 Fast 同带印证过滤。
            if (InRange(stapm, tier) && InRange(fast, tier))
            {
                if (confirmed is not null)
                {
                    return null;
                }

                confirmed = tier;
            }
        }

        return confirmed;
    }

    /// <summary>值是否落在该档的档位带内（闭区间，来源见 <see cref="PowerPreset.BandOf"/>）。</summary>
    private static bool InRange(double value, PowerTierKind tier) =>
        PowerPreset.BandOf(ToModeKind(tier)) is { } band && value >= band.MinW && value <= band.MaxW;

    /// <summary>
    /// 推断用的档位枚举 → 预设枚举。
    /// </summary>
    /// <remarks>
    /// 两套枚举不是历史遗留的重复：<see cref="PowerTierKind"/> 描述"读数像哪一档"（含 Unknown/Indeterminate），
    /// <see cref="PowerModeKind"/> 描述"要写哪一档"（含 Manual）。职责不同，但档位带必须同一份，
    /// 所以在这里做一次显式映射，而不是各自维护区间。
    /// </remarks>
    private static PowerModeKind ToModeKind(PowerTierKind tier) => tier switch
    {
        PowerTierKind.Silent => PowerModeKind.Quiet,
        PowerTierKind.Balanced => PowerModeKind.Balanced,
        PowerTierKind.Performance => PowerModeKind.Performance,
        _ => PowerModeKind.Manual,
    };
}
