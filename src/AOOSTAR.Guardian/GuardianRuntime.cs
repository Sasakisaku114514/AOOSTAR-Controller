using System.ServiceProcess;
using System.Threading.Channels;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Heartbeat;

namespace AOOSTAR.Guardian;

/// <summary><see cref="GuardianRuntime"/> 的依赖（全部可注入；测试用假时钟与假件驱动）。</summary>
public sealed record GuardianRuntimeParts
{
    /// <summary>时钟（测试用假实现；生产 = <see cref="TimeProvider.System"/>）。</summary>
    public required TimeProvider Time { get; init; }

    /// <summary>存活判定器。</summary>
    public required LivenessProbe Probe { get; init; }

    /// <summary>判决状态机。</summary>
    public required GuardianStateMachine Machine { get; init; }

    /// <summary>回退执行器。</summary>
    public required FallbackExecutor Fallback { get; init; }

    /// <summary>服务拉起器。</summary>
    public required ServiceRestarter Restarter { get; init; }

    /// <summary>Guardian 审计链。</summary>
    public required GuardianAuditSink Audit { get; init; }

    /// <summary>服务状态查询（adopt 判据；测试注入假件）。</summary>
    public required IServiceStatusQuery Status { get; init; }

    /// <summary>被监控的服务名（<c>sc start</c> 的目标；与服务安装名一致）。</summary>
    public required string TargetServiceName { get; init; }

    /// <summary>诊断回调（可选；服务模式下落 stderr，控制台模式落 stdout）。</summary>
    public Action<string>? Warn { get; init; }
}

/// <summary>
/// Guardian 运行时（M5 计划 §2.2 交付物 5/6/7/8 的接线点）：
/// 2 s tick → 存活判定 → 状态机 → 翻转落审计 → 判死时「回退 → 拉起」（裁决 C3 控制流）。
/// </summary>
/// <remarks>
/// <para>
/// <b>tick 通道与服务的 <c>HostTick</c> 同风格</b>：容量 1 + DropOldest——这一拍是幂等轮询
/// （读心跳、探互斥体、推进状态机），回退执行期间积压的拍没有独立价值，丢掉正确。
/// 回退 + 拉起最坏 ~30 s，期间会积压十几拍，全部折叠成消费循环里的一拍。
/// </para>
/// <para>
/// <b>恢复期间（Recovering）tick 不推进判定</b>：状态机忽略存活结果（回退/拉起物理上占着时间线）；
/// 恢复完成后 <see cref="GuardianStateMachine.OnRecoveryAttempted"/> 开启动宽限期，
/// 判定重新开始。seq 基线同步重置（服务重启后 seq 归 1，旧基线会把重启误判成倒退）。
/// </para>
/// <para>
/// <b>tick 周期可注入</b>（M5 批次 3）：默认取 <see cref="GuardianPolicy.LivenessTick"/>；
/// 真实 timer 冒烟测试传小值（如 50 ms）在亚秒级验证 StartAsync → 真实 timer 循环 →
/// StopAsync 全链路。判定阈值/窗口仍走 <see cref="GuardianPolicy"/>，缩短周期只影响采样密度，
/// 不改变判决语义。
/// </para>
/// </remarks>
public sealed class GuardianRuntime : IAsyncDisposable
{
    private readonly GuardianRuntimeParts _p;
    private readonly Channel<byte> _ticks;

    private ITimer? _timer;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private bool _recoveryInFlight;

    /// <summary>adopt 的次数上限（每进程复位）：三次拉起全部被 SCM 拒绝就不再纠缠。</summary>
    private const int AdoptAttemptLimit = 3;

    /// <summary>本进程内服务是否曾经存活过（adopt 只在"从未存活"时做）。</summary>
    private bool _everAlive;

    /// <summary>已发出的 adopt 拉起次数。</summary>
    private int _adoptAttempts;

    /// <summary>下一次允许 adopt 的时刻（失败退避 1 min；成功后由宽限期接管）。</summary>
    private DateTimeOffset _nextAdoptAt = DateTimeOffset.MinValue;

    /// <summary>
    /// 「启动中」宽限上限：180 s（= 6 × SCM waitHint 30 s）。
    /// </summary>
    /// <remarks>
    /// <b>为什么需要这条规则</b>（2026-11-25 真机 204 实测）：服务启动要 64 s（写后 60 s 读回校验
    /// 卡在启动路径上），而判活窗口只有 6 s + 10 s。服务其实在 <c>StartPending</c>（SCM 里启动命令
    /// 正在执行），Guardian 却判死两次并执行 <c>SetDefault</c> 回退，把刚恢复的功耗档位冲掉，
    /// 还留下两条被 SCM 拒绝的 <c>restart-attempt</c>。
    /// </remarks>
    private static readonly TimeSpan StartPendingCap = TimeSpan.FromSeconds(180);

    /// <summary>本轮「启动中」的起始时刻；离开 StartPending 即清空。</summary>
    private DateTimeOffset? _startPendingSince;

    /// <summary>tick 周期（构造注入，默认 <see cref="GuardianPolicy.LivenessTick"/> = 2 s）。</summary>
    public TimeSpan TickPeriod { get; }

    /// <summary>已完成的拍数（诊断与测试同步点）。</summary>
    public long TickCount { get; private set; }

    /// <summary>创建运行时（不启动）。</summary>
    /// <param name="parts">依赖件。</param>
    /// <param name="tickPeriod">tick 周期；null = 取 <see cref="GuardianPolicy.LivenessTick"/>。</param>
    public GuardianRuntime(GuardianRuntimeParts parts, TimeSpan? tickPeriod = null)
    {
        ArgumentNullException.ThrowIfNull(parts);
        _p = parts;
        TickPeriod = tickPeriod ?? GuardianPolicy.LivenessTick;

        // 容量 1 + DropOldest：与 HostTick 同理（幂等轮询，丢一拍无损失）。
        _ticks = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
            AllowSynchronousContinuations = false,
        });
    }

    /// <summary>启动 tick 循环。</summary>
    public Task StartAsync(CancellationToken ct)
    {
        if (_loop is not null)
        {
            throw new InvalidOperationException("Guardian 运行时已启动。");
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _cts = cts;

        // 令牌在启动时取好（HostTick 的教训）：StopAsync 把 _cts 置 null 后，
        // lambda 里现读 _cts.Token 会在「启动后立刻停止」时空引用。
        var token = cts.Token;

        // dueTime = period：启动瞬间不补一拍（首拍立即判定会把「服务还没来得及写第一份心跳」
        // 当作一次 miss，虽然 3 次才进判决不至于误判，但没有任何收益）。
        _timer = _p.Time.CreateTimer(OnTick, state: null, TickPeriod, TickPeriod);
        _loop = Task.Run(() => RunAsync(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>停止（幂等）：停 timer、结束消费循环。互斥体与审计尾由宿主（Program）收尾。</summary>
    public async Task StopAsync()
    {
        var cts = _cts;
        _cts = null;

        if (cts is null)
        {
            return;
        }

        await cts.CancelAsync().ConfigureAwait(false);

        if (_timer is not null)
        {
            await _timer.DisposeAsync().ConfigureAwait(false);
            _timer = null;
        }

        _ticks.Writer.TryComplete();

        var loop = _loop;
        _loop = null;
        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 收敛理由：本类自己发起的取消，是 StopAsync 的正常出口。
            }
        }

        cts.Dispose();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    /// <summary>
    /// 执行一拍（<b>测试直接驱动</b>）：判定 → 状态机 → 审计 → 判死时同步走完回退 + 拉起。
    /// </summary>
    internal async Task TickOnceAsync(CancellationToken ct)
    {
        var now = _p.Time.GetUtcNow();

        // ── 采用启动（N8）：开机后服务从未存活、且此刻 SCM 报 Stopped → 直接拉起，
        // 不等三轮 miss + 判决窗口（那要 ~16 s，开机这段时间风扇完全没人管）。
        // 失败**不 return**：本拍还要走一次判定与计数，状态机的时间线不能被 adopt 打断。
        if (!_everAlive
            && _adoptAttempts < AdoptAttemptLimit
            && now >= _nextAdoptAt
            && _p.Machine.Phase != GuardianPhase.Recovering
            && _p.Status.IsStopped(_p.TargetServiceName))
        {
            _adoptAttempts++;
            _p.Audit.TryAppend(now, "adopt-start", "服务从未存活且当前 Stopped，直接拉起", ErrorCode.Ok);

            var startResult = _p.Restarter.TryStart(_p.TargetServiceName);
            if (startResult.Status is ServiceStartStatus.Accepted or ServiceStartStatus.AlreadyStarted)
            {
                // 刚拉起（或复核确认别人已拉起）的服务要 ~10 s 才有心跳：开宽限期，
                // 否则接下来两拍 miss 就会立刻判死。AlreadyStarted 同样不能再触发 adopt。
                _everAlive = true;
                _p.Machine.ArmStartupGrace(now);
                _nextAdoptAt = now + GuardianPolicy.StartupGrace;
            }
            else
            {
                // SCM 拒绝时 1 min 后再试：立刻重试只会得到同一个拒绝，还会把审计刷满。
                _nextAdoptAt = now + TimeSpan.FromMinutes(1);
                _p.Audit.TryAppend(now, "adopt-failed", startResult.Detail, ErrorCode.ControlUnavailable);
                _p.Warn?.Invoke("adopt-failed:" + startResult.Detail);
            }
        }

        var result = _p.Probe.Evaluate(now);
        if (result.IsAlive)
        {
            // 判活也是"曾经活过"的证据：之后服务再死就该走判死 → 回退，而不是再 adopt。
            _everAlive = true;
        }

        // 启动中宽限：服务处于 StartPending 时，SCM 里"启动命令正在执行"——
        // 它不是死了，只是还没写完心跳（服务在 host-ready 之后才第一次写心跳）。
        // 此时判死会去做 SetDefault 硬件回退，把服务正在恢复的档位冲掉（真机证据见 StartPendingCap 注释）。
        // 上限 180 s：超过就恢复正常判定——真卡死在 StartPending 的服务必须能被看门狗处理，
        // 否则"永久 StartPending"会把看门狗变成哑巴（SCM 侧此时也已超时）。
        // 只在"判定为不活"时才查 SCM：健康时每拍多一次跨进程查询没有收益。
        var startingAlive = !result.IsAlive && IsStartPendingWithinCap(now);
        var alive = result.IsAlive || startingAlive;
        if (startingAlive)
        {
            _everAlive = true;
        }

        var transition = _p.Machine.OnLivenessResult(alive, now);

        switch (transition.Event)
        {
            case GuardianEvent.EnteredJudgment:
                _p.Audit.TryAppend(now, "liveness-miss", DescribeMiss(result), ErrorCode.Stale);
                break;

            case GuardianEvent.VerdictDead:
                _p.Audit.TryAppend(now, "verdict-dead", "连续 miss 达阈值且判决窗口期满，执行回退 + 拉起", ErrorCode.ControlUnavailable);
                await RunRecoveryAsync(now, ct).ConfigureAwait(false);
                break;
        }

        TickCount++;
    }

    private void OnTick(object? state) => _ticks.Writer.TryWrite(0);

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (await _ticks.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (_ticks.Reader.TryRead(out _))
                {
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }

                    try
                    {
                        await TickOnceAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // 收敛理由：一拍失败不得让 Guardian 停摆——停摆 = 无人监控也无人回退。
                        // 单拍失败下一拍再来；失败留诊断。
                        _p.Warn?.Invoke("tick-fault:" + ex.GetType().Name);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 收敛理由：StopAsync 取消了 WaitToReadAsync，是正常出口。
        }
    }

    /// <summary>
    /// 恢复序列（M5 计划 §2.2 交付物 7/8）：回退 → 拉起，<b>无论回退 outcome 如何都拉起</b>
    /// （SDS §5.5 #70 / 计划 §7 裁决 C3：能力门控只门「写硬件」，不门「拉起服务」）。
    /// </summary>
    private async Task RunRecoveryAsync(DateTimeOffset now, CancellationToken ct)
    {
        // 回退可能因 _recoveryInFlight 之外的原因重入吗？不会：状态机只在 VerdictDead 时进入
        // Recovering，且 Recovering 态忽略全部存活结果，同一时间至多一条恢复序列。
        // 这道标志只防「停机与恢复交错」的窄窗口（StopAsync 取消后 TickOnce 仍可能在进行中）。
        if (_recoveryInFlight)
        {
            return;
        }

        _recoveryInFlight = true;
        try
        {
            FallbackResult fallbackResult;
            try
            {
                fallbackResult = await _p.Fallback.ExecuteAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                fallbackResult = new FallbackResult(FallbackOutcome.Failed, "executor:" + ex.GetType().Name, false);
            }
            ct.ThrowIfCancellationRequested();

            var outcomeName = fallbackResult.Outcome switch
            {
                FallbackOutcome.Success => "success",
                FallbackOutcome.SkippedLockTimeout => "skipped-lock-timeout",
                FallbackOutcome.SkippedCapability => "skipped-capability",
                _ => "failed",
            };

            _p.Audit.TryAppend(
                now,
                "fallback-" + outcomeName,
                fallbackResult.Detail,
                fallbackResult.Outcome == FallbackOutcome.Success ? ErrorCode.Ok : ErrorCode.ControlUnavailable,
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["lockAbandoned"] = fallbackResult.LockWasAbandoned,
                    ["lastReleaseFailed"] = _p.Fallback.LastReleaseFailed,
                });

            _p.Warn?.Invoke("fallback:" + outcomeName + ":" + fallbackResult.Detail);

            _p.Audit.TryAppend(now, "restart-attempt", _p.TargetServiceName, ErrorCode.Ok);
            var startResult = _p.Restarter.TryStart(_p.TargetServiceName);

            if (startResult.Status is ServiceStartStatus.Accepted or ServiceStartStatus.AlreadyStarted)
            {
                _p.Audit.TryAppend(now, "restart-ok", startResult.Detail, ErrorCode.Ok);
            }
            else
            {
                _p.Audit.TryAppend(now, "restart-failed", startResult.Detail, ErrorCode.ControlUnavailable);
                _p.Warn?.Invoke("restart-failed:" + startResult.Detail);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // 收敛理由（M5 批次 2 独立审核修订 A）：恢复序列里的意外异常（回退执行器、
            // 拉起器、审计序列化……）如果穿透到 RunAsync 的循环级 catch，状态机会永久卡在
            // Recovering——该态忽略一切存活结果，唯一的出口 OnRecoveryAttempted 再也不会被
            // 调用，Guardian 从此失明。这里把异常折成审计 + 诊断；状态机出口由 finally 保证。
            _p.Audit.TryAppend(
                now,
                "fallback-failed",
                "恢复序列异常：" + ex.GetType().Name + ":" + ex.Message,
                ErrorCode.ControlUnavailable);
            _p.Warn?.Invoke("recovery-fault:" + ex.GetType().Name);
        }
        finally
        {
            // 无条件出口：无论上面的序列走完、折损还是被取消（停机竞态），状态机都必须
            // 回 Monitoring + 开宽限期、seq 基线同步重置——否则卡 Recovering = 看门狗失明。
            // 停机竞态下这一调用只改内存状态机，无副作用。
            _p.Probe.ResetSeqBaseline();
            _p.Machine.OnRecoveryAttempted(now);
            _recoveryInFlight = false;
        }
    }

    /// <summary>
    /// 服务是否处于「启动中」（SCM <c>StartPending</c>）且未超过 <see cref="StartPendingCap"/>。
    /// </summary>
    /// <remarks>
    /// <b>查询失败必须返回 false</b>：<see cref="IServiceStatusQuery.GetStatus"/> 用 <c>null</c>
    /// 表达"不知道"，把"不知道"当成"正在启动"就是给看门狗开一个静默失效的口子。
    /// </remarks>
    private bool IsStartPendingWithinCap(DateTimeOffset now)
    {
        var status = _p.Status.GetStatus(_p.TargetServiceName);
        if (status != ServiceControllerStatus.StartPending)
        {
            _startPendingSince = null;
            return false;
        }

        _startPendingSince ??= now;
        return now - _startPendingSince.Value < StartPendingCap;
    }

    /// <summary>miss 的人读描述（进审计 args；排障时区分「进程没了」与「心跳停了」）。</summary>
    private static string DescribeMiss(LivenessResult result)
    {
        var missing = new List<string>(3);
        if (!result.AliveMutexPresent)
        {
            missing.Add("alive-mutex-absent");
        }

        if (!result.HeartbeatFresh)
        {
            missing.Add("heartbeat-stale");
        }

        if (!result.SeqMonotonic)
        {
            missing.Add("seq-not-monotonic");
        }

        return "连续 miss 达阈值：" + string.Join(",", missing);
    }
}
