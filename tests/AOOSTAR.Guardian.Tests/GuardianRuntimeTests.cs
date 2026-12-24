using System.ServiceProcess;
using AOOSTAR.Domain;
using AOOSTAR.Guardian;
using AOOSTAR.Infrastructure.Devices;
using AOOSTAR.Infrastructure.Heartbeat;
using Microsoft.Extensions.Time.Testing;

namespace AOOSTAR.Guardian.Tests;

/// <summary>
/// Guardian 运行时的控制流（M5 计划 §7 裁决 C3）：判死 → 回退（无论 outcome）→ 拉起，状态翻转落审计。
/// 直接驱动 <c>TickOnceAsync</c>（internal，测试专设），配合假时钟，无任何真实等待。
/// </summary>
public sealed class GuardianRuntimeTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly FakeTimeProvider _time = new(GuardianTestSupport.BaseTime);
    private readonly FakeStartAttempt _startAttempt = new();

    /// <summary>服务状态查询假件：默认"不在 Stopped"，adopt 用例显式置 true。</summary>
    private readonly FakeStatusQuery _status = new();
    private readonly DeviceAccessMutex _deviceLock;
    private readonly string _lockName;

    /// <summary>服务的 Alive 互斥体在场标志（探针闭包读取，用例可翻转）。</summary>
    private bool _servicePresent;

    public GuardianRuntimeTests()
    {
        _lockName = "AOOSTARTest.Runtime." + Guid.NewGuid().ToString("N");
        _deviceLock = new DeviceAccessMutex(_lockName);
    }

    public void Dispose() => _deviceLock.Dispose();

    /// <summary>装配运行时：默认「服务已死」（无心跳 + 互斥体缺席）；用例可翻转在场标志、写心跳制造恢复。
    /// 时钟与 tick 周期可注入（真实 timer 冒烟用系统时钟 + 短 tick）。
    /// <paramref name="statusStopped"/> 控制 SCM 假件（adopt 判据）；<paramref name="machine"/> 可放宽阈值，
    /// 让 adopt 用例在判定之前有足够拍数而不触发回退。</summary>
    private GuardianRuntime BuildRuntime(
        TimeProvider? time = null,
        TimeSpan? tickPeriod = null,
        GuardianStateMachine? machine = null,
        bool statusStopped = false)
    {
        var reader = new HeartbeatReader(Path.Combine(_directory.Path, "heartbeat.bin"));
        var audit = GuardianTestSupport.CreateAuditSink(_directory);
        _status.Stopped = statusStopped;

        return new GuardianRuntime(new GuardianRuntimeParts
        {
            Time = time ?? _time,
            Probe = new LivenessProbe(
                reader.Read,
                serviceAlivePresent: () => _servicePresent),
            Machine = machine ?? new GuardianStateMachine(),
            Fallback = new FallbackExecutor(_deviceLock, new FakeCapabilityGate(), () => new FakeDeviceStack()),
            Restarter = new ServiceRestarter(_startAttempt, _status),
            Audit = audit,
            Status = _status,
            TargetServiceName = "AOOSTARControllerAgentService",
            Warn = _ => { },
        }, tickPeriod);
    }

    [Fact]
    public async Task 三次miss进判决_窗口期满判死并执行回退与拉起_锁超时也不例外()
    {
        // 裁决 C3 的核心断言：抢锁超时（回退被跳过）也必须继续拉起服务——
        // 能力门控/锁只门「写硬件」，绝不门「拉起」。
        using (new MutexHoldScope(_lockName))
        {
            var runtime = BuildRuntime();

            // 3 拍 miss（t=2,4,6）→ 进入判决。
            await AdvanceTicksAsync(runtime, 3);
            Assert.True(GuardianTestSupport.HasOp(_directory, "liveness-miss"));
            Assert.False(GuardianTestSupport.HasOp(_directory, "verdict-dead"));

            // 判决窗口 10 s（t=6 进入）→ 第 5 拍（t=16）期满判死，回退（锁超时跳过）+ 拉起。
            await AdvanceTicksAsync(runtime, 5);

            Assert.True(GuardianTestSupport.HasOp(_directory, "verdict-dead"));
            Assert.True(GuardianTestSupport.HasOp(_directory, "fallback-skipped-lock-timeout"));
            Assert.True(GuardianTestSupport.HasOp(_directory, "restart-attempt"));
            Assert.True(GuardianTestSupport.HasOp(_directory, "restart-ok"));
            Assert.Equal(1, _startAttempt.AttemptCount);
        }
    }

    [Fact]
    public async Task 判死后的回退在能力未过门控时跳过但仍然拉起()
    {
        // SDS §5.5 #70：能力门控只门「写硬件」。这里走 SkippedCapability 分支验证同一控制流。
        var runtime = new GuardianRuntime(new GuardianRuntimeParts
        {
            Time = _time,
            Probe = new LivenessProbe(
                new HeartbeatReader(Path.Combine(_directory.Path, "heartbeat.bin")).Read,
                serviceAlivePresent: () => false),
            Machine = new GuardianStateMachine(),
            Fallback = new FallbackExecutor(
                _deviceLock,
                new FakeCapabilityGate { Supported = false },
                () => new FakeDeviceStack()),
            Restarter = new ServiceRestarter(_startAttempt, _status),
            Audit = GuardianTestSupport.CreateAuditSink(_directory),
            Status = _status,
            TargetServiceName = "AOOSTARControllerAgentService",
            Warn = _ => { },
        });

        await AdvanceTicksAsync(runtime, 3); // 进判决。
        await AdvanceTicksAsync(runtime, 5); // 窗口期满 → 判死 → 回退（跳过）→ 拉起。

        Assert.True(GuardianTestSupport.HasOp(_directory, "fallback-skipped-capability"));
        Assert.True(GuardianTestSupport.HasOp(_directory, "restart-ok"));
        Assert.Equal(1, _startAttempt.AttemptCount);
    }

    [Fact]
    public async Task 判决窗口内恢复不触发回退与拉起()
    {
        var runtime = BuildRuntime();

        await AdvanceTicksAsync(runtime, 3); // t=6 进判决。
        Assert.True(GuardianTestSupport.HasOp(_directory, "liveness-miss"));

        // 窗口内服务恢复：互斥体回归 + 心跳出现（seq 基线为空 → 无证据违规，直接判 alive）。
        _servicePresent = true;
        GuardianTestSupport.WriteHeartbeat(
            Path.Combine(_directory.Path, "heartbeat.bin"),
            _time.GetUtcNow().AddSeconds(-1),
            seq: 1);
        await runtime.TickOnceAsync(CancellationToken.None);

        Assert.False(GuardianTestSupport.HasOp(_directory, "verdict-dead"));
        Assert.False(GuardianTestSupport.HasOp(_directory, "restart-attempt"));
        Assert.Equal(0, _startAttempt.AttemptCount);
    }

    [Fact]
    public async Task 恢复后宽限期内连续miss不会立即再次判死()
    {
        var runtime = BuildRuntime();

        // 判死 → 回退（锁由专用线程持有 → SkippedLockTimeout）→ 拉起。
        using (new MutexHoldScope(_lockName))
        {
            await AdvanceTicksAsync(runtime, 3);
            await AdvanceTicksAsync(runtime, 5);
            Assert.True(GuardianTestSupport.HasOp(_directory, "restart-ok"));
        }

        // 拉起后服务仍缺席（在场标志仍为 false），但宽限期 15 s 内不计数：
        // 3 拍（6 s）若被计数就会再次进判决——这里必须保持 Monitoring。
        var opsBefore = _directory.ReadGuardianLogLines().Count(static line => line.Contains("\"op\":\"liveness-miss\"", StringComparison.Ordinal));
        await AdvanceTicksAsync(runtime, 3);
        var opsAfter = _directory.ReadGuardianLogLines().Count(static line => line.Contains("\"op\":\"liveness-miss\"", StringComparison.Ordinal));

        Assert.Equal(opsBefore, opsAfter);
        Assert.Equal(1, _startAttempt.AttemptCount); // 没有第二次拉起。
    }

    [Fact]
    public async Task 判死后的回退成功也拉起服务()
    {
        // 裁决 C3 的 Success 分支补覆盖（M5 批次 2 独立审核建议 1）：
        // 空闲锁 + 假设备栈全流程成功 → 回退 Success → 仍拉起。
        var runtime = BuildRuntime();

        await AdvanceTicksAsync(runtime, 3); // 进判决。
        await AdvanceTicksAsync(runtime, 5); // 窗口期满 → 判死 → 回退 Success → 拉起。

        Assert.True(GuardianTestSupport.HasOp(_directory, "fallback-success"));
        Assert.True(GuardianTestSupport.HasOp(_directory, "restart-ok"));
        Assert.Equal(1, _startAttempt.AttemptCount);

        // 建议 3 的判据：fallback 审计 args 必须带上 lastReleaseFailed 标志。
        Assert.Contains(
            _directory.ReadGuardianLogLines(),
            static line => line.Contains("\"op\":\"fallback-success\"", StringComparison.Ordinal) &&
                line.Contains("lastReleaseFailed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 判死后的回退失败仍拉起服务()
    {
        // 裁决 C3 的 Failed 分支补覆盖（M5 批次 2 独立审核建议 1）：
        // 写回退执行了但失败（SetDefault 返回非 Ok）→ 审计 fallback-failed → 仍拉起。
        var runtime = new GuardianRuntime(new GuardianRuntimeParts
        {
            Time = _time,
            Probe = new LivenessProbe(
                new HeartbeatReader(Path.Combine(_directory.Path, "heartbeat.bin")).Read,
                serviceAlivePresent: static () => false),
            Machine = new GuardianStateMachine(),
            Fallback = new FallbackExecutor(
                _deviceLock,
                new FakeCapabilityGate(),
                static () => new FakeDeviceStack { Provider = { SetDefaultCode = ErrorCode.DeviceBusy } }),
            Restarter = new ServiceRestarter(_startAttempt, _status),
            Audit = GuardianTestSupport.CreateAuditSink(_directory),
            Status = _status,
            TargetServiceName = "AOOSTARControllerAgentService",
            Warn = _ => { },
        });

        await AdvanceTicksAsync(runtime, 3); // 进判决。
        await AdvanceTicksAsync(runtime, 5); // 窗口期满 → 判死 → 回退 Failed → 拉起。

        Assert.True(GuardianTestSupport.HasOp(_directory, "fallback-failed"));
        Assert.True(GuardianTestSupport.HasOp(_directory, "restart-ok"));
        Assert.Equal(1, _startAttempt.AttemptCount);
    }

    [Fact]
    public async Task 回退执行器意外抛异常_折成审计且状态机回Monitoring下一轮判死可达()
    {
        // M5 批次 2 独立审核修订 A 的回归判据：Fallback.ExecuteAsync 的意外异常如果穿透到
        // 循环级 catch，状态机会永久卡在 Recovering（该态只有 OnRecoveryAttempted 能出来，
        // 而它不会再被调用）。本用例钉死两件事：异常折成审计；宽限期过后状态机能再次
        // 走完 Monitoring → Judgment → VerdictDead（第二次判死）。
        // 注意：异常发生在恢复序列第一步，本轮的「拉起」被中止——这正是该修法的语义：
        // 拉起由下一轮判决重试（状态机回 Monitoring 是这一切的前提）。
        var runtime = new GuardianRuntime(new GuardianRuntimeParts
        {
            Time = _time,
            Probe = new LivenessProbe(
                new HeartbeatReader(Path.Combine(_directory.Path, "heartbeat.bin")).Read,
                serviceAlivePresent: static () => false),
            Machine = new GuardianStateMachine(),
            Fallback = new ThrowingFallbackExecutor(_deviceLock),
            Restarter = new ServiceRestarter(_startAttempt, _status),
            Audit = GuardianTestSupport.CreateAuditSink(_directory),
            Status = _status,
            TargetServiceName = "AOOSTARControllerAgentService",
            Warn = _ => { },
        });

        await AdvanceTicksAsync(runtime, 3); // 进判决。
        await AdvanceTicksAsync(runtime, 5); // 判死 → 恢复序列（回退抛异常 → 折成审计）。

        Assert.True(GuardianTestSupport.HasOp(_directory, "fallback-failed"));
        Assert.Equal(1, _startAttempt.AttemptCount); // 回退异常也必须尝试拉起服务。
        Assert.Equal(1, CountOps("verdict-dead"));

        // 状态机已回 Monitoring：宽限期 15 s（7 拍多）过后 miss 重新计数，
        // 3 拍进判决 + 5 拍期满 → 第二次判死 → 第二次恢复序列（再次折成审计）。
        // 若异常曾让状态机卡在 Recovering，这 15 拍全部被忽略，verdict-dead 停在 1 条 → 变红。
        await AdvanceTicksAsync(runtime, 15);
        Assert.Equal(2, CountOps("verdict-dead"));
        Assert.Equal(2, CountOps("fallback-failed"));
    }

    /// <summary>统计审计日志中指定 op 的条数（判据：某事件发生「几次」而不是「有没有」）。</summary>
    private int CountOps(string op) =>
        _directory.ReadGuardianLogLines().Count(line =>
            line.Contains("\"op\":\"" + op + "\"", StringComparison.Ordinal));

    [Fact]
    public async Task 拍内意外异常被循环吞掉_循环保持存活()
    {
        // M5 批次 2 独立审核修订 B（W3 幸存者）的判据：RunAsync 的循环级容错（catch 后
        // 继续下一拍）必须有直接覆盖。假探针首拍抛异常、其后正常：循环若停摆，
        // TickCount 不再增长；W3 变异（catch 里加 return）会让本用例变红。
        var reader = new HeartbeatReader(Path.Combine(_directory.Path, "heartbeat.bin"));
        var reads = 0;
        var warnings = new List<string>();

        Func<HeartbeatSnapshot?> read = () =>
        {
            reads++;
            if (reads == 1)
            {
                throw new IOException("首拍假故障（注入）");
            }

            return reader.Read();
        };

        var runtime = new GuardianRuntime(new GuardianRuntimeParts
        {
            Time = _time,
            Probe = new LivenessProbe(read, serviceAlivePresent: static () => false),
            Machine = new GuardianStateMachine(),
            Fallback = new FallbackExecutor(_deviceLock, new FakeCapabilityGate(), static () => new FakeDeviceStack()),
            Restarter = new ServiceRestarter(_startAttempt, _status),
            Audit = GuardianTestSupport.CreateAuditSink(_directory),
            Status = _status,
            TargetServiceName = "AOOSTARControllerAgentService",
            Warn = warnings.Add,
        });

        await runtime.StartAsync(CancellationToken.None);
        try
        {
            // 真实时钟等待只用于「循环任务消费通道」的同步（假时钟推进 timer 回调是同步的，
            // 消费循环是异步任务）；上限 10 s 是超时护栏，不是等待预算。
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (runtime.TickCount < 4 && DateTime.UtcNow < deadline)
            {
                _time.Advance(runtime.TickPeriod);
                await Task.Delay(10);
            }

            Assert.True(
                runtime.TickCount >= 4,
                "首拍故障后循环停摆（TickCount 不再增长）——循环级容错失效。");
            Assert.Contains(warnings, static w => w.StartsWith("tick-fault:", StringComparison.Ordinal));
        }
        finally
        {
            await runtime.StopAsync();
        }
    }

    // ---------------------------------------------------------------- N8 采用启动

    [Fact]
    public async Task 未存活且Stopped时采用启动一次()
    {
        // 开机形态：服务从未存活、SCM 报 Stopped。旧路径要等三轮 miss + 判决窗口（~16 s）
        // 才拉起；这段时间风扇完全没人管。adopt 让它第一拍就拉。
        var runtime = BuildRuntime(machine: new GuardianStateMachine(missThreshold: 100), statusStopped: true);

        await runtime.TickOnceAsync(CancellationToken.None);

        Assert.Equal(1, _startAttempt.AttemptCount);
        Assert.True(GuardianTestSupport.HasOp(_directory, "adopt-start"));
        Assert.True(runtime.TickCount >= 1, "adopt 分支不得 return：本拍还要走判定与计数");

        // 拉起成功后 _everAlive 置位：此后不再 adopt（再死就该走判死 → 回退）。
        await AdvanceTicksAsync(runtime, 3);
        Assert.Equal(1, _startAttempt.AttemptCount);
    }

    [Fact]
    public async Task 采用启动失败后一分钟内不重试()
    {
        // SCM 拒绝时立刻重试只会得到同一个拒绝，还会把审计刷满：退避 1 min。
        _startAttempt.Result = new ServiceStartResult(ServiceStartStatus.Rejected, "fake-rejected");
        var runtime = BuildRuntime(machine: new GuardianStateMachine(missThreshold: 100), statusStopped: true);

        await runtime.TickOnceAsync(CancellationToken.None);
        Assert.Equal(1, _startAttempt.AttemptCount);
        Assert.True(GuardianTestSupport.HasOp(_directory, "adopt-failed"));

        // 下一拍（+2 s）仍在退避窗口内：不许重试，但拍数照常增长。
        await AdvanceTicksAsync(runtime, 1);
        Assert.Equal(1, _startAttempt.AttemptCount);
        Assert.Equal(2, runtime.TickCount);

        // 退避期满（+60 s）：再试一次。
        await AdvanceTicksAsync(runtime, 30);
        Assert.Equal(2, _startAttempt.AttemptCount);
    }

    [Fact]
    public async Task 采用启动三次后不再尝试()
    {
        // 三次拉起全被拒 = 不是"还没起来"，是这台机器上起不来；继续每 2 s 敲 SCM 没有意义。
        _startAttempt.Result = new ServiceStartResult(ServiceStartStatus.Rejected, "fake-rejected");
        var runtime = BuildRuntime(machine: new GuardianStateMachine(missThreshold: 100), statusStopped: true);

        await AdvanceTicksAsync(runtime, 1);   // 第 1 次
        await AdvanceTicksAsync(runtime, 30);  // 第 2 次（退避 1 min 后）
        await AdvanceTicksAsync(runtime, 30);  // 第 3 次
        Assert.Equal(3, _startAttempt.AttemptCount);

        await AdvanceTicksAsync(runtime, 40);  // 远超退避窗口
        Assert.Equal(3, _startAttempt.AttemptCount);
    }

    [Fact]
    public async Task 服务运行中无心跳仍计数()
    {
        // SCM 报"没停"（服务在跑）但心跳停了：adopt 不得插手，判定必须照常累积 miss。
        // 这是 adopt 的边界——"Stopped" 是唯一授权信号，缺了它就只能走判死路径。
        _servicePresent = true;
        var runtime = BuildRuntime(statusStopped: false);

        await AdvanceTicksAsync(runtime, 3);

        Assert.Equal(0, _startAttempt.AttemptCount);
        Assert.True(GuardianTestSupport.HasOp(_directory, "liveness-miss"));
        Assert.Equal(3, runtime.TickCount);
    }

    [Fact]
    public async Task 采用启动竞态_拒绝后复核已有启动_不误报失败且开宽限期()
    {
        _startAttempt.Result = new ServiceStartResult(ServiceStartStatus.Rejected, "Win32=1056:already-running");
        _startAttempt.OnAttempt = () => _status.Status = ServiceControllerStatus.Running;
        var machine = new GuardianStateMachine(missThreshold: 1);
        var runtime = BuildRuntime(machine: machine, statusStopped: true);

        await runtime.TickOnceAsync(CancellationToken.None);

        Assert.Equal(1, _startAttempt.AttemptCount);
        Assert.True(GuardianTestSupport.HasOp(_directory, "adopt-start"));
        Assert.False(GuardianTestSupport.HasOp(_directory, "adopt-failed"));
        Assert.False(GuardianTestSupport.HasOp(_directory, "liveness-miss"), "已有启动必须进入 startup grace，不能同拍计 miss。");
        Assert.Equal(GuardianPhase.Monitoring, machine.Phase);

        // 之后仍无心跳也不重复 adopt；已有启动的语义与 Accepted 一致。
        _status.Stopped = false;
        await AdvanceTicksAsync(runtime, 3);
        Assert.Equal(1, _startAttempt.AttemptCount);
        Assert.False(GuardianTestSupport.HasOp(_directory, "liveness-miss"));
    }

    [Fact]
    public async Task 采用启动异常后复核StartPending_视为已有启动()
    {
        _startAttempt.Thrown = new InvalidOperationException("another starter won");
        _startAttempt.OnAttempt = () => _status.Status = ServiceControllerStatus.StartPending;
        var runtime = BuildRuntime(machine: new GuardianStateMachine(missThreshold: 1), statusStopped: true);

        await runtime.TickOnceAsync(CancellationToken.None);

        Assert.Equal(1, _startAttempt.AttemptCount);
        Assert.False(GuardianTestSupport.HasOp(_directory, "adopt-failed"));
        Assert.False(GuardianTestSupport.HasOp(_directory, "liveness-miss"));
    }

    [Fact]
    public async Task 服务处于StartPending时不判死也不做硬件回退()
    {
        // 2026-11-25 真机 204：服务启动 64 s，其间 SCM 状态是 StartPending（启动命令正在执行），
        // 但心跳还没开始写。旧逻辑按 6 s + 10 s 判死，执行 SetDefault 回退，
        // 把服务正在恢复的功耗档位冲掉，还留下两条被 SCM 拒绝的 restart-attempt。
        _status.Status = ServiceControllerStatus.StartPending;
        var runtime = BuildRuntime();

        await AdvanceTicksAsync(runtime, 12); // 12 拍 = 24 s，超过 6 s + 10 s 的判决窗口

        Assert.False(GuardianTestSupport.HasOp(_directory, "verdict-dead"));
        Assert.Equal(0, _startAttempt.AttemptCount);
    }

    [Fact]
    public async Task StartPending超过上限后恢复判死()
    {
        // 上限 180 s 是"别把看门狗变哑巴"的守卫：真卡在 StartPending 的服务必须能被处理。
        _status.Status = ServiceControllerStatus.StartPending;
        var runtime = BuildRuntime();

        // 2 s 一拍，走到 180 s 之后（91 拍 = 182 s），再给 3 拍进入判死。
        await AdvanceTicksAsync(runtime, 115); // 115 拍 = 230 s：180 s 上限 + 6 s miss 阈值 + 10 s 判决窗口

        Assert.True(GuardianTestSupport.HasOp(_directory, "verdict-dead"));
    }

    [Fact]
    public async Task 采用启动失败后复核仍Stopped_保留失败审计与退避()
    {
        _startAttempt.Result = new ServiceStartResult(ServiceStartStatus.Rejected, "access-denied");
        var runtime = BuildRuntime(machine: new GuardianStateMachine(missThreshold: 100), statusStopped: true);

        await runtime.TickOnceAsync(CancellationToken.None);
        await AdvanceTicksAsync(runtime, 1);

        Assert.True(GuardianTestSupport.HasOp(_directory, "adopt-failed"));
        Assert.Equal(1, _startAttempt.AttemptCount);
        // adopt 判据 + Start 失败后的状态复核 + 每拍（仅"判定不活"时）的 StartPending 探测。
        // 2026-11-25 起 Guardian 会问 SCM"服务是不是正在启动中"，所以查询次数不再是恰好 2 次；
        // 这条用例真正要守的是"退避期间不再发起 Start"（AttemptCount），查询次数只作下界断言。
        Assert.True(_status.QueryCount >= 2, "至少要有 adopt 判据与 Start 失败复核两次查询");
    }

    [Fact]
    public async Task 判死拉起竞态_已有启动记restart_ok而非restart_failed()
    {
        _startAttempt.Result = new ServiceStartResult(ServiceStartStatus.Rejected, "already-running");
        _startAttempt.OnAttempt = () => _status.Status = ServiceControllerStatus.StartPending;
        var runtime = BuildRuntime();

        await AdvanceTicksAsync(runtime, 8);

        Assert.True(GuardianTestSupport.HasOp(_directory, "restart-attempt"));
        Assert.True(GuardianTestSupport.HasOp(_directory, "restart-ok"));
        Assert.False(GuardianTestSupport.HasOp(_directory, "restart-failed"));
    }

    /// <summary>推进一个 tick 周期并执行一拍（时间与拍严格交替，等价真实 tick 循环的节奏）。</summary>
    private async Task AdvanceTicksAsync(GuardianRuntime runtime, int count)
    {
        for (var i = 0; i < count; i++)
        {
            _time.Advance(runtime.TickPeriod);
            await runtime.TickOnceAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task 真实timer冒烟_短tick驱动TickCount增长且StopAsync干净停止()
    {
        // M5 批次 3 补遗：StartAsync 的真实 timer 循环此前只有人工验证——其余用例
        // 假时钟直驱 TickOnceAsync，绕过了 TimeProvider.CreateTimer 的真实调度与
        // StartAsync/StopAsync 的启停链路。本用例用系统时钟 + 50 ms 短 tick 跑真循环，
        // 亚秒级完成。判定语义不参与：阈值/窗口按 GuardianPolicy 原值（2 s 粒度），
        // 50 ms tick 在测试时长内只累积 miss、至多进判决（10 s 窗口远不可达），
        // 不会触发回退/拉起（Restarter 是假件，但根本不应被调到）。
        var runtime = BuildRuntime(
            time: TimeProvider.System,
            tickPeriod: TimeSpan.FromMilliseconds(50));

        await runtime.StartAsync(CancellationToken.None);
        var before = 0L;
        try
        {
            // 等 5 拍完成（50 ms/拍，理论 ~250 ms；护栏 2 s 只在循环挂死时触发）。
            // 「等待直到」轮询：上限是超时护栏，不是等待预算。
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            while (runtime.TickCount < 5 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            Assert.True(
                runtime.TickCount >= 5,
                $"真实 timer 循环未推进：TickCount = {runtime.TickCount}");

            // 判定管线真的在跑：无心跳 + 互斥体缺席 → 3 拍后审计里必有 liveness-miss。
            Assert.True(
                GuardianTestSupport.HasOp(_directory, "liveness-miss"),
                "真实循环没有走完判定管线（审计里无 liveness-miss）。");
            Assert.Equal(0, _startAttempt.AttemptCount); // 判决窗口远未到期，不得拉起。

            before = runtime.TickCount;
        }
        finally
        {
            await runtime.StopAsync();
        }

        // 停止后再给若干个 tick 周期：timer 若未被停掉，TickCount 会继续增长。
        await Task.Delay(150);
        Assert.Equal(before, runtime.TickCount);
    }
}
