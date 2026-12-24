using AOOSTAR.Application.Control;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Application.Tests.Control;

/// <summary>
/// 厂商工具互斥装饰器（SDS §8.4 / A-7）。本案的重点是<b>「拿不到锁就一个字节都不写」</b>
/// 与<b>「任何路径退出都要把锁还回去」</b>——只断返回码不够：
/// 码对了但写下去了、或者锁没还，都是比"失败"更严重的事故。
/// </summary>
public sealed class VendorLockedFanControlProviderTests
{
    private static readonly TimeSpan WriteWait = TimeSpan.FromMilliseconds(200);

    private static readonly TimeSpan FallbackWait = TimeSpan.FromSeconds(1);

    [Fact]
    public async Task 拿不到锁时写入被拒绝且不触达硬件()
    {
        var harness = new Harness { LockAvailable = false };

        var result = await harness.Provider.SetDutyAsync(1, 55.0, CancellationToken.None);

        Assert.Equal(ErrorCode.NotSupported, result.Code);
        Assert.Null(result.ReadbackPercent);

        // 关键断言：不是"返回了错码"，而是"根本没写"。
        Assert.Equal(0, harness.Inner.SetDutyCalls);
    }

    [Fact]
    public async Task 拿不到锁时回退也被拒绝且不触达硬件()
    {
        var harness = new Harness { LockAvailable = false };

        var single = await harness.Provider.SetDefaultAsync(null, CancellationToken.None);
        var all = await harness.Provider.RestoreAllAsync(CancellationToken.None);

        Assert.Equal(ErrorCode.NotSupported, single);
        Assert.Equal(ErrorCode.NotSupported, all);
        Assert.Equal(0, harness.Inner.SetDefaultCalls);
        Assert.Equal(0, harness.Inner.RestoreAllCalls);
    }

    [Fact]
    public async Task 拿到锁后写入成功并在结束后释放锁()
    {
        var harness = new Harness();

        var result = await harness.Provider.SetDutyAsync(1, 55.0, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, result.Code);
        Assert.Equal(1, harness.Inner.SetDutyCalls);
        Assert.Equal(55.0, harness.Inner.LastPercent);

        // 释放是必须的：没还回去等于本进程此后所有写都只读降级。
        Assert.Equal(1, harness.Lock.AcquireCalls);
        Assert.Equal(1, harness.Lock.ReleaseCalls);
        Assert.False(harness.Lock.IsHeld);
    }

    [Fact]
    public async Task 只读路径不加锁()
    {
        var harness = new Harness { LockAvailable = false };

        // 锁被厂商工具占着时，探测与读数仍然必须可用：UI 要显示温度/转速，
        // 而"读不到"会被渲染成"传感器坏了"，与真实原因（锁被占）完全不同。
        var info = await harness.Provider.ProbeAsync(CancellationToken.None);
        var duty = await harness.Provider.ReadDutyAsync(1, CancellationToken.None);

        Assert.Single(info.Channels);
        Assert.Equal(50.0, duty);
        Assert.Equal(0, harness.Lock.AcquireCalls);
    }

    [Fact]
    public async Task 内层抛异常时仍然释放锁()
    {
        var harness = new Harness { WriteThrows = new InvalidOperationException("boom") };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Provider.SetDutyAsync(1, 55.0, CancellationToken.None));

        Assert.Equal(1, harness.Lock.AcquireCalls);
        Assert.Equal(1, harness.Lock.ReleaseCalls);
        Assert.False(harness.Lock.IsHeld);
    }

    [Fact]
    public async Task 锁不可用时审计记录不可用原因而不是被占用()
    {
        var harness = new Harness { LockAvailable = false, LockUnavailableReason = "acl-denied" };

        await harness.Provider.SetDutyAsync(1, 55.0, CancellationToken.None);

        // "锁建立不起来"与"被厂商工具占用"是两种运维结论，混成一条会让排障方向跑偏。
        Assert.Contains(
            VendorLockedFanControlProvider.AuditVendorLockUnavailable + ":acl-denied",
            harness.Audits);
        Assert.DoesNotContain(VendorLockedFanControlProvider.AuditVendorLockHeld, harness.Audits);
    }

    [Fact]
    public async Task 释放失败必须留审计()
    {
        var harness = new Harness { ReleaseFails = true };

        await harness.Provider.SetDutyAsync(1, 55.0, CancellationToken.None);

        // 忽略这个返回值，用户看到的是"风扇页突然不能用了"，而日志里没有任何线索。
        Assert.Contains(VendorLockedFanControlProvider.AuditVendorLockReleaseFailed, harness.Audits);
    }

    private sealed class Harness
    {
        public Harness()
        {
            Provider = new VendorLockedFanControlProvider(Inner, Lock, WriteWait, FallbackWait, Audits.Add);
        }

        public FakeFanProvider Inner { get; } = new();

        public FakeVendorLock Lock { get; } = new();

        /// <summary>收到的审计串。</summary>
        public List<string> Audits { get; } = new();

        public VendorLockedFanControlProvider Provider { get; }

        public bool LockAvailable
        {
            get => Lock.Available;
            init => Lock.Available = value;
        }

        public string? LockUnavailableReason
        {
            get => Lock.UnavailableReason;
            init => Lock.UnavailableReason = value;
        }

        public bool ReleaseFails
        {
            get => Lock.ReleaseFails;
            init => Lock.ReleaseFails = value;
        }

        public Exception? WriteThrows
        {
            get => Inner.WriteThrows;
            init => Inner.WriteThrows = value;
        }
    }

    private sealed class FakeFanProvider : IFanControlProvider
    {
        public int SetDutyCalls { get; private set; }

        public int SetDefaultCalls { get; private set; }

        public int RestoreAllCalls { get; private set; }

        public double LastPercent { get; private set; }

        public Exception? WriteThrows { get; set; }

        public Task<FanControlInfo> ProbeAsync(CancellationToken ct) =>
            Task.FromResult(new FanControlInfo(
                IsWritable: true,
                ControlMode: FanControlModes.Default,
                MinPercent: 1.0,
                MaxPercent: 100.0,
                Channels: new[] { new FanChannel(1, "Control #1", 2, "Fan #2", 0, 100) }));

        public Task<double?> ReadDutyAsync(int controlIndex, CancellationToken ct) => Task.FromResult<double?>(50.0);

        public Task<DutyWriteResult> SetDutyAsync(int controlIndex, double percent, CancellationToken ct)
        {
            SetDutyCalls++;
            LastPercent = percent;

            if (WriteThrows is not null)
            {
                throw WriteThrows;
            }

            return Task.FromResult(new DutyWriteResult(ErrorCode.Ok, percent, percent));
        }

        public Task<ErrorCode> SetDefaultAsync(int? controlIndex, CancellationToken ct)
        {
            SetDefaultCalls++;
            return Task.FromResult(ErrorCode.Ok);
        }

        public Task<ErrorCode> RestoreAllAsync(CancellationToken ct)
        {
            RestoreAllCalls++;
            return Task.FromResult(ErrorCode.Ok);
        }
    }

    private sealed class FakeVendorLock : IVendorToolLock
    {
        public bool Available { get; set; } = true;

        public string? UnavailableReason { get; set; }

        public bool ReleaseFails { get; set; }

        public int AcquireCalls { get; private set; }

        public int ReleaseCalls { get; private set; }

        public bool IsHeld => _held;

        private bool _held;

        public string Name => "fake-vendor-lock";

        public bool WasAbandoned => false;

        public bool TryAcquire(TimeSpan timeout)
        {
            AcquireCalls++;

            if (!Available || UnavailableReason is not null)
            {
                return false;
            }

            _held = true;
            return true;
        }

        public bool TryRelease()
        {
            ReleaseCalls++;

            if (ReleaseFails)
            {
                // 真实实现的失败形态：锁仍留在手里（_held 不变）。
                return false;
            }

            _held = false;
            return true;
        }

        public void Dispose()
        {
        }
    }
}
