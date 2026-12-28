using AOOSTAR.Application.State;
using AOOSTAR.Domain.Power;
using AOOSTAR.Domain.Ports;
using AOOSTAR.UI.Services.Localization;
using AOOSTAR.UI.Services;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;
using AOOSTAR.UI.Services.Fan;
using AOOSTAR.UI.Services.Ipc;
using AOOSTAR.UI.ViewModels;
using Xunit;

namespace AOOSTAR.UI.Tests;

public sealed class FanRecoveryTests
{
    [Theory]
    [InlineData("S.Ipc.Disconnected")]
    [InlineData("S.Error.LeaseNotHeld")]
    public async Task RestoresOnlyActivePresetWithoutLossMessage(string reason)
    {
        var fake = new Fake();
        using var vm = fake.Create();
        vm.OnAutoTakeover(false);
        await vm.RefreshAsync();
        await vm.SetPresetAsync("performance");
        Assert.Equal("performance", vm.ActivePreset);
        fake.Actions.Clear();
        fake.Lose(reason);
        await vm.RefreshAsync();
        Assert.Equal(["take", "performance"], fake.Actions);
        Assert.True(vm.IsManual);
        Assert.Equal("performance", vm.ActivePreset);
        Assert.Empty(vm.FeedbackText);
        await vm.RefreshAsync();
        Assert.Equal(2, fake.Actions.Count);
    }

    [Theory]
    [InlineData("silent")]
    [InlineData("balanced")]
    [InlineData("performance")]
    public async Task OldUnmodifiedCurveRestoresAsPresetAndRequiresExplicitCopy(string level)
    {
        var preset = level switch { "silent" => FanCurvePresets.Quiet, "balanced" => FanCurvePresets.Standard,
            _ => FanCurvePresets.Aggressive };
        var fake = new Fake { Stored = preset.Points.ToArray() };
        using var vm = fake.Create();
        vm.OnAutoTakeover(false);
        await vm.RefreshAsync();
        Assert.Equal([level], fake.Actions);
        Assert.Null(fake.Stored);
        Assert.Equal(level, vm.ActivePreset);
        Assert.Equal(level, vm.TemplateLevel);
        Assert.False(vm.CanEditPoints);
        Assert.False(vm.ApplyCurveCommand.CanExecute(null));
        var before = vm.EditorRevision;
        var draft = preset.Points.ToArray();
        draft[2] = draft[2] with { DutyPercent = draft[2].DutyPercent + 1 };
        Assert.False(vm.SetProfileDraft(draft));
        await vm.ApplyDraftAsync(draft, default);
        Assert.True(vm.CopyTemplate(level));
        Assert.True(vm.CanEditPoints);
        Assert.True(vm.EditorRevision > before);
        Assert.Equal(preset.Points, vm.CurrentCurvePoints());
        await vm.ApplyDraftAsync(preset.Points, default);
        Assert.Equal([level], fake.Actions);
        Assert.Equal(level, vm.ActivePreset);
        await vm.ApplyDraftAsync(draft, default);
        Assert.Equal([level, "curve"], fake.Actions);
        Assert.Empty(vm.ActivePreset);
        Assert.NotEqual(preset.Points[2], vm.CurrentCurvePoints()[2]);
        await vm.SetPresetAsync(level);
        Assert.False(vm.CanEditPoints);
        Assert.Equal(preset.Points, vm.CurrentCurvePoints());
        Assert.Equal([level, "curve", level], fake.Actions);
    }

    [Fact]
    public async Task ReplaysAppliedCurveOnce()
    {
        var custom = FanCurvePresets.Standard.Points.ToArray();
        custom[2] = custom[2] with { DutyPercent = 46 };
        var fake = new Fake { Stored = custom };
        using var vm = fake.Create();
        vm.OnAutoTakeover(false);
        await vm.RefreshAsync();
        Assert.Contains("curve", fake.Actions);
        fake.Actions.Clear();
        fake.Lose();
        await vm.RefreshAsync();
        await vm.RefreshAsync();
        Assert.Equal(["take", "curve"], fake.Actions);
        Assert.True(vm.IsManual);
    }

    [Theory]
    [InlineData("other")]
    [InlineData("blocked")]
    [InlineData("safe")]
    [InlineData("locked")]
    [InlineData("firmware")]
    [InlineData("never")]
    [InlineData("expired")]
    [InlineData("denied")]
    [InlineData("returned")]
    [InlineData("monitor")]
    public async Task NoAutomaticWritesOutsideConfirmedSession(string scenario)
    {
        var fake = new Fake();
        using var vm = fake.Create();
        if (scenario != "monitor") vm.OnAutoTakeover(false);
        if (scenario == "returned") await vm.ReturnToFirmwareAsync();
        fake.Actions.Clear();
        fake.Lose(scenario == "denied" ? "S.Error.Unauthorized" : "S.Ipc.Disconnected");
        fake.State = fake.State with
        {
            SafeMode = scenario == "safe",
            ManualEntryBlocked = scenario == "blocked",
            ControlState = scenario == "locked" ? ControlState.Locked : ControlState.Auto,
            LastTrigger = scenario == "firmware" ? FallbackTrigger.FirmwareTakeover : FallbackTrigger.LeaseLost,
            Lease = scenario == "other" ? new LeaseDto("other", 5000, fake.Now.AddSeconds(5), 99) : null
        };
        fake.Allow = scenario != "never";
        if (scenario == "expired") fake.Now = fake.Now.AddMinutes(1);
        await vm.RefreshAsync();
        Assert.Empty(fake.Actions);
        Assert.False(vm.IsManual);
        if (scenario is "blocked" or "safe" or "locked") Assert.True(vm.IsProtected);
    }

    [Fact]
    public async Task WaitsForOldLeaseAndStopsAfterThreeUnsuccessfulRequests()
    {
        var fake = new Fake { FailTakeover = true };
        using var vm = fake.Create();
        vm.OnAutoTakeover(false);
        fake.Lose();
        fake.State = fake.State with { Lease = new LeaseDto("self", 5000, fake.Now.AddSeconds(5), 1) };
        await vm.RefreshAsync();
        Assert.Empty(fake.Actions);
        fake.State = fake.State with { Lease = null };
        for (var i = 0; i < 20; i++)
        {
            await vm.RefreshAsync();
            fake.Now = fake.Now.AddSeconds(1);
        }
        Assert.Equal(["take", "take", "take"], fake.Actions);
        Assert.False(vm.IsManual);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    public async Task UnlockIsDeliberateAndDoesNotOpenOtherWrites(bool ready, bool blocked, bool safe)
    {
        var fake = new Fake();
        using var vm = fake.Create();
        fake.Lose();
        fake.State = fake.State with
        {
            ControlState = ControlState.Locked, CanUnlockFan = ready, ManualEntryBlocked = blocked, SafeMode = safe
        };
        await vm.RefreshAsync();
        Assert.True(vm.IsProtected);
        Assert.False(vm.CanAdjust);
        Assert.Empty(fake.Actions);
        var allow = ready && !blocked && !safe;
        Assert.Equal(allow, vm.CanPickPreset);
        Assert.Equal(allow, vm.CanTakeover);
        await vm.TakeoverAsync();
        Assert.Equal(allow, vm.IsManual);
        Assert.Equal(!allow, vm.IsProtected);
        if (allow) Assert.Equal(["unlock"], fake.Actions);
        else Assert.Empty(fake.Actions);
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    public async Task PresetClickCanResumeOnlyAfterVerifiedRecovery(bool ready, bool blocked, bool safe, bool allowed)
    {
        var fake = new Fake();
        using var vm = fake.Create();
        fake.Lose();
        fake.State = fake.State with
        {
            ControlState = ControlState.Locked, LastTrigger = FallbackTrigger.TemperatureInvalid,
            CanUnlockFan = ready, ManualEntryBlocked = blocked, SafeMode = safe
        };
        await vm.RefreshAsync();
        Assert.Equal(!allowed, vm.PowerRestricted);
        Assert.False(vm.CanAdjust);
        Assert.Empty(fake.Actions);
        await vm.SetPresetOrTakeoverAsync("performance");
        Assert.Equal(allowed, vm.IsManual);
        if (allowed) Assert.Equal(["unlock", "performance"], fake.Actions);
        else Assert.Empty(fake.Actions);
    }

    [Fact]
    public async Task ReconnectToActiveServiceDoesNotOverwriteTheRunningCurve()
    {
        var fake = new Fake();
        using var vm = fake.Create();
        vm.OnAutoTakeover(false);
        fake.Lose();
        fake.State = fake.State with { ControlState = ControlState.Manual, CanResumeLease = true };
        await vm.RefreshAsync();
        Assert.Equal(["take"], fake.Actions);
        Assert.True(vm.IsManual);
        Assert.True(fake.IsLeaseHeld);
    }

    [Fact]
    public async Task InheritedDutyAllowsFirstPresetWithoutClaimingFirmwareOwnership()
    {
        var fake = new Fake();
        fake.Lose();
        fake.State = fake.State with { LastTrigger = null, DegradedReason = ControlSnapshot.PendingFan };
        using var vm = fake.Create();
        await vm.ReadForTrayAsync(default);
        Assert.True(vm.CanTakeover && vm.TrayReady && vm.CanPickPreset);
        Assert.True(vm.PowerRestricted);
        Assert.Null(vm.ReportedOwner);
        await vm.SetPresetOrTakeoverAsync("performance");
        Assert.Equal(["take", "performance"], fake.Actions);
        fake.State = fake.State with { DegradedReason = null };
        await vm.RefreshAsync();
        Assert.Equal("performance", vm.ActivePreset);
        Assert.False(vm.PowerRestricted);
        Assert.Equal(ControlState.Manual, vm.ReportedOwner);
    }

    [Fact]
    public async Task FirstPresetFailureNeverRequestsFirmware()
    {
        var fake = new Fake { FailPreset = true };
        fake.Lose();
        using var vm = fake.Create();
        await vm.RefreshAsync();
        await vm.SetPresetOrTakeoverAsync("performance");
        Assert.Equal(["take", "performance"], fake.Actions);
    }

    [Fact]
    public async Task FailedReplayDoesNotCommandFirmware()
    {
        var fake = new Fake { FailPreset = true };
        using var vm = fake.Create();
        vm.OnAutoTakeover(false);
        fake.Lose();
        await vm.RefreshAsync();
        Assert.Equal(["take", "balanced"], fake.Actions);
        Assert.False(vm.IsManual);
    }

    [Fact]
    public async Task AdmissionWaitDoesNotUseRetryBudget()
    {
        var fake = new Fake();
        using var vm = fake.Create();
        vm.OnAutoTakeover(false);
        fake.Lose();
        fake.State = fake.State with { CanResumeLease = false };
        for (var i = 0; i < 7; i++)
        {
            await vm.RefreshAsync();
            fake.Now = fake.Now.AddSeconds(5);
        }
        Assert.Empty(fake.Actions);
        fake.State = fake.State with { CanResumeLease = true };
        await vm.RefreshAsync();
        Assert.Equal(["take", "balanced"], fake.Actions);
    }

    [Theory]
    [InlineData("ready")]
    [InlineData("late")]
    [InlineData("other")]
    [InlineData("unverified")]
    [InlineData("generation")]
    [InlineData("never")]
    [InlineData("safe")]
    [InlineData("write")]
    [InlineData("watchdog")]
    [InlineData("replay-failed")]
    [InlineData("take-failed")]
    public async Task OnlyOneAutomaticResumeInSameConfirmedTemperatureSession(string scenario)
    {
        var fake = new Fake();
        using var vm = fake.Create();
        vm.OnAutoTakeover(false);
        await vm.RefreshAsync();
        await vm.SetPresetAsync("performance");
        fake.Actions.Clear();
        fake.State = fake.State with
        {
            ControlState = ControlState.Locked, StateVersion = 8,
            LastTrigger = FallbackTrigger.TemperatureInvalid,
            Lease = new LeaseDto("self", 5000, fake.Now.AddSeconds(5), 1)
        };
        await vm.RefreshAsync();
        Assert.True(vm.IsProtected);
        Assert.False(vm.IsManual);
        Assert.True(vm.NeedsRecoveryCheck);
        fake.Now = fake.Now.AddSeconds(scenario == "late" ? 61 : 35);
        fake.State = fake.State with
        {
            StateVersion = scenario == "generation" ? 10 : 8,
            LastTrigger = scenario switch
            {
                "write" => FallbackTrigger.WriteFailure, "watchdog" => FallbackTrigger.Watchdog,
                _ => FallbackTrigger.TemperatureInvalid
            },
            CanUnlockFan = true, SafeMode = scenario == "safe", ManualEntryBlocked = scenario == "unverified",
            Lease = new LeaseDto(scenario == "other" ? "other" : "self", 5000, fake.Now.AddSeconds(5), 1)
        };
        fake.Allow = scenario != "never";
        fake.FailPreset = scenario == "replay-failed";
        fake.FailTakeover = scenario == "take-failed";
        await vm.ReadForTrayAsync(CancellationToken.None);
        Assert.Empty(fake.Actions);
        await vm.RefreshAsync();
        Assert.False(vm.NeedsRecoveryCheck);
        if (scenario == "ready")
        {
            Assert.Equal(["unlock", "performance"], fake.Actions);
            Assert.Equal(8L, fake.ResumeVersion);
            Assert.True(vm.IsManual);
            Assert.False(vm.IsProtected);
            Assert.Empty(vm.FeedbackText);
            fake.State = fake.State with { StateVersion = 10, ControlState = ControlState.Locked };
            await vm.RefreshAsync();
            Assert.True(vm.IsProtected);
            Assert.Equal(2, fake.Actions.Count);
        }
        else if (scenario == "replay-failed") Assert.Equal(["unlock", "performance"], fake.Actions);
        else if (scenario == "take-failed") Assert.Equal(["unlock"], fake.Actions);
        else Assert.Empty(fake.Actions);
    }

    [Theory]
    [InlineData("shared")]
    [InlineData("7735u")]
    [InlineData("gt37")]
    [InlineData("nex395")]
    public async Task OnlyThreeOfNineCombinationsAskForConfirmation(string table)
    {
        var io = new PowerIo([], table);
        var power = new PowerViewModel(io, io);
        string[] tiers = ["silent", "balanced", "performance"];
        for (int i = 0; i < 3; i++)
        {
            io.Level = i;
            await power.ReadForTrayAsync(default);
            Assert.Equal(tiers[i], power.PanelTier);
            for (int j = 0; j < 3; j++)
                Assert.Equal(i > j, FanPowerLink.Below(FanPowerLink.FanTarget("fan-" + tiers[j]), power.PanelTier));
        }
        Assert.False(FanPowerLink.Below(FanPowerLink.FanTarget("return-fan"), "performance"));
        Assert.True(FanPowerLink.Below(FanPowerLink.FanTarget("take"), "performance"));
        Assert.False(FanPowerLink.Below("performance", ""));
        Assert.Empty(io.Actions);
    }

    [Theory]
    [InlineData("shared")]
    [InlineData("7735u")]
    [InlineData("gt37")]
    [InlineData("nex395")]
    public async Task PowerRaisesCoolingFirstAndUndoWaitsForLowerReadback(string table)
    {
        var fake = new Fake();
        using var fan = fake.Create();
        fan.OnAutoTakeover(false);
        await fan.RefreshAsync();
        await fan.SetPresetAsync("silent");
        var io = new PowerIo(fake.Actions, table);
        var power = new PowerViewModel(io, io) { TierInferenceTrusted = true };
        await power.ReadForTrayAsync(default);
        fake.Actions.Clear();
        Assert.Equal(LinkResult.Applied, await FanPowerLink.ApplyAsync(power, fan, power.ApplyPerformanceCommand,
            "performance", () => true, default));
        Assert.Equal(["performance", "power-performance"], fake.Actions);
        await power.ReadForTrayAsync(default);
        Assert.Equal("silent", power.UndoTier);
        Assert.Equal(LinkResult.Applied, await FanPowerLink.ApplyAsync(power, fan, power.UndoCommand,
            power.UndoTier, () => true, default));
        Assert.Equal(["performance", "power-performance", "power-quiet", "silent"], fake.Actions);
        Assert.Equal("silent", power.PanelTier);
        await fan.SetPresetAsync("balanced");
        Assert.Equal("silent", power.PanelTier);
        Assert.Equal("balanced", fake.Actions.Last());
        Assert.Equal(5, fake.Actions.Count);
    }

    [Theory]
    [InlineData("fan")]
    [InlineData("power")]
    [InlineData("readback")]
    [InlineData("after")]
    [InlineData("raised")]
    public async Task FailedStepNeverLowersCoolingOrBlindlyRaisesPower(string failed)
    {
        bool up = failed is "fan" or "raised";
        var fake = new Fake();
        using var fan = fake.Create();
        fan.OnAutoTakeover(false);
        await fan.RefreshAsync();
        await fan.SetPresetAsync(up ? "silent" : "performance");
        var io = new PowerIo(fake.Actions, "shared") { Level = up ? 0 : 2, Fail = failed };
        var power = new PowerViewModel(io, io);
        await power.ReadForTrayAsync(default);
        fake.Actions.Clear();
        fake.FailPreset = failed is "fan" or "after";
        var result = await FanPowerLink.ApplyAsync(power, fan,
            up ? power.ApplyPerformanceCommand : power.ApplyQuietCommand,
            up ? "performance" : "silent", () => true, default);
        Assert.Equal(failed switch
        {
            "fan" => LinkResult.FanFailed, "power" => LinkResult.PowerFailed,
            "readback" => LinkResult.ReadbackPending, "after" => LinkResult.PowerOnly,
            _ => LinkResult.FanRaisedOnly
        }, result);
        if (failed == "fan") Assert.Equal(["performance"], fake.Actions);
        if (failed == "raised") Assert.Equal(["performance", "power-performance"], fake.Actions);
        if (failed is "power" or "readback") Assert.Equal(["power-quiet"], fake.Actions);
        if (failed == "after") Assert.Equal(["power-quiet", "silent"], fake.Actions);
    }

    [Theory]
    [InlineData(2, true, true)]
    [InlineData(1, true, false)]
    [InlineData(0, false, false)]
    public async Task ProtectedPowerExposesOnlyLowerTiersOnBothSurfaces(int level, bool quiet, bool balanced)
    {
        var fake = new Fake { FailTakeover = true };
        fake.Lose();
        fake.State = fake.State with { DegradedReason = ControlSnapshot.CoolingOverride };
        using var fan = fake.Create();
        await fan.ReadForTrayAsync(default);
        var io = new PowerIo(fake.Actions, "shared") { Level = level, Reduction = new(quiet, balanced, false, 30) };
        var power = new PowerViewModel(io, io) { TierInferenceTrusted = true };
        await power.ReadForTrayAsync(default);
        var modes = power.Modes(true, fan.PowerRestricted);
        Assert.Equal(new PowerModes(quiet, balanced, false), modes);
        Assert.Equal(default, power.Modes(false, fan.PowerRestricted));
        Assert.False(modes.Allows("power-performance"));
        Assert.False(modes.Allows("undo"));
        Assert.Equal(LinkResult.PowerFailed, await FanPowerLink.ApplyAsync(power, fan, power.ApplyPerformanceCommand,
            "performance", () => true, default));
        Assert.Empty(fake.Actions);
        if (level == 0) return;
        var command = balanced ? power.ApplyBalancedCommand : power.ApplyQuietCommand;
        Assert.Equal(LinkResult.Applied, await FanPowerLink.ApplyAsync(power, fan, command,
            balanced ? "balanced" : "silent", () => true, default));
        Assert.Equal([balanced ? "power-balanced" : "power-quiet"], fake.Actions);
        Assert.True(io.LastReduction);
        Assert.Null(io.LastBootSetting);
        Assert.False(fan.IsManual);
        Assert.Empty(power.UndoTier);
    }

    [Fact]
    public async Task CoolingRestrictionWithoutReductionOrWithSealedSmuNeverEnablesTiers()
    {
        var io = new PowerIo([], "shared");
        var power = new PowerViewModel(io, io);
        await power.ReadForTrayAsync(default);
        Assert.Equal(new PowerModes(true, true, true), power.Modes(true, false));
        Assert.Equal(default, power.Modes(true, true));
        io.Reduction = new(true, false, false, 30);
        io.Sealed = true;
        await power.ReadForTrayAsync(default);
        Assert.Equal(default, power.Modes(true, true));
        Assert.Empty(io.Actions);
    }

    [Theory]
    [InlineData("shared")]
    [InlineData("gt37")]
    [InlineData("7735u")]
    [InlineData("nex395")]
    public async Task PowerPresetTakesFanBeforeRaisingAndFanSelectionNeverAdjustsPower(string table)
    {
        var fake = new Fake();
        fake.Lose();
        using var fan = fake.Create();
        await fan.ReadForTrayAsync(default);
        var io = new PowerIo(fake.Actions, table);
        var power = new PowerViewModel(io, io);
        await power.ReadForTrayAsync(default);
        Assert.Equal(LinkResult.Applied, await FanPowerLink.ApplyAsync(power, fan, power.ApplyPerformanceCommand,
            "performance", () => true, default));
        Assert.Equal(["take", "performance", "power-performance"], fake.Actions);
        Assert.False(io.LastReduction);
        await fan.SetPresetOrTakeoverAsync("balanced");
        Assert.Equal(["take", "performance", "power-performance", "balanced"], fake.Actions);
        Assert.Equal(2, io.Level);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TakeoverOrPresetFailureDoesNotRaiseLimits(bool takeoverFails)
    {
        var fake = new Fake { FailTakeover = takeoverFails, FailPreset = !takeoverFails };
        fake.Lose();
        using var fan = fake.Create();
        await fan.ReadForTrayAsync(default);
        var io = new PowerIo(fake.Actions, "shared");
        var power = new PowerViewModel(io, io);
        await power.ReadForTrayAsync(default);
        Assert.Equal(LinkResult.FanFailed, await FanPowerLink.ApplyAsync(power, fan, power.ApplyBalancedCommand,
            "balanced", () => true, default));
        Assert.Equal(takeoverFails ? ["take"] : new[] { "take", "balanced" }, fake.Actions);
        Assert.Equal(0, io.Level);
    }

    [Fact]
    public async Task TakingOverWhileLoweringKeepsHigherFanUntilPowerMatches()
    {
        var fake = new Fake();
        fake.Lose();
        using var fan = fake.Create();
        await fan.ReadForTrayAsync(default);
        var io = new PowerIo(fake.Actions, "shared") { Level = 2 };
        var power = new PowerViewModel(io, io);
        await power.ReadForTrayAsync(default);
        Assert.Equal(LinkResult.Applied, await FanPowerLink.ApplyAsync(power, fan, power.ApplyQuietCommand,
            "silent", () => true, default));
        Assert.Equal(["take", "performance", "power-quiet", "silent"], fake.Actions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualWattageTakesFanExceptDuringProtectiveReduction(bool protective)
    {
        var fake = new Fake();
        fake.Lose();
        using var fan = fake.Create();
        await fan.ReadForTrayAsync(default);
        var io = new PowerIo(fake.Actions, "shared") { Level = protective ? 2 : 0 };
        if (protective) io.Reduction = new(true, true, false, 40);
        var power = new PowerViewModel(io, io);
        power.RequestRangeProbe();
        await power.RefreshAsync();
        power.CustomWatts = "40";
        Assert.Equal(LinkResult.Applied, await FanPowerLink.ApplyAsync(power, fan, power.ApplyCustomCommand,
            "custom", () => true, default));
        Assert.Equal(protective ? ["watts"] : new[] { "take", "balanced", "watts" }, fake.Actions);
        Assert.Equal(protective, io.LastReduction);
    }

    [Fact]
    public async Task LowerCustomLimitWaitsForAllReadingsBeforeRelaxingNewlyAcquiredFan()
    {
        var fake = new Fake();
        fake.Lose();
        using var fan = fake.Create();
        await fan.ReadForTrayAsync(default);
        var io = new PowerIo(fake.Actions, "shared") { Level = 2 };
        var power = new PowerViewModel(io, io);
        power.RequestRangeProbe();
        await power.RefreshAsync();
        power.CustomWatts = "30";
        Assert.False(power.MatchesPowerTarget("silent", 30));
        Assert.Equal(LinkResult.Applied, await FanPowerLink.ApplyAsync(power, fan, power.ApplyCustomCommand,
            "custom", () => true, default));
        Assert.Equal(["take", "performance", "watts", "silent"], fake.Actions);
        Assert.True(power.MatchesPowerTarget("silent", 30));
    }

    [Fact]
    public async Task EditingRangeIsIndependentOfTheTemporaryReductionCeiling()
    {
        var io = new PowerIo([], "shared");
        var power = new PowerViewModel(io, io);
        Assert.Null(power.CustomRange(true, false));
        power.RequestRangeProbe();
        await power.RefreshAsync();
        Assert.Null(power.CustomRange(false, false));
        Assert.Null(power.CustomRange(true, true));
        Assert.Equal(70, power.CustomRange(true, false)?.max);
        io.Reduction = new(true, false, false, 30);
        await power.RefreshAsync();
        Assert.Equal(70, power.CustomRange(true, true)?.max);
        io.Reduction = new(false, false, false, null);
        await power.RefreshAsync();
        Assert.Equal(70, power.CustomRange(true, true)?.max);
        Assert.Empty(io.Actions);
    }

    private sealed class PowerLabels : ILocalizer
    {
        public System.Globalization.CultureInfo Current => System.Globalization.CultureInfo.InvariantCulture;
        public event EventHandler? LanguageChanged { add { } remove { } }
        public void SetLanguage(string tag) { }
        public string Get(string key) => key switch
        {
            "S.Power.ModeResult" => "{tier} · {result}",
            "S.Power.Current.CustomValue" or "S.Power.Current.Value" => "{watts} {tier}",
            _ => key
        };
    }

    [Theory]
    [InlineData("shared", 40)]
    [InlineData("gt37", 45)]
    public async Task PresetReplacesCustomEvenWithDelayedVerification(string table, int watts)
    {
        var io = new PowerIo([], table) { Ticket = Guid.NewGuid() };
        var power = new PowerViewModel(io, io, null, null, new PowerLabels());
        power.RequestRangeProbe();
        await power.RefreshAsync();
        power.CustomWatts = watts.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await power.ApplyCustomCommand.TryExecuteAsync(null);
        await power.RefreshAsync();
        Assert.True(power.IsCustomActive);
        Assert.Equal("custom", power.DisplayTier);
        Assert.Equal($"{watts} / {watts} / {watts} W", power.DiagnosticLimits);
        Assert.Contains("S.Power.Tier.Custom", power.CurrentPowerText);
        Assert.Equal("S.Power.Tier.Custom · S.Power.Verifying", power.LastActionResultText);

        var id = Guid.NewGuid();
        io.Ticket = id;
        await power.ApplyBalancedCommand.TryExecuteAsync(null);
        Assert.Equal("S.Power.Tier.Balanced · S.Power.Verifying", power.LastActionResultText);
        Assert.Empty(power.StatusSlotText);
        io.Verification = new(id, PowerVerification.Matched);
        await power.RefreshAsync();
        Assert.Equal("S.Power.Tier.Balanced · S.Power.Verified", power.LastActionResultText);
        Assert.Empty(power.StatusSlotText);
        Assert.Equal("balanced", power.PanelTier);
        Assert.False(power.IsCustomActive);
        Assert.Contains("S.Power.Tier.Balanced", power.CurrentPowerText);
        Assert.Equal(["watts", "power-balanced"], io.Actions);
    }

    [Fact]
    public async Task VerificationMismatchKeepsTechnicalReadingsOutOfCustomerMessages()
    {
        var id = Guid.NewGuid();
        var io = new PowerIo([], "shared") { Ticket = id };
        var power = new PowerViewModel(io, io, null, null, new PowerLabels());
        string? warning = null;
        power.VerificationWarning += message => warning = message;
        await power.RefreshAsync();
        await power.ApplyPerformanceCommand.TryExecuteAsync(null);
        Assert.Empty(power.StatusSlotText);
        io.Verification = new(id, PowerVerification.Mismatch, "Stapm", 45, 30);
        await power.RefreshAsync();
        Assert.Contains("S.Power.Drift", power.LastActionResultText);
        Assert.Equal("S.Power.Notice.Rejected", power.StatusSlotText);
        Assert.Equal(power.StatusSlotText, warning);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BootPreferenceCanBeTurnedBackOnEvenDuringTemporaryReduction(bool restricted)
    {
        var io = new PowerIo([], "shared");
        if (restricted) io.Reduction = new(true, false, false, 30);
        var power = new PowerViewModel(io, io);
        await power.RefreshAsync();
        Assert.True(power.AutoApplyOnBoot);
        foreach (var enabled in new[] { false, true, false, true })
        {
            Assert.True(power.IsAutoApplyEnabled);
            await power.SetAutoApplyOnBootAsync(enabled);
            await power.RefreshAsync();
            Assert.Equal(enabled, power.AutoApplyOnBoot);
            Assert.Equal(enabled, io.Boot);
            Assert.Equal("silent", power.PanelTier);
        }
        Assert.Equal(["boot-off", "boot-on", "boot-off", "boot-on"], io.Actions);
    }

    [Fact]
    public async Task StaleBootReadDoesNotOverwriteSaveAndFailedSaveCanBeRetried()
    {
        var io = new PowerIo([], "shared");
        var power = new PowerViewModel(io, io);
        await power.RefreshAsync();
        var stale = await io.ReadAsync(default);
        var delayed = new TaskCompletionSource<PowerReadResult>();
        io.DelayedRead = delayed.Task;
        var refresh = power.RefreshAsync();
        await power.SetAutoApplyOnBootAsync(false);
        delayed.SetResult(stale);
        await refresh;
        Assert.False(power.AutoApplyOnBoot);
        io.DelayedRead = null;
        io.Fail = "boot";
        await power.SetAutoApplyOnBootAsync(true);
        Assert.False(power.AutoApplyOnBoot);
        Assert.NotEmpty(power.StatusSlotText);
        io.Fail = "";
        await power.SetAutoApplyOnBootAsync(true);
        Assert.True(power.AutoApplyOnBoot);
        Assert.Empty(power.StatusSlotText);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PendingFanAtQuietCanRestoreBootThenRaisePower(bool custom, bool failFan)
    {
        var fake = new Fake { FailTakeover = failFan };
        fake.Lose();
        fake.State = fake.State with { DegradedReason = ControlSnapshot.PendingFan };
        using var fan = fake.Create();
        await fan.ReadForTrayAsync(default);
        var io = new PowerIo(fake.Actions, "shared") { Level = 0, Reduction = new(false, false, false, 30) };
        var power = new PowerViewModel(io, io);
        power.RequestRangeProbe();
        await power.RefreshAsync();
        await power.SetAutoApplyOnBootAsync(false);
        await power.SetAutoApplyOnBootAsync(true);
        Assert.True(io.Boot);
        Assert.True(fan.CanPreparePower);
        Assert.True(power.Modes(true, fan.PowerRestricted, fan.CanPreparePower).performance);
        Assert.Equal(70, power.CustomRange(true, fan.PowerRestricted, fan.CanPreparePower)?.max);
        power.CustomWatts = "70";
        var result = await FanPowerLink.ApplyAsync(power, fan, custom ? power.ApplyCustomCommand : power.ApplyPerformanceCommand,
            custom ? "custom" : "performance", () => true, default);
        Assert.Equal(failFan ? LinkResult.FanFailed : LinkResult.Applied, result);
        Assert.Equal(failFan ? ["boot-off", "boot-on", "take"] :
            new[] { "boot-off", "boot-on", "take", "performance", custom ? "watts" : "power-performance" }, fake.Actions);
        Assert.False(io.LastReduction);
        Assert.Null(io.LastBootSetting);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetestRequiresCoolingClearanceBeforeIncreasingPower(bool recovered)
    {
        var fake = new Fake { ClearCooling = recovered };
        fake.State = fake.State with { DegradedReason = ControlSnapshot.CoolingOverride };
        using var fan = fake.Create();
        await fan.ReadForTrayAsync(default);
        var io = new PowerIo(fake.Actions, "shared") { Reduction = new(false, false, false, 30) };
        var power = new PowerViewModel(io, io);
        await power.RefreshAsync();
        Assert.True(fan.CanRetestCooling);
        var result = await FanPowerLink.ApplyAsync(power, fan, power.ApplyBalancedCommand, "balanced", () => true, default);
        Assert.Equal(recovered ? LinkResult.Applied : LinkResult.FanFailed, result);
        Assert.Equal(recovered ? ["performance", "power-balanced", "balanced"] : new[] { "performance" }, fake.Actions);
    }

    [Fact]
    public async Task OldReadbackDoesNotBlockRaisingOrLaterSlowDownTheFan()
    {
        var fake = new Fake();
        using var fan = fake.Create();
        fan.OnAutoTakeover(false);
        await fan.RefreshAsync();
        await fan.SetPresetAsync("performance");
        var io = new PowerIo(fake.Actions, "shared") { Level = 2 };
        var power = new PowerViewModel(io, io) { TierInferenceTrusted = true };
        await power.RefreshAsync();
        fake.Actions.Clear();
        var read = new TaskCompletionSource<PowerReadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        io.DelayedRead = read.Task;
        Task<LinkResult>? follow = null;
        Assert.Equal(LinkResult.Applied, await FanPowerLink.ApplyAsync(power, fan, power.ApplyQuietCommand,
            "silent", () => true, default, task => follow = task));
        Assert.NotNull(follow);
        Assert.False(follow.IsCompleted);
        Assert.True(power.Modes(true, false).performance);
        Assert.Equal(LinkResult.Applied, await FanPowerLink.ApplyAsync(power, fan, power.ApplyPerformanceCommand,
            "performance", () => true, default));
        io.DelayedRead = null;
        read.SetResult(PowerReadResult.Ok(new PowerReadDto(30, 35, 40, "fake", false, DateTimeOffset.UtcNow)));
        await follow;
        Assert.Equal(["power-quiet", "power-performance"], fake.Actions);
        Assert.Equal("performance", fan.ActivePreset);
    }

    private sealed class PowerIo(List<string> actions, string table) : IPowerReadSource, IPowerControlSource
    {
        public List<string> Actions { get; } = actions;
        public int Level;
        public PowerReduction? Reduction;
        public bool Sealed, LastReduction;
        public double? AppliedWatts;
        public Guid? Ticket;
        public PowerVerification? Verification;
        public bool? LastBootSetting;
        public bool Boot = true;
        public Task<PowerReadResult>? DelayedRead;
        public string Fail = "";
        public bool IsLeaseHeld => true;
        public event EventHandler<LeaseLostEventArgs>? LeaseLost { add { } remove { } }
        public Task ReleaseLeaseAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<PowerReadResult> ReadAsync(CancellationToken ct)
        {
            if (DelayedRead is not null) return DelayedRead;
            if (AppliedWatts is double w)
                return Task.FromResult(PowerReadResult.Ok(new PowerReadDto(w, w, w, "fake", Sealed, DateTimeOffset.UtcNow, Boot)
                    { PresetTable = table, Reduction = Reduction, Verification = Verification }));
            var p = PowerDefaults.Catalog.First(row => row.PresetTable == table).Presets[Level];
            return Task.FromResult(PowerReadResult.Ok(new PowerReadDto(p.StapmW, p.PptSlowW,
                p.PptFastW, "fake", Sealed, DateTimeOffset.UtcNow, Boot) { PresetTable = table, Reduction = Reduction, Verification = Verification }));
        }
        public Task<UiReadResult<PowerPresetResult>> ApplyPresetAsync(string kind, bool userConfirmed,
            bool? autoApplyOnBoot, CancellationToken ct, bool reductionOnly = false)
        {
            LastBootSetting = autoApplyOnBoot;
            LastReduction = reductionOnly;
            Actions.Add("power-" + kind);
            if (Fail is "power" or "raised") return Task.FromResult(UiReadResult<PowerPresetResult>.NotConnected);
            AppliedWatts = null;
            if (!reductionOnly) Reduction = null;
            if (Fail != "readback") Level = kind switch { "quiet" => 0, "balanced" => 1, _ => 2 };
            return Task.FromResult(UiReadResult<PowerPresetResult>.Ok(new(PowerWriteStatus.Succeeded, ErrorCode.Ok, "", null) { VerificationId = Ticket }));
        }
        public Task<UiReadResult<PowerProbeDto>> ProbeAsync(CancellationToken ct) =>
            Task.FromResult(UiReadResult<PowerProbeDto>.Ok(new(true, 10, 70, "fake")));
        public Task<UiReadResult<PowerPresetResult>> ApplyCustomWattsAsync(double watts, bool userConfirmed,
            CancellationToken ct, bool reductionOnly = false)
        {
            Actions.Add("watts");
            AppliedWatts = watts;
            LastReduction = reductionOnly;
            return Task.FromResult(UiReadResult<PowerPresetResult>.Ok(new(PowerWriteStatus.Succeeded, ErrorCode.Ok, "", null) { VerificationId = Ticket }));
        }
        public Task<UiReadResult<PowerPresetResult>> SetAutoApplyOnBootAsync(bool enabled, CancellationToken ct)
        {
            if (Fail == "boot") return Task.FromResult(UiReadResult<PowerPresetResult>.NotConnected);
            Boot = enabled;
            Actions.Add(enabled ? "boot-on" : "boot-off");
            return Task.FromResult(UiReadResult<PowerPresetResult>.Ok(new(PowerWriteStatus.Succeeded, ErrorCode.Ok, "", null)));
        }
    }

    private sealed class Fake : IControlStateSource, IFanControlSource, IFanCurveStore
    {
        public StateDto State = new(ControlState.Manual, 7, false, null, false, null, null);
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public bool IsLeaseHeld { get; private set; } = true;
        public bool Allow = true;
        public bool ClearCooling;
        public bool FailPreset;
        public bool FailTakeover;
        public long? ResumeVersion;
        public List<string> Actions { get; } = [];
        public IReadOnlyList<FanCurvePoint>? Stored;
        public event EventHandler<LeaseLostEventArgs>? LeaseLost;
        public FanControlViewModel Create() => new(this, this, NotConnectedSensorSnapshotSource.Instance,
            curveStore: this, profileStore: new JsonFileFanCurveProfileStore(System.IO.Path.Join(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N"))),
            clock: () => Now) { MayReconnect = () => Allow };
        public void Lose(string reason = "S.Ipc.Disconnected")
        {
            IsLeaseHeld = false;
            State = State with { ControlState = ControlState.Auto, LastTrigger = FallbackTrigger.LeaseLost };
            LeaseLost?.Invoke(this, new LeaseLostEventArgs(reason));
        }
        public IReadOnlyList<FanCurvePoint>? Read() => Stored;
        public void Write(IReadOnlyList<FanCurvePoint> points) => Stored = points;
        public void Clear() => Stored = null;
        public Task ReleaseLeaseAsync(CancellationToken ct)
        {
            IsLeaseHeld = false;
            return Task.CompletedTask;
        }
        private static Task<UiReadResult<T>> Ok<T>(T item) where T : class => Task.FromResult(UiReadResult<T>.Ok(item));
        public Task<UiReadResult<StateDto>> ReadAsync(CancellationToken ct) => Ok(State);
        public Task<UiReadResult<FanControlInfoDto>> ProbeAsync(CancellationToken ct) =>
            Ok(new FanControlInfoDto(true, "Default", 30, 100, []));
        public Task<UiReadResult<FanTakeoverDto>> TakeoverAsync(int? channel, CancellationToken ct, bool unlock = false, long? resumeTemperatureVersion = null)
        {
            ResumeVersion = resumeTemperatureVersion;
            Actions.Add(unlock ? "unlock" : "take");
            if (FailTakeover) return Task.FromResult(UiReadResult<FanTakeoverDto>.NotConnected);
            State = State with { ControlState = ControlState.Manual };
            IsLeaseHeld = true;
            return Ok(new FanTakeoverDto(1, "Software", true, 30, 100));
        }
        public Task<UiReadResult<FanCurveResult>> SetCurveAsync(IReadOnlyList<FanCurvePoint> points, CancellationToken ct)
        {
            Actions.Add("curve");
            return Ok(new FanCurveResult(55, 55));
        }
        public Task<UiReadResult<FanPresetResult>> SetPresetAsync(string level, CancellationToken ct)
        {
            Actions.Add(level);
            if (ClearCooling) State = State with { DegradedReason = null };
            return FailPreset ? Task.FromResult(UiReadResult<FanPresetResult>.NotConnected) : Ok(new FanPresetResult(level, 55, 55));
        }
        public Task<UiReadResult<FanWriteResult>> ReturnToFirmwareAsync(int? channel, CancellationToken ct)
        {
            Actions.Add("return");
            IsLeaseHeld = false;
            State = State with { ControlState = ControlState.Auto };
            return Ok(new FanWriteResult(FanWriteStatus.Succeeded, null, null, 1, ErrorCode.Ok, ""));
        }
        public Task<UiReadResult<FanWriteResult>> SetDutyAsync(int channel, double percent, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
