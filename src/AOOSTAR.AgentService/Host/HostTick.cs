using System.Threading.Channels;
using AOOSTAR.Application.Control;
using AOOSTAR.Application.Safety;
using AOOSTAR.Domain;

namespace AOOSTAR.AgentService.Host;

/// <summary><see cref="HostTick"/> 的依赖（全部可注入，便于用假时钟推进 5 s 并数调用次数）。</summary>
public sealed record HostTickParts
{
    /// <summary>时钟（测试用假实现；生产必须与其余组件同源）。</summary>
    public required TimeProvider Time { get; init; }

    /// <summary>管道端点槽（读 <c>Fault</c> 并重启）。</summary>
    public required IpcEndpointSlot Ipc { get; init; }

    /// <summary>租约到期检测与丢租消费。</summary>
    public required ILeaseControl Lease { get; init; }

    /// <summary>控制循环（投 <c>LeaseLostEvent</c>）。</summary>
    public required IControlLoop Control { get; init; }

    /// <summary>心跳（每 2 s）。</summary>
    public required IHeartbeatSink Heartbeat { get; init; }

    /// <summary>写失败滑窗（<c>UnattributedFailures</c> 增量）。</summary>
    public required WriteFailureTracker WriteFailures { get; init; }

    /// <summary>审计（管道故障与重启必须留痕）。</summary>
    public required IAuditSink Audit { get; init; }

    /// <summary>诊断/指标（<c>write-unattributed</c> 只进这里）。</summary>
    public required IHostDiagnostics Diagnostics { get; init; }

    /// <summary>
    /// Guardian 存活探测（M5，可选）：每拍调用；<c>null</c> = 未接线，跳过检测（测试夹具不告警）。
    /// </summary>
    public Func<bool>? GuardianPresenceProbe { get; init; }

    /// <summary>
    /// Guardian 在场信号的回填口（M5，可选）：每次探测结果都回填（实时），
    /// 与审计的「状态翻转才记」解耦。
    /// </summary>
    public Action<bool>? GuardianPresenceSink { get; init; }
}

/// <summary>
/// 宿主 1 s 心跳拍（SDS §5.4 / §6.4；M4-A 与 M4-B 的移交项落点）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么必须有这一拍</b>：两条移交项都挂在它上面，缺一条就等于上一轮修复失效：
/// </para>
/// <list type="number">
/// <item><b>租约静默到期（M4-A 缺陷 2）</b>：UI 冻结（进程活着、管道不断、不再 <c>renew</c>）时
/// 15 s 后租约到期，但没有任何「失败」发生。若没人调 <c>EvaluateExpiry()</c> 并消费
/// <c>TryConsumeLost()</c>，<c>LeaseLostEvent</c> 永远不会被投递 —— 状态机停在 Manual、
/// 硬件停在最后一次软件占空比上，而屏幕写着「手动」。这正是 §3.6 I2 强制义务无法履行的一种形态。</item>
/// <item><b>管道故障不得静默（M4-B 审核 A2）</b>：断连补实例时发现名字被抢占会置 <c>Fault</c>，
/// 之后服务「在运行但谁也连不进来」。不审计就是一次彻底的静默失效。</item>
/// </list>
/// <para>
/// <b>为什么 tick 通道容量是 1 且丢弃最旧</b>：这一拍做的是<b>幂等轮询</b>（到期检查、心跳、
/// 故障检查），丢一拍不丢信息；而 <c>TelemetryPump</c> 的 tick 是「该采一帧了」，
/// 每帧都有独立价值，所以那里是容量 2。两处的容量不同是有意的，不要「统一一下」。
/// </para>
/// <para>
/// <b>为什么重启要退避</b>：管道名被抢占时立刻无限重试等于把一次攻击变成 CPU 打满；
/// 而「重试间隔」本身是可观测的（审计里能看到 <c>listener-restart-failed</c> 的节奏）。
/// 退避 5 s 起、翻倍到 60 s 封顶：目标机上一次管道重建是毫秒级，
/// 5 s 已经足够让「瞬时的句柄回收」自愈。
/// </para>
/// </remarks>
public sealed class HostTick : IAsyncDisposable
{
    /// <summary>拍周期：1 s（SDS §5.4）。</summary>
    public const int PeriodMilliseconds = 1_000;

    /// <summary>心跳周期：2 s（SDS §5.4 <c>heartbeat.bin</c>）。</summary>
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(2);

    /// <summary>首次重启退避。</summary>
    public static readonly TimeSpan InitialRestartBackoff = TimeSpan.FromSeconds(5);

    /// <summary>重启退避上限。</summary>
    public static readonly TimeSpan MaxRestartBackoff = TimeSpan.FromSeconds(60);

    private readonly HostTickParts _p;
    private readonly Channel<byte> _ticks;
    private readonly object _waiterGate = new();
    private readonly List<(long Target, TaskCompletionSource Completion)> _waiters = [];

    private ITimer? _timer;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    private DateTimeOffset? _lastHeartbeatAt;
    private long _lastUnattributed;
    private string? _lastFault;
    private TimeSpan _restartBackoff = InitialRestartBackoff;
    private DateTimeOffset? _nextRestartAt;
    private long _tickCount;
    private bool? _lastGuardianPresent;

    /// <summary>创建 tick。</summary>
    public HostTick(HostTickParts parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        _p = parts;

        // 容量 1 + DropOldest：见类型注释（幂等轮询，丢一拍无损失）。
        _ticks = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
            AllowSynchronousContinuations = false,
        });
    }

    /// <summary>已完成的拍数（诊断与测试同步点）。</summary>
    public long TickCount => Interlocked.Read(ref _tickCount);

    /// <summary>启动定时器与消费循环。</summary>
    public Task StartAsync(CancellationToken ct)
    {
        if (_loop is not null)
        {
            throw new InvalidOperationException("tick 已启动。");
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _cts = cts;

        // 令牌必须在这里取好再交给后台任务：StopAsync 会把 _cts 置 null，
        // 若 lambda 里现读 _cts.Token，就会出现「启动后立刻停止」时的空引用
        // （实测：全量并行跑测试时偶发 NRE，单跑不复现）。
        var token = cts.Token;

        // 与 TelemetryPump 一致：dueTime = period，不立刻补一拍。启动完成时宿主已经写过心跳，
        // 立刻再写一次只会让「心跳节奏」在启动瞬间抖动一次。
        var period = TimeSpan.FromMilliseconds(PeriodMilliseconds);
        _timer = _p.Time.CreateTimer(OnTick, state: null, period, period);
        _loop = Task.Run(() => RunAsync(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>停止（幂等）。</summary>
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

        lock (_waiterGate)
        {
            // 停止后不再有拍：把等待者全部放行，避免停机会话里出现「等到超时」的假失败。
            foreach (var (_, completion) in _waiters)
            {
                completion.TrySetResult();
            }

            _waiters.Clear();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _ticks.Writer.TryComplete();
    }

    /// <summary>
    /// 执行一拍（<b>测试直接驱动</b>：用假时钟推进后再调它，可以确定地数调用次数）。
    /// </summary>
    internal async Task TickOnceAsync(CancellationToken ct)
    {
        var now = _p.Time.GetUtcNow();

        try
        {
            _p.Control.CheckTemperature();
            await TickLeaseAsync(now, ct).ConfigureAwait(false);
            TickHeartbeat(now);
            await TickIpcAsync(now, ct).ConfigureAwait(false);
            TickUnattributedFailures();
            TickGuardianPresence(now);
        }
        finally
        {
            CompleteTick();
        }
    }

    /// <summary>
    /// 等待已完成的拍数达到 <paramref name="count"/>（测试同步点）。
    /// </summary>
    /// <remarks>
    /// 用事件而不是轮询：假时钟推进 <c>Advance</c> 会同步触发定时器回调，但消费循环在另一个
    /// 线程上跑，不等待就只能靠 <c>Thread.Sleep</c> 猜时间 —— 那正是「CI 偶发超时」的来源。
    /// </remarks>
    internal async Task WaitForTicksAsync(long count, CancellationToken ct)
    {
        TaskCompletionSource completion;
        lock (_waiterGate)
        {
            if (TickCount >= count)
            {
                return;
            }

            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((count, completion));
        }

        await completion.Task.WaitAsync(ct).ConfigureAwait(false);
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
                        // 收敛理由：一拍失败（例如审计写入器抛了非预期异常）不得让 tick 停摆——
                        // 停摆意味着租约到期没人检测、心跳不再写、Guardian 判死并抢硬件。
                        // 单拍失败下一拍再来；失败本身留诊断。
                        _p.Diagnostics.Error("tick-fault:" + ex.GetType().Name, ErrorCode.Internal);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 收敛理由：StopAsync 取消了 WaitToReadAsync，是正常出口。
        }
    }

    private void CompleteTick()
    {
        var count = Interlocked.Increment(ref _tickCount);

        List<TaskCompletionSource>? ready = null;
        lock (_waiterGate)
        {
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Target > count)
                {
                    continue;
                }

                (ready ??= []).Add(_waiters[i].Completion);
                _waiters.RemoveAt(i);
            }
        }

        if (ready is null)
        {
            return;
        }

        foreach (var completion in ready)
        {
            completion.TrySetResult();
        }
    }

    /// <summary>
    /// 租约到期：<b>每拍都调</b> <c>EvaluateExpiry</c>，但只在 <c>TryConsumeLost</c> 返回 true 时投一次事件。
    /// </summary>
    private async Task TickLeaseAsync(DateTimeOffset now, CancellationToken ct)
    {
        // 返回值不用：投不投事件由 TryConsumeLost 决定（它才是「只消费一次」的语义）。
        _ = _p.Lease.EvaluateExpiry();

        if (!_p.Lease.TryConsumeLost())
        {
            return;
        }

        var result = await _p.Control.PostAsync(new LeaseLostEvent(now), ct).ConfigureAwait(false);
        _p.Audit.TryAppend(now, "lease", "lost-event-posted:" + result, ErrorCode.Ok);

        if (result != ControlPostResult.Accepted)
        {
            // 安全事件走无界通道，只有「控制循环已停止」才可能失败。留痕，别让它变成谜。
            _p.Diagnostics.Warn("lease-lost-post:" + result);
        }
    }

    private void TickHeartbeat(DateTimeOffset now)
    {
        if (_lastHeartbeatAt is { } last && now - last < HeartbeatInterval)
        {
            return;
        }

        _lastHeartbeatAt = now;

        if (!_p.Heartbeat.TryWrite(now, out var reason))
        {
            // 心跳写失败的方向是安全的（旧文件保留 → ts 变旧 → Guardian 判死并抢硬件），
            // 但连续失败意味着「服务活着却会被判死」，必须可见。
            _p.Diagnostics.Warn("heartbeat-write-failed:" + reason);
        }
    }

    /// <summary>
    /// 管道故障：<b>先审计，再按退避重启</b>。不静默是这条的全部意义。
    /// </summary>
    private async Task TickIpcAsync(DateTimeOffset now, CancellationToken ct)
    {
        var fault = _p.Ipc.Fault;
        if (fault is null)
        {
            _lastFault = null;
            _restartBackoff = InitialRestartBackoff;
            _nextRestartAt = null;
            return;
        }

        if (!string.Equals(fault, _lastFault, StringComparison.Ordinal))
        {
            _lastFault = fault;
            _p.Audit.TryAppend(now, "ipc", "listener-fault:" + fault, ErrorCode.Internal);
            _p.Diagnostics.Error("ipc-listener-fault:" + fault, ErrorCode.Internal);
        }

        if (_nextRestartAt is { } next && now < next)
        {
            return;
        }

        try
        {
            await _p.Ipc.RestartAsync(ct).ConfigureAwait(false);
            _restartBackoff = InitialRestartBackoff;
            _nextRestartAt = null;
            _lastFault = null;
            _p.Diagnostics.Info("ipc-listener-restarted");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _nextRestartAt = now + _restartBackoff;
            _p.Audit.TryAppend(
                now,
                "ipc",
                "listener-restart-failed:" + ex.GetType().Name + ":retry-in=" + _restartBackoff.TotalSeconds + "s",
                ErrorCode.ControlUnavailable);
            _p.Diagnostics.Error("ipc-listener-restart-failed:" + ex.GetType().Name, ErrorCode.ControlUnavailable);

            _restartBackoff = TimeSpan.FromTicks(Math.Min(_restartBackoff.Ticks * 2, MaxRestartBackoff.Ticks));
        }
    }

    /// <summary>
    /// <c>UnattributedFailures</c> 的增量 → <b>指标 + 日志</b>，<b>不进持久审计链</b>（M4-A 移交项）。
    /// </summary>
    /// <remarks>
    /// 阈值判定已经在 <c>WriteFailureTracker.Record</c> 里做过（那就是它存在的意义）。
    /// 这里只负责让「没人认领的失败」在指标上可见：一次正常的温度回退会制造成串的
    /// <c>DeviceBusy</c>，而那些是「明确忽略」的码，不会进这个计数；
    /// 能让它涨的只有「适配器把真实写失败映射成了 Internal」这类缺陷。
    /// </remarks>
    private void TickUnattributedFailures()
    {
        var total = _p.WriteFailures.UnattributedFailures;
        if (total <= _lastUnattributed)
        {
            return;
        }

        var delta = total - _lastUnattributed;
        _lastUnattributed = total;

        _p.Diagnostics.Metric("write.unattributed", total, "delta=" + delta);
        _p.Diagnostics.Warn("write-unattributed:total=" + total + ":delta=" + delta);
    }

    /// <summary>
    /// Guardian 存活检测（M5，SDS §5.5 #69）：每拍 <c>OpenExisting</c> 探测对称互斥体。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>信号与审计的节奏不同</b>：探测结果<b>每拍</b>都回填（<see cref="HostTickParts.GuardianPresenceSink"/>，
    /// UI 的「保护降级」标记要实时），但<b>审计只在状态翻转时记一条</b>——缺席持续时每秒刷一条
    /// <c>guardian-absent</c> 会把审计链刷成垃圾，淹没真正的事件边界。
    /// 首次观察即为在场时不记审计（那是正常态，不是事件）。
    /// </para>
    /// <para>
    /// <b>单向性</b>：缺席只告警 + 更新信号；服务没有任何拉起 Guardian 的路径（M5 计划 §4 决策 7）。
    /// </para>
    /// </remarks>
    private void TickGuardianPresence(DateTimeOffset now)
    {
        var probe = _p.GuardianPresenceProbe;
        if (probe is null)
        {
            return;
        }

        var present = probe();
        _p.GuardianPresenceSink?.Invoke(present);

        if (present == _lastGuardianPresent)
        {
            return;
        }

        var previous = _lastGuardianPresent;
        _lastGuardianPresent = present;

        if (!present)
        {
            _p.Audit.TryAppend(now, "guardian", "absent", ErrorCode.ControlUnavailable);
            _p.Diagnostics.Warn("guardian-absent");
            return;
        }

        // 从「确认缺席」恢复才记 present；启动后第一次探测到在场是正常态，不留痕。
        if (previous is false)
        {
            _p.Audit.TryAppend(now, "guardian", "present", ErrorCode.Ok);
            _p.Diagnostics.Info("guardian-present");
        }
    }
}
