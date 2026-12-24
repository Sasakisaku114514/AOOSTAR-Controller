using AOOSTAR.Application.Control;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Application.Tests;

/// <summary>
/// 固件接管检测器（F-4，SDS #107）的 A 类用例。
/// </summary>
/// <remarks>
/// 全部直接驱动 <see cref="FanTakeoverMonitor.TickOnceAsync"/>（不靠真实 1 s 节拍），
/// 只有生命周期用例用毫秒级周期跑真循环。变异自验锚点：
/// ① 判据改成「非 Software」→ <c>Unknown与Default交替十拍</c> 红；
/// ② 阈值 5 改成 1 → <c>Default仅两拍</c> 红；
/// ③ 去掉读回偏离条件 → <c>Mode说谎_读回与下发一致</c> 红；
/// ④ 容差改成极大 → <c>Default且读回偏离_连续五拍才投事件</c> 红；
/// ⑤ 移除投递前的状态复查 → <c>投递时状态已离开手动</c> 红。
/// </remarks>
public sealed class FanTakeoverMonitorTests
{
    /// <summary>测试用毫秒级周期：生命周期用例不等待真实的 1 s。</summary>
    private static readonly TimeSpan FastPeriod = TimeSpan.FromMilliseconds(10);

    /// <summary>用例默认的实发占空比（联合证据的一半）。</summary>
    private const double AppliedPercent = 42;

    /// <summary>与 <see cref="AppliedPercent"/> 偏离 8 个百分点的读回值（容差是 2）。</summary>
    private const double DeviatingReadback = 50;

    /// <summary>审计收集器（生命周期用例里由节拍线程写入，必须加锁）。</summary>
    private sealed class AuditSink
    {
        private readonly object _gate = new();
        private readonly List<string> _lines = new();

        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (_gate)
                {
                    return _lines.ToArray();
                }
            }
        }

        public void Add(string line)
        {
            lock (_gate)
            {
                _lines.Add(line);
            }
        }
    }

    private sealed record MonitorFixture(
        WorkerHarness Harness,
        FanTakeoverMonitor Monitor,
        AuditSink Audit) : IAsyncDisposable
    {
        /// <summary>已处理的接管事件条数（控制环真正消费过的）。</summary>
        public int TakeoverEvents => Harness.Handled.Count(h => h.Event is FirmwareTakeoverEvent);

        public async ValueTask DisposeAsync() => await Harness.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>创建夹具：真实 ControlWorker（消费循环已启动）+ 假端口 + 假时钟 + 审计收集器。</summary>
    private static async Task<MonitorFixture> Create()
    {
        var harness = new WorkerHarness();
        await harness.StartAsync().ConfigureAwait(false);
        var audit = new AuditSink();
        var monitor = new FanTakeoverMonitor(
            harness.Fan,
            harness.Worker,
            () => harness.Capability,
            harness.Time,
            period: FastPeriod,
            audit: audit.Add);
        return new MonitorFixture(harness, monitor, audit);
    }

    /// <summary>
    /// 建立联合证据：真实走一次 <c>fan.set</c>（实发值进 <see cref="ControlWorker.LastAppliedPercent"/>），
    /// 并把后续读回设成 <paramref name="readback"/>。
    /// </summary>
    /// <remarks>
    /// 不用「直接塞字段」而是走真实写路径：这样"实发值从哪来"这件事本身也被覆盖——
    /// 检测器读到的是控制环写完之后的事实，不是测试替它编的值。
    /// </remarks>
    private static async Task ApplyAsync(
        MonitorFixture f,
        double applied = AppliedPercent,
        double? readback = DeviatingReadback)
    {
        var result = await f.Harness.Worker
            .SetManualTargetAsync(f.Harness.SessionId, applied, CancellationToken.None)
            .ConfigureAwait(false);

        Assert.Equal(ErrorCode.Ok, result.Code);
        Assert.Equal(applied, result.AppliedPercent);
        Assert.Equal((double?)applied, f.Harness.Worker.LastAppliedPercent);
        Assert.Equal(1, f.Harness.Worker.ManualChannel);

        f.Harness.Fan.Baseline = readback;
    }

    /// <summary>按给定模式打一拍（端口模式逐拍可换）。</summary>
    private static async Task Tick(MonitorFixture f, string mode)
    {
        f.Harness.Fan.ControlMode = mode;
        await f.Monitor.TickOnceAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>按给定模式连打若干拍（端口模式逐拍可换）。</summary>
    private static async Task TickDefault(MonitorFixture f, int times, string mode = FanControlModes.Default)
    {
        for (var i = 0; i < times; i++)
        {
            await Tick(f, mode).ConfigureAwait(false);
        }
    }

    // -------------------------------------------------------------- 触发与不触发

    /// <summary>连续 5 拍 Default 且读回偏离 → 恰好一次接管事件 + 一行带真实值的 detected 审计。</summary>
    [Fact]
    public async Task Default连续五拍_投一次接管事件()
    {
        await using var f = await Create();
        await f.Harness.EnterManualAsync();
        await ApplyAsync(f);

        await TickDefault(f, 4);
        await f.Harness.DrainAsync();
        Assert.Equal(0, f.TakeoverEvents);           // 第 4 拍还不够：阈值是 5
        Assert.Equal(4, f.Monitor.ConsecutiveDefault);

        await TickDefault(f, 1);
        await f.Harness.DrainAsync();

        Assert.Equal(1, f.TakeoverEvents);
        Assert.Equal(0, f.Monitor.ConsecutiveDefault);     // 投递即清零
        Assert.Equal(FanTakeoverMonitor.CooldownTicks, f.Monitor.RemainingCooldown);

        // 事件真的被状态机消费：Manual → Auto（固件已接管，不再与我们拉锯）。
        Assert.Equal(ControlState.Auto, f.Harness.Coordinator.State);

        // 审计写真实的两半证据（此前只能落 applied=n/a）。
        Assert.Contains(
            f.Audit.Lines,
            l => l == "fan-takeover:detected:mode=Default:count=5:applied=42:readback=50");
    }

    /// <summary>
    /// Unknown 与 Default 交替十拍 → 不投事件：Unknown（manual 期间的常态）必须打断连续计数。
    /// </summary>
    /// <remarks>变异自验锚点①：把判据改成「非 Software 计数」后，10 拍全计数，本用例必红。</remarks>
    [Fact]
    public async Task Unknown与Default交替十拍_不投事件()
    {
        await using var f = await Create();
        await f.Harness.EnterManualAsync();
        await ApplyAsync(f);

        for (var i = 0; i < 5; i++)
        {
            await TickDefault(f, 1, FanControlModes.Default);
            await TickDefault(f, 1, FanControlModes.Unknown);
        }

        await f.Harness.DrainAsync();

        Assert.Equal(0, f.TakeoverEvents);
        Assert.Equal(0, f.Monitor.ConsecutiveDefault);
        Assert.DoesNotContain(f.Audit.Lines, l => l.Contains("fan-takeover:detected", StringComparison.Ordinal));
    }

    /// <summary>Default 只两拍 → 不投事件（阈值不是 1，也不是 2）。</summary>
    /// <remarks>变异自验锚点②：阈值改成 1 后第二拍即投递，本用例必红。</remarks>
    [Fact]
    public async Task Default仅两拍_不投事件()
    {
        await using var f = await Create();
        await f.Harness.EnterManualAsync();
        await ApplyAsync(f);

        await TickDefault(f, 2);
        await f.Harness.DrainAsync();

        Assert.Equal(0, f.TakeoverEvents);
        Assert.Equal(2, f.Monitor.ConsecutiveDefault);
    }

    /// <summary>
    /// 「Mode 说谎」：恒 Default 但读回始终等于实发值 → 不投事件。
    /// </summary>
    /// <remarks>
    /// 这正是多通道聚合的误报形态：受控通道报 Unknown、未受控通道报 Default，聚合恒 Default，
    /// 而我们在受控通道上写得很好（读回 == 实发值）。误报的后果是 Manual → Auto 不写 SetDefault，
    /// 硬件锁存在最后一个下发值上，曲线泵被状态闸挡住 → 状态说谎 + 长期低转速。
    /// 变异自验锚点③：去掉读回偏离条件后本用例必红。
    /// </remarks>
    [Fact]
    public async Task Mode说谎_读回与下发一致_不投事件()
    {
        await using var f = await Create();
        await f.Harness.EnterManualAsync();
        await ApplyAsync(f, applied: AppliedPercent, readback: AppliedPercent);

        await TickDefault(f, 10);
        await f.Harness.DrainAsync();

        Assert.Equal(0, f.TakeoverEvents);
        Assert.Equal(0, f.Monitor.ConsecutiveDefault);
        Assert.Equal(ControlState.Manual, f.Harness.Coordinator.State);
        Assert.DoesNotContain(f.Audit.Lines, l => l.Contains("fan-takeover:detected", StringComparison.Ordinal));
    }

    /// <summary>
    /// 读回偏离是逐拍判定的：中途一拍读回与实发值一致就清零，必须重新连续 5 拍才投。
    /// </summary>
    /// <remarks>变异自验锚点④：容差改成极大（任何偏离都算"一致"）后计数永不增长，本用例必红。</remarks>
    [Fact]
    public async Task Default且读回偏离_连续五拍才投事件()
    {
        await using var f = await Create();
        await f.Harness.EnterManualAsync();
        await ApplyAsync(f);

        await TickDefault(f, 2);
        Assert.Equal(2, f.Monitor.ConsecutiveDefault);

        // 第 3 拍读回 == 实发值：我们写的值还在硬件上 → 这一拍的 Default 不可信，计数清零。
        f.Harness.Fan.Baseline = AppliedPercent;
        await TickDefault(f, 1);
        Assert.Equal(0, f.Monitor.ConsecutiveDefault);

        // 恢复偏离：从 0 重新累计，4 拍仍不够。
        f.Harness.Fan.Baseline = DeviatingReadback;
        await TickDefault(f, 4);
        await f.Harness.DrainAsync();
        Assert.Equal(0, f.TakeoverEvents);

        await TickDefault(f, 1);
        await f.Harness.DrainAsync();
        Assert.Equal(1, f.TakeoverEvents);
        Assert.Contains(
            f.Audit.Lines,
            l => l == "fan-takeover:detected:mode=Default:count=5:applied=42:readback=50");
    }

    /// <summary>纯 Software 恒手动 → 不投事件（我们显然还在控制，模式闸直接返回）。</summary>
    [Fact]
    public async Task 纯Software恒手动_不投事件()
    {
        await using var f = await Create();
        await f.Harness.EnterManualAsync();
        await ApplyAsync(f);

        var probesBefore = f.Harness.Fan.ProbeCalls;

        await TickDefault(f, 10, FanControlModes.Software);
        await f.Harness.DrainAsync();

        Assert.Equal(0, f.TakeoverEvents);
        Assert.Equal(0, f.Monitor.ConsecutiveDefault);
        Assert.Equal(probesBefore + 10, f.Harness.Fan.ProbeCalls);   // 探查了，只是模式不一致
        Assert.DoesNotContain(f.Audit.Lines, l => l.Contains("fan-takeover:detected", StringComparison.Ordinal));
    }

    /// <summary>非手动状态（Auto）下即使恒 Default 也不投事件，且根本不探测。</summary>
    [Fact]
    public async Task 非手动状态_不投事件()
    {
        await using var f = await Create();

        // 不进 Manual：状态机停在 Auto（固件在控制就是 Auto 的语义，不需要我们报告）。
        Assert.Equal(ControlState.Auto, f.Harness.Coordinator.State);

        await TickDefault(f, 10);
        await f.Harness.DrainAsync();

        Assert.Equal(0, f.TakeoverEvents);
        Assert.Equal(0, f.Monitor.ConsecutiveDefault);
        Assert.Equal(0, f.Harness.Fan.ProbeCalls);   // 状态闸先于探测：不做无意义的硬件访问
    }

    /// <summary>能力不支持时同样不探测、不计数（我们没在控制，谈不上被接管）。</summary>
    [Fact]
    public async Task 能力不支持_不探测不投递()
    {
        await using var f = await Create();
        await f.Harness.EnterManualAsync();
        f.Harness.Capability = false;

        // 进 Manual 本身会探测硬件一次（ControlWorker 自己的能力自检），所以只比较增量。
        var probesBefore = f.Harness.Fan.ProbeCalls;

        await TickDefault(f, 10);
        await f.Harness.DrainAsync();

        Assert.Equal(0, f.TakeoverEvents);
        Assert.Equal(0, f.Monitor.ConsecutiveDefault);
        Assert.Equal(probesBefore, f.Harness.Fan.ProbeCalls);
    }

    // -------------------------------------------------------------- 联合证据缺失

    /// <summary>
    /// 拿到不到最后下发值（本轮手动从未写过）→ 不计数、不投事件，且 evidence-missing 只写一次。
    /// </summary>
    /// <remarks>
    /// "说不出我们最后下发了什么"时无法把读回偏离归因为接管：那可能只是我们从未写过。
    /// 逐拍写审计会把哈希链灌成心跳，所以按状态变化去重。
    /// </remarks>
    [Fact]
    public async Task 拿不到最后下发值_不计数()
    {
        await using var f = await Create();
        await f.Harness.EnterManualAsync();          // 建了通道，但一手都没下发过

        Assert.Null(f.Harness.Worker.LastAppliedPercent);
        Assert.Equal(1, f.Harness.Worker.ManualChannel);

        await TickDefault(f, 10);
        await f.Harness.DrainAsync();

        // 模式逐拍跳变（Default/Unknown 交替）也不得让缺证据审计变成心跳：它是持续状态，不是事件。
        for (var i = 0; i < 5; i++)
        {
            await TickDefault(f, 1, FanControlModes.Default);
            await TickDefault(f, 1, FanControlModes.Unknown);
        }

        await f.Harness.DrainAsync();

        Assert.Equal(0, f.TakeoverEvents);
        Assert.Equal(0, f.Monitor.ConsecutiveDefault);
        Assert.Equal(1, f.Audit.Lines.Count(l => l == "fan-takeover:evidence-missing"));
    }

    // -------------------------------------------------------------- 投递

    /// <summary>
    /// 投递前复查状态：读回窗口里状态被推离 Manual（Manual → Locked/Auto 竞态）→ 丢弃本拍计数、不投递。
    /// </summary>
    /// <remarks>变异自验锚点⑤：移除投递前的 <c>State == Manual</c> 复查后，本用例必红（会多一条 detected 审计）。</remarks>
    [Fact]
    public async Task 投递时状态已离开手动_不投递()
    {
        await using var f = await Create();
        await f.Harness.EnterManualAsync();
        await ApplyAsync(f);

        var reads = 0;
        f.Harness.Fan.OnReadDuty = async _ =>
        {
            // 第 5 拍的读回窗口里，另一条路径把状态推离 Manual：本拍 ② 的状态闸已经通过，
            // 若投递前不复查，这条过期观测就会被当成接管事实投出去。
            if (++reads == FanTakeoverMonitor.ConsecutiveDefaultThreshold)
            {
                var posted = await f.Harness
                    .PostAsync(new ShutdownEvent(f.Harness.Time.GetUtcNow()))
                    .ConfigureAwait(false);
                Assert.Equal(ControlPostResult.Accepted, posted);
                await f.Harness.DrainAsync().ConfigureAwait(false);
            }

            return DeviatingReadback;
        };

        await TickDefault(f, 5);
        await f.Harness.DrainAsync();

        Assert.NotEqual(ControlState.Manual, f.Harness.Coordinator.State);   // 竞态确实发生了
        Assert.Equal(0, f.TakeoverEvents);
        Assert.Equal(0, f.Monitor.ConsecutiveDefault);
        Assert.Equal(0, f.Monitor.RemainingCooldown);                        // 没投递就不该进冷却
        Assert.DoesNotContain(f.Audit.Lines, l => l.StartsWith("fan-takeover:detected", StringComparison.Ordinal));
    }

    /// <summary>
    /// 投递被拒（控制环已停 → <see cref="ControlPostResult.Stopped"/>）：不写 detected 审计，改写 undelivered。
    /// </summary>
    /// <remarks>
    /// detected 的语义是"这条接管事实进了队、会被控制环处理"。Stopped 时它谁也没收到，
    /// 写 detected 等于让审计链声称发生过一次不存在的接管。
    /// </remarks>
    [Fact]
    public async Task 投递被拒_不写detected审计()
    {
        await using var f = await Create();
        await f.Harness.EnterManualAsync();
        await ApplyAsync(f);

        await f.Harness.Worker.StopAsync();          // 控制环已停：投递只会拿到 Stopped
        Assert.Equal(ControlState.Manual, f.Harness.Worker.State);   // 状态字段不因停机改变

        await TickDefault(f, FanTakeoverMonitor.ConsecutiveDefaultThreshold);

        Assert.Equal(0, f.TakeoverEvents);
        Assert.Contains(
            f.Audit.Lines,
            l => l.StartsWith("fan-takeover:detected-undelivered:", StringComparison.Ordinal)
                 && l.EndsWith(":post=Stopped", StringComparison.Ordinal));
        Assert.DoesNotContain(f.Audit.Lines, l => l.StartsWith("fan-takeover:detected:", StringComparison.Ordinal));

        // 同一次接管事实的重复投递由冷却压制，与投递是否成功无关。
        Assert.Equal(FanTakeoverMonitor.CooldownTicks, f.Monitor.RemainingCooldown);
    }

    // -------------------------------------------------------------- 冷却

    /// <summary>
    /// 投递后 5 拍冷却：冷却期内重新进入 Manual 并再次连续 Default 也不重复投递；
    /// 冷却耗尽后重新计数（同样的 5 拍才再次投递）。
    /// </summary>
    [Fact]
    public async Task 投递后冷却期_不重复投递()
    {
        await using var f = await Create();
        await f.Harness.EnterManualAsync();
        await ApplyAsync(f);

        await TickDefault(f, 5);
        await f.Harness.DrainAsync();
        Assert.Equal(1, f.TakeoverEvents);
        Assert.Equal(ControlState.Auto, f.Harness.Coordinator.State);

        // 回到 Manual（新的一轮手动控制）：冷却仍属于上一次接管事实，必须继续压制重复投递。
        await f.Harness.EnterManualAsync();
        await ApplyAsync(f);
        Assert.Equal(ControlState.Manual, f.Harness.Coordinator.State);

        // 冷却 5 拍：期间连探测都不做，计数恒 0。
        for (var i = 0; i < FanTakeoverMonitor.CooldownTicks; i++)
        {
            await TickDefault(f, 1);
            Assert.Equal(0, f.Monitor.ConsecutiveDefault);
        }

        await f.Harness.DrainAsync();
        Assert.Equal(1, f.TakeoverEvents);
        Assert.Equal(0, f.Monitor.RemainingCooldown);

        // 冷却结束：重新计数，4 拍仍不够。
        await TickDefault(f, FanTakeoverMonitor.ConsecutiveDefaultThreshold - 1);
        await f.Harness.DrainAsync();
        Assert.Equal(1, f.TakeoverEvents);

        // 第 5 拍 → 第二次投递。
        await TickDefault(f, 1);
        await f.Harness.DrainAsync();
        Assert.Equal(2, f.TakeoverEvents);
    }

    // -------------------------------------------------------------- 探针失败

    /// <summary>
    /// 探针抛异常：不投事件、计数清零、循环继续（异常后仍能累计到阈值并投递）。
    /// </summary>
    [Fact]
    public async Task 探针抛出_不投事件且循环继续()
    {
        await using var f = await Create();
        await f.Harness.EnterManualAsync();
        await ApplyAsync(f);

        await TickDefault(f, 4);
        Assert.Equal(4, f.Monitor.ConsecutiveDefault);

        f.Harness.Fan.ProbeError = new IOException("probe boom");
        await f.Monitor.TickOnceAsync(CancellationToken.None);
        Assert.Equal(0, f.Monitor.ConsecutiveDefault);     // 一次失败打断连续计数
        Assert.Contains(f.Audit.Lines, l => l == "fan-takeover:probe-error:IOException");

        // 异常之后循环必须继续：再 4 拍不该触发（计数从 0 重来）。
        f.Harness.Fan.ProbeError = null;
        await TickDefault(f, 4);
        await f.Harness.DrainAsync();
        Assert.Equal(0, f.TakeoverEvents);

        // 第 5 拍 → 投递，证明检测器没有因为一次异常而停摆。
        await TickDefault(f, 1);
        await f.Harness.DrainAsync();
        Assert.Equal(1, f.TakeoverEvents);
    }

    // -------------------------------------------------------------- 生命周期

    /// <summary>启停幂等；毫秒级周期真的在探测；停机后不再探测。</summary>
    [Fact]
    public async Task 循环按注入周期探测_停机后不再探测()
    {
        await using var harness = new WorkerHarness();
        await harness.StartAsync();

        // 检测只在 Manual 下探测（状态闸）：先把手动控制建立起来，否则循环每拍都在闸前返回。
        await harness.EnterManualAsync();
        var probesBefore = harness.Fan.ProbeCalls;

        await using var monitor = new FanTakeoverMonitor(
            harness.Fan,
            harness.Worker,
            () => harness.Capability,
            TimeProvider.System,          // 真时钟：本用例要的是「定时器真的会打拍」
            period: FastPeriod,
            audit: null);

        await monitor.StartAsync(CancellationToken.None);
        await monitor.StartAsync(CancellationToken.None);   // 幂等：不抛
        Assert.True(monitor.IsRunning);

        await WaitUntilAsync(() => harness.Fan.ProbeCalls >= probesBefore + 2);

        await monitor.StopAsync();
        await monitor.StopAsync();                          // 幂等：不抛
        Assert.False(monitor.IsRunning);

        var stoppedAt = harness.Fan.ProbeCalls;
        await Task.Delay(100);
        Assert.Equal(stoppedAt, harness.Fan.ProbeCalls);

        // 停机不抛、且允许再启动（生命周期 = 采样循环）。
        await monitor.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => harness.Fan.ProbeCalls > stoppedAt);
        await monitor.StopAsync();
    }

    /// <summary>令牌已取消时不启动：不得把 <see cref="FanTakeoverMonitor.IsRunning"/> 置真。</summary>
    [Fact]
    public async Task 已取消的令牌_不启动()
    {
        await using var f = await Create();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await f.Monitor.StartAsync(cts.Token);

        Assert.False(f.Monitor.IsRunning);
        Assert.Equal(0, f.Harness.Fan.ProbeCalls);
    }

    /// <summary>Dispose 之后拒绝再启动与再探测。</summary>
    [Fact]
    public async Task Dispose后拒绝再启动与探测()
    {
        await using var f = await Create();
        await f.Monitor.StartAsync(CancellationToken.None);
        await f.Monitor.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => f.Monitor.StartAsync(CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => f.Monitor.TickOnceAsync(CancellationToken.None));
    }

    /// <summary>真实时间轮询直到条件成立；超时即失败（不用固定 sleep 赌时序）。</summary>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10).ConfigureAwait(false);
        }

        Assert.Fail("等待条件超时（5 s）。");
    }
}
