using AOOSTAR.Adapters.SuperIO;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Devices;

namespace AOOSTAR.Guardian.Tests;

public sealed class MacoFanAccessTests
{
    [Theory]
    [InlineData(FanChannelMode.Undefined)]
    [InlineData(FanChannelMode.Default)]
    public void InheritedDutyCannotBecomeAnAutomaticBaseline(FanChannelMode mode)
    {
        var error = Assert.Throws<InvalidOperationException>(() => MacoFanAccess.CheckBaseline(mode, 30f));
        Assert.Contains("no-session-baseline", error.Message);
        MacoFanAccess.CheckBaseline(mode, null);
        MacoFanAccess.CheckBaseline(FanChannelMode.Software, 30f);
    }

    [Theory]
    [InlineData(null, StartupFanState.Automatic)]
    [InlineData(35f, StartupFanState.InheritedDuty)]
    [InlineData(100f, StartupFanState.InheritedDuty)]
    [InlineData(float.NaN, StartupFanState.Unavailable)]
    public void StartupIsReadOnlyAndKeepsInheritedDutySeparateFromFirmware(float? percent, StartupFanState expected)
    {
        var hardware = new MacoChannel(percent);
        Assert.Equal(expected, LhmFanControlHardwareSession.InspectStartup(hardware));
        if (expected != StartupFanState.Unavailable)
            MacoFanAccess.CheckManualChannel(1, 1, percent);
        else Assert.Throws<InvalidOperationException>(() => MacoFanAccess.CheckManualChannel(1, 1, percent));
        hardware.TachIndex = null;
        Assert.Equal(StartupFanState.Unavailable, LhmFanControlHardwareSession.InspectStartup(hardware));
        Assert.Throws<InvalidOperationException>(() => MacoFanAccess.CheckManualChannel(1, null, percent));
        Assert.Throws<InvalidOperationException>(() => MacoFanAccess.CheckManualChannel(2, 2, percent));
    }

    [Fact]
    public async Task A20StartupAt35AllowsVerifiedTakeoverWithoutWritingDefault()
    {
        var hardware = new MacoChannel(35);
        var provider = new SuperIoFanControlProvider(hardware,
            new FanLimits(30, 100, 5, TimeSpan.FromSeconds(5))) { MaintainCooling = true };
        Assert.Equal(StartupFanState.InheritedDuty, LhmFanControlHardwareSession.InspectStartup(hardware));
        Assert.Equal(0, hardware.Writes);
        Assert.True((await provider.ProbeAsync(default)).IsWritable);
        var result = await provider.SetDutyAsync(1, 60, default);
        Assert.Equal(ErrorCode.Ok, result.Code);
        Assert.InRange(result.ReadbackPercent!.Value, 39.5, 40);
        Assert.Equal(result.AppliedPercent, result.ReadbackPercent.Value, 3);
        Assert.Equal(1, hardware.Writes);
        Assert.Equal(0, hardware.Returns);
    }

    private sealed class MacoChannel(float? duty) : IFanControlHardware, IFanControlChannel, IFanControlHardwareSession
    {
        public string HardwareName => "ITE IT8613E";
        public IReadOnlyList<IFanControlChannel> Channels => [this];
        public void Refresh() { }
        public int ControlIndex => 1;
        public string ControlName => "PWM1";
        public int? TachIndex { get; set; } = 1;
        public string TachName => "CPU";
        public float MinSoftwareValue => 30;
        public float MaxSoftwareValue => 100;
        public FanChannelMode Mode { get; private set; } = FanChannelMode.Undefined;
        public float? CurrentPercent { get; private set; } = duty;
        public int Writes, Returns;
        public void SetSoftware(float percent)
        {
            MacoFanAccess.CheckManualChannel(ControlIndex, TachIndex, CurrentPercent);
            Mode = FanChannelMode.Software;
            CurrentPercent = percent;
            Writes++;
        }
        public void SetDefault() => Returns++;
        public Task<T> ExecuteAsync<T>(Func<IFanControlHardware, T> op, DeviceOpPriority priority, CancellationToken ct) =>
            Task.FromResult(op(this));
    }

    [Fact]
    public void MissingBusCannotChangeControlMode()
    {
        var ex = Assert.Throws<DeviceAccessException>(() => MacoFanAccess.Execute(
            DeviceOpPriority.Fallback, default, () => 1, Guid.NewGuid().ToString("N")));
        Assert.Equal(ErrorCode.ControlUnavailable, ex.Code);
    }

    [Fact]
    public void ContentionDoesNotAdvanceModeAndFallbackCanRetry()
    {
        var name = Guid.NewGuid().ToString("N");
        using var bus = new Mutex(false, name);
        using var ready = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            bus.WaitOne();
            try { ready.Set(); release.Wait(TimeSpan.FromSeconds(5)); }
            finally { bus.ReleaseMutex(); }
        });
        var calls = 0;
        holder.Start();
        try
        {
            Assert.True(ready.Wait(TimeSpan.FromSeconds(2)));
            var ex = Assert.Throws<DeviceAccessException>(() => MacoFanAccess.Execute(
                DeviceOpPriority.Write, default, () => ++calls, name));
            Assert.Equal(ErrorCode.DeviceBusy, ex.Code);
            Assert.Equal(0, calls);
        }
        finally { release.Set(); holder.Join(); }

        var result = MacoFanAccess.Execute(DeviceOpPriority.Fallback, default, () =>
        {
            // LHM takes the same mutex a second time, from the device thread.
            Assert.True(bus.WaitOne(0));
            try { return ++calls; }
            finally { bus.ReleaseMutex(); }
        }, name);
        Assert.Equal(1, result);
    }

    [Fact]
    public void FailureReleasesTheMutexForAnotherThread()
    {
        var name = Guid.NewGuid().ToString("N");
        using var bus = new Mutex(false, name);
        Assert.Throws<InvalidOperationException>(() => MacoFanAccess.Execute<int>(
            DeviceOpPriority.Fallback, default, () => throw new InvalidOperationException(), name));
        var acquired = false;
        var next = new Thread(() =>
        {
            if (bus.WaitOne(100))
            {
                acquired = true;
                bus.ReleaseMutex();
            }
        });
        next.Start();
        next.Join();
        Assert.True(acquired);
    }
}
