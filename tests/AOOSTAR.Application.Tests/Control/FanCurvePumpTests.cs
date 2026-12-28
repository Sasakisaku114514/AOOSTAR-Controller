using AOOSTAR.Domain.Power;
using AOOSTAR.Application.Control;
using AOOSTAR.Application.Lease;
using AOOSTAR.Application.State;
using AOOSTAR.Application.Telemetry;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using Microsoft.Extensions.Time.Testing;

namespace AOOSTAR.Application.Tests;

/// <summary>
/// 曲线泵的防回退用例（评审方案 C §5 的 8 条 + 生命周期）。
/// </summary>
/// <remarks>
/// 全部 A 类假件（真实 ControlWorker + SpyFanControlProvider + 假时钟）。
/// 「曲线写路径」的安全属性靠两条链守护：四道门（<c>curve-skip:gate-*</c> 原因行）
/// 与写入口（<c>SetManualTargetAsync</c> 的滑窗计数）。变异自验锚点：
/// ① 删掉泵的四道门 → capability / 租约 / 固件接管用例红（原因行消失、或写入发生）；
/// ② 把下发入口改成直连 <c>IFanControlProvider.SetDutyAsync</c> → 滑窗计数用例红
/// （滑窗只被 <c>SetManualTargetAsync</c> 记录）。
/// </remarks>
public sealed class FanCurvePumpTests
{
    private static readonly DateTimeOffset At = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>测试曲线：40 ℃/30 % → 60 ℃/50 % → 80 ℃/90 %（滞回 2 ℃，最低启动 20 %）。</summary>
    private static FanCurveProfile Profile(bool enabled = true) => new(
        FanCurveProfile.CurrentVersion,
        "test",
        new[]
        {
            new FanCurvePoint(40.0, 30.0),
            new FanCurvePoint(60.0, 50.0),
            new FanCurvePoint(80.0, 90.0),
        },
        FanCurveEvaluator.DefaultHysteresisC,
        FanCurveEvaluator.DefaultMinStartupPercent,
        enabled);

    private sealed record PumpFixture(
        WorkerHarness Harness,
        FanCurvePump Pump,
        List<string> Lines) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await Harness.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>创建夹具并启动控制循环（EnterManualAsync 依赖消费循环在线）。</summary>
    private static async Task<PumpFixture> Create(
        FanCurveProfile? profile = null,
        Func<string, bool>? audit = null, bool maintainCooling = false)
    {
        var harness = new WorkerHarness(maintainCooling: maintainCooling);
        await harness.StartAsync();
        var lines = new List<string>();
        var pump = new FanCurvePump(
            new FanCurveService(profile ?? Profile()),
            harness.Worker,
            () => harness.Leases.Current,
            () => harness.Capability,
            harness.Policy.CriticalSensors,
            harness.Time,
            trace: lines.Add,
            audit: audit);
        return new PumpFixture(harness, pump, lines);
    }

    [Fact]
    public async Task VerifiedCurveContinuesWithoutUiButDetachedClientsCannotWrite()
    {
        await using var f = await Create(maintainCooling: true);
        var h = f.Harness;
        await h.EnterManualAsync();
        f.Pump.OnFrame(Frame(61));
        await f.Pump.TickOnceAsync(default);
        Assert.Single(h.Fan.Writes);

        await h.Leases.ReleaseAsync(h.Leases.CurrentToken!, ReleaseReason.PipeBroken, default);
        await h.PostAsync(new LeaseLostEvent(h.Time.GetUtcNow()));
        await h.DrainAsync();
        Assert.True(h.Worker.CanResumeLease);
        Assert.Equal(ErrorCode.LeaseNotHeld, (await h.Worker.SetManualTargetAsync(h.SessionId, 30)).Code);
        f.Pump.OnFrame(Frame(82));
        await f.Pump.TickOnceAsync(default);
        Assert.Equal(2, h.Fan.Writes.Count);
        Assert.True(h.Fan.Writes.Last().Percent > h.Fan.Writes.First().Percent);
        Assert.Equal(0, h.Fallback.Calls);
        h.Capability = false;
        f.Pump.OnFrame(Frame(70));
        await f.Pump.TickOnceAsync(default);
        Assert.Equal(2, h.Fan.Writes.Count);
    }

    [Fact]
    public async Task MissingTemperatureRequestsFullSpeedUntilFreshFrameWithoutDroppingManual()
    {
        await using var f = await Create(maintainCooling: true);
        var h = f.Harness;
        await h.EnterManualAsync();
        h.Store.UpdateDegradedReason(ControlSnapshot.PendingFan);
        Assert.Equal(PowerWriteCondition.ReductionOnly, h.Store.Snapshot.PowerCondition(false, false));
        f.Pump.OnFrame(Frame(65));
        await f.Pump.TickOnceAsync(default);
        Assert.Null(h.Store.Snapshot.DegradedReason);
        h.TickInvalid();
        Assert.False(h.Worker.CheckTemperature());
        await h.DrainAsync();
        Assert.Equal(100, h.Fan.Writes.Last().Percent);
        Assert.Equal(ControlState.Manual, h.Worker.State);
        Assert.Equal(ControlSnapshot.CoolingOverride, h.Store.Snapshot.DegradedReason);
        Assert.Equal(ErrorCode.ControlUnavailable, (await h.Worker.SetManualTargetAsync(h.SessionId, 30)).Code);
        await h.DrainAsync();
        h.TickValid();
        f.Pump.OnFrame(Frame(61));
        await f.Pump.TickOnceAsync(default);
        Assert.True(h.Fan.Writes.Last().Percent < 100);
        Assert.Equal(ControlState.Manual, h.Worker.State);
        Assert.Null(h.Store.Snapshot.DegradedReason);
        Assert.Equal(0, h.Fallback.Calls);
    }

    [Fact]
    public async Task UnverifiedProtectiveWriteRetriesOnNextTickWithoutUiOrFirmwareHandoff()
    {
        await using var f = await Create(maintainCooling: true);
        var h = f.Harness;
        await h.EnterManualAsync();
        h.Fan.OnWrite = (_, target) => new DutyWriteResult(ErrorCode.Ok, target, null);
        var result = await h.Worker.SetManualTargetAsync(h.SessionId, 45);
        Assert.Equal(ErrorCode.WriteVerifyFailed, result.Code);
        await h.DrainAsync();
        Assert.Equal(ControlSnapshot.CoolingOverride, h.Store.Snapshot.DegradedReason);
        Assert.Equal(2, h.Fan.Writes.Count);
        h.Fan.OnWrite = null;
        h.TickValid();
        Assert.True(h.Worker.CheckTemperature());
        await h.DrainAsync();
        Assert.Equal(3, h.Fan.Writes.Count);
        Assert.Equal(100, h.Fan.Writes.Last().Percent);
        Assert.Equal(0, h.Fallback.Calls);
        Assert.Equal(ControlState.Manual, h.Worker.State);
    }

    [Fact]
    public async Task FailedWriteRequestsVerifiedCoolingAndStopsOnlyOnExplicitHandoff()
    {
        await using var f = await Create(maintainCooling: true);
        var h = f.Harness;
        await h.EnterManualAsync();
        h.Fan.OnWrite = (_, target) => target < 100
            ? new DutyWriteResult(ErrorCode.ReadbackMismatch, target, 35)
            : new DutyWriteResult(ErrorCode.Ok, 100, 100);
        f.Pump.OnFrame(Frame(65));
        await f.Pump.TickOnceAsync(default);
        await h.DrainAsync();
        Assert.Equal(100, h.Fan.Writes.Last().Percent);
        Assert.Equal(0, h.Fallback.Calls);
        Assert.Equal(ControlState.Manual, h.Worker.State);
        h.Fan.OnWrite = null;
        f.Pump.OnFrame(Frame(60));
        await f.Pump.TickOnceAsync(default);
        Assert.Null(h.Store.Snapshot.DegradedReason);
        var total = h.Fan.Writes.Count;
        Assert.Equal(ErrorCode.Ok, await h.Worker.ReturnByUserAsync(h.Worker.ManualChannel, default));
        f.Pump.OnFrame(Frame(60));
        await f.Pump.TickOnceAsync(default);
        await h.PostAsync(new FirmwareTakeoverEvent(h.Time.GetUtcNow()));
        await h.DrainAsync();
        Assert.Equal(ControlState.Auto, h.Worker.State);
        Assert.Equal(total, h.Fan.Writes.Count);
    }

    private static TelemetryFrame Frame(double? cpuTemp) => new(
        TestData.Frame(At, cpuTemp),
        At,
        AnyCriticalInvalid: cpuTemp is null,
        InvalidCritical: Array.Empty<SensorId>(),
        DegradedReason: null,
        ConsecutiveFailures: 0);

    /// <summary>断言这一拍没有写下发、也没有任何「curve-write」痕迹。</summary>
    private static void AssertNoWrite(PumpFixture f)
    {
        Assert.Empty(f.Harness.Fan.Writes);
        Assert.DoesNotContain(f.Lines, l => l.StartsWith("curve-write", StringComparison.Ordinal));
    }

    // -------------------------------------------------------------- 8 条防回退

    [Fact]
    public async Task 门2_capability不支持时零写并留原因()
    {
        await using var f = await Create();
        await f.Harness.EnterManualAsync();
        f.Harness.Capability = false;

        f.Pump.OnFrame(Frame(61.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);

        AssertNoWrite(f);
        Assert.Contains(f.Lines, l => l.Contains("gate-capability", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 门3_无租约时零写并留原因()
    {
        await using var f = await Create();
        var harness = f.Harness;

        // 自己申请租约（拿到 token 以便释放），进 Manual，再把租约还掉。
        var lease = await harness.Leases.AcquireAsync(harness.SessionId, force: false, userConfirmed: false, CancellationToken.None);
        Assert.Equal(ErrorCode.Ok, lease.Code);
        harness.MakeTempsReady();
        Assert.Equal(ControlPostResult.Accepted, await harness.PostAsync(new EnterManualRequest(true, harness.Time.GetUtcNow())));
        await harness.DrainAsync();
        await harness.Leases.ReleaseAsync(lease.Token!, ReleaseReason.UserExplicit, CancellationToken.None);

        // 状态机没有收到 LeaseLostEvent（那是 HostTick 的义务），仍停在 Manual：
        // 此时若泵不查租约，SetManualTargetAsync 会替它拒绝——但门 3 必须自己先挡住并留原因。
        Assert.Equal(ControlState.Manual, harness.Coordinator.State);

        f.Pump.OnFrame(Frame(61.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);

        AssertNoWrite(f);
        Assert.Contains(f.Lines, l => l.Contains("gate-lease", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 门4_固件接管后零写并留原因()
    {
        await using var f = await Create();
        var harness = f.Harness;
        await harness.EnterManualAsync();

        // 接管前正常写一拍（证明拦截来自门 4，而不是别处）。
        f.Pump.OnFrame(Frame(61.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);
        Assert.Single(harness.Fan.Writes);

        harness.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(ControlPostResult.Accepted, await harness.PostAsync(new FirmwareTakeoverEvent(harness.Time.GetUtcNow())));
        await harness.DrainAsync();
        Assert.Equal(ControlState.Auto, harness.Coordinator.State);

        f.Pump.OnFrame(Frame(61.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);

        // 固件接管后不得拉锯（SDS §7.3）：仍只有接管前那一次写（写路径唯一），
        // 且接管后的拍只留门 4 的原因行。
        Assert.Single(harness.Fan.Writes);
        Assert.Equal(1, f.Lines.Count(l => l.StartsWith("curve-write", StringComparison.Ordinal)));
        Assert.Contains(f.Lines, l => l.Contains("gate-manual", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 门1_曲线关闭时零写并留原因()
    {
        await using var f = await Create(Profile(enabled: false));
        await f.Harness.EnterManualAsync();

        f.Pump.OnFrame(Frame(61.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);

        AssertNoWrite(f);
        Assert.Contains(f.Lines, l => l.Contains("curve-disabled", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 温度无效时零写并留原因()
    {
        await using var f = await Create();
        await f.Harness.EnterManualAsync();

        f.Pump.OnFrame(Frame(null));
        await f.Pump.TickOnceAsync(CancellationToken.None);

        AssertNoWrite(f);
        Assert.Contains(f.Lines, l => l.Contains("temp-invalid", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 无帧时零写并留原因()
    {
        await using var f = await Create();
        await f.Harness.EnterManualAsync();

        await f.Pump.TickOnceAsync(CancellationToken.None);

        AssertNoWrite(f);
        Assert.Contains(f.Lines, l => l.Contains("no-frame", StringComparison.Ordinal));
    }

    /// <summary>
    /// 写路径 == SetManualTargetAsync（评审护栏）：下发值按曲线求值、
    /// 会话号取租约持有者、且失败会计入写失败滑窗——滑窗只有 SetManualTargetAsync 会记录，
    /// 直连 provider 的写路径在这里必然露出马脚（变异自验锚点②）。
    /// </summary>
    [Fact]
    public async Task 写路径走SetManualTargetAsync且失败计入滑窗()
    {
        await using var f = await Create();
        var harness = f.Harness;
        await harness.EnterManualAsync();

        // 成功路径：61 ℃ → 档 2（50 %），适配器按请求值下发。
        f.Pump.OnFrame(Frame(61.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);

        var write = Assert.Single(harness.Fan.Writes);
        Assert.Equal(1, write.Channel); // SpyFanControlProvider 的 PrimaryChannel
        Assert.Equal(50.0, write.Percent);

        // 失败路径：写完成但读不回 → 必须计入滑窗（§3.3 规则 5）。
        harness.Fan.OnWrite = (_, _) => new DutyWriteResult(ErrorCode.WriteVerifyFailed, 50.0, null);
        f.Pump.OnFrame(Frame(62.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);

        Assert.Equal(1, harness.Failures.FailureCount);
        Assert.Contains(f.Lines, l => l.Contains("code=WriteVerifyFailed", StringComparison.Ordinal));
    }

    /// <summary>限斜率归适配器（SDS §7.1）：曲线跨档跳变时泵必须原值下发，不双重限速。</summary>
    [Fact]
    public async Task 跨档跳变按求值值下发_不做应用层双重限速()
    {
        await using var f = await Create();
        var harness = f.Harness;
        await harness.EnterManualAsync();

        f.Pump.OnFrame(Frame(45.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);
        Assert.Equal(30.0, harness.Fan.Writes[0].Percent);

        // 45 → 85 ℃：档 0 → 档 2，30 % → 90 %。若泵自作主张按上一拍夹步长，会写出 35 %。
        f.Pump.OnFrame(Frame(85.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);

        Assert.Equal(90.0, harness.Fan.Writes[1].Percent);
    }

    // -------------------------------------------------------------- Reset 三时机

    /// <summary>挂点 a（lease 换手）后第一拍直接按温度落档，不再被旧档位滞回拖住。</summary>
    [Fact]
    public async Task Reset后第一拍直接按温度落档()
    {
        await using var f = await Create();
        var harness = f.Harness;
        await harness.EnterManualAsync();

        f.Pump.OnFrame(Frame(61.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);
        Assert.Equal(50.0, harness.Fan.Writes[0].Percent);

        // 58 ℃ 落在滞回带内（58 ≮ 60-2）：不 Reset 会停在档 2（50 %）。
        // 组合根的 lease 换手挂点调 RequestReset（与生产同一条路径的汇入口）。
        f.Pump.RequestReset();
        f.Pump.OnFrame(Frame(58.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);

        Assert.Equal(30.0, harness.Fan.Writes[1].Percent);
        Assert.Contains(f.Lines, l => l.Contains("curve-reset", StringComparison.Ordinal));
    }

    /// <summary>对照：不 Reset 时滞回保持生效——证明上一条的 30 % 来自 Reset 而非求值语义漂移。</summary>
    [Fact]
    public async Task 不Reset时滞回保持_曲线语义未被泵破坏()
    {
        await using var f = await Create();
        var harness = f.Harness;
        await harness.EnterManualAsync();

        f.Pump.OnFrame(Frame(61.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);

        f.Pump.OnFrame(Frame(58.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);

        Assert.Equal(50.0, harness.Fan.Writes[1].Percent);
    }

    /// <summary>挂点 c（profile 换实例）后新曲线从温度对应档位直接开始。</summary>
    [Fact]
    public async Task 换曲线实例后第一拍直接按温度落档()
    {
        await using var f = await Create();
        var harness = f.Harness;
        await harness.EnterManualAsync();

        f.Pump.OnFrame(Frame(61.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);
        Assert.Equal(50.0, harness.Fan.Writes[0].Percent);

        f.Pump.SwapCurve(new FanCurveService(Profile()));
        f.Pump.OnFrame(Frame(58.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);

        Assert.Equal(30.0, harness.Fan.Writes[1].Percent);
    }

    /// <summary>
    /// 永不投递 ControlEvent（评审第 8 条，unknown-event 白名单断言）：
    /// 泵对控制环的唯一影响是 SetManualTargetAsync 调用本身。
    /// 白名单 = 测试自己投的那一次 EnterManualRequest；泵跑完全部跳过路径、成功写、
    /// 复位与换曲线之后，观测集合必须与白名单完全一致。
    /// </summary>
    [Fact]
    public async Task 泵的任何动作都不投递控制事件()
    {
        await using var f = await Create();
        var harness = f.Harness;
        await harness.EnterManualAsync(); // 白名单成员：测试自己的动作

        // 全部会「想投递」的诱因都走一遍。
        f.Pump.OnFrame(Frame(null));
        await f.Pump.TickOnceAsync(CancellationToken.None);   // 温度无效

        await f.Pump.TickOnceAsync(CancellationToken.None);   // 无帧

        f.Harness.Capability = false;
        f.Pump.OnFrame(Frame(61.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);   // 门 2 拒绝
        f.Harness.Capability = true;

        f.Pump.RequestReset();
        f.Pump.OnFrame(Frame(61.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);   // 复位 + 成功写

        f.Pump.SwapCurve(new FanCurveService(Profile()));
        f.Pump.OnFrame(Frame(65.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);   // 换曲线 + 成功写

        var posted = harness.Handled.Select(x => x.Event.GetType().Name).ToHashSet(StringComparer.Ordinal);
        Assert.True(
            posted.SetEquals(["EnterManualRequest"]),
            "泵不得投递任何控制事件，实际观测到：" + string.Join(",", posted));
    }

    // -------------------------------------------------------------- 生命周期

    /// <summary>
    /// N10：审计不可用时<b>不准停泵</b>——散热优先于留痕，失败只留诊断并每分钟重试一次。
    /// </summary>
    /// <remarks>
    /// 变异自验：把 <c>EnsureStartAudit</c> 的失败分支改成提前 return（或让它抛），
    /// 这条用例立刻红在"写次数不再增长"上。
    /// </remarks>
    [Fact]
    public async Task 审计委托返回false时曲线泵照常下发()
    {
        var auditCalls = 0;
        await using var f = await Create(audit: _ =>
        {
            auditCalls++;
            return false;
        });
        await f.Harness.EnterManualAsync();

        f.Pump.OnFrame(Frame(61.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);

        Assert.NotEmpty(f.Harness.Fan.Writes);
        Assert.Equal(1, auditCalls);
        Assert.Contains(f.Lines, l => l.Contains("curve-audit:start-failed", StringComparison.Ordinal));

        // 后续拍继续工作：温度来回跳，确保每一拍都真的写下去。
        for (var tick = 2; tick <= 60; tick++)
        {
            f.Pump.OnFrame(Frame(tick % 2 == 0 ? 79.0 : 61.0));
            await f.Pump.TickOnceAsync(CancellationToken.None);
        }

        var writesAtSixty = f.Harness.Fan.Writes.Count;
        Assert.True(writesAtSixty > 1, "审计失败后泵必须继续写硬件，实际写次数：" + writesAtSixty);

        // 60 拍内不重复打扰（每次都失败的重试会把 1 Hz 节拍耗在注定失败的 IO 上）。
        Assert.Equal(1, auditCalls);

        // 第 61 拍才重试一次。
        f.Pump.OnFrame(Frame(61.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);
        Assert.Equal(2, auditCalls);
    }

    /// <summary>
    /// 重启（Stop → Start）后必须重新记一条 <c>curve-pump:start</c>。
    /// </summary>
    /// <remarks>
    /// 那条审计是"泵在什么时候跑起来"的生命周期起点，不是"这条泵曾经启动过"的一次性事实。
    /// 上一轮的成功结论若留到这一轮，重启后的泵在审计链里就没有起点——事后读起来像
    /// "泵只启动过一次、之后一直在跑"。变异自验：删掉 <c>StartAsync</c> 里的复位，
    /// 第二条断言会掉到 1。
    /// </remarks>
    [Fact]
    public async Task 重启后重新记一条曲线泵启动审计()
    {
        var records = new List<string>();
        await using var f = await Create(audit: op =>
        {
            records.Add(op);
            return true;
        });
        await f.Harness.EnterManualAsync();

        f.Pump.OnFrame(Frame(61.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);
        Assert.Single(records);

        await f.Pump.StartAsync(CancellationToken.None);
        f.Pump.OnFrame(Frame(61.0));
        await f.Pump.TickOnceAsync(CancellationToken.None);

        Assert.Equal(2, records.Count);
        Assert.All(records, op => Assert.Equal("curve-pump:start", op));
        await f.Pump.StopAsync();
    }

    [Fact]
    public async Task Start与Stop幂等()
    {
        await using var f = await Create();
        await f.Pump.StartAsync(CancellationToken.None);
        await f.Pump.StartAsync(CancellationToken.None); // 幂等：不抛
        Assert.True(f.Pump.IsRunning);

        await f.Pump.StopAsync();
        await f.Pump.StopAsync(); // 幂等：不抛
        Assert.False(f.Pump.IsRunning);

        // 停止后允许再次启动（生命周期 = 采样循环，随它启停）。
        await f.Pump.StartAsync(CancellationToken.None);
        Assert.True(f.Pump.IsRunning);
        await f.Pump.StopAsync();
    }

    [Fact]
    public async Task Dispose归还后拒绝再启动与求值()
    {
        await using var f = await Create();
        await f.Pump.StartAsync(CancellationToken.None);
        await f.Pump.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => f.Pump.StartAsync(CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => f.Pump.TickOnceAsync(CancellationToken.None));
    }

    [Fact]
    public async Task 构造期拒绝空关键传感器集合()
    {
        var harness = new WorkerHarness();
        Assert.Throws<ArgumentException>(() => new FanCurvePump(
            new FanCurveService(Profile()),
            harness.Worker,
            () => harness.Leases.Current,
            () => harness.Capability,
            Array.Empty<SensorId>(),
            harness.Time));
    }

    /// <summary>
    /// F1（接线审核必改）：Stop 后通道里残留的帧，必须在下次 Start 起手排空——
    /// 否则重启第一拍会用停机前的陈旧温度（最坏无上限时龄）向硬件下发一次占空比。
    /// </summary>
    [Fact]
    public async Task 重启后残留帧被排空_首拍不基于陈旧温度写入()
    {
        await using var f = await Create();
        await f.Harness.EnterManualAsync();
        f.Harness.MakeTempsReady();

        // 运行期喂一帧（进通道），随即停止——帧留在通道里
        f.Pump.OnFrame(Frame(61.0));
        await f.Pump.StopAsync();

        // 重启：残留帧必须被排空；未喂新帧时第一拍只能得到 no-frame，绝不能写入
        await f.Pump.StartAsync(CancellationToken.None);
        await f.Pump.TickOnceAsync(CancellationToken.None);

        AssertNoWrite(f);
        Assert.Contains(f.Lines, l => l.Contains("no-frame", StringComparison.Ordinal));
    }
}
