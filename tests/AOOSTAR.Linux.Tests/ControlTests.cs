using AOOSTAR.Linux.Control;

namespace AOOSTAR.Linux.Tests;

public sealed class ControlTests
{
    private sealed class Board(int level) : IHardware
    {
        internal readonly List<string> Log = [];
        internal Limits Current = NexControl.Target(level);
        internal double Temp = 65;
        internal int OfflineReads;
        internal bool Spin = true, RejectPower, RejectFan;
        public bool HasChanges { get; private set; }
        public double Temperature() => Temp;
        public bool Spinning() => Spin;
        public void SetFans(int value)
        {
            HasChanges = true;
            Log.Add($"fan:{value}");
            if (RejectFan) throw new IOException();
        }
        public Limits ReadPower()
        {
            if (OfflineReads <= 0) return Current;
            OfflineReads--;
            throw new IOException("Resuming");
        }
        public void SetPower(Limits old, Limits target)
        {
            HasChanges = true;
            Log.Add($"power:{target.Fast}");
            if (RejectPower) throw new IOException();
            Current = target;
        }
        public void Restore() { Current = NexControl.Target(level); HasChanges = false; Log.Add("restore"); }
        public void RestoreFans() => Log.Add("automatic");
    }

    private sealed class Installation : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
        internal string FileName => Path.Combine(root.FullName, "strategy.json");
        internal ControlSession Boot(Board board, uint user = 1000)
        {
            var session = new ControlSession(new Controller(board), user, FileName);
            session.Start();
            return session;
        }
        public void Dispose() => root.Delete(true);
    }

    [Fact]
    public void ExplicitFanReleaseKeepsPowerAndStartupPolicy()
    {
        using var pc = new Installation();
        var hw = new Board(2);
        var live = pc.Boot(hw);
        live.Execute(new("power", 1));
        live.Execute(new("boot-fan", (int)FanStartup.Always));
        var bytes = File.ReadAllBytes(pc.FileName);
        hw.Log.Clear();
        var result = live.Execute(new("auto-fan"));
        Assert.Equal(-1, result.Fan);
        Assert.Equal(1, result.Power);
        Assert.Equal(NexControl.Target(1), result.Limits);
        Assert.Equal(["automatic"], hw.Log);
        Assert.Equal(bytes, File.ReadAllBytes(pc.FileName));
        live.Execute(new("boot-fan", (int)FanStartup.Never));
        var taken = live.Execute(new("take"));
        Assert.Equal(1, taken.Fan);
        Assert.Equal(FanStartup.Never, taken.Startup!.FanPolicy);
        Assert.DoesNotContain(hw.Log, line => line.StartsWith("power:"));
    }

    [Fact]
    public void VariableLengthCurvesSurviveRestart()
    {
        using var pc = new Installation();
        var session = pc.Boot(new Board(0));
        int[] curve = [30, 40, 70, 80, 85, 100, 100, 100];
        Assert.Equal("", session.Execute(new("fan", 3, Curve: curve)).Error);
        session.Execute(new("boot-fan", (int)FanStartup.Always));
        Assert.Equal(curve, pc.Boot(new Board(0)).Execute(new("status")).Curve);
        foreach (int[] bad in new int[][] { [30, 40, 100, 100], [30, 40, 65, 60, 70, 100, 100] })
            Assert.Equal("invalid", session.Execute(new("fan", 3, Curve: bad)).Error);
    }

    [Fact]
    public void FirstStartDoesNotTakeOverOrInventTargets()
    {
        using var pc = new Installation();
        var hw = new Board(2);
        var session = pc.Boot(hw);
        var startup = session.Execute(new("status")).Startup!;
        Assert.True(startup.RestorePower);
        Assert.Equal(-1, startup.Power);
        Assert.Equal(FanStartup.Never, startup.FanPolicy);
        Assert.False(File.Exists(pc.FileName));
        Assert.Equal("invalid", session.Execute(new("boot-power", 2)).Error);
        Assert.Equal("invalid", session.Execute(new("boot-fan", 3)).Error);
        session.Execute(new("boot-power", 1));
        pc.Boot(hw);
        Assert.Empty(hw.Log);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    [InlineData(3, 70)]
    [InlineData(3, 140)]
    public void PowerRestoresIndependentlyOfFanTakeover(int mode, int watts)
    {
        using var pc = new Installation();
        var session = pc.Boot(new Board(2));
        session.Execute(new("boot-power", 0));
        var applied = session.Execute(new("power", mode, watts));
        Assert.False(applied.Startup!.RestorePower);
        var board = new Board(2);
        var next = pc.Boot(board);
        Assert.Empty(board.Log);
        Assert.True(next.Execute(new("boot-power", 1)).Startup!.RestorePower);
        Assert.Empty(board.Log);
        var data = File.ReadAllBytes(pc.FileName);
        var status = pc.Boot(board).Execute(new("status"));
        Assert.Equal(applied.Limits, status.Limits);
        Assert.Equal(mode, status.Power);
        Assert.Equal(-1, status.Fan);
        Assert.DoesNotContain(board.Log, x => x.StartsWith("fan:"));
        Assert.Equal(data, File.ReadAllBytes(pc.FileName));
    }

    [Fact]
    public void RestoresAppliedCurveAfterPowerAndResetClearsBoth()
    {
        using var pc = new Installation();
        var session = pc.Boot(new Board(2));
        session.Execute(new("power", 1));
        var curve = NexControl.Template(2);
        Assert.Equal("", session.Execute(new("fan", 3, Curve: curve)).Error);
        session.Execute(new("boot-fan", (int)FanStartup.Always));
        var board = new Board(2);
        var restarted = pc.Boot(board);
        var current = restarted.Execute(new("status"));
        Assert.Equal("power:110", board.Log[0]);
        Assert.Equal(curve, current.Curve);
        Assert.Equal(3, current.Fan);
        Assert.Equal(1, current.Power);
        restarted.Execute(new("reset"));
        board.Log.Clear();
        pc.Boot(board);
        Assert.Empty(board.Log);
    }

    [Fact]
    public void AskWaitsForDesktopAndNeverDoesNotOverrideALiveFan()
    {
        using var pc = new Installation();
        var session = pc.Boot(new Board(1));
        session.Execute(new("fan", 2));
        session.Execute(new("boot-fan", (int)FanStartup.Ask));
        var hw = new Board(1);
        var next = pc.Boot(hw);
        Assert.Empty(hw.Log);
        var reply = next.Execute(new("takeover"));
        Assert.Equal(FanStartup.Always, reply.Startup!.FanPolicy);
        Assert.Equal(2, reply.Fan);
        Assert.Equal(2, next.Execute(new("boot-fan", (int)FanStartup.Never)).Fan);
        Assert.All(hw.Log, entry => Assert.StartsWith("fan:", entry));
        hw.Log.Clear();
        pc.Boot(hw);
        Assert.Empty(hw.Log);
    }

    [Fact]
    public void DoesNotReuseAWeakCurveAtAHigherLimit()
    {
        using var pc = new Installation();
        var session = pc.Boot(new Board(1));
        var prompt = session.Execute(new("fan", 0));
        Assert.Equal("confirm", prompt.Error);
        Assert.False(File.Exists(pc.FileName));
        session.Execute(new("fan", 0, Confirm: prompt.Revision));
        session.Execute(new("boot-fan", (int)FanStartup.Always));
        Assert.Equal(0, pc.Boot(new Board(1)).Execute(new("status")).Fan);
        var board = new Board(2);
        var status = pc.Boot(board).Execute(new("status"));
        Assert.True(status.Startup!.FanSkipped);
        Assert.Equal(-1, status.Fan);
        Assert.Empty(board.Log);
    }

    [Fact]
    public void DoNotRaiseTighterLimitsOrReplaceTheSavedTarget()
    {
        using var pc = new Installation();
        var board = new Board(2);
        var session = pc.Boot(board);
        session.Execute(new("power", 1));
        byte[] valid = File.ReadAllBytes(pc.FileName);
        board.Spin = false;
        session.Execute(new("power", 0));
        Assert.Equal(valid, File.ReadAllBytes(pc.FileName));
        var lower = new Board(0);
        Assert.True(pc.Boot(lower).Execute(new("status")).Startup!.PowerSkipped);
        Assert.Empty(lower.Log);
        Assert.True(pc.Boot(new Board(2) { RejectPower = true }).Execute(new("status")).Startup!.PowerSkipped);
        Assert.Equal(valid, File.ReadAllBytes(pc.FileName));
    }

    [Fact]
    public void CorruptOrForeignStateNeverApplies()
    {
        using var pc = new Installation();
        pc.Boot(new Board(2)).Execute(new("power", 0));
        var board = new Board(2);
        Assert.True(pc.Boot(board, 1001).Execute(new("status")).Startup!.StorageError);
        foreach (var invalid in new[] { "{}", "null", "{", new string('0', 5000),
            File.ReadAllText(pc.FileName).Replace("\"Watts\":0", "\"Watts\":500") })
        {
            File.WriteAllText(pc.FileName, invalid);
            Assert.True(pc.Boot(board).Execute(new("status")).Startup!.StorageError);
            Assert.Equal(invalid, File.ReadAllText(pc.FileName));
        }
        Assert.Empty(board.Log);
    }

    [Theory]
    [InlineData(0, 0, 55, 65, 80, 0)]
    [InlineData(1, 0, 85, 95, 110, 1)]
    [InlineData(2, 0, 120, 120, 140, 2)]
    [InlineData(3, 40, 40, 40, 40, 0)]
    [InlineData(3, 56, 56, 56, 56, 1)]
    [InlineData(3, 86, 86, 86, 86, 2)]
    [InlineData(3, 135, 120, 120, 135, 2)]
    [InlineData(3, 140, 120, 120, 140, 2)]
    public void UsesWindowsTable(int mode, int w, int stapm, int slow, int fast, int tier)
    {
        var hw = new Board(2);
        var r = new Controller(hw).Execute(new("power", mode, w));
        Assert.Equal(new Limits(stapm, slow, fast), r.Limits);
        Assert.Equal(mode, r.Power);
        Assert.Equal(tier, r.Fan);
        Assert.Equal("", r.Error);
    }

    [Fact]
    public void FullDutyModeZeroIsValidOnlyAtMaximum()
    {
        Assert.True(NexHardware.Matches(0, 255, 255));
        Assert.True(NexHardware.Matches(1, 255, 255));
        Assert.True(NexHardware.Matches(1, 140, 140));
        Assert.False(NexHardware.Matches(0, 230, 230));
        Assert.False(NexHardware.Matches(0, 255, 230));
        Assert.False(NexHardware.Matches(2, 255, 255));
        Assert.False(NexHardware.Matches(1, 140, 230));
    }

    [Fact]
    public void ResumeReappliesLostPowerCapAndCustomFanOnce()
    {
        var hw = new Board(2);
        var c = new Controller(hw);
        c.Execute(new("power", 3, 80));
        var draft = NexControl.Template(2);
        var before = c.Execute(new("fan", 3, Curve: draft));
        hw.Log.Clear();
        hw.Current = NexControl.Target(2);
        long now = Environment.TickCount64;
        c.Resume(now);
        c.Tick(now + 1200);
        var r = c.Execute(new("status"));
        Assert.True(r.Revision > before.Revision);
        Assert.Equal(["power:80", "fan:75", "fan:75"], hw.Log);
        Assert.Equal(new Limits(80, 80, 80), r.Limits);
        Assert.Equal((3, 3), (r.Power, r.Fan));
        Assert.Equal(draft, r.Curve);
    }

    [Fact]
    public void ResumeDoesNotRaiseLowerFirmwareLimit()
    {
        var hw = new Board(0);
        var c = new Controller(hw);
        c.Execute(new("power", 2));
        hw.Current = NexControl.Target(1);
        hw.Log.Clear();
        c.Resume(Environment.TickCount64);
        Assert.Equal(["fan:75"], hw.Log);
        Assert.Equal(1, c.Execute(new("status")).Power);
    }

    [Fact]
    public void ResumeLeavesMonitorAndFanOnlyUsersInTheirOwnModes()
    {
        var hw = new Board(0);
        var c = new Controller(hw);
        c.Resume(Environment.TickCount64);
        Assert.Empty(hw.Log);
        var fan = c.Execute(new("fan", 2));
        hw.Current = NexControl.Target(2);
        c.Resume(Environment.TickCount64);
        Assert.Equal(["fan:75", "fan:75"], hw.Log);
        Assert.Equal("confirm", c.Execute(new("fan", 0, Confirm: fan.Revision)).Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SlowWakeReadDefersToNewUserChoice(bool change)
    {
        var hw = new Board(2);
        var c = new Controller(hw);
        c.Execute(new("power", 1));
        hw.Current = NexControl.Target(2);
        hw.OfflineReads = 1;
        hw.Log.Clear();
        long now = Environment.TickCount64;
        c.Resume(now);
        Assert.Equal("power", c.Execute(new("status")).Error);
        if (change) c.Execute(new("power", 0));
        c.Tick(now + 1500);
        Assert.Equal(change ? NexControl.Target(0) : NexControl.Target(1), hw.Current);
        Assert.Equal("", c.Execute(new("status")).Error);
    }

    [Fact]
    public void WakeSpinUpToleratesOneMissingTachButProtectsPersistentLoss()
    {
        var hw = new Board(2) { Temp = 40 };
        var c = new Controller(hw);
        c.Execute(new("power", 1));
        long now = Environment.TickCount64;
        hw.Spin = false;
        c.Resume(now);
        Assert.Equal("", c.Execute(new("status")).Error);
        Assert.Equal("cooling", c.Execute(new("power", 2)).Error);
        hw.Spin = true;
        c.Tick(now + 1100);
        Assert.Equal(1, c.Execute(new("status")).Fan);
        hw.Spin = false;
        c.Tick(now + 2200);
        c.Tick(now + 3300);
        Assert.Equal("", c.Execute(new("status")).Error);
        c.Tick(now + 4400);
        var fault = c.Execute(new("status"));
        Assert.Equal("cooling", fault.Error);
        Assert.Equal(100, fault.Duty);
        Assert.Equal(1, fault.Power);
        hw.Spin = true;
        c.Tick(now + 5500);
        Assert.Equal("", c.Execute(new("status")).Error);
    }

    [Fact]
    public void MissingSamplesDoNotInventWakeEvents()
    {
        var counter = new SuspendCounter();
        counter.Observe(2);
        Assert.False(counter.Observe(null));
        Assert.False(counter.Observe(2));
        Assert.True(counter.Observe(3));
        Assert.False(counter.Observe(3));
    }

    [Fact]
    public void FanFirstWhenRaisingAndLastWhenLowering()
    {
        var hw = new Board(0);
        var c = new Controller(hw);
        c.Execute(new("power", 2));
        Assert.Equal(["fan:75", "power:140"], hw.Log);
        hw.Log.Clear();
        c.Execute(new("power", 0));
        Assert.Equal(["fan:75", "power:80", "fan:35"], hw.Log);
        Assert.Equal(-1, c.Execute(new("reset")).Fan);
    }

    [Fact]
    public void FanOnlyRequiresMatchingConfirmationAndNeverSetsPower()
    {
        var hw = new Board(2);
        var c = new Controller(hw);
        var r = c.Execute(new("fan", 1));
        Assert.Equal("confirm", r.Error);
        Assert.Empty(hw.Log);
        hw.Current = new(100, 110, 125);
        Assert.Equal("confirm", c.Execute(new("fan", 1, Confirm: r.Revision)).Error);
        var now = c.Execute(new("status"));
        Assert.Equal(1, c.Execute(new("fan", 1, Confirm: now.Revision)).Fan);
        Assert.Equal(2, c.Execute(new("fan", 2)).Fan);
        Assert.Equal(["fan:45", "fan:75"], hw.Log);
    }

    [Fact]
    public void InvalidCommandsNeverWrite()
    {
        var hw = new Board(0);
        var c = new Controller(hw);
        foreach (var request in new ControlRequest[] { new("power", 3, 141), new("power", 3, 39), new("power", -1),
            new("fan", 0, Curve: NexControl.Template(0)), new("fan", 3, Curve: [1, 2]), new("fan", 4), new("raw") })
            Assert.Equal("invalid", c.Execute(request).Error);
        Assert.Empty(hw.Log);
    }

    [Fact]
    public void EditableCopiesKeepPresetAndCustomSeparate()
    {
        var hw = new Board(0);
        var c = new Controller(hw);
        var template = NexControl.Template(1);
        template[5] = 46;
        Assert.Equal(3, c.Execute(new("fan", 3, Curve: template)).Fan);
        Assert.Equal(45, NexControl.Template(1)[5]);
        Assert.Equal(46, c.Execute(new("status")).Duty);
        Assert.Equal(3, c.Execute(new("power", 3, 45)).Fan);
        Assert.Equal(0, c.Execute(new("power", 0)).Fan);
    }

    [Fact]
    public void HigherCustomPowerKeepsSufficientCustomCoolingOnly()
    {
        var c = new Controller(new Board(0));
        c.Execute(new("fan", 3, Curve: NexControl.Template(2)));
        Assert.Equal(3, c.Execute(new("power", 3, 80)).Fan);
        c.Execute(new("power", 0));
        c.Execute(new("fan", 3, Curve: NexControl.Template(0)));
        Assert.Equal(2, c.Execute(new("power", 3, 140)).Fan);
    }

    [Fact]
    public void FailedPowerDoesNotReduceCoolingAndLostTachAllowsReduction()
    {
        var hw = new Board(2) { RejectPower = true };
        var c = new Controller(hw);
        Assert.Equal("power", c.Execute(new("power", 0)).Error);
        Assert.Equal(2, c.Execute(new("status")).Fan);
        hw.RejectPower = false;
        hw.Spin = false;
        Assert.Equal(0, c.Execute(new("power", 0)).Power);
        Assert.Equal("cooling", c.Execute(new("power", 1)).Error);
    }

    [Fact]
    public void StartupFanFailureBlocksIncrease()
    {
        var hw = new Board(0) { RejectFan = true };
        var c = new Controller(hw);
        var r = c.Execute(new("power", 2));
        Assert.Equal("cooling", r.Error);
        Assert.Equal(-1, r.Fan);
        Assert.True(r.CanRestore);
        hw.RejectFan = false;
        c.Tick(Environment.TickCount64 + 2000);
        Assert.Equal(2, c.Execute(new("status")).Fan);
        Assert.Equal(NexControl.Target(0), hw.Current);
    }

    [Fact]
    public void ReductionWithoutTachStillHasARestoreAction()
    {
        var hw = new Board(2) { Spin = false };
        var c = new Controller(hw);
        var result = c.Execute(new("power", 0));
        Assert.True(result.CanRestore);
        Assert.Equal(-1, result.Fan);
        Assert.Equal(["power:80"], hw.Log);
        var reset = c.Execute(new("reset"));
        Assert.Equal(2, reset.Power);
        Assert.False(reset.CanRestore);
    }

    [Fact]
    public void FailedFanWriteDoesNotBlockReductionOrClaimSuccess()
    {
        var hw = new Board(2);
        var c = new Controller(hw);
        c.Execute(new("fan", 2));
        hw.RejectFan = true;
        var r = c.Execute(new("power", 0));
        Assert.Equal("cooling", r.Error);
        Assert.Equal(0, r.Power);
        Assert.Equal(2, r.Fan);
        Assert.Equal(0, r.Duty);
        Assert.Equal(NexControl.Target(0), hw.Current);
        hw.RejectFan = false;
        c.Tick(Environment.TickCount64 + 2000);
        Assert.Equal("", c.Execute(new("status")).Error);
        Assert.Equal(0, c.Execute(new("power", 0)).Fan);
    }

    [Fact]
    public void LostTemperatureCanOnlyReduceAndCoolingRecovers()
    {
        var hw = new Board(2);
        var c = new Controller(hw);
        c.Execute(new("fan", 2));
        hw.Temp = double.NaN;
        var r = c.Execute(new("power", 1));
        Assert.Equal(100, r.Duty);
        Assert.Equal(1, r.Power);
        Assert.Equal("cooling", c.Execute(new("power", 2)).Error);
        hw.Temp = 60;
        c.Tick(Environment.TickCount64 + 2000);
        Assert.Equal(95, c.Execute(new("status")).Duty);
        Assert.Equal(1, c.Execute(new("status")).Power);
    }

    [Fact]
    public void StaleOrHotInputsDoNotRaisePower()
    {
        var hw = new Board(0) { Temp = 86 };
        var c = new Controller(hw);
        Assert.Equal("hot", c.Execute(new("power", 2)).Error);
        hw.Temp = 60;
        c.Execute(new("fan", 1));
        hw.Temp = double.NaN;
        c.Tick(Environment.TickCount64 + 2000);
        Assert.Equal(100, c.Execute(new("status")).Duty);
        hw.Temp = 90;
        c.Tick(Environment.TickCount64 + 4000);
        Assert.Equal(100, c.Execute(new("status")).Duty);
    }

    private sealed class FakeSmu : ISmu
    {
        internal Limits Limits = NexControl.Target(0);
        internal bool Fail = true;
        public Limits Read() => Limits;
        public void Write(int field, int watts)
        {
            if (Fail && field == 0) { Fail = false; throw new IOException(); }
            Limits = field switch
            {
                0 => Limits with { Stapm = watts },
                1 => Limits with { Slow = watts },
                _ => Limits with { Fast = watts }
            };
            Assert.True(Limits.Valid);
        }
    }

    [Fact]
    public void PartialWriteReturnsToStartingLimits()
    {
        var s = new FakeSmu();
        Assert.Throws<IOException>(() => PowerWrite.Apply(s, s.Limits, NexControl.Target(2)));
        Assert.Equal(NexControl.Target(0), s.Limits);
    }
}
