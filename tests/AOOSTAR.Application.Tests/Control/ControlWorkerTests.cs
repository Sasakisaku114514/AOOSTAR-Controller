using AOOSTAR.Application.Control;
using AOOSTAR.Application.Lease;
using AOOSTAR.Application.State;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Application.Tests.Control;

/// <summary>
/// 控制编排（SDS §3.6、§5.4、§6.3、§6.5；M4-A 约束 1–4）。
/// <para>
/// 覆盖四类性质：①<see cref="ControlContext"/> 必须来自真实事实（能力/租约/温度窗口任一为假即拒绝）；
/// ②回退的副作用与事件回灌（成功不投事件、失败投一次 <c>FallbackFailedEvent</c> 并封锁）；
/// ③回退期间写命令快速失败而不是排队；④队列满时丢用户请求但不丢安全事件。
/// </para>
/// </summary>
public sealed class ControlWorkerTests
{
    [Fact]
    public async Task NoSamplesWhileLeaseHeldRejectsWriteAndPostsFallback()
    {
        await using var harness = new WorkerHarness();
        await harness.StartAsync();
        await harness.EnterManualAsync();
        harness.Time.Advance(harness.Policy.StaleTimeout + TimeSpan.FromMilliseconds(1));
        Assert.NotNull(harness.Leases.Current);
        var result = await harness.Worker.SetManualTargetAsync(harness.SessionId, 55);
        Assert.Equal(ErrorCode.ControlUnavailable, result.Code);
        await harness.DrainAsync();
        Assert.Equal(ControlState.Locked, harness.Worker.State);
    }

    [Theory]
    [InlineData("healthy", true)]
    [InlineData("cached", false)]
    [InlineData("invalid", false)]
    [InlineData("suspend", false)]
    [InlineData("gap", false)]
    public async Task OnlyCleanFirstEntryCanUseTwoFreshSamples(string scenario, bool permitted)
    {
        await using var h = new WorkerHarness(SafetyPolicy.Default);
        await h.StartAsync();
        if (scenario == "invalid") h.TickInvalid();
        if (scenario == "suspend") { h.Worker.SetSuspended(true); h.Worker.SetSuspended(false); }
        if (scenario == "gap") { h.TickValid(); h.Time.Advance(TimeSpan.FromSeconds(7)); }
        h.TickValid();
        if (scenario == "cached")
        {
            var cached = TestData.Frame(h.Time.GetUtcNow(), 52);
            h.Time.Advance(TimeSpan.FromSeconds(1));
            h.Temps.Record(h.Time.GetUtcNow(), cached);
        }
        else h.TickValid();
        await h.Leases.AcquireAsync(h.SessionId, false, false, CancellationToken.None);
        await h.PostAsync(new EnterManualRequest(true, h.Time.GetUtcNow()));
        await h.DrainAsync();
        Assert.Equal(permitted ? ControlState.Manual : ControlState.Auto, h.Worker.State);
        Assert.False(h.Temps.IsSatisfied(ControlState.Locked, h.Time.GetUtcNow()));
    }

    [Fact]
    public async Task SilenceBreaksAdmissionWindow()
    {
        await using var h = new WorkerHarness(SafetyPolicy.Default);
        h.TickValid();
        h.Time.Advance(TimeSpan.FromSeconds(31));
        h.TickValid();
        Assert.False(h.Temps.IsSatisfied(ControlState.Auto, h.Time.GetUtcNow()));
        Assert.False(h.Temps.IsSatisfied(ControlState.Locked, h.Time.GetUtcNow()));
    }

    [Fact]
    public void 初始状态为Auto()
    {
        var harness = new WorkerHarness();

        Assert.Equal(ControlState.Auto, harness.Worker.State);
        Assert.False(harness.Worker.IsFallingBack);
        Assert.Null(harness.Worker.ManualChannel);
    }

    [Fact]
    public async Task 四项准入满足时进入Manual()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();

        await harness.EnterManualAsync();

        Assert.Equal(ControlState.Manual, harness.Worker.State);
        Assert.Equal(ControlState.Manual, harness.Store.Snapshot.ControlState);
    }

    [Fact]
    public async Task 能力不支持时拒绝进入Manual()
    {
        // ctx 必须来自注入的能力委托：若实现用常量 AllValid，这条会失败。
        var harness = new WorkerHarness { Capability = false };
        await harness.StartAsync();
        await harness.Leases.AcquireAsync(harness.SessionId, false, false, CancellationToken.None);
        harness.MakeTempsReady();

        await harness.PostAsync(new EnterManualRequest(UserConfirmed: true, harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.Equal(ControlState.Auto, harness.Worker.State);
        AssertSoleReason(harness, "missing:capability");
    }

    [Fact]
    public async Task 无租约时拒绝进入Manual()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();
        harness.MakeTempsReady();

        await harness.PostAsync(new EnterManualRequest(UserConfirmed: true, harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.Equal(ControlState.Auto, harness.Worker.State);
        AssertSoleReason(harness, "missing:lease");
    }

    [Fact]
    public async Task 温度窗口未满足时拒绝进入Manual()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();
        await harness.Leases.AcquireAsync(harness.SessionId, false, false, CancellationToken.None);

        // 只有一拍有效：Auto 的再入窗口（2 s）还没满。
        harness.TickValid();

        await harness.PostAsync(new EnterManualRequest(UserConfirmed: true, harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.Equal(ControlState.Auto, harness.Worker.State);
        AssertSoleReason(harness, "missing:temps");
    }

    [Fact]
    public async Task 用户未确认时拒绝进入Manual()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();
        await harness.Leases.AcquireAsync(harness.SessionId, false, false, CancellationToken.None);
        harness.MakeTempsReady();

        await harness.PostAsync(new EnterManualRequest(UserConfirmed: false, harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.Equal(ControlState.Auto, harness.Worker.State);
        AssertSoleReason(harness, "missing:confirm");
    }

    [Fact]
    public async Task 进入Manual时探测通道并读基线()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();

        await harness.EnterManualAsync();

        Assert.Equal(1, harness.Fan.ProbeCalls);
        Assert.Equal(1, harness.Fan.ReadCalls);
        Assert.Equal(1, harness.Worker.ManualChannel);
        Assert.Contains("manual-baseline-established", harness.AuditMessages);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(0, null)]
    [InlineData(3, null)]
    [InlineData(-1, null)]
    public async Task RequestedChannelNeverFallsThroughToAnotherFan(int? requested, int? expected)
    {
        await using var h = new WorkerHarness();
        h.Fan.Channels.Add(new FanChannel(2, "Control #2", 2, "Fan #3", 1, 100));
        h.Fan.Channels.Add(new FanChannel(3, "Control #3", null, "", 1, 100));
        await h.StartAsync();
        await h.Leases.AcquireAsync(h.SessionId, false, false, CancellationToken.None);
        h.MakeTempsReady();
        await h.PostAsync(new EnterManualRequest(true, h.Time.GetUtcNow()) { Channel = requested });
        await h.DrainAsync();

        Assert.Equal(expected, h.Worker.ManualChannel);
        if (expected is null)
        {
            Assert.Equal(ControlState.Auto, h.Worker.State);
            Assert.Empty(h.Fan.Writes);
            return;
        }

        Assert.Equal(ErrorCode.Ok, (await h.Worker.SetManualTargetAsync(h.SessionId, 55)).Code);
        Assert.Equal(expected, Assert.Single(h.Fan.Writes).Channel);
        await h.PostAsync(new FirmwareTakeoverEvent(h.Time.GetUtcNow()));
        await h.DrainAsync();
        Assert.Null(h.Worker.ManualChannel);
    }

    [Fact]
    public async Task 基线读不到时仍然进入Manual()
    {
        // SDS §3.4：读回 null 是"基线建立拍"，不是失败（固件在自动模式时 PWM 读不到值）。
        var harness = new WorkerHarness();
        harness.Fan.Baseline = null;
        await harness.StartAsync();

        await harness.EnterManualAsync();

        Assert.Equal(ControlState.Manual, harness.Worker.State);
        Assert.Contains("manual-baseline-unavailable", harness.AuditMessages);
    }

    [Fact]
    public async Task 没有可写通道时退回Auto()
    {
        // 能力层说 Supported、实测却一路都无 tach：不能带着"写不了的手动状态"继续。
        var harness = new WorkerHarness();
        harness.Fan.Channels.Clear();
        harness.Fan.Channels.Add(new FanChannel(1, "Control #1", null, string.Empty, 1, 100));
        await harness.StartAsync();

        await harness.Leases.AcquireAsync(harness.SessionId, false, false, CancellationToken.None);
        harness.MakeTempsReady();
        await harness.PostAsync(new EnterManualRequest(true, harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.Equal(ControlState.Auto, harness.Worker.State);
        Assert.Null(harness.Worker.ManualChannel);
        Assert.Contains("manual-entry-no-writable-channel", harness.AuditMessages);
    }

    [Fact]
    public async Task Manual态温度失效时执行回退并锁定()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();
        await harness.EnterManualAsync();

        await harness.PostAsync(new TempInvalidatedEvent(new[] { TestData.Cpu }, harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.Equal(1, harness.Fallback.Calls);
        Assert.Equal(ControlState.Locked, harness.Worker.State);
        Assert.Equal(ControlState.Locked, harness.Store.Snapshot.ControlState);
    }

    [Fact]
    public async Task 回退成功时不投递回退失败事件()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();
        await harness.EnterManualAsync();

        await harness.PostAsync(new TempInvalidatedEvent(new[] { TestData.Cpu }, harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.DoesNotContain(harness.Handled, handled => handled.Event is FallbackFailedEvent);
        Assert.False(harness.Coordinator.ManualEntryBlocked);
        Assert.Contains("fallback-verified", harness.AuditMessages);
    }

    [Fact]
    public async Task FailedHandoffOnLeaseLossBlocksQueuedManualEntry()
    {
        var harness = new WorkerHarness();
        harness.Fallback.Outcome = new FallbackOutcome(false, false, null, ErrorCode.WriteVerifyFailed);
        await harness.StartAsync();
        await harness.EnterManualAsync();
        await harness.PostAsync(new LeaseLostEvent(harness.Time.GetUtcNow()));
        await harness.PostAsync(new EnterManualRequest(true, harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.Equal(ControlState.Locked, harness.Store.Snapshot.ControlState);
        Assert.True(harness.Store.Snapshot.ManualEntryBlocked);
        Assert.Contains(harness.AuditMessages, entry => entry.Contains("trigger=LeaseLost", StringComparison.Ordinal));
        Assert.Single(harness.Handled, handled => handled.Event is FallbackFailedEvent);
    }

    [Fact]
    public async Task VerifiedFallbackUnlockRequiresContinuousReadingsAndKeepsTheChosenChannel()
    {
        await using var h = new WorkerHarness(TestData.FastPolicy() with
            { ManualUnlockValidDuration = TimeSpan.FromSeconds(30) });
        await h.StartAsync();
        await h.EnterManualAsync();
        h.TickInvalid();
        await h.PostAsync(new TempInvalidatedEvent([TestData.Cpu], h.Time.GetUtcNow()));
        await h.DrainAsync();
        Assert.False(h.Worker.CanRequestUnlock);
        for (var i = 0; i < 30; i++) h.TickValid();
        Assert.False(h.Worker.CanRequestUnlock);
        h.TickValid();
        Assert.True(h.Worker.CanRequestUnlock);
        h.Capability = false;
        Assert.False(h.Worker.CanRequestUnlock);
        h.Capability = true;
        h.Fan.Channels.Add(new FanChannel(2, "Second", 2, "Fan", 1, 100));
        await h.Leases.AcquireAsync(h.SessionId, false, false, CancellationToken.None);
        await h.PostAsync(new EnterManualRequest(true, h.Time.GetUtcNow()));
        await h.DrainAsync();
        Assert.Equal(ControlState.Locked, h.Worker.State);
        await h.PostAsync(new UnlockRequest(true, h.Time.GetUtcNow()) { Channel = 2 });
        await h.DrainAsync();
        Assert.Equal(ControlState.Manual, h.Worker.State);
        Assert.Equal(2, h.Worker.ManualChannel);
        Assert.False(h.Worker.CanRequestUnlock);
    }

    [Fact]
    public async Task StartupFailureLocksBeforeManualControl()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();
        await harness.PostAsync(new FallbackFailedEvent(harness.Time.GetUtcNow()));
        await harness.DrainAsync();
        harness.MakeTempsReady();
        await harness.Leases.AcquireAsync(harness.SessionId, false, false, CancellationToken.None);
        Assert.False(harness.Worker.CanRequestUnlock);
        await harness.PostAsync(new UnlockRequest(true, harness.Time.GetUtcNow()));
        await harness.DrainAsync();
        Assert.Equal(ControlState.Locked, harness.Store.Snapshot.ControlState);
        Assert.True(harness.Store.Snapshot.ManualEntryBlocked);
    }

    [Fact]
    public async Task 回退失败时投递回退失败事件并封锁手工入口()
    {
        var harness = new WorkerHarness();
        harness.Fallback.Outcome = new FallbackOutcome(false, false, null, ErrorCode.WriteVerifyFailed);
        await harness.StartAsync();
        await harness.EnterManualAsync();

        await harness.PostAsync(new TempInvalidatedEvent(new[] { TestData.Cpu }, harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.Contains(harness.Handled, handled => handled.Event is FallbackFailedEvent);
        Assert.True(harness.Coordinator.ManualEntryBlocked);
        Assert.True(harness.Store.Snapshot.ManualEntryBlocked);
        Assert.Contains(harness.AuditMessages, entry => entry.Contains("manual-entry-blocked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 适配器报控制不可用时回退算失败并投递回退失败事件()
    {
        // N42 的下游出口：适配器在交还固件时硬件失败会收敛成 ControlUnavailable
        // （见 SuperIoFanControlProviderTests.交还固件时硬件失败不得记成Ok）。
        // 这个失败码到 worker 这一层必须变成"回退失败"：投一次 FallbackFailedEvent 并封锁手工入口，
        // 不允许因为 Written/Verified 恰好是 false/false 就被当成"无需处理"。
        var harness = new WorkerHarness();
        harness.Fallback.Outcome = new FallbackOutcome(
            Written: false,
            Verified: false,
            ReadbackPercent: null,
            Error: ErrorCode.ControlUnavailable);
        await harness.StartAsync();
        await harness.EnterManualAsync();

        await harness.PostAsync(new TempInvalidatedEvent(new[] { TestData.Cpu }, harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.Contains(harness.Handled, handled => handled.Event is FallbackFailedEvent);
        Assert.True(harness.Coordinator.ManualEntryBlocked);
        Assert.Contains(
            harness.AuditMessages,
            entry => entry.StartsWith("fallback-unverified", StringComparison.Ordinal)
                && entry.Contains("ControlUnavailable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 回退执行器抛出异常时按失败处理()
    {
        var harness = new WorkerHarness();
        harness.Fallback.Throw = new IOException("句柄失效");
        await harness.StartAsync();
        await harness.EnterManualAsync();

        await harness.PostAsync(new TempInvalidatedEvent(new[] { TestData.Cpu }, harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.Contains(harness.Handled, handled => handled.Event is FallbackFailedEvent);
        Assert.True(harness.Coordinator.ManualEntryBlocked);
        Assert.Contains(harness.AuditMessages, entry => entry.Contains("fallback-exception", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task 回退结果不自洽时一律按失败处理(bool written, bool verified)
    {
        // A6：判据必须是 fail-closed 的"写入 ∧ 读回校验"。
        //  - (true, false)：硬件被确认改过、却不知道改成什么 —— 比"根本没写"更危险；
        //  - (false, true)：没写却"校验通过"，只可能来自没被正确实现的执行器；
        //  - (false, false)：明摆着的失败。
        // 三种都必须投 FallbackFailedEvent 并封锁手工入口，否则状态机会宣称已回到固件控制。
        var harness = new WorkerHarness();
        harness.Fallback.Outcome = new FallbackOutcome(written, verified, 50.0, ErrorCode.Internal);
        await harness.StartAsync();
        await harness.EnterManualAsync();

        await harness.PostAsync(new TempInvalidatedEvent(new[] { TestData.Cpu }, harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.Contains(harness.Handled, handled => handled.Event is FallbackFailedEvent);
        Assert.True(harness.Coordinator.ManualEntryBlocked);
        Assert.True(harness.Store.Snapshot.ManualEntryBlocked);
        Assert.DoesNotContain("fallback-verified", harness.AuditMessages);
    }

    [Fact]
    public async Task 回退结果自相矛盾时不得认为回退成功()
    {
        // (Written: false, Verified: true)：没写却"校验通过" —— 这个组合在物理上不可能，
        // 只可能来自没被正确实现的执行器（或把两个字段搞反的适配器）。
        // 旧判据 `!Verified` 恰恰会把它当成<b>成功</b>：于是状态机宣称已回到固件控制，
        // 而实际上我们从未写过任何值。这也是"独立见证"：即使删掉参数化用例，判据回退也必须红。
        var harness = new WorkerHarness();
        harness.Fallback.Outcome = new FallbackOutcome(
            Written: false,
            Verified: true,
            ReadbackPercent: 50.0,
            Error: ErrorCode.Internal);
        await harness.StartAsync();
        await harness.EnterManualAsync();

        await harness.PostAsync(new TempInvalidatedEvent(new[] { TestData.Cpu }, harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.Contains(harness.Handled, handled => handled.Event is FallbackFailedEvent);
        Assert.True(harness.Coordinator.ManualEntryBlocked);
        Assert.DoesNotContain("fallback-verified", harness.AuditMessages);
    }

    [Fact]
    public async Task 回退已写入但读回未确认时不得记成回退成功()
    {
        // 与上面那条参数化用例刻意重叠，但它是<b>独立的见证</b>：判据一旦退回"只看 !Verified"，
        // 单独删掉参数化用例并不能让变异活下来 —— 这个形态（硬件被确认改过、却不知道改成什么）
        // 必须始终走失败路径。断言落在审计串上，顺带把"审计说了什么"也钉住。
        var harness = new WorkerHarness();
        harness.Fallback.Outcome = new FallbackOutcome(
            Written: true,
            Verified: false,
            ReadbackPercent: null,
            Error: ErrorCode.WriteVerifyFailed);
        await harness.StartAsync();
        await harness.EnterManualAsync();

        await harness.PostAsync(new TempInvalidatedEvent(new[] { TestData.Cpu }, harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.Contains(
            harness.AuditMessages,
            entry => entry.StartsWith("fallback-unverified", StringComparison.Ordinal));
        Assert.DoesNotContain("fallback-verified", harness.AuditMessages);
        Assert.Contains(harness.Handled, handled => handled.Event is FallbackFailedEvent);
    }

    [Fact]
    public async Task 回退执行时把关键传感器集合传给执行器()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();
        await harness.EnterManualAsync();

        await harness.PostAsync(new TempInvalidatedEvent(new[] { TestData.Cpu }, harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.Equal(harness.Temps.Critical, harness.Fallback.LastCritical);
    }

    [Fact]
    public async Task 回退执行期间写命令立刻返回控制不可用()
    {
        var harness = new WorkerHarness();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Fallback.Gate = gate;
        await harness.StartAsync();
        await harness.EnterManualAsync();
        harness.MakeTempsReady();

        await harness.PostAsync(new TempInvalidatedEvent(new[] { TestData.Cpu }, harness.Time.GetUtcNow()));
        await harness.Fallback.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var result = await harness.Worker.SetManualTargetAsync(harness.SessionId, 40);

        Assert.Equal(ErrorCode.ControlUnavailable, result.Code);
        Assert.Empty(harness.Fan.Writes);
        Assert.True(harness.Worker.IsFallingBack);

        gate.SetResult();
        await harness.DrainAsync();
        Assert.False(harness.Worker.IsFallingBack);
    }

    [Fact]
    public async Task 回退成功后状态为Locked且不再写硬件()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();
        await harness.EnterManualAsync();

        await harness.PostAsync(new TempInvalidatedEvent(new[] { TestData.Cpu }, harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        var result = await harness.Worker.SetManualTargetAsync(harness.SessionId, 40);

        Assert.Equal(ErrorCode.ControlUnavailable, result.Code);
        Assert.Empty(harness.Fan.Writes);
    }

    [Fact]
    public async Task 非Manual态写命令返回控制不可用()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();

        var result = await harness.Worker.SetManualTargetAsync(harness.SessionId, 40);

        Assert.Equal(ErrorCode.ControlUnavailable, result.Code);
        Assert.Empty(harness.Fan.Writes);
    }

    [Fact]
    public async Task 无租约时写命令返回LeaseNotHeld()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();
        await harness.EnterManualAsync();

        await harness.Leases.ReleaseAsync(harness.Leases.CurrentToken!, ReleaseReason.UserExplicit, CancellationToken.None);
        var result = await harness.Worker.SetManualTargetAsync(harness.SessionId, 40);

        Assert.Equal(ErrorCode.LeaseNotHeld, result.Code);
        Assert.Empty(harness.Fan.Writes);
    }

    [Fact]
    public async Task 非持有者会话写入被拒()
    {
        // A5：SDS §4.6 要求所有写命令校验 caller.sessionId == lease.holderSessionId。
        // 旧签名没有会话号 ⇒ 任何连上管道的会话都能改写持有者的手动占空比，
        // 租约从"控制权证"退化成一张贴纸。
        var harness = new WorkerHarness();
        await harness.StartAsync();
        await harness.EnterManualAsync();

        var result = await harness.Worker.SetManualTargetAsync(harness.SessionId + 1, 40);

        Assert.Equal(ErrorCode.LeaseNotHeld, result.Code);
        Assert.Empty(harness.Fan.Writes);
    }

    [Fact]
    public async Task 持有者会话写入成功()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();
        await harness.EnterManualAsync();

        var result = await harness.Worker.SetManualTargetAsync(harness.SessionId, 40);

        Assert.Equal(ErrorCode.Ok, result.Code);
        Assert.Equal((1, 40.0), Assert.Single(harness.Fan.Writes));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.5)]
    [InlineData(100.5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task 越界或非有限参数被拒绝且不下发(double percent)
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();
        await harness.EnterManualAsync();

        var result = await harness.Worker.SetManualTargetAsync(harness.SessionId, percent);

        Assert.Equal(ErrorCode.OutOfRange, result.Code);
        Assert.Empty(harness.Fan.Writes);
    }

    [Fact]
    public async Task 写入成功时透传请求值并回报实际下发值()
    {
        var harness = new WorkerHarness();
        harness.Fan.OnWrite = (channel, percent) => new DutyWriteResult(ErrorCode.Ok, percent - 0.14, percent - 0.14);
        await harness.StartAsync();
        await harness.EnterManualAsync();

        var result = await harness.Worker.SetManualTargetAsync(harness.SessionId, 37.0);

        Assert.Equal(ErrorCode.Ok, result.Code);
        Assert.Equal(36.86, result.AppliedPercent, precision: 6);
        Assert.Equal(36.86, result.ReadbackPercent!.Value, precision: 6);
        Assert.Equal((1, 37.0), Assert.Single(harness.Fan.Writes));
    }

    [Fact]
    public async Task 写命令回报当前状态版本()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();
        await harness.EnterManualAsync();

        var result = await harness.Worker.SetManualTargetAsync(harness.SessionId, 50);

        Assert.Equal(harness.Store.StateVersion, result.StateVersion);
    }

    [Fact]
    public async Task 三次写失败触发锁定与回退()
    {
        var harness = new WorkerHarness();
        harness.Fan.OnWrite = (_, percent) => new DutyWriteResult(ErrorCode.WriteVerifyFailed, percent, null);
        await harness.StartAsync();
        await harness.EnterManualAsync();

        await harness.Worker.SetManualTargetAsync(harness.SessionId, 40);
        await harness.Worker.SetManualTargetAsync(harness.SessionId, 41);
        var third = await harness.Worker.SetManualTargetAsync(harness.SessionId, 42);

        Assert.Equal(ErrorCode.WriteVerifyFailed, third.Code);
        await harness.DrainAsync();

        Assert.Equal(ControlState.Locked, harness.Worker.State);
        Assert.Equal(1, harness.Fallback.Calls);
        Assert.Contains(harness.Handled, handled => handled.Event is WriteFailedEvent);
    }

    [Fact]
    public async Task DeviceBusy连发一百次不会锁定()
    {
        // 设备门超时/被回退抢占不是写失败：连发一百次也不能把用户锁死。
        var harness = new WorkerHarness();
        harness.Fan.OnWrite = (_, percent) => new DutyWriteResult(ErrorCode.DeviceBusy, percent, null);
        await harness.StartAsync();
        await harness.EnterManualAsync();

        for (var i = 0; i < 100; i++)
        {
            var result = await harness.Worker.SetManualTargetAsync(harness.SessionId, 40);
            Assert.Equal(ErrorCode.DeviceBusy, result.Code);
        }

        await harness.DrainAsync();

        Assert.Equal(ControlState.Manual, harness.Worker.State);
        Assert.Equal(0, harness.Fallback.Calls);
        Assert.Equal(0, harness.Failures.FailureCount);
    }

    [Fact]
    public async Task 写失败后一次成功会清零计数()
    {
        var harness = new WorkerHarness();
        var outcome = new DutyWriteResult(ErrorCode.WriteVerifyFailed, 40, null);
        harness.Fan.OnWrite = (_, _) => outcome;
        await harness.StartAsync();
        await harness.EnterManualAsync();

        await harness.Worker.SetManualTargetAsync(harness.SessionId, 40);
        await harness.Worker.SetManualTargetAsync(harness.SessionId, 40);
        Assert.Equal(2, harness.Failures.FailureCount);

        harness.Fan.OnWrite = (_, percent) => new DutyWriteResult(ErrorCode.Ok, percent, percent);
        await harness.Worker.SetManualTargetAsync(harness.SessionId, 40);

        Assert.Equal(0, harness.Failures.FailureCount);
        Assert.Equal(ControlState.Manual, harness.Worker.State);
    }

    [Fact]
    public async Task 写入抛异常时按写校验失败计数()
    {
        var harness = new WorkerHarness();
        harness.Fan.WriteError = new IOException("通道炸了");
        await harness.StartAsync();
        await harness.EnterManualAsync();

        var result = await harness.Worker.SetManualTargetAsync(harness.SessionId, 40);

        Assert.Equal(ErrorCode.WriteVerifyFailed, result.Code);
        Assert.Equal(1, harness.Failures.FailureCount);
    }

    [Fact]
    public async Task 队列满时拒绝新的用户请求()
    {
        // 不启动循环，队列自然被填满（容量 64）。
        var harness = new WorkerHarness();

        for (var i = 0; i < ControlWorker.EventQueueCapacity; i++)
        {
            Assert.Equal(
                ControlPostResult.Accepted,
                await harness.PostAsync(new EnterManualRequest(true, harness.Time.GetUtcNow())));
        }

        Assert.Equal(
            ControlPostResult.QueueFull,
            await harness.PostAsync(new EnterManualRequest(true, harness.Time.GetUtcNow())));
    }

    [Fact]
    public async Task 队列满时安全事件仍然能投递()
    {
        var harness = new WorkerHarness();
        for (var i = 0; i < ControlWorker.EventQueueCapacity; i++)
        {
            await harness.PostAsync(new EnterManualRequest(true, harness.Time.GetUtcNow()));
        }

        var posted = await harness.PostAsync(new TempInvalidatedEvent(new[] { TestData.Cpu }, harness.Time.GetUtcNow()));

        Assert.Equal(ControlPostResult.Accepted, posted);
    }

    [Fact]
    public async Task 安全事件插到积压的用户请求之前处理()
    {
        var harness = new WorkerHarness();
        for (var i = 0; i < 10; i++)
        {
            await harness.PostAsync(new EnterManualRequest(true, harness.Time.GetUtcNow()));
        }

        await harness.PostAsync(new TempInvalidatedEvent(new[] { TestData.Cpu }, harness.Time.GetUtcNow()));
        await harness.StartAsync();
        await harness.DrainAsync();

        Assert.IsType<TempInvalidatedEvent>(harness.Handled[0].Event);
    }

    [Fact]
    public async Task 安全事件持续到达时用户请求仍能被处理()
    {
        // B2：公平配额。没有上界时，只要安全通道持续有货，用户请求永远排不上队——
        // 实测预置 5000 条安全事件后用户请求被排到第 5001 位。症状是"点按钮没反应"，
        // 看起来像 UI bug，其实是队列饥饿（活锁）。
        var harness = new WorkerHarness();
        for (var i = 0; i < 100; i++)
        {
            await harness.PostAsync(new TempInvalidatedEvent(new[] { TestData.Cpu }, harness.Time.GetUtcNow()));
        }

        var userEvent = new EnterManualRequest(true, harness.Time.GetUtcNow());
        await harness.PostAsync(userEvent);
        await harness.StartAsync();
        await harness.DrainAsync();

        var index = harness.Handled.ToList().FindIndex(handled => ReferenceEquals(handled.Event, userEvent));

        Assert.True(index >= 0, "用户请求根本没被处理。");
        // 每轮最多连取 SafetyBurstLimit 条安全事件，故上界是 SafetyBurstLimit + 1。
        // 放宽到 2 倍只是不让实现细节被写死，仍足以把"无限优先"（index = 100）挡在外面。
        Assert.True(
            index <= 2 * ControlWorker.SafetyBurstLimit,
            $"用户请求被排在第 {index} 位处理（上界应为 {2 * ControlWorker.SafetyBurstLimit}）。");
    }

    [Fact]
    public async Task 停止后不再接受事件()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();
        await harness.Worker.StopAsync();

        var posted = await harness.Worker.PostAsync(
            new EnterManualRequest(true, harness.Time.GetUtcNow()),
            CancellationToken.None);

        Assert.Equal(ControlPostResult.Stopped, posted);
    }

    [Fact]
    public async Task 调用方已取消时投递被当作停止()
    {
        var harness = new WorkerHarness();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var posted = await harness.Worker.PostAsync(
            new EnterManualRequest(true, harness.Time.GetUtcNow()),
            cts.Token);

        Assert.Equal(ControlPostResult.Stopped, posted);
    }

    [Fact]
    public async Task 排空超时抛出异常()
    {
        var harness = new WorkerHarness();
        await harness.PostAsync(new EnterManualRequest(true, harness.Time.GetUtcNow()));

        var drain = harness.Worker.DrainAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        harness.Time.Advance(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAsync<TimeoutException>(() => drain);
    }

    [Fact]
    public async Task 状态版本比状态机版本多计入租约变化()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();
        await harness.EnterManualAsync();

        Assert.Equal(ControlState.Manual, harness.Store.Snapshot.ControlState);

        // 状态机只数了"Auto → Manual"一次；状态快照还数了"租约 无 → 有"一次。
        Assert.Equal(1, harness.Coordinator.Version);
        Assert.Equal(2, harness.Store.StateVersion);
    }

    [Fact]
    public async Task Auto态收到回退失败会留痕并锁定()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();

        await harness.PostAsync(new FallbackFailedEvent(harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.Equal(ControlState.Locked, harness.Worker.State);
        Assert.Contains(harness.AuditMessages, entry => entry.Contains("trigger=FallbackFailed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Manual态丢租约回到Auto并回退()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();
        await harness.EnterManualAsync();

        await harness.PostAsync(new LeaseLostEvent(harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.Equal(ControlState.Auto, harness.Worker.State);
        Assert.Equal(1, harness.Fallback.Calls);
    }

    [Fact]
    public async Task 离开Manual后清空手动通道()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();
        await harness.EnterManualAsync();
        Assert.Equal(1, harness.Worker.ManualChannel);

        await harness.PostAsync(new FirmwareTakeoverEvent(harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.Equal(ControlState.Auto, harness.Worker.State);
        Assert.Null(harness.Worker.ManualChannel);
    }

    [Fact]
    public async Task 固件接管不要求回退()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();
        await harness.EnterManualAsync();

        await harness.PostAsync(new FirmwareTakeoverEvent(harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.Equal(0, harness.Fallback.Calls);
        Assert.Equal(ControlState.Auto, harness.Worker.State);
    }

    [Fact]
    public async Task 固件接管导致的Manual到Auto迁移会写审计()
    {
        // B4：Manual → Auto（FirmwareTakeoverEvent）的 RequiresFallback 与 RequiresAudit 都是 false，
        // 原先因此<b>不产生任何审计</b> —— 而"固件把控制权抢回去了"恰恰是最需要追溯的事件
        // （意味着有人在 AOOSTARController 之外改了硬件，或者我们的写根本没生效）。
        var harness = new WorkerHarness();
        await harness.StartAsync();
        await harness.EnterManualAsync();

        await harness.PostAsync(new FirmwareTakeoverEvent(harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.Equal(ControlState.Auto, harness.Worker.State);
        Assert.Contains(
            harness.AuditMessages,
            entry => entry.Contains("state-transition:from=Manual:to=Auto", StringComparison.Ordinal));
        Assert.Contains(
            harness.AuditMessages,
            entry => entry.Contains("firmware-takeover", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 拒绝迁移不写状态迁移审计()
    {
        // 反向断言：迁移审计不能变成"每条事件都写一条"，否则审计链会被用户连点刷满。
        var harness = new WorkerHarness();
        await harness.StartAsync();

        await harness.PostAsync(new EnterManualRequest(true, harness.Time.GetUtcNow()));
        await harness.DrainAsync();

        Assert.DoesNotContain(
            harness.AuditMessages,
            entry => entry.StartsWith("state-transition:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 一百条随机事件序列不抛异常()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync();
        var random = new Random(20260101);
        var accepted = 0;

        for (var i = 0; i < 100; i++)
        {
            var controlEvent = RandomEvent(random, harness.Time.GetUtcNow());
            if (await harness.PostAsync(controlEvent) == ControlPostResult.Accepted)
            {
                accepted++;
            }

            if (i % 10 == 0)
            {
                await harness.DrainAsync();
            }
        }

        await harness.DrainAsync();

        Assert.True(accepted > 0);
        Assert.Contains(harness.Worker.State, new[] { ControlState.Auto, ControlState.Manual, ControlState.Locked });
        Assert.DoesNotContain(harness.Handled, handled => handled.Change.Reason == ControlCoordinator.UnknownEventReason);
    }

    [Fact]
    public async Task 未启动时排空立即返回()
    {
        var harness = new WorkerHarness();

        await harness.Worker.DrainAsync(TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.Equal(0, harness.Store.StateVersion);
    }

    /// <summary>拒绝类事件不写审计（矩阵里 <c>RequiresAudit</c> 为 false），原因串在 <c>StateChange</c> 上。</summary>
    private static void AssertSoleReason(WorkerHarness harness, string reason)
    {
        var handled = Assert.Single(harness.Handled);
        Assert.Equal(ControlState.Auto, handled.Change.To);
        Assert.Contains(reason, handled.Change.Reason, StringComparison.Ordinal);
    }

    private static ControlEvent RandomEvent(Random random, DateTimeOffset at) => random.Next(10) switch
    {
        0 => new TempInvalidatedEvent(new[] { TestData.Cpu }, at),
        1 => new WriteFailedEvent(at),
        2 => new WatchdogEvent(at),
        3 => new SuspendResumeEvent(at),
        4 => new LeaseLostEvent(at),
        5 => new FirmwareTakeoverEvent(at),
        6 => new FallbackFailedEvent(at),
        7 => new EnterManualRequest(random.Next(2) == 0, at),
        8 => new UnlockRequest(random.Next(2) == 0, at),
        _ => new ShutdownEvent(at),
    };
}
