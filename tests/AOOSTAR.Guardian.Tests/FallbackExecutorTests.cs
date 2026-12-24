using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Guardian;
using AOOSTAR.Infrastructure.Devices;

namespace AOOSTAR.Guardian.Tests;

/// <summary>
/// 回退执行器（M5 计划 §2.2 交付物 7）的分支钉死：四态 outcome、预算超时、锁与能力门控的短路顺序。
/// 预算用毫秒级真实值（CancelAfter 是墙钟定时器，假时钟无法推进）——必要的极短等待。
/// </summary>
public sealed class FallbackExecutorTests : IDisposable
{
    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    private static FallbackOptions TinyOptions() => new()
    {
        LockTimeout = TimeSpan.FromMilliseconds(50),
        InitBudget = TimeSpan.FromMilliseconds(200),
        SetDefaultBudget = TimeSpan.FromMilliseconds(100),
        ReadbackBudget = TimeSpan.FromMilliseconds(100),
    };

    [Fact]
    public async Task 抢锁超时返回SkippedLockTimeout且不初始化设备栈()
    {
        var lockName = UniqueLockName();
        using var deviceLock = new DeviceAccessMutex(lockName);

        // 另一个持有者占住锁（专用线程持锁：互斥体属主是线程，async 测试不能自己持有，见假件注释）。
        using (new MutexHoldScope(lockName))
        {
            var gate = new FakeCapabilityGate();
            var stack = new FakeDeviceStack();
            var executor = new FallbackExecutor(
                deviceLock,
                gate,
                () => stack,
                TinyOptions());

            var result = await executor.ExecuteAsync(CancellationToken.None);

            Assert.Equal(FallbackOutcome.SkippedLockTimeout, result.Outcome);
            Assert.False(gate.EvaluationCount > 0, "锁都没拿到就不该评估能力门控。");
            Assert.Equal(0, stack.OpenCount);
            Assert.False(result.LockWasAbandoned);
        }
    }

    [Fact]
    public async Task 能力未过门控返回SkippedCapability且设备栈不初始化()
    {
        // FR-07 非 Supported（含验签失败/文件缺失/门控异常）：不写硬件，但 detail 必须携带
        // 门控诊断（裁决 C4——调用方拿去落审计，禁止静默降级）。
        using var deviceLock = new DeviceAccessMutex(UniqueLockName());
        var gate = new FakeCapabilityGate
        {
            Supported = false,
            Detail = "capability.signature-rejected: 验签失败（假件注入）",
        };
        var stack = new FakeDeviceStack();
        var executor = new FallbackExecutor(deviceLock, gate, () => stack, TinyOptions());

        var result = await executor.ExecuteAsync(CancellationToken.None);

        Assert.Equal(FallbackOutcome.SkippedCapability, result.Outcome);
        Assert.Contains("signature-rejected", result.Detail, StringComparison.Ordinal);
        Assert.Equal(0, stack.OpenCount);
        Assert.Equal(0, stack.DisposeCount);
        // 锁必须被释放（抢了就要还，否则下一次回退抢不到）。
        Assert.False(deviceLock.IsHeld);
    }

    [Fact]
    public async Task 全部成功返回Success并释放锁()
    {
        using var deviceLock = new DeviceAccessMutex(UniqueLockName());
        var stack = new FakeDeviceStack
        {
            Provider =
            {
                SetDefaultCode = ErrorCode.Ok,
                ControlMode = FanControlModes.Default,
            },
        };
        var executor = new FallbackExecutor(
            deviceLock,
            new FakeCapabilityGate(),
            () => stack,
            TinyOptions());

        var result = await executor.ExecuteAsync(CancellationToken.None);

        Assert.Equal(FallbackOutcome.Success, result.Outcome);
        Assert.Equal(1, stack.OpenCount);
        Assert.Equal(1, stack.DisposeCount);
        Assert.False(deviceLock.IsHeld);
    }

    [Fact]
    public async Task 交还固件时provider抛异常返回Failed且释放锁()
    {
        // N42：假 provider 此前 SetDefault 恒 Ok，"硬件写不进去"这条真实失败形态没有用例。
        // 执行器必须把它收敛成 Failed（不抛、不吞成 Success），且设备锁与设备栈都要释放——
        // 回退线程带着未释放的锁退出，下一次回退就永远抢不到。
        using var deviceLock = new DeviceAccessMutex(UniqueLockName());
        var stack = new FakeDeviceStack
        {
            Provider =
            {
                SetDefaultFailure = new InvalidOperationException("假件注入：PWM 写失败"),
            },
        };
        var executor = new FallbackExecutor(
            deviceLock,
            new FakeCapabilityGate(),
            () => stack,
            TinyOptions());

        var result = await executor.ExecuteAsync(CancellationToken.None);

        Assert.Equal(FallbackOutcome.Failed, result.Outcome);
        Assert.Contains("SetDefault", result.Detail, StringComparison.Ordinal);
        Assert.Equal(1, stack.DisposeCount);
        Assert.False(deviceLock.IsHeld);
    }

    [Fact]
    public async Task 全开初始化超时返回Failed()
    {
        using var deviceLock = new DeviceAccessMutex(UniqueLockName());
        var stack = new FakeDeviceStack
        {
            // Open 永不完成、只响应取消：预算（200 ms）到点后 OCE → Failed。
            OnOpen = async ct => await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false),
        };
        var executor = new FallbackExecutor(
            deviceLock,
            new FakeCapabilityGate(),
            () => stack,
            TinyOptions());

        var result = await executor.ExecuteAsync(CancellationToken.None);

        Assert.Equal(FallbackOutcome.Failed, result.Outcome);
        // 修订 D 的判据：detail 必须写明「初始化预算」而不是误报「调用方取消」
        // （stage 常量曾与 DescribeBudget 的 switch 错配，审计 detail 因此说谎）。
        Assert.Contains("初始化预算", result.Detail, StringComparison.Ordinal);
        Assert.Contains("初始化", result.Detail, StringComparison.Ordinal);
        Assert.Equal(1, stack.DisposeCount); // 失败也要关设备栈。
        Assert.False(deviceLock.IsHeld);
    }

    [Fact]
    public async Task SetDefault超时返回Failed()
    {
        using var deviceLock = new DeviceAccessMutex(UniqueLockName());
        var stack = new FakeDeviceStack
        {
            Provider =
            {
                // SetDefault 挂死且只响应取消：SDS §3.3 规则 5 的真实形态。
                OnSetDefault = async (_, ct) =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                    return ErrorCode.Ok;
                },
            },
        };
        var executor = new FallbackExecutor(
            deviceLock,
            new FakeCapabilityGate(),
            () => stack,
            TinyOptions());

        var result = await executor.ExecuteAsync(CancellationToken.None);

        Assert.Equal(FallbackOutcome.Failed, result.Outcome);
        Assert.Contains("SetDefault", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 读回仍在软件控制返回Failed()
    {
        // SetDefault 返回 Ok 但读回 ControlMode == Software：无法证明已交还固件，判失败。
        using var deviceLock = new DeviceAccessMutex(UniqueLockName());
        var stack = new FakeDeviceStack
        {
            Provider = { ControlMode = FanControlModes.Software },
        };
        var executor = new FallbackExecutor(
            deviceLock,
            new FakeCapabilityGate(),
            () => stack,
            TinyOptions());

        var result = await executor.ExecuteAsync(CancellationToken.None);

        Assert.Equal(FallbackOutcome.Failed, result.Outcome);
        Assert.Contains("软件控制", result.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(FanControlModes.Unknown)]
    [InlineData("FutureMode")]
    public async Task 读回未明确为固件控制返回Failed(string mode)
    {
        using var deviceLock = new DeviceAccessMutex(UniqueLockName());
        var stack = new FakeDeviceStack
        {
            Provider = { ControlMode = mode },
        };
        var executor = new FallbackExecutor(
            deviceLock,
            new FakeCapabilityGate(),
            () => stack,
            TinyOptions());

        var result = await executor.ExecuteAsync(CancellationToken.None);

        Assert.Equal(FallbackOutcome.Failed, result.Outcome);
        Assert.Contains(mode, result.Detail, StringComparison.Ordinal);
        Assert.Equal(1, stack.DisposeCount);
        Assert.False(deviceLock.IsHeld);
    }

    [Fact]
    public async Task 抢到被遗弃的锁视为成功并记入结果()
    {
        // 服务崩溃的直接证据（AbandonedMutex）： Guardian 必须拿到锁继续回退——
        // 这是「服务刚崩溃」这个最需要回退的场景。abandoned 标志进审计。
        var lockName = UniqueLockName();
        using var deviceLock = new DeviceAccessMutex(lockName);

        // 让持有者在专用线程上「拥有 → 不释放 → 线程终止」：Join 返回即线程已退出，
        // 内核已把互斥体置为 abandoned（确定性，不与线程退出竞速）。
        var holder = new Thread(() =>
        {
            // 不能用 initiallyOwned: true：内核对「已存在的命名互斥体」忽略 bInitialOwner
            // （构造只是打开句柄，所有权并没有取得），线程退出就不构成 abandoned，
            // 下面的 WaitOne(0) 会正常成功而不是拿到「前持有者崩溃」的锁。
            // 显式 WaitOne 真正取得所有权后，再带着句柄终止。
            using var owned = new Mutex(initiallyOwned: false, lockName, out _);
            owned.WaitOne();
            // 不释放：句柄随线程终止关闭，内核置 abandoned。
        })
        {
            IsBackground = true,
        };
        holder.Start();
        holder.Join(10_000);
        Assert.False(holder.IsAlive, "持有线程未按预期退出。");

        var stack = new FakeDeviceStack();
        var executor = new FallbackExecutor(
            deviceLock,
            new FakeCapabilityGate(),
            () => stack,
            TinyOptions());

        var result = await executor.ExecuteAsync(CancellationToken.None);

        Assert.Equal(FallbackOutcome.Success, result.Outcome);
        Assert.True(result.LockWasAbandoned);
    }

    private static string UniqueLockName() => "AOOSTARTest.Fallback." + Guid.NewGuid().ToString("N");
}
