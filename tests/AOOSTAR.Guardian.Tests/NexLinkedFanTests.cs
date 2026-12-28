using AOOSTAR.Adapters.SuperIO;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Devices;

namespace AOOSTAR.Guardian.Tests;

public sealed class NexLinkedFanTests
{
    private sealed class Pwm(int index) : IFanControlChannel
    {
        public int ControlIndex => index;
        public string ControlName => $"PWM{index}";
        public int? TachIndex { get; set; } = index;
        public string TachName => $"Tach{index}";
        public float MinSoftwareValue => 1;
        public float MaxSoftwareValue { get; init; } = 100;
        public FanChannelMode Mode { get; private set; }
        public float? CurrentPercent { get; set; }
        public bool FailWrite, FailReturn, MissingReadback;
        public float Error;
        public int Writes, Returns;

        public void SetSoftware(float percent)
        {
            Writes++;
            Mode = FanChannelMode.Software;
            CurrentPercent = MissingReadback ? null : percent + Error;
            if (FailWrite) throw new InvalidOperationException();
        }
        public void SetDefault()
        {
            Returns++;
            if (FailReturn) throw new InvalidOperationException();
            Mode = FanChannelMode.Default;
            CurrentPercent = null;
        }
    }

    private sealed class Device(params Pwm[] fans) : IFanControlHardwareSession, IFanControlHardware
    {
        public string HardwareName => "ITE IT8613E";
        public IReadOnlyList<IFanControlChannel> Channels { get; } = [new Nex395LinkedChannel(fans)];
        public bool FailRefreshAfterWrite;
        public void Refresh()
        {
            if (FailRefreshAfterWrite && Channels[0].Mode == FanChannelMode.Software)
                throw new InvalidOperationException();
        }
        public Task<T> ExecuteAsync<T>(Func<IFanControlHardware, T> op, DeviceOpPriority priority, CancellationToken ct) =>
            Task.FromResult(op(this));

        public SuperIoFanControlProvider Provider() =>
            new(this, new FanLimits(1, 100, 5, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task RunningServiceNeverRestoresPairAfterAMismatchAndCanApplyFullSpeed()
    {
        var a = new Pwm(1) { CurrentPercent = 35 };
        var b = new Pwm(2) { CurrentPercent = 35 };
        var p = new SuperIoFanControlProvider(new Device(a,b),
            new FanLimits(1, 100, 5, TimeSpan.FromSeconds(5))) { MaintainCooling = true };
        b.FailWrite = true;
        Assert.NotEqual(ErrorCode.Ok, (await p.SetDutyAsync(1, 50, default)).Code);
        Assert.Equal((0,0), (a.Returns,b.Returns));
        b.FailWrite = false;
        var result = await p.SetDutyAsync(1, 100, default);
        Assert.Equal(ErrorCode.Ok, result.Code);
        Assert.Equal(100, result.ReadbackPercent);
        Assert.Equal((0,0), (a.Returns,b.Returns));
    }

    [Fact]
    public async Task OneControlDrivesBothFansWithOneSlopeAndRestoresBoth()
    {
        var (x, a, b, y) = (new Pwm(0), new Pwm(1), new Pwm(2) { MaxSoftwareValue = 95 }, new Pwm(3));
        var p = new Device(x, b, a, y).Provider();
        var info = await p.ProbeAsync(default);
        Assert.True(info.IsWritable);
        Assert.Equal(1, Assert.Single(info.Channels).ControlIndex);
        Assert.Equal(30, info.MinPercent);
        Assert.Equal(95, info.MaxPercent);
        Assert.Equal(ErrorCode.Ok, (await p.SetDutyAsync(1, 55, default)).Code);
        Assert.Equal(a.CurrentPercent, b.CurrentPercent);
        Assert.InRange((await p.ReadDutyAsync(1, default))!.Value, 54.5, 55.5);
        Assert.Equal(ErrorCode.Ok, (await p.SetDutyAsync(1, 90, default)).Code);
        Assert.Equal(a.CurrentPercent, b.CurrentPercent);
        Assert.InRange(a.CurrentPercent!.Value, 59f, 60.1f);
        Assert.Equal(ErrorCode.Ok, await p.SetDefaultAsync(1, default));
        Assert.Null(a.CurrentPercent);
        Assert.Null(b.CurrentPercent);
        Assert.Equal((2, 2, 1, 1), (a.Writes, b.Writes, a.Returns, b.Returns));
        Assert.Equal((0, 0, 0, 0), (x.Writes, y.Writes, x.Returns, y.Returns));
    }

    [Fact]
    public async Task ASecondIndependentControlCannotBeAddressed()
    {
        var (a,b) = (new Pwm(1), new Pwm(2));
        var p = new Device(a,b).Provider();
        foreach (int i in new[] { 0, 2, 3 })
        {
            Assert.Equal(ErrorCode.ControlUnavailable, (await p.SetDutyAsync(i, 55, default)).Code);
            Assert.Equal(ErrorCode.ControlUnavailable, await p.SetDefaultAsync(i, default));
        }
        Assert.Equal(ErrorCode.OutOfRange, (await p.SetDutyAsync(1, 29, default)).Code);
        Assert.Equal((0,0,0,0), (a.Writes,b.Writes,a.Returns,b.Returns));
    }

    [Theory]
    [InlineData("first")]
    [InlineData("second")]
    [InlineData("refresh")]
    [InlineData("missing")]
    [InlineData("different")]
    [InlineData("both-wrong")]
    public async Task PartialOrUnverifiedWriteReleasesBoth(string fault)
    {
        var a = new Pwm(1) { FailWrite = fault == "first", Error = fault == "both-wrong" ? 7 : 0 };
        var b = new Pwm(2) { FailWrite = fault == "second", MissingReadback = fault == "missing",
            Error = fault is "both-wrong" or "different" ? 7 : 0 };
        var p = new Device(a,b) { FailRefreshAfterWrite = fault == "refresh" }.Provider();
        Assert.NotEqual(ErrorCode.Ok, (await p.SetDutyAsync(1, 55, default)).Code);
        Assert.Equal((1,1), (a.Returns,b.Returns));
        Assert.Null(a.CurrentPercent);
        Assert.Null(b.CurrentPercent);
    }

    [Fact]
    public async Task MissingControlIsNeverReportedAsAPair()
    {
        var a = new Pwm(1);
        var p = new Device(a).Provider();
        Assert.False((await p.ProbeAsync(default)).IsWritable);
        Assert.Equal(ErrorCode.ControlUnavailable, (await p.SetDutyAsync(1, 55, default)).Code);
        Assert.Equal(0, a.Writes);
        Assert.Equal(ErrorCode.WriteVerifyFailed, await p.RestoreAllAsync(default));
        Assert.Equal(1, a.Returns);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingTachOrDivergentDutyDoesNotContinueOnOneFan(bool tachLost)
    {
        var (a,b) = (new Pwm(1), new Pwm(2));
        var p = new Device(a,b).Provider();
        Assert.Equal(ErrorCode.Ok,(await p.SetDutyAsync(1, 55, default)).Code);
        if (tachLost) b.TachIndex = null;
        else b.CurrentPercent = 41;
        Assert.False((await p.ProbeAsync(default)).IsWritable);
        Assert.NotEqual(ErrorCode.Ok, (await p.SetDutyAsync(1, 65, default)).Code);
        Assert.Equal((1,1,1,1), (a.Writes,b.Writes,a.Returns,b.Returns));
    }

    [Fact]
    public async Task FailedReturnStillReleasesTheOtherFanAndReportsFailure()
    {
        var a = new Pwm(1) { FailReturn = true };
        var b = new Pwm(2);
        var p = new Device(a,b).Provider();
        Assert.Equal(ErrorCode.Ok, (await p.SetDutyAsync(1, 55, default)).Code);
        Assert.Equal(ErrorCode.WriteVerifyFailed, await p.RestoreAllAsync(default));
        Assert.Equal((1,1), (a.Returns,b.Returns));
        Assert.Null(b.CurrentPercent);
        Assert.NotNull(a.CurrentPercent);
    }
}
