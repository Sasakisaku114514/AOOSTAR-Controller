using AOOSTAR.Application.Power;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Domain.Power;

namespace AOOSTAR.Application.Tests.Power;

/// <summary>
/// #105 的 IPC 手动路径：原始三元组重载与 <see cref="IPowerApplyGate"/> 的失败出口。
/// </summary>
public sealed class PowerLimitServiceTargetTests
{
    [Fact]
    public async Task 原始三元组走同一把锁与同一个DC门()
    {
        var harness = new Harness { AcLineStatus = 0 };

        var outcome = await harness.Service.ApplyAsync(new PowerLimitTarget(54, 65, 60), CancellationToken.None);

        Assert.Equal(ErrorCode.NotSupported, outcome.Code);
        Assert.Equal(PowerLimitService.ReasonDcNotCalibrated, outcome.Reason);
        Assert.Equal(0, harness.Provider.ReadCalls);
        Assert.Equal(0, harness.Provider.ApplyCalls);
    }

    [Fact]
    public async Task 原始三元组支持部分null且原样下发()
    {
        // 部分目标（30 = 只降 STAPM）：null 分量不参与上浮比较（M10-2 §8.8.3），纯降额放行；
        // "原样下发"的断言落在 LastTarget 的逐字段相等上。
        var harness = new Harness();

        var outcome = await harness.Service.ApplyAsync(new PowerLimitTarget(30, null, null), CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, outcome.Code);
        Assert.Equal(new PowerLimitTarget(30, null, null), harness.Provider.LastTarget);
    }

    [Fact]
    public async Task 原始三元组全部null时拒写()
    {
        var harness = new Harness();

        var outcome = await harness.Service.ApplyAsync(new PowerLimitTarget(null, null, null), CancellationToken.None);

        Assert.Equal(ErrorCode.OutOfRange, outcome.Code);
        Assert.Equal(PowerLimitService.ReasonInvalidArgument, outcome.Reason);
        Assert.Equal(0, harness.Provider.ApplyCalls);
    }

    [Fact]
    public async Task 原始三元组越出硬夹时拒写()
    {
        var harness = new Harness();

        var outcome = await harness.Service.ApplyAsync(new PowerLimitTarget(80, 65, 60), CancellationToken.None);

        Assert.Equal(ErrorCode.OutOfRange, outcome.Code);
        Assert.Equal(0, harness.Provider.ApplyCalls);
    }

    [Fact]
    public async Task 不可用门只返回NotSupported且恢复幂等成功()
    {
        var gate = new UnavailablePowerApplyGate();

        var outcome = await gate.ApplyAsync(new PowerLimitTarget(54, 65, 60), CancellationToken.None);

        Assert.Equal(ErrorCode.NotSupported, outcome.Code);
        Assert.Equal(UnavailablePowerApplyGate.ReasonPowerUnavailable, outcome.Reason);
        Assert.Null(outcome.Result);
        Assert.Equal(ErrorCode.Ok, await gate.RestoreAsync(CancellationToken.None));
    }

    private sealed class Harness
    {
        public Harness()
        {
            Assert.True(PowerDefaults.TryResolve("G-FLIP", "1.28", 0x1A, 0x24, out var defaults));
            Service = new PowerLimitService(Provider, Lock, Status, defaults!, TimeProvider.System);
        }

        public FakeProvider Provider { get; } = new();

        public FakeLock Lock { get; } = new();

        public FakeStatus Status { get; } = new();

        public PowerLimitService Service { get; }

        public int AcLineStatus
        {
            get => Status.AcLineStatus;
            init => Status.AcLineStatus = value;
        }
    }

    private sealed class FakeProvider : IPowerLimitProvider
    {
        public int ReadCalls { get; private set; }

        public int ApplyCalls { get; private set; }

        public PowerLimitTarget? LastTarget { get; private set; }

        public Task<PowerLimitInfo> ProbeAsync(CancellationToken ct) =>
            Task.FromResult(new PowerLimitInfo(true, 30, 70, "fake"));

        public Task<PowerApplyResult> ApplyAsync(PowerLimitTarget target, CancellationToken ct)
        {
            ApplyCalls++;
            LastTarget = target;
            return Task.FromResult(new PowerApplyResult(ErrorCode.Ok, 54, 54, 54, null, DateTimeOffset.UnixEpoch));
        }

        public Task<PowerLimitSnapshot> ReadAsync(CancellationToken ct)
        {
            ReadCalls++;
            return Task.FromResult(new PowerLimitSnapshot(45, 54, 50, DateTimeOffset.UnixEpoch));
        }

        public Task<ErrorCode> RestoreAsync(CancellationToken ct) => Task.FromResult(ErrorCode.Ok);
    }

    private sealed class FakeStatus : ISystemPowerStatus
    {
        public int AcLineStatus { get; set; } = 1;
    }

    private sealed class FakeLock : IVendorToolLock
    {
        public string Name => "test-lock";

        public bool WasAbandoned => false;

        public string? UnavailableReason => null;

        public bool TryAcquire(TimeSpan timeout) => true;

        public bool TryRelease() => true;

        public void Dispose()
        {
        }
    }
}
