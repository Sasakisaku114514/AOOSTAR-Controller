using AOOSTAR.Application.Power;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Domain.Power;
using Microsoft.Extensions.Time.Testing;

namespace AOOSTAR.Application.Tests.Power;

/// <summary>
/// 功耗下发编排（SDS §8.3 / §8.4）。四道门禁的<b>顺序</b>与"不写"证据是本案的重点：
/// 每一条拒绝路径都必须断言「适配器没被写」，只断码不够——码对了但写下去了，是更严重的事故。
/// </summary>
public sealed class PowerLimitServiceTests
{
    [Fact]
    public async Task 拿不到厂商工具锁时只读降级且不读不写()
    {
        var harness = new Harness { LockAvailable = false };

        var outcome = await harness.Service.ApplyAsync(PowerPreset.Balanced, CancellationToken.None);

        Assert.Equal(ErrorCode.NotSupported, outcome.Code);
        Assert.Equal(PowerLimitService.ReasonVendorLockHeld, outcome.Reason);
        Assert.Null(outcome.Result);
        Assert.False(outcome.IsApplied);

        // 锁最先：连基线都不许读（厂商工具刚写的值会被我们当成"固件回写"）。
        Assert.Equal(0, harness.Provider.ReadCalls);
        Assert.Equal(0, harness.Provider.ApplyCalls);
        Assert.Equal(0, harness.Provider.RestoreCalls);
        Assert.Equal(1, harness.Lock.AcquireCalls);
        Assert.Equal(0, harness.Lock.ReleaseCalls);
    }

    [Fact]
    public async Task 拿不到锁时恢复默认也不写硬件()
    {
        var harness = new Harness { LockAvailable = false };

        var code = await harness.Service.RestoreAsync(CancellationToken.None);

        Assert.Equal(ErrorCode.NotSupported, code);
        Assert.Equal(0, harness.Provider.RestoreCalls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(255)]
    public async Task 电池或供电状态未知时拒绝写入(int acLineStatus)
    {
        // 255 = GetSystemPowerStatus 读不出来：fail-closed，绝不按 AC 处理。
        var harness = new Harness { AcLineStatus = acLineStatus };

        var outcome = await harness.Service.ApplyAsync(PowerPreset.Balanced, CancellationToken.None);

        Assert.Equal(ErrorCode.NotSupported, outcome.Code);
        Assert.Equal(PowerLimitService.ReasonDcNotCalibrated, outcome.Reason);
        Assert.Equal(0, harness.Provider.ReadCalls);
        Assert.Equal(0, harness.Provider.ApplyCalls);

        // DC 门在 try/finally 内部：拒绝路径同样必须把锁还回去。
        Assert.Equal(1, harness.Lock.ReleaseCalls);
        Assert.False(harness.Lock.IsHeld);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task 基线任一项为null时一个字节都不写(int missingIndex)
    {
        var harness = new Harness();
        harness.Provider.MakeBaselineMissing(missingIndex);

        var outcome = await harness.Service.ApplyAsync(PowerPreset.Balanced, CancellationToken.None);

        Assert.Equal(ErrorCode.NotSupported, outcome.Code);
        Assert.Equal(PowerLimitService.ReasonBaselineUnavailable, outcome.Reason);
        Assert.Null(outcome.Result);

        // 「读了但读不全」与「根本没读」的区别只在 ReadCalls：写入次数必须同为 0。
        Assert.Equal(1, harness.Provider.ReadCalls);
        Assert.Equal(0, harness.Provider.ApplyCalls);
        Assert.False(harness.Lock.IsHeld);
    }

    [Fact]
    public async Task 越出硬夹的预设被拒绝()
    {
        var harness = new Harness();
        var tooHot = new PowerPreset(PowerModeKind.Manual, "手动", 45.0, 60.0, 75.0);

        var outcome = await harness.Service.ApplyAsync(tooHot, CancellationToken.None);

        Assert.Equal(ErrorCode.OutOfRange, outcome.Code);
        Assert.Equal(PowerLimitService.ReasonInvalidArgument, outcome.Reason);
        Assert.Equal(0, harness.Provider.ApplyCalls);
    }

    [Theory]
    [InlineData(PowerModeKind.Quiet, 45.0, 48.0, 50.0)]
    [InlineData(PowerModeKind.Balanced, 54.0, 58.0, 62.0)]
    [InlineData(PowerModeKind.Performance, 30.0, 35.0, 40.0)]
    public async Task 不在本档区间的预设被拒绝(
        PowerModeKind kind,
        double stapm,
        double slow,
        double fast)
    {
        // 能过硬夹却过不了档位区间：没有物理危险，但会让 UI 的名字说谎（P-1 无法对齐厂商口径）。
        var harness = new Harness();
        var mislabeled = new PowerPreset(kind, "错档", stapm, slow, fast);

        var outcome = await harness.Service.ApplyAsync(mislabeled, CancellationToken.None);

        Assert.Equal(ErrorCode.OutOfRange, outcome.Code);
        Assert.Equal(PowerLimitService.ReasonInvalidArgument, outcome.Reason);
        Assert.Equal(0, harness.Provider.ApplyCalls);
    }

    [Fact]
    public async Task 正常路径只调用一次且参数为预设三值()
    {
        var harness = new Harness();

        var outcome = await harness.Service.ApplyAsync(PowerPreset.Balanced, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, outcome.Code);
        Assert.Null(outcome.Reason);
        Assert.True(outcome.IsApplied);

        // 一次调用 = 一次事务（#98）：逐项调用会退化成 3 × 61 s，且没有回滚目标。
        Assert.Equal(1, harness.Provider.ApplyCalls);
        var target = Assert.IsType<PowerLimitTarget>(harness.Provider.LastTarget);
        // 平衡档（M10-4 裁决 STAPM/SLOW/FAST = 40/45/54）；端口记录顺序是 (Stapm, Fast, Slow)。
        Assert.Equal(40.0, target.StapmW);
        Assert.Equal(54.0, target.PptFastW);
        Assert.Equal(45.0, target.PptSlowW);

        Assert.Equal(1, harness.Lock.ReleaseCalls);
        Assert.False(harness.Lock.IsHeld);
    }

    [Fact]
    public async Task 适配器结果原样上抛()
    {
        // 性能档相对假件基线（45/54/50）是上浮：M10-2 双闸下沉后必须显式确认 + 给出 ≤85 ℃ 的温度。
        var harness = new Harness(60.0) { ApplyCode = ErrorCode.WriteVerifyFailed };
        harness.Provider.Readback1s = 43.0;

        var outcome = await harness.Service.ApplyAsync(PowerPreset.Performance, userConfirmed: true, CancellationToken.None);

        Assert.Equal(ErrorCode.WriteVerifyFailed, outcome.Code);
        Assert.Null(outcome.Reason);
        Assert.False(outcome.IsApplied);
        Assert.NotNull(outcome.Result);
        Assert.Equal(ErrorCode.WriteVerifyFailed, outcome.Result!.Code);
        Assert.Equal(43.0, outcome.Result.Readback1s);

        // 服务层不改写、不修补适配器的结论（回滚与读回判据都在适配器）。
        Assert.Same(harness.Provider.LastResult, outcome.Result);
    }

    [Fact]
    public async Task 恢复默认透传适配器结果码()
    {
        var harness = new Harness { RestoreCode = ErrorCode.ReadbackMismatch };

        var code = await harness.Service.RestoreAsync(CancellationToken.None);

        Assert.Equal(ErrorCode.ReadbackMismatch, code);
        Assert.Equal(1, harness.Provider.RestoreCalls);
        Assert.Equal(1, harness.Lock.ReleaseCalls);
        Assert.False(harness.Lock.IsHeld);
    }

    [Fact]
    public async Task 适配器抛异常时锁仍然释放()
    {
        var harness = new Harness { ApplyThrows = new InvalidOperationException("SMU 邮箱无响应") };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Service.ApplyAsync(PowerPreset.Balanced, CancellationToken.None));

        // 异常路径不释放锁 = 本次进程内的后续调用全部只读降级（且用户看不到原因）。
        Assert.Equal(1, harness.Lock.ReleaseCalls);
        Assert.False(harness.Lock.IsHeld);
    }

    [Fact]
    public async Task 释放失败必须留审计而不是静默()
    {
        // 锁留在手里不会报错，只会让后续每次调用悄悄走 vendor-lock-held 只读降级；
        // 没有这条审计，用户看到的就是"功耗页突然不能用了"而日志里毫无线索。
        var harness = new Harness { ReleaseFails = true };

        var outcome = await harness.Service.ApplyAsync(PowerPreset.Balanced, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, outcome.Code);
        Assert.Contains(PowerLimitService.AuditLockReleaseFailed, harness.Audits);
    }

    [Fact]
    public async Task 锁建立不起来时审计不可用原因()
    {
        // "锁不可用"（目录/ACL）与"锁被厂商工具占用"是两种运维结论：前者重试无用，后者等对方退出即可。
        var harness = new Harness { LockAvailable = false, LockUnavailableReason = "directory-acl:UnauthorizedAccessException" };

        await harness.Service.ApplyAsync(PowerPreset.Balanced, CancellationToken.None);

        Assert.Contains(
            harness.Audits,
            a => a.StartsWith(PowerLimitService.AuditVendorLockUnavailable + ":directory-acl:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 手动档只受硬夹约束()
    {
        // 手动档的意义就是"用户自定"，没有档位区间可套（只有硬夹，当前 30–70 W）。
        // 相对当前值是上浮：双闸下沉后需确认 + 温度（与档位无关——闸挂在内核上）。
        var harness = new Harness(60.0);
        var manual = new PowerPreset(PowerModeKind.Manual, "手动", 50.0, 58.0, 62.0);

        var outcome = await harness.Service.ApplyAsync(manual, userConfirmed: true, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, outcome.Code);
        Assert.Equal(1, harness.Provider.ApplyCalls);
    }

    /// <summary>整套装配：真实服务 + 三个假件 + 假时钟。</summary>
    /// <param name="temperature">温度闸读数；<c>null</c>（默认）= 不装配温度源（上浮一律"读不到"拒绝）。</param>
    /// <remarks>温度必须是构造参数而不是 init 属性：对象初始化器在构造器<b>之后</b>执行，
    /// 而 Service 构造期就要拿到温度源实例。</remarks>
    [Theory]
    [InlineData("quiet", 35, PowerTierKind.Silent)]
    [InlineData("balanced", 45, PowerTierKind.Balanced)]
    [InlineData("performance", 54, PowerTierKind.Performance)]
    public async Task Gt37PresetReachesProviderAndReadsBackAsTheSameTier(string name, double watts, PowerTierKind kind)
    {
        Assert.True(PowerDefaults.TryResolve("GT37", "1.00", 0x1A, 0x24, "AMD Ryzen AI 9 HX 370", out var profile));
        var harness = new Harness(50, profile);
        var result = await harness.Service.ApplyAsync(name, true, false, false, CancellationToken.None);
        Assert.True(result.IsApplied, result.Reason);
        var target = Assert.IsType<PowerLimitTarget>(harness.Provider.LastTarget);
        Assert.Equal(watts, target.StapmW);
        Assert.Equal(watts, target.PptSlowW);
        Assert.Equal(watts, target.PptFastW);
        var read = new AOOSTAR.Application.Protocol.PowerReadDto(target.StapmW, target.PptSlowW,
            target.PptFastW, "smu-pawnio", false, TestData.At);
        Assert.Equal(kind, PowerTier.Infer(read, gt37: true).Kind);
        Assert.Equal(ErrorCode.Ok, await harness.Service.RestoreAsync(CancellationToken.None));
        Assert.Equal(1, harness.Provider.RestoreCalls);
    }

    private sealed class Harness
    {
        public Harness(double? temperature = null, PowerDefaults? profile = null)
        {
            // SKU 用 SMBIOS 的 BaseBoard Product 原串（370 实测为 "G-FLIP"，前缀 Manufacturer 会 miss）。
            Assert.True(PowerDefaults.TryResolve("G-FLIP", "1.28", 0x1A, 0x24, out var defaults));

            Service = new PowerLimitService(
                Provider,
                Lock,
                Status,
                profile ?? defaults!,
                Time,
                vendorLockWait: null,
                audit: Audits.Add,
                temperatureSource: temperature is { } t ? new FixedTemperature(t) : null);
        }

        public FakePowerLimitProvider Provider { get; } = new();

        public FakeVendorToolLock Lock { get; } = new();

        public FakePowerStatus Status { get; } = new();

        public FakeTimeProvider Time { get; } = new(TestData.At);

        /// <summary>收到的审计串（顺序即写入顺序）。</summary>
        public List<string> Audits { get; } = new();

        public PowerLimitService Service { get; }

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

        public int AcLineStatus
        {
            get => Status.AcLineStatus;
            init => Status.AcLineStatus = value;
        }

        public ErrorCode ApplyCode
        {
            get => Provider.ApplyCode;
            init => Provider.ApplyCode = value;
        }

        public ErrorCode RestoreCode
        {
            get => Provider.RestoreCode;
            init => Provider.RestoreCode = value;
        }

        public Exception? ApplyThrows
        {
            get => Provider.ApplyThrows;
            init => Provider.ApplyThrows = value;
        }
    }

    /// <summary>假功耗适配器：记录调用次数与目标，可选返回码 / 抛异常 / 缺失基线分量。</summary>
    private sealed class FakePowerLimitProvider : IPowerLimitProvider
    {
        private readonly double?[] _baseline = { 45.0, 54.0, 50.0 };

        public int ReadCalls { get; private set; }

        public int ApplyCalls { get; private set; }

        public int RestoreCalls { get; private set; }

        public PowerLimitTarget? LastTarget { get; private set; }

        public PowerApplyResult? LastResult { get; private set; }

        public ErrorCode ApplyCode { get; set; } = ErrorCode.Ok;

        public ErrorCode RestoreCode { get; set; } = ErrorCode.Ok;

        public Exception? ApplyThrows { get; set; }

        public double? Readback1s { get; set; }

        /// <summary>把第 index 个基线分量置为 <c>null</c>（0=STAPM 1=PPT-fast 2=PPT-slow）。</summary>
        public void MakeBaselineMissing(int index) => _baseline[index] = null;

        public Task<PowerLimitInfo> ProbeAsync(CancellationToken ct) =>
            Task.FromResult(new PowerLimitInfo(true, 30.0, 70.0, "fake-smu"));

        public Task<PowerApplyResult> ApplyAsync(PowerLimitTarget target, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            ApplyCalls++;
            LastTarget = target;

            if (ApplyThrows is not null)
            {
                throw ApplyThrows;
            }

            LastResult = new PowerApplyResult(
                ApplyCode,
                Readback1s,
                Readback1s,
                Readback1s,
                SteadyPackagePowerW: 51.1,
                AppliedAt: TestData.At);

            return Task.FromResult(LastResult);
        }

        public Task<PowerLimitSnapshot> ReadAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            ReadCalls++;
            return Task.FromResult(new PowerLimitSnapshot(_baseline[0], _baseline[1], _baseline[2], TestData.At));
        }

        public Task<ErrorCode> RestoreAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            RestoreCalls++;
            return Task.FromResult(RestoreCode);
        }
    }

    /// <summary>假锁：<see cref="Available"/> 控制"厂商工具是否正持有"，<see cref="ReleaseFails"/> 模拟"释放失败"。</summary>
    private sealed class FakeVendorToolLock : IVendorToolLock
    {
        private bool _held;

        public bool Available { get; set; } = true;

        public string? UnavailableReason { get; set; }

        public bool ReleaseFails { get; set; }

        public int AcquireCalls { get; private set; }

        public int ReleaseCalls { get; private set; }

        public bool IsHeld => _held;

        public string Name => "fake-vendor-lock";

        public bool WasAbandoned => false;

        public bool TryAcquire(TimeSpan timeout)
        {
            AcquireCalls++;

            if (!Available || _held)
            {
                return false;
            }

            _held = true;
            return true;
        }

        public bool TryRelease()
        {
            if (!_held)
            {
                return false;
            }

            ReleaseCalls++;

            if (ReleaseFails)
            {
                return false;
            }

            _held = false;
            return true;
        }

        public void Dispose()
        {
            if (_held)
            {
                _held = false;
            }
        }
    }

    /// <summary>假供电状态：默认 AC 在线（1）。</summary>
    private sealed class FakePowerStatus : ISystemPowerStatus
    {
        public int AcLineStatus { get; set; } = 1;
    }

    /// <summary>恒定温度源（Harness 专用；值固定、不模拟陈旧——陈旧判据在 AgentService 实现里测）。</summary>
    private sealed class FixedTemperature(double value) : IPowerTemperatureSource
    {
        public double? TryReadFreshPackageC() => value;
    }
}
