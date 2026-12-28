using AOOSTAR.Adapters.Smu;
using AOOSTAR.Adapters.Smu.PawnIo;
using AOOSTAR.Application.State;
using AOOSTAR.Application.Power;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Domain.Power;

namespace AOOSTAR.Guardian.Tests;

public sealed class PowerProtectionTests : IDisposable
{
    private readonly PowerSealStore _store = new(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".pending"));
    private readonly FakeMailbox _fake = new();

    public void Dispose() => File.Delete(_store.FilePath);

    private SmuPowerLimitProvider Create() => new(_fake, _fake,
        sealStore: _store, delay: (_, _) => Task.CompletedTask,
        defaults: PowerDefaults.Catalog.First(p => p.SkuPattern == "MACO" && p.CpuNamePattern == "6850H"))
    {
        WriteCondition = () => _fake.Condition
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyPreferenceChangesAreIndependentOfFanRestrictions(bool autoApplyOnBoot)
    {
        var args = ProtocolJson.ToElement(new { autoApplyOnBoot, expectedStateVersion = 10 });
        Assert.True(ArgsReader.IsPowerPreferenceOnly(ProtocolOps.PowerPreset, args));
        Assert.False(ArgsReader.IsPowerPreferenceOnly(ProtocolOps.PowerApply, args));
        Assert.False(ArgsReader.IsPowerPreferenceOnly(ProtocolOps.PowerPreset,
            ProtocolJson.ToElement(new { autoApplyOnBoot, preset = "performance" })));
        Assert.False(ArgsReader.IsPowerPreferenceOnly(ProtocolOps.PowerPreset,
            ProtocolJson.ToElement(new { autoApplyOnBoot, reductionOnly = true })));
        Assert.False(ArgsReader.IsPowerPreferenceOnly(ProtocolOps.PowerPreset,
            ProtocolJson.ToElement(new { autoApplyOnBoot = "true" })));
        Assert.False(ArgsReader.IsPowerPreferenceOnly(ProtocolOps.PowerPreset, null));
    }

    [Fact]
    public void StableTelemetryRestoresPowerWithoutRequiringFanTakeover()
    {
        var state = new ControlSnapshot(ControlState.Locked, 7, false, FallbackTrigger.TemperatureInvalid, false, null, null);
        Assert.Equal(PowerWriteCondition.Normal, state.PowerCondition(false, true));
        Assert.Equal(PowerWriteCondition.ReductionOnly, state.PowerCondition(false, false));
        Assert.Equal(PowerWriteCondition.Blocked, state.PowerCondition(true, true));
        Assert.Equal(PowerWriteCondition.Blocked, (state with { SafeMode = true }).PowerCondition(false, true));
        Assert.Equal(PowerWriteCondition.ReductionOnly, (state with { ManualEntryBlocked = true }).PowerCondition(false, true));
        foreach (var trigger in new[] { FallbackTrigger.WriteFailure, FallbackTrigger.Watchdog, FallbackTrigger.FallbackFailed })
            Assert.Equal(PowerWriteCondition.ReductionOnly, (state with { LastTrigger = trigger }).PowerCondition(false, true));
    }

    [Fact]
    public async Task ConfirmedReductionSurvivesProviderRestartWithoutRaisingBaseline()
    {
        var provider = Create();
        var result = await provider.ApplyAsync(new(35, 45, 40), PowerVerifyProfile.ReductionOnly, default);
        Assert.Equal(ErrorCode.Ok, result.Code);
        Assert.NotNull(result.VerificationId);
        Assert.Equal([35000u, 35000u, 40000u, 40000u, 45000u, 45000u], _fake.Writes);
        Assert.True(_store.Read().ReductionOnly);
        Assert.Equal(PowerTransactionState.Committed, _store.Read().State);
        _fake.Condition = PowerWriteCondition.Normal;
        var restored = await Create().RestoreAsync(default);
        Assert.Equal(ErrorCode.ControlUnavailable, restored);
        Assert.Equal(6, _fake.Writes.Count);
        Assert.Equal(PowerTransactionState.Committed, _store.Read().State);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("stale")]
    [InlineData("echo")]
    public async Task ResamplesEachStepAndNeverRollsBackUp(string fault)
    {
        _fake.Fault = fault;
        var provider = Create();
        var result = await provider.ApplyAsync(new(35, 45, 40), PowerVerifyProfile.ReductionOnly, default);
        Assert.NotEqual(ErrorCode.Ok, result.Code);
        Assert.Null(result.VerificationId);
        Assert.Equal([35000u, 35000u], _fake.Writes);
        Assert.True(provider.IsSealed);
        Assert.True(_store.Read().ReductionOnly);
        Assert.Equal(PowerTransactionState.Begun, _store.Read().State);
        _fake.Condition = PowerWriteCondition.Normal;
        await Create().RestoreAsync(default);
        Assert.Equal(2, _fake.Writes.Count);
    }

    [Theory]
    [InlineData(PowerWriteCondition.Blocked, PowerVerifyProfile.ReductionOnly, 30)]
    [InlineData(PowerWriteCondition.ReductionOnly, PowerVerifyProfile.Interactive, 30)]
    [InlineData(PowerWriteCondition.ReductionOnly, PowerVerifyProfile.ReductionOnly, 60)]
    public async Task RefusesWrongModeOrRaisedTarget(PowerWriteCondition condition, PowerVerifyProfile profile, int watts)
    {
        _fake.Condition = condition;
        var result = await Create().ApplyAsync(new(watts, watts, watts), profile, default);
        Assert.NotEqual(ErrorCode.Ok, result.Code);
        Assert.Empty(_fake.Writes);
        Assert.Equal(PowerTransactionState.Absent, _store.Read().State);
    }

    [Theory]
    [InlineData(30.000001907348633)]
    [InlineData(29.999998092651367)]
    public async Task A20CustomReductionHandlesFloatNoiseAtEqualLimits(double raw)
    {
        _fake.SetLimits(raw, 35, 40);
        _fake.Fault = "raw-float";
        var provider = Create();
        var result = await provider.ApplyAsync(new(30, 30, 30), PowerVerifyProfile.ReductionOnly, default);
        Assert.Equal(ErrorCode.Ok, result.Code);
        Assert.False(provider.IsSealed);
        Assert.Equal([30000u, 30000u, 30000u, 30000u], _fake.Writes);
        Assert.Equal(PowerVerification.Matched, (await VerifiedReadAsync(provider, result.VerificationId!.Value)).Verification!.Status);
        Assert.Equal(PowerTransactionState.Committed, _store.Read().State);
        Assert.True(_store.Read().ReductionOnly);
    }

    [Fact]
    public async Task SubMilliwattChangesDoNotCreateAWriteRecord()
    {
        _fake.SetLimits(30, 35, 40);
        var result = await Create().ApplyAsync(new(30, 40, 34.99999), PowerVerifyProfile.ReductionOnly, default);
        Assert.NotEqual(ErrorCode.Ok, result.Code);
        Assert.Empty(_fake.Writes);
        Assert.Equal(PowerTransactionState.Absent, _store.Read().State);
    }

    [Fact]
    public async Task UpgradeConfirmsA20BaselineWithoutWritesThenAllowsNormalPresets()
    {
        Assert.True(_store.BeginTransition(new(30.000001907348633, 40, 35), DateTimeOffset.UtcNow, true));
        _fake.SetLimits(30, 35, 40);
        var provider = Create();
        Assert.True(provider.IsSealed);
        Assert.True(provider.TryReconcileStartupReduction());
        Assert.False(provider.TryReconcileStartupReduction());
        Assert.Equal(3, _fake.Reads);
        Assert.Empty(_fake.Writes);
        Assert.False(provider.IsSealed);
        Assert.True(_store.Read().ReductionOnly);
        Assert.Equal(PowerTransactionState.Committed, _store.Read().State);
        Assert.False(Create().IsSealed);
        _fake.Condition = PowerWriteCondition.Normal;
        var result = await provider.ApplyAsync(new(40, 54, 45), PowerVerifyProfile.Interactive, default);
        Assert.Equal(ErrorCode.Ok, result.Code);
        Assert.Equal(PowerVerification.Matched, (await VerifiedReadAsync(provider, result.VerificationId!.Value)).Verification!.Status);
        Assert.False(_store.Read().ReductionOnly);
    }

    [Theory]
    [InlineData("not-reduction")]
    [InlineData("malformed")]
    [InlineData("blocked")]
    [InlineData("absent")]
    [InlineData("bad-pm")]
    [InlineData("partial")]
    [InlineData("small-change")]
    [InlineData("unstable")]
    [InlineData("replaced")]
    [InlineData("invalid")]
    public void UpgradeKeepsUnconfirmedRecordAndNeverWrites(string fault)
    {
        var before = new PowerLimitTriple(fault == "invalid" ? 36 : 30, 40, 35);
        Assert.True(_store.BeginTransition(before, DateTimeOffset.UtcNow, fault != "not-reduction"));
        if (fault == "malformed") File.AppendAllText(_store.FilePath, "state=begun\n");
        var initial = _store.ReadAllText();
        _fake.SetLimits(before.StapmW, fault switch { "partial" => 30, "small-change" => 35.001, _ => 35 },
            40, fault == "bad-pm" ? 0u : 0x450005u);
        _fake.Fault = fault;
        _fake.OnRead = n =>
        {
            if (n == 2 && fault == "unstable") _fake.SetLimits(30, 34, 40);
            if (n == 3 && fault == "replaced")
            {
                Assert.True(_store.BeginTransition(new(40, 54, 45), DateTimeOffset.UtcNow, true));
                initial = _store.ReadAllText();
            }
        };
        var provider = Create();
        Assert.False(provider.TryReconcileStartupReduction());
        Assert.True(provider.IsSealed);
        Assert.Empty(_fake.Writes);
        Assert.Equal(initial, _store.ReadAllText());
        Assert.Equal(PowerTransactionState.Begun, _store.Read().State);
    }

    private static uint TableVersion(uint family, uint model) => (family, model) switch
    {
        (0x1A, 0x70) => 0x64020C,
        (0x1A, _) => 0x5D0008,
        (_, 0x44) => 0x450005,
        _ => 0x4C0009
    };

    [Theory]
    [InlineData("shared", 70)]
    [InlineData("nex395", 140)]
    [InlineData("gt37", 54)]
    [InlineData("7735u", 35)]
    public async Task Probe_reports_custom_limit_for_every_profile_without_writing(string table, double expectedMax)
    {
        var profiles = PowerDefaults.Catalog.Where(p => p.PresetTable == table).ToArray();
        Assert.NotEmpty(profiles);
        foreach (var profile in profiles)
        {
            var preset = profile.Presets[1];
            _fake.SetLimits(preset.StapmW, preset.PptSlowW, preset.PptFastW,
                TableVersion(profile.CpuFamily, profile.CpuModel));
            var provider = new SmuPowerLimitProvider(_fake, _fake, sealStore: _store, defaults: profile);
            var info = await provider.ProbeAsync(default);
            Assert.True(info.IsWritable);
            Assert.Equal(expectedMax, info.MaxW);
        }
        Assert.Empty(_fake.Writes);
    }

    public static IEnumerable<object[]> SharedMachines() =>
        PowerDefaults.Catalog.Where(p => p.PresetTable == "shared")
            .Select(p => new object[] { p.Board, p.CpuNamePattern, p.CpuFamily, p.CpuModel });

    [Theory]
    [MemberData(nameof(SharedMachines))]
    public async Task SharedTableWritesAndVerifiesAllThreeLimits(MachineModel board, string cpu, uint family, uint model)
    {
        var profile = Assert.Single(PowerDefaults.Catalog, p => p.Board == board && p.CpuNamePattern == cpu &&
            p.CpuFamily == family && p.CpuModel == model);
        _fake.Condition = PowerWriteCondition.Normal;
        // Enter balanced from a mixed firmware baseline, then test both directions.
        uint version = TableVersion(family, model);
        _fake.SetLimits(35, 42, 60, version);
        var log = new List<string>();
        var provider = new SmuPowerLimitProvider(_fake, _fake, sealStore: _store, audit: log.Add,
            delay: (_, _) => Task.CompletedTask, defaults: profile) { WriteCondition = () => _fake.Condition };
        var gate = new PowerLimitService(provider, _fake, _fake, profile, TimeProvider.System, temperatureSource: _fake);
        foreach (var (name, stapm, slow, fast, tier) in new[]
        {
            ("balanced", 40d, 45d, 54d, PowerTierKind.Balanced),
            ("quiet", 30d, 35d, 40d, PowerTierKind.Silent),
            ("performance", 45d, 54d, 65d, PowerTierKind.Performance),
            ("balanced", 40d, 45d, 54d, PowerTierKind.Balanced)
        })
        {
            _fake.Writes.Clear();
            var applied = await gate.ApplyAsync(name, true, null, false, PowerVerifyProfile.Interactive, default);
            Assert.True(applied.IsApplied, $"{name} {applied.Code} {applied.Reason}");
            var result = await VerifiedReadAsync(provider, applied.Result!.VerificationId!.Value);
            Assert.Equal(PowerVerification.Matched, result.Verification!.Status);
            Assert.Equal(6, _fake.Writes.Count);
            var checks = log.Where(line => line.StartsWith($"power-readback:id={result.Verification.Id:N};", StringComparison.Ordinal)).ToList();
            Assert.Equal(3, checks.Count);
            for (int i = 0; i < checks.Count; i++)
                Assert.EndsWith(FormattableString.Invariant($"checkpoint={i + 1};attempt=1;pm=0x{version:X};stapm={stapm:F3};slow={slow:F3};fast={fast:F3};status=matched"), checks[i]);
            Assert.Equal(stapm, result.StapmW);
            Assert.Equal(slow, result.PptSlowW);
            Assert.Equal(fast, result.PptFastW);
            var read = PowerReadDto.ToDto(result, SmuPowerLimitProvider.ChannelKind, false, null)
                with { PresetTable = profile.PresetTable };
            Assert.Equal(tier, PowerTier.Infer(read).Kind);
        }
    }

    [Theory]
    [InlineData(true, PowerVerification.Matched)]
    [InlineData(false, PowerVerification.Mismatch)]
    public async Task LateFirmwareChangeIsRereadWithoutRewriting(bool transient, string expected)
    {
        _fake.Condition = PowerWriteCondition.Normal;
        Task Delay(TimeSpan delay, CancellationToken token)
        {
            if (delay == TimeSpan.FromSeconds(50)) _fake.SetLimits(30, 35, 44);
            if (transient && delay == TimeSpan.FromMilliseconds(350)) _fake.SetLimits(30, 35, 40);
            return Task.CompletedTask;
        }
        var provider = new SmuPowerLimitProvider(_fake, _fake, sealStore: _store, delay: Delay,
            defaults: PowerDefaults.Catalog.First(p => p.Board == MachineModel.Maco && p.CpuNamePattern == "6850H"));
        var apply = await provider.ApplyAsync(new(30, 40, 35), PowerVerifyProfile.Interactive, default);
        var read = await VerifiedReadAsync(provider, apply.VerificationId!.Value);
        Assert.Equal(expected, read.Verification!.Status);
        Assert.Equal(6, _fake.Writes.Count);
        Assert.False(provider.IsSealed);
    }

    [Fact]
    public async Task ReceiptWithoutChangedLimitsIsNotVerification()
    {
        _fake.Condition = PowerWriteCondition.Normal;
        _fake.Fault = "echo";
        var provider = Create();
        var applied = await provider.ApplyAsync(new(30, 40, 35), PowerVerifyProfile.Interactive, default);
        var result = await VerifiedReadAsync(provider, applied.VerificationId!.Value);
        Assert.Equal(PowerVerification.Mismatch, result.Verification!.Status);
        Assert.False(provider.IsSealed);
    }

    private static async Task<PowerLimitSnapshot> VerifiedReadAsync(SmuPowerLimitProvider provider, Guid id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var snapshot = await provider.ReadAsync(timeout.Token);
            Assert.Equal(id, snapshot.Verification?.Id);
            if (snapshot.Verification!.Status != PowerVerification.Pending) return snapshot;
            await Task.Delay(1, timeout.Token);
        }
    }

    private sealed class FakeMailbox : ISmuMailbox, ISmuWriteGate, IVendorToolLock, ISystemPowerStatus, IPowerTemperatureSource
    {
        public string Name => "test";
        public bool WasAbandoned => false;
        public string? UnavailableReason => null;
        public bool TryAcquire(TimeSpan timeout) => true;
        public bool TryRelease() => true;
        public void Dispose() { }
        public int AcLineStatus => 1;
        public double? TryReadFreshPackageC() => 58;
        public void SetLimits(double stapm, double slow, double fast, uint version = 0x450005) =>
            _table = _table with { StapmW = stapm, SlowW = slow, FastW = fast, Version = version };

        public bool IsChannelReady => Fault != "absent";
        public string ChannelDetail => "test";
        public SmuWriteGateVerdict Evaluate() => Fault == "blocked" ? SmuWriteGateVerdict.Deny("blocked") : SmuWriteGateVerdict.Allow;
        public PowerWriteCondition Condition = PowerWriteCondition.ReductionOnly;
        public string Fault = "";
        public List<uint> Writes { get; } = [];
        private PmTableReadResult _table = new(true, 0x450005, 0, 45, 54, 50, "test");
        public int Reads;
        public Action<int>? OnRead;
        public PmTableReadResult ReadPowerTable()
        {
            Reads++;
            OnRead?.Invoke(Reads);
            return _table;
        }

        public PawnIoExecution Send(uint commandId, uint arg0Milliwatts)
        {
            Writes.Add(arg0Milliwatts);
            var watts = arg0Milliwatts / 1000d;
            if (Fault != "echo")
            {
                _table = commandId switch
                {
                    SmuCommandIds.StapmRsmu => _table with { StapmW = watts },
                    SmuCommandIds.PptSlowRsmu => _table with { SlowW = watts },
                    SmuCommandIds.PptFastRsmu => _table with { FastW = watts },
                    _ => _table
                };
            }
            if (Fault == "raw-float" && _table.StapmW == 30)
                _table = _table with { StapmW = 30.000001907348633 };
            if (Fault == "") Assert.True(_table.StapmW <= _table.SlowW && _table.SlowW <= _table.FastW);
            if (Writes.Count == 2 && Fault == "partial") Condition = PowerWriteCondition.Blocked;
            if (Writes.Count == 2 && Fault == "stale") _table = _table with { SlowW = 36 };
            return PawnIoExecution.Ok([arg0Milliwatts]);
        }
    }
}
