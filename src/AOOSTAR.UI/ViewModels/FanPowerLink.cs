namespace AOOSTAR.UI.ViewModels;

internal readonly record struct CustomPowerRange(int min, int max, int watts);

internal readonly record struct PowerModes(bool silent, bool balanced, bool performance)
{
    internal bool Allows(string action) => action switch
    {
        "power-silent" => silent,
        "power-balanced" => balanced,
        "power-performance" => performance,
        _ => false
    };
}

internal enum LinkResult
{
    Applied, PowerFailed, FanFailed, FanRaisedOnly, ReadbackPending, PowerOnly
}

internal static class FanPowerLink
{
    internal static string FanTarget(string action) => action switch
    {
        "fan-silent" => "silent",
        "fan-balanced" or "take" or "unlock" => "balanced",
        "fan-performance" => "performance",
        _ => ""
    };

    internal static bool Below(string fan, string power) => (fan, power) is
        ("silent", "balanced" or "performance") or ("balanced", "performance");

    internal static async Task<LinkResult> ApplyAsync(PowerViewModel power, FanControlViewModel fan,
        DelegateCommand command, string target, Func<bool> ready, CancellationToken ct,
        Action<Task<LinkResult>>? finishCooling = null)
    {
        bool Ready() => !ct.IsCancellationRequested && ready();
        bool Limited() => fan.PowerRestricted || power.Reduction is not null;
        bool SameFan(string level) => fan.IsManual && fan.ActivePreset == level && fan.TemplateLevel == level;
        async Task<bool> SetFanAsync(string level)
        {
            if (!fan.CanPickPreset && Ready() && !Limited()) await fan.ReadForTrayAsync(ct);
            if (!fan.CanPickPreset || !Ready() || Limited()) return false;
            var before = fan.PresetGeneration;
            await fan.SetPresetOrTakeoverAsync(level, ct);
            return fan.PresetGeneration != before && SameFan(level);
        }

        if (!Ready() || !power.CanApplyFromDesktop || !command.CanExecute(null)) return LinkResult.PowerFailed;
        var generation = power.AppliedGeneration;
        bool custom = command == power.ApplyCustomCommand;
        var watts = custom ? power.RequestedWatts : null;
        if (custom && watts is null) return LinkResult.PowerFailed;

        bool CanReduce() => custom
            ? power.Reduction?.MaxWatts is int cap && watts <= cap
            : command != power.UndoCommand && power.Modes(true, fan.PowerRestricted).Allows("power-" + target);

        if (Limited() && fan.CanPreparePower && !(fan.CanRetestCooling && CanReduce()))
        {
            var retest = fan.CanRetestCooling;
            var desired = custom ? power.CoolingLevel(watts) : target;
            var currentLevel = power.CoolingLevel();
            var firstLevel = retest ? "performance" : Below(desired, currentLevel) ? currentLevel : desired;
            var before = fan.PresetGeneration;
            await fan.SetPresetOrTakeoverAsync(firstLevel, ct);
            if (retest && fan.PresetGeneration != before)
                await fan.ReadForTrayAsync(ct);
            if (!Ready() || fan.PresetGeneration == before || !SameFan(firstLevel) || fan.PowerRestricted)
            {
                if (Ready() && CanReduce() && await command.TryExecuteAsync(null) && generation != power.AppliedGeneration)
                    return LinkResult.Applied;
                return LinkResult.FanFailed;
            }
            power.CoolingPrepared();
        }

        // A protective reduction must remain possible even if fan control is unavailable.
        if (Limited())
        {
            return CanReduce() && await command.TryExecuteAsync(null) && generation != power.AppliedGeneration
                ? LinkResult.Applied : LinkResult.PowerFailed;
        }

        if (custom) target = power.CoolingLevel(watts);
        var current = power.CoolingLevel();
        // On takeover keep at least the current cooling tier until a lower limit is confirmed.
        bool takingOver = !fan.IsManual || (fan.ActivePreset.Length == 0 && !fan.ShowsAppliedCustom);
        var first = takingOver && Below(target, current) ? current : target;
        bool prepare = takingOver || Below(fan.ActivePreset, target) ||
            !custom && fan.ShowsAppliedCustom && !Below(target, current);
        if (prepare && !await SetFanAsync(first)) return LinkResult.FanFailed;

        if (!Ready() || Limited() || !power.CanApplyFromDesktop || generation != power.AppliedGeneration ||
            (custom && power.RequestedWatts != watts) ||
            !await command.TryExecuteAsync(null) || generation == power.AppliedGeneration)
            return prepare ? LinkResult.FanRaisedOnly : LinkResult.PowerFailed;

        if ((custom && !takingOver) || SameFan(target)) return LinkResult.Applied;
        // A delayed read may postpone reducing cooling, never the next power selection.
        var powerVersion = power.AppliedGeneration;
        var fanVersion = fan.PresetGeneration;
        var editorVersion = fan.EditorRevision;
        async Task<LinkResult> FinishAsync()
        {
            if (!await power.WaitForTargetAsync(target, watts, ct)) return LinkResult.ReadbackPending;
            if (!Ready() || Limited() || powerVersion != power.AppliedGeneration ||
                fanVersion != fan.PresetGeneration || editorVersion != fan.EditorRevision ||
                !fan.IsManual || !fan.CanPickPreset || !power.MatchesPowerTarget(target, watts))
                return LinkResult.PowerOnly;
            return SameFan(target) || await SetFanAsync(target) ? LinkResult.Applied : LinkResult.PowerOnly;
        }
        var follow = FinishAsync();
        if (finishCooling is null || follow.IsCompleted) return await follow;
        finishCooling(follow);
        return LinkResult.Applied;
    }
}
