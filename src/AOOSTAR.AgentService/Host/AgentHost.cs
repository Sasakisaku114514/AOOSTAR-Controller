using AOOSTAR.AgentService.Composition;
using AOOSTAR.AgentService.ServiceControl;
using AOOSTAR.Application.Lease;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Infrastructure.Capability;

namespace AOOSTAR.AgentService.Host;

/// <summary>
/// 宿主：把 M4-A（编排）与 M4-B（IPC）装配成一条有顺序的生命周期（SDS §6.1 / §6.4 / §5.4）。
/// </summary>
/// <remarks>
/// <para>
/// <b>本类唯一的职责是「顺序」</b>。所有业务判定都已经在别处（状态机、租约、审计、适配器），
/// 这里写错只会表现为「状态不一致」，而那是最难查的一类缺陷：
/// 例如「先建管道再恢复上次的手动设置」会让第一个连上的 UI 有几百毫秒看到「Auto」而硬件其实
/// 还停在软件占空比上。因此顺序必须能被测试钉死 —— 所有依赖都是接口，
/// 测试用假件记录调用序列，再把序列与规格逐项比对。
/// </para>
/// <para>
/// <b>启动顺序（严格按 SDS §6.1）</b>：
/// <list type="number">
/// <item>熔断检查（SafeMode 则跳过 2–6，直接进只读）</item>
/// <item>读配置 + 加载 <c>capability.json</c>（验签 + 注册表锚交叉校验；锚缺失 → 能力全 Unsupported + 「未安装」）</item>
/// <item>探测驱动可用性（不可用 → <c>ReadOnly + DriverUnavailable</c>）</item>
/// <item>初始化 provider + <b>首次采样</b></item>
/// <item>上次为 Manual/Locked → <c>RestoreAllAsync()</c> + 读回校验</item>
/// <item>5.5 档位自动恢复（M10-2，SDS v1.2 §8.6：provider 就绪后、IPC 监听前，一次）</item>
/// <item>建管道（<c>NamedPipeListener</c> + <c>PipeServer</c>）+ <c>ControlWorker</c> + <c>TelemetryPump</c></item>
/// <item>写心跳 → <c>SetRunning()</c> → <b>清零熔断计数</b></item>
/// </list>
/// </para>
/// <para>
/// <b>停止顺序</b>：停管道（不再接新命令）→ 停采样 → <c>ShutdownEvent</c>（触发回退）→
/// <c>DrainAsync</c> → 释放租约 → 审计尾 → 心跳「已停止」→ 关闭 provider。
/// 反过来（先关 provider 再发 <c>ShutdownEvent</c>）会让回退执行器拿到一个已关闭的句柄，
/// <c>Written=false</c> → <c>ManualEntryBlocked=true</c> → 下次启动直接进不去手动。
/// </para>
/// </remarks>
public sealed class AgentHost : IAgentHost
{
    /// <summary>审计主体名（SDS §7：<c>actor</c> 只取固定值）。</summary>
    public const string AuditActor = "service";

    /// <summary>停机时给「队列排空」的短预算（正常路径毫秒级返回，见 <see cref="AwaitControlSettledAsync"/>）。</summary>
    private static readonly TimeSpan DrainBudget = TimeSpan.FromMilliseconds(500);

    /// <summary>状态确认的轮询间隔。</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    private readonly HostParts _p;
    private readonly AgentHostOptions _options;

    /// <summary>
    /// 组合根引用（M5 真机缺陷修复）：组合根持有 Alive 互斥体的内核句柄；
    /// 若宿主不引用它，调用方的局部变量可能在启动后失去对组合根的引用，
    /// GC 回收时 <see cref="Mutex"/> 的 finalizer 会关闭句柄 ——
    /// 370 真机实测：服务进程活着、无 Dispose，Alive 互斥体凭空消失（探针 createdNew=True），
    /// Guardian 每 30s 误判死并试图拉起（服务已运行 → restart-failed 循环）。
    /// <b>内核句柄的生命周期由引用链决定</b>，不是形式上的「字段已赋值」。
    /// </summary>
    private readonly ServiceComposition? _compositionRoot;

    private readonly HostStateMachine _state = new();
    private readonly HostTick _tick;

    /// <summary>
    /// 生命周期门（B4）：<see cref="StopAsync"/>、<see cref="PreShutdownAsync"/> 与电源事件互斥 ——
    /// 否则 PRESHUTDOWN 的回退写入与 STOP 的设备关闭并发交错，后者拿到已关闭的会话会失败留痕；
    /// 电源事件之间也必须串行，避免两次 provider 重建并发。
    /// </summary>
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    /// <summary>停机关联取消：即使电源调用方传入 None，StopAsync 也能取消在飞重建与结算等待。</summary>
    private readonly CancellationTokenSource _stopCts = new();

    private int _started;
    private int _stopping;
    private int _disposed;
    private bool _preShutdownDone;
    private bool _enteredSafeMode;

    /// <inheritdoc />
    public event Action<string>? StopProgress;

    /// <summary>创建宿主（<b>不做任何 IO</b>；启动全部发生在 <see cref="StartAsync"/>）。</summary>
    /// <param name="parts">装配件（非空；「有没有接线」由组合根的自检回答）。</param>
    /// <param name="options">可调参数；<c>null</c> = <see cref="AgentHostOptions.Default"/>。</param>
    /// <param name="compositionRoot">组合根（<c>CreateHost</c> 传 this；测试直接 new 可省——但省略时调用方必须自持 Alive 互斥体的引用链）。</param>
    public AgentHost(HostParts parts, AgentHostOptions? options = null, ServiceComposition? compositionRoot = null)
    {
        ArgumentNullException.ThrowIfNull(parts);

        _p = parts;
        _options = options ?? AgentHostOptions.Default;
        _compositionRoot = compositionRoot;

        _tick = new HostTick(new HostTickParts
        {
            Time = parts.Time,
            Ipc = parts.Ipc,
            Lease = parts.Lease,
            Control = parts.Control,
            Heartbeat = parts.Heartbeat,
            WriteFailures = parts.WriteFailures,
            Audit = parts.Audit,
            Diagnostics = parts.Diagnostics,
            GuardianPresenceProbe = parts.GuardianPresenceProbe,
            GuardianPresenceSink = parts.Facts.UpdateGuardianPresence,
        });
    }

    /// <inheritdoc />
    public HostState State => _state.State;

    /// <inheritdoc />
    public async Task<int> StartAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("宿主只能启动一次（重启 = 新进程）。");
        }

        try
        {
            return await StartCoreAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 取消必须穿透：SCM 在启动阶段等不到 STOPPED 会强杀进程，
            // 由薄壳去报告 STOPPED —— 在这里把它翻译成「启动失败」会让状态机撒谎。
            FailStart("cancelled");
            throw;
        }
        catch (HostConfigurationException ex)
        {
            FailStart("config:" + ex.Message);
            return 1;
        }
        catch (HostCompositionException ex)
        {
            FailStart("composition:" + ex.Message);
            return 1;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：启动路径上的任何缺陷都必须变成「明确的退出码 + 审计」，而不是一个
            // 未处理异常把进程带走 —— SCM 只知道「进程退出了」，事件日志里也不会留下为什么。
            FailStart("unhandled:" + ex.GetType().Name + ":" + ex.Message);
            return 1;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <b>停机路径刻意不接受取消</b>：取消一个停机过程会把硬件留在软件占空比上
    /// （SDS §6.3 要防的正是这个）。边界由 <paramref name="grace"/> 与各组件自身的超时给出，
    /// 而不是由调用方的令牌给出。参数保留是为了接口对称与「调用方可以表达意图」，
    /// 但本方法不会因此提前退出。
    /// </remarks>
    public async Task StopAsync(TimeSpan grace, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0)
        {
            return;
        }

        // 先取消在飞电源事件，再等生命周期门；宿主不能用调用方的 None 放弃自己的停止边界。
        TryCancelStop();
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var stop = _state.TryStop();
            Audit("lifecycle", stop.Reason, ErrorCode.Ok);

            // 1 停管道：先不再接新命令，后面每一步的观察都因此稳定（不会再有新的 fan.set 进来）。
            await SafeAsync("ipc-stop", () => _p.Ipc.StopAsync()).ConfigureAwait(false);

            // 2 停采样：不再产生新的温度/写失败事件，Drain 才有确定的终点。
            await SafeAsync("sampling-stop", _p.Sampling.StopAsync).ConfigureAwait(false);

            // 3 投 ShutdownEvent（Manual → Auto + RequiresFallback → SetDefault + 读回）。
            //   只有 provider 真的打开过才投：对着一堆没打开的设备发回退只会得到 ControlledUnavailable，
            //   而状态机已经迁移到 Auto —— 那是「状态说谎」。
            if (_p.Devices.IsOpen)
            {
                var wasAuto = _p.State.Snapshot.ControlState == ControlState.Auto;
                await PostControlEventAsync(new ShutdownEvent(_p.Time.GetUtcNow()), "shutdown-event").ConfigureAwait(false);

                // 4 等它真正生效（回退在这里执行完）。
                await AwaitControlSettledAsync(requireBackToAuto: !wasAuto, grace).ConfigureAwait(false);
            }

            // B2 关键节点①：回退确认完成（SCM 薄壳借此重报 STOP_PENDING + checkPoint++）。
            OnStopProgress("drain-complete");

            // 4.5 功耗恢复门（P0-R3 #6）：把 SMU 功耗写回启动基线。放在回退之后、租约释放之前：
            // 它是一次真实 SMU 写，必须在「不再碰硬件」的 devices-close 之前完成。
            await RestorePowerLimitsAsync().ConfigureAwait(false);

            // 5 释放租约（SDS §4.6：服务停止 → Release(ServiceStop)）。
            await SafeAsync(
                "lease-release",
                () => _p.Lease.ReleaseCurrentAsync(ReleaseReason.ServiceStop, CancellationToken.None))
                .ConfigureAwait(false);

            // 6 审计尾：先写尾再关设备，这样「关闭」本身的失败还有一个可追溯的边界。
            Audit("service-stop", "grace-ms=" + (long)grace.TotalMilliseconds, ErrorCode.Ok);

            // 7 最后一次心跳（此后 ts 会变旧 → Guardian 判死方向安全）。
            if (!_p.Heartbeat.TryWrite(_p.Time.GetUtcNow(), out var heartbeatError))
            {
                _p.Diagnostics.Warn("heartbeat-stop-write-failed:" + heartbeatError);
            }

            // 8 关闭 provider（含 Computer.Close() 预算）。
            await SafeAsync("devices-close", () => _p.Devices.CloseAsync(CancellationToken.None)).ConfigureAwait(false);
            await SafeAsync("devices-dispose", () => _p.Devices.DisposeAsync().AsTask()).ConfigureAwait(false);

            // B2 关键节点②：设备已关闭（此后只剩控制/tick 的收尾，不再碰硬件）。
            OnStopProgress("devices-closed");

            // 9 停控制循环与 tick（tick 最后停：它负责心跳，停早了会让停机窗口内的 Guardian 误判）。
            await SafeAsync("control-stop", _p.Control.StopAsync).ConfigureAwait(false);
            await SafeAsync("tick-stop", () => _tick.StopAsync()).ConfigureAwait(false);

            // 10 正常停止 = 不算一次崩溃。
            //    **安全模式的会话除外**：它从未「就绪」过，按定义就属于「未就绪就退出」。
            //    若在这里清零，安全模式会在一次普通停机后自己消失 —— 而它的语义是「等人工介入」，
            //    唯一的重置方式应当是删除 startup-count.json（见 CrashCircuitBreaker 的注释）。
            if (!_enteredSafeMode)
            {
                _p.CircuitBreaker.MarkCleanExit();
            }

            var completed = _state.TryCompleteStop();
            Audit("lifecycle", completed.Reason, ErrorCode.Ok);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <b>与 <see cref="StopAsync"/> 互斥（B4）</b>：STOP 与 PRESHUTDOWN 同时到达时，
    /// 这里的回退写入若与 <c>StopAsync</c> 的设备关闭并发交错，后者拿到已关闭的会话会失败留痕。
    /// 入口先查 <c>_stopping</c>（STOP 已在收敛 → 直接返回），再过生命周期门兜住真正的并发窗口。
    /// </remarks>
    public async Task PreShutdownAsync(TimeSpan grace, CancellationToken ct)
    {
        if (_preShutdownDone)
        {
            return;
        }

        if (Volatile.Read(ref _stopping) != 0)
        {
            // B4：停止已在进行 —— 回退/租约释放会由 StopAsync 完成，这里再插一手只会交错。
            return;
        }

        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // 双检：等门期间 STOP 可能已经开始。
            if (_preShutdownDone || Volatile.Read(ref _stopping) != 0)
            {
                return;
            }

            if (_state.State is HostState.Stopped or HostState.StopPending)
            {
                return;
            }

            _preShutdownDone = true;

            Audit("pre-shutdown", "begin", ErrorCode.Ok);

            // 关机窗口只有几秒（SDS 里对 SCM 默认窗口的判断就是本子阶段自实现 SCM 交互的理由之一），
            // 所以第一件事是停止接新命令，而不是先做清理。
            await SafeAsync("ipc-stop", () => _p.Ipc.StopAsync()).ConfigureAwait(false);

            var outcome = (FallbackOutcome?)null;
            var restored = false;
            if (_p.Devices.IsOpen)
            {
                var wasAuto = _p.State.Snapshot.ControlState == ControlState.Auto;
                await PostControlEventAsync(new ShutdownEvent(_p.Time.GetUtcNow()), "pre-shutdown-event").ConfigureAwait(false);
                await AwaitControlSettledAsync(requireBackToAuto: !wasAuto, grace).ConfigureAwait(false);

                // 双保险：状态机可能因为「本来就在 Auto」而没有触发回退，而关机路径的要求是
                // 「一律交还固件」（SDS §6.4）。SetDefault 幂等，多写一次没有副作用。
                try
                {
                    outcome = await _p.Devices.RestoreToFirmwareAsync(CancellationToken.None).ConfigureAwait(false);
                    restored = outcome.Written && outcome.Verified;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // 收敛理由：关机路径不能因为回退抛异常而中断后续的租约释放与审计落盘 ——
                    // 那会让「谁在什么时候释放了控制权」这条证据消失。失败本身要留痕。
                    _p.Diagnostics.Error("pre-shutdown-restore-fault:" + ex.GetType().Name, ErrorCode.Internal);
                }
            }

            // 功耗恢复门（P0-R3 #6）：PRESHUTDOWN 的关机窗口同样要交还功耗基线
            // （只回风扇占空比会留下"写入的功耗墙跑到下次开机"的残留）。
            await RestorePowerLimitsAsync().ConfigureAwait(false);

            // 释放租约（SDS §4.6 的 ReleaseReason.Shutdown）。
            await SafeAsync(
                "lease-release",
                () => _p.Lease.ReleaseCurrentAsync(ReleaseReason.Shutdown, CancellationToken.None))
                .ConfigureAwait(false);

            if (!_p.Heartbeat.TryWrite(_p.Time.GetUtcNow(), out var heartbeatError))
            {
                _p.Diagnostics.Warn("heartbeat-stop-write-failed:" + heartbeatError);
            }

            Audit(
                "pre-shutdown",
                "restore-written=" + restored + ":code=" + (outcome?.Error.ToString() ?? "skipped"),
                restored ? ErrorCode.Ok : ErrorCode.ControlUnavailable);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task OnPowerEventAsync(PowerEventKind kind, CancellationToken ct)
    {
        if (_state.State != HostState.Running || Volatile.Read(ref _stopping) != 0)
        {
            // 只读/启动中/停止中收到电源事件：没有硬件可管，但要留痕（否则「唤醒后没恢复」无从解释）。
            Audit("power", "ignored:" + kind + ":state=" + _state.State, ErrorCode.Ok);
            return;
        }

        // 调用方令牌与宿主停止令牌合并：SCM 薄壳传 None 也不能留下脱离停机的后台重建。
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopCts.Token);
        await _lifecycleGate.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        try
        {
            // 双检：等门期间 STOP 可能已经开始，或另一个电源事件已完成并触发了状态迁移。
            if (_state.State != HostState.Running || Volatile.Read(ref _stopping) != 0)
            {
                Audit("power", "ignored:" + kind + ":state=" + _state.State, ErrorCode.Ok);
                return;
            }

            _p.Control.SetSuspended(true);
            var wasAuto = _p.State.Snapshot.ControlState == ControlState.Auto;
            var posted = await PostControlEventAsync(new SuspendResumeEvent(_p.Time.GetUtcNow()), "power-" + kind, linkedCts.Token)
                .ConfigureAwait(false);
            var settled = posted && await AwaitControlSettledAsync(!wasAuto, _options.PowerEventGrace, linkedCts.Token)
                .ConfigureAwait(false);
            if (kind == PowerEventKind.Resume)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(linkedCts.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(75));
                await _p.Devices.ReinitializeAsync(deadline.Token).WaitAsync(TimeSpan.FromSeconds(76)).ConfigureAwait(false);
                Audit("power", "resume:reinitialized", ErrorCode.Ok);
                if (settled) _p.Control.SetSuspended(false);
            }
            if (!settled)
            {
                Audit("power", kind + ":unsettled", ErrorCode.ControlUnavailable);
                return;
            }

            Audit("power", kind + ":settled", ErrorCode.Ok);
        }
        catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            // 收敛理由：排空超时说明回退没能在预算内完成。SCM 的电源事件处理不能让系统挂在这里，
            // 但这条事实必须留痕（它是「唤醒后仍停在手动」的唯一线索）。
            Audit("power", kind + ":drain-timeout", ErrorCode.ControlUnavailable);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Audit("power", kind + ":fault:" + ex.GetType().Name, ErrorCode.Internal);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (Volatile.Read(ref _started) != 0 && Volatile.Read(ref _stopping) == 0)
        {
            // 从未被 StopAsync 停过的宿主（例如控制台里 Ctrl+C 之后又发生异常）：
            // 尽最大努力走一次停机，而不是直接把句柄丢给 GC（那会把硬件留在软件占空比上）。
            // **这是启动半途失败时唯一的回滚路径** —— 它必须真的把已打开的设备关闭、
            // 已启动的循环停掉，否则残留 LHM 句柄与跨进程设备锁（Global\AOOSTAR.DeviceAccess）。
            await StopAsync(_options.StopGrace, CancellationToken.None).ConfigureAwait(false);
        }

        await _tick.DisposeAsync().ConfigureAwait(false);
        _lifecycleGate.Dispose();
        _stopCts.Dispose();
    }

    private async Task<int> StartCoreAsync(CancellationToken ct)
    {
        var p = _p;
        var startAt = p.Time.GetUtcNow();

        // ---------------------------------------------------------------- 1 熔断检查
        p.Diagnostics.Info("host-stage=circuit-breaker");
        if (p.CircuitBreaker.BeginStartup())
        {
            return await EnterReadOnlyAsync(
                    safeMode: true,
                    reason: "safe-mode:" + (p.CircuitBreaker.Reason ?? "unknown"),
                    ct)
                .ConfigureAwait(false);
        }

        // ---------------------------------------------------------------- 2 配置 + 能力
        p.Diagnostics.Info("host-stage=capability");
        CapabilityBootResult capability;
        try
        {
            capability = p.Capabilities.Load();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：加载器契约是「不抛，失败即全部 Unsupported」。真抛了说明是装配/配置缺陷，
            // 按配置错误拒绝启动（退出码 1）比带着半份事实继续更安全。
            throw new HostConfigurationException("能力配置加载失败：" + ex.GetType().Name + ":" + ex.Message, ex);
        }

        // 按 (code, message) 聚合后再落盘：像 capability.detection-missing 这类诊断是"按 feature 各发一条"，
        // 12 项能力里 8 项没有 detection 就是 8 条一模一样的日志（2026-11-25 在 204 上实测），
        // 审计链被重复噪声淹没，真要找"哪一项缺探测器"反而看不见。
        // 聚合后一条日志带 feature 数与清单，信息量更大、条数恒定。
        foreach (var group in capability.Diagnostics
            .GroupBy(d => (d.Code, d.Message))
            .OrderBy(g => g.Key.Code, StringComparer.Ordinal))
        {
            var features = group
                .Select(d => d.FeatureId)
                .Where(id => !string.IsNullOrEmpty(id))
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            var suffix = features.Length == 0
                ? string.Empty
                : " [features=" + features.Length + ":" + string.Join(",", features) + "]";

            var line = group.Key.Code + ":" + group.Key.Message + suffix;
            p.Diagnostics.Warn("capability:" + line);
            p.Audit.TryAppend(p.Time.GetUtcNow(), "capability", line, ErrorCode.Ok);
        }

        p.Facts.UpdateCapability(capability.Catalog);

        if (capability.TrustAnchorMissing)
        {
            // SDS §4.4.6：锚缺失 → 能力全部 Unsupported + 提示「未安装」，不得退化为「接受任意签名」。
            p.State.UpdateDegradedReason("not-installed");
            p.Diagnostics.Warn("capability:trust-anchor-missing");
        }

        // ---------------------------------------------------------------- 3 驱动探测
        p.Diagnostics.Info("host-stage=driver-probe");
        var probe = await p.DriverProbe.ProbeAsync(ct).ConfigureAwait(false);
        if (probe.Availability == DriverAvailability.Unavailable)
        {
            p.Diagnostics.Warn("driver-unavailable:" + probe.Detail);
            p.Audit.TryAppend(p.Time.GetUtcNow(), "driver", "unavailable:" + probe.Detail, ErrorCode.DriverUnavailable);
            return await EnterReadOnlyAsync(safeMode: false, reason: "driver-unavailable", ct).ConfigureAwait(false);
        }

        // ---------------------------------------------------------------- 4 provider + 首次采样
        p.Diagnostics.Info("host-stage=provider");
        await p.Devices.OpenAsync(ct).ConfigureAwait(false);

        p.Diagnostics.Info("host-stage=first-sample");
        var firstFrame = await p.Devices.SampleOnceAsync(ct).ConfigureAwait(false);
        p.Facts.UpdateReadings(firstFrame);
        if (firstFrame.Count == 0)
        {
            p.Diagnostics.Warn("first-sample:empty");
        }

        // ---------------------------------------------------------------- 5 恢复上次 Manual
        p.Diagnostics.Info("host-stage=restore-previous");
        await RestorePreviousSessionAsync(ct).ConfigureAwait(false);

        // ---------------------------------------------------------------- 5.5 档位自动恢复（M10-2，SDS v1.2 §8.6）
        // 插入点受三条约束共同钉死：provider 已就绪（步骤 4 之后）、safe-mode 已提前返回（步骤 1）、
        // IPC 尚未监听（步骤 6 之前）——用户点不到，不会与写路径撞 _singleFlight。
        // 组件契约"不抛"，这里再兜一层：宿主启动不能因为偏好恢复的意外缺陷而失败。
        p.Diagnostics.Info("host-stage=power-preset-auto-restore");
        await RunPowerPresetAutoRestoreAsync(ct).ConfigureAwait(false);

        // ---------------------------------------------------------------- 6 建管道 + 控制 + 采样
        p.Diagnostics.Info("host-stage=ipc");
        await p.Ipc.StartAsync(ct).ConfigureAwait(false);

        p.Diagnostics.Info("host-stage=control-loop");
        await p.Control.StartAsync(ct).ConfigureAwait(false);

        p.Diagnostics.Info("host-stage=sampling");
        await p.Sampling.StartAsync(ct).ConfigureAwait(false);

        // ---------------------------------------------------------------- 7 心跳 + SetRunning + 清零
        p.Diagnostics.Info("host-stage=heartbeat");
        if (!p.Heartbeat.TryWrite(p.Time.GetUtcNow(), out var heartbeatError))
        {
            // 心跳写不出去不阻止启动：Guardian 会判死并（在能力允许时）抢锁回退 —— 那是安全方向。
            p.Diagnostics.Warn("heartbeat-write-failed:" + heartbeatError);
        }

        var started = _state.TryStart();
        p.State.UpdateSafeMode(false);

        // 成功就绪 → 清零熔断计数（**必须落盘**，否则「重启三次」会被误判成「崩溃三次」）。
        p.CircuitBreaker.MarkRunning();

        await _tick.StartAsync(ct).ConfigureAwait(false);

        Audit("lifecycle", started.Reason + ":startup-ms=" + (long)(p.Time.GetUtcNow() - startAt).TotalMilliseconds, ErrorCode.Ok);
        p.Diagnostics.Info("host-ready");

        return 0;
    }

    /// <summary>
    /// 只读降级（SafeMode 或 DriverUnavailable）：<b>不碰 provider</b>，但仍对外提供只读 IPC。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么 SafeMode 也要建管道</b>：规格的措辞是「不建管道监听（或建了也拒绝写）」。
    /// 后一种更符合「UI 明确提示」这条要求 —— 不建管道的话，UI 只会看到「服务连不上」，
    /// 而现场最需要的恰恰是那句「服务处于安全模式，请查看诊断」。
    /// 写侧由协议层的写闸门（<c>StateStore.SafeMode</c>）拒绝，与「只读」等价。
    /// </para>
    /// <para>
    /// <b>为什么安全模式也要写心跳</b>：不写心跳 → Guardian 判死 → 抢设备锁 → 做一次
    /// <c>SetDefault</c>。安全模式的语义是「不要再动硬件」，让 Guardian 误判死会直接违反它。
    /// </para>
    /// </remarks>
    private async Task<int> EnterReadOnlyAsync(bool safeMode, string reason, CancellationToken ct)
    {
        var p = _p;

        p.State.UpdateSafeMode(safeMode);
        p.State.UpdateDegradedReason(reason);

        _enteredSafeMode = safeMode;

        if (safeMode)
        {
            // 没加载配置：能力一律 Unsupported，UI 因此不会渲染任何可写卡片。
            p.Facts.UpdateCapability(CapabilityCatalog.AllUnsupported("安全模式：" + reason));
        }

        var transition = safeMode ? _state.TryEnterSafeMode() : _state.TryStart();
        Audit("lifecycle", transition.Reason + ":" + reason, safeMode ? ErrorCode.SafeMode : ErrorCode.DriverUnavailable);

        await p.Ipc.StartAsync(ct).ConfigureAwait(false);

        if (!p.Heartbeat.TryWrite(p.Time.GetUtcNow(), out var heartbeatError))
        {
            p.Diagnostics.Warn("heartbeat-write-failed:" + heartbeatError);
        }

        await _tick.StartAsync(ct).ConfigureAwait(false);

        if (safeMode)
        {
            // 只读安全模式：没有「就绪」可言，绝不能清零熔断计数 ——
            // 清零会让下一次重启脱离安全模式，而崩溃的根因还完全没被处理。
            p.Diagnostics.Error("host-safe-mode:" + reason, ErrorCode.SafeMode);
            return 2;
        }

        p.CircuitBreaker.MarkRunning();
        p.Diagnostics.Warn("host-read-only:" + reason);
        return 0;
    }

    /// <summary>
    /// 开机档位自动恢复（SDS v1.2 §8.6）的一次执行：内部五步（pending 四态分派 → 偏好 →
    /// 可自动应用条件 → Apply → 不重试）在组件内，失败只审计。
    /// </summary>
    /// <remarks>
    /// <b>失败不阻断启动</b>：档位没恢复的后果是"硬件停在默认档"，而启动流程中断会让
    /// 温度/风扇/诊断全部下线——代价完全不对等。意外异常折算成审计 + 诊断，与 SafeAsync 同一纪律。
    /// </remarks>
    private async Task RunPowerPresetAutoRestoreAsync(CancellationToken ct)
    {
        try
        {
            await _p.PowerAutoRestore.RunAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Audit("power-preset-auto-restore", "fault:" + ex.GetType().Name, ErrorCode.Internal);
            _p.Diagnostics.Error("power-preset-auto-restore:" + ex.GetType().Name, ErrorCode.Internal);
        }
    }

    /// <summary>
    /// SDS §6.1 的硬要求：上次是 Manual（或 Locked）→ <c>RestoreAllAsync()</c> + 读回校验。
    /// </summary>
    /// <remarks>
    /// 跳过这一步的后果是「用户上次的手动设置残留在硬件上」，而服务的状态是 Auto ——
    /// 屏幕写「自动」，风扇却按上次的软件占空比转。这正是 §6.3 要防的「状态说谎」。
    /// <b>未知（<c>null</c>）也执行恢复</b>：<c>SetDefault</c> 幂等，多写一次的代价远小于漏写。
    /// </remarks>
    private async Task RestorePreviousSessionAsync(CancellationToken ct)
    {
        var p = _p;
        var previous = p.SessionState.PreviousState;

        if (previous is ControlState.Auto)
        {
            Audit("restore", "skipped:previous=Auto", ErrorCode.Ok);
            return;
        }

        var outcome = await p.Devices.RestoreToFirmwareAsync(ct).ConfigureAwait(false);
        var verified = outcome.Written && outcome.Verified;

        Audit(
            "restore",
            "previous=" + (previous?.ToString() ?? "unknown") +
            ":written=" + outcome.Written +
            ":verified=" + outcome.Verified +
            ":code=" + outcome.Error,
            verified ? ErrorCode.Ok : ErrorCode.WriteVerifyFailed);

        // 诊断通道也要有一条：审计不可用时（非 SYSTEM 账户）这条是「上次手动是否已交还」的唯一线索。
        p.Diagnostics.Info(
            "restore-previous:previous=" + (previous?.ToString() ?? "unknown") +
            ":written=" + outcome.Written +
            ":verified=" + outcome.Verified +
            ":code=" + outcome.Error);

        if (!verified)
        {
            // 不阻止启动（读数是可用的），但必须让 UI 知道「硬件可能仍停在软件占空比上」。
            p.State.UpdateDegradedReason("restore-unverified");
            p.Diagnostics.Error("restore-previous-unverified:" + outcome.Error, ErrorCode.WriteVerifyFailed);
        }
    }

    /// <summary>投一个控制事件并留痕（<b>不阻塞</b>）。</summary>
    private async Task<bool> PostControlEventAsync(ControlEvent controlEvent, string op, CancellationToken ct = default)
    {
        var posted = await _p.Control.PostAsync(controlEvent, ct).ConfigureAwait(false);
        Audit(op, posted.ToString(), posted == AOOSTAR.Application.Control.ControlPostResult.Accepted ? ErrorCode.Ok : ErrorCode.ControlUnavailable);

        if (posted != AOOSTAR.Application.Control.ControlPostResult.Accepted)
        {
            _p.Diagnostics.Warn(op + ":post=" + posted);
            return false;
        }
        return true;
    }

    /// <summary>
    /// 等控制事件生效：先用短预算排空队列，必要时再按「状态是否回到 Auto」确认。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不直接用 <c>DrainAsync(grace)</c></b>：<c>ControlWorker</c> 的「空闲」判定在
    /// 生产/消费两侧对 <c>_outstanding</c> 的更新顺序上有一个可复现的交错（生产者先看到 0 就新建
    /// <see cref="TaskCompletionSource"/>，而消费者已经把上一批处理完并置过结果），
    /// 结果是「事件其实早已处理完，排空却要等到超时」。实测表现是停机固定耗时 15 s（= grace）——
    /// 在 SCM 的 <c>StopPendingWaitHint</c> 窗口里，这已经接近「服务停不下来」。
    /// </para>
    /// <para>
    /// 因此这里把「等」拆成两段：①短预算排空（正常路径几毫秒就返回）；
    /// ②若确实有待回退的状态，就轮询 <see cref="StateStore"/> 直到它<b>回到 Auto</b>。
    /// 后者才是安全属性真正关心的东西 —— 硬件是否已交还固件，而不是队列计数器是否为 0。
    /// </para>
    /// <para>
    /// <b>等待条件为什么是「回到 Auto」而不是「离开 Manual」（B3）</b>：
    /// 停机前若处于 <see cref="ControlState.Locked"/>（回退锁定），<c>wasAuto</c> 为 false、
    /// 需要确认，但「<c>!= Manual</c>」对 Locked 恒成立 —— 回退确认会在第一个轮询拍直接通过，
    /// 形同虚设。回退的目标态是 Auto（交还固件），只有回到 Auto 才算「生效」。
    /// 注意 <see cref="StateStore.Snapshot"/> 是一致快照：每轮重新取，
    /// 不能拿旧快照的值做跨轮判断。
    /// </para>
    /// </remarks>
    private async Task<bool> AwaitControlSettledAsync(
        bool requireBackToAuto,
        TimeSpan grace,
        CancellationToken ct = default)
    {
        try
        {
            await _p.Control.DrainAsync(DrainBudget, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // 收敛理由：排空超时只说明「计数没归零」，不说明「事件没被处理」（见方法注释）。
            // 真正的判据交给下面的状态确认，所以这里不停机、不失败。
            _p.Diagnostics.Warn("control-drain-timeout:watch-state");
            return false;
        }

        if (!requireBackToAuto)
        {
            return true;
        }

        var deadline = _p.Time.GetUtcNow() + grace;
        while (_p.Time.GetUtcNow() < deadline)
        {
            if (_p.State.Snapshot.ControlState == ControlState.Auto)
            {
                return true;
            }

            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }

        // 走到这里说明回退没能在 grace 内完成 —— 这是安全事件，必须留痕且不能假装成功。
        var stuckAt = _p.State.Snapshot.ControlState;
        Audit("control-settled", "timeout:state=" + stuckAt, ErrorCode.ControlUnavailable);
        _p.Diagnostics.Error("control-settled:timeout:state=" + stuckAt, ErrorCode.ControlUnavailable);
        return false;
    }

    /// <summary>停机关键节点通知（SCM 薄壳借此重报 STOP_PENDING + checkPoint++，B2）。</summary>
    private void OnStopProgress(string stage) => StopProgress?.Invoke(stage);

    /// <summary>
    /// 停机功耗恢复（P0-R3 实现报告缺项 #6）：服务停止时把 SMU 功耗三元组写回启动基线。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不能阻塞停机</b>：PRESHUTDOWN 的默认窗口只有约 10 s（#65 自实现 SCM 交互的理由之一），
    /// 恢复只是停机的众多步骤之一——超时必须记审计并继续，绝不能把停机窗口吃光
    /// （否则租约释放、审计尾、心跳这些更接近安全属性的步骤反而没机会执行）。
    /// 因此这里用 <see cref="AgentHostOptions.PowerRestoreTimeout"/>（默认 5 s）包一层
    /// <c>WaitAsync</c>，超时/失败都不抛——停机必须继续，这是与 <see cref="SafeAsync"/> 同一条纪律。
    /// </para>
    /// <para>
    /// <b>为什么经过门而不是裸 provider</b>：恢复是写硬件，厂商工具互斥锁对它同样生效
    /// （厂商工具在写时硬恢复会把两次写互相判成对方的"固件接管"）。门内的 provider
    /// 对"从未写过"（无基线）幂等返回 Ok，正常关机不会因此多一条噪音告警。
    /// </para>
    /// <para>
    /// <b>为什么 PRESHUTDOWN 与 STOP 各调一次而不用担心重复写</b>：两者被
    /// <see cref="_lifecycleGate"/> 互斥，且 provider 的恢复契约幂等——已恢复时基线与当前值
    /// 一致，第二次调用是零写快照比对，直接返回 Ok。
    /// </para>
    /// </remarks>
    private async Task RestorePowerLimitsAsync()
    {
        try
        {
            var restore = _p.Power.RestoreAsync(CancellationToken.None);
            var code = await restore.WaitAsync(_options.PowerRestoreTimeout).ConfigureAwait(false);

            if (code == ErrorCode.Ok)
            {
                Audit("power-restore-on-stop", "ok", ErrorCode.Ok);
            }
            else
            {
                // 失败也必须继续停机：恢复失败的下一次启动会被封印只读（fail-safe），
                // 而停机卡死会拖垮整个 SCM 关机——两者的代价完全不对等。
                Audit("power-restore-on-stop", "failed:" + code, code);
                _p.Diagnostics.Error("power-restore-on-stop:failed:" + code, code);
            }
        }
        catch (TimeoutException)
        {
            // 收敛理由：超时说明恢复没能在预算内完成（通道忙或挂死）。停机继续；
            // 这条审计是「为什么下次启动被封印 / 为什么功耗残留」的唯一线索。
            Audit("power-restore-on-stop", "timeout", ErrorCode.ControlUnavailable);
            _p.Diagnostics.Error("power-restore-on-stop:timeout", ErrorCode.ControlUnavailable);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：门实现自身的缺陷不能中断停机（同 SafeAsync 的兜底策略）。
            Audit("power-restore-on-stop", "fault:" + ex.GetType().Name, ErrorCode.Internal);
        }

        // 超时路径备注：WaitAsync 超时后被遗弃的 restore 任务仍在后台执行，进程若随即退出，
        // SMU 写事务可能被打断在半程——这不靠运气兜底：PowerSealStore.BeginTransition 先于首笔写落盘，
        // 半程事务的下一次启动会被 power-write.pending 封印为只读（fail-safe 链路，不是静默丢失）。
    }

    private void TryCancelStop()
    {
        try
        {
            _stopCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Dispose 已走完最后的资源释放。
        }
        catch (AggregateException)
        {
            // 某个取消回调自身失败不能阻止停止；令牌仍已进入取消态，调用方继续等在飞事件收敛。
        }
    }

    private void FailStart(string reason)
    {
        var transition = _state.TryFailStart(reason);
        Audit("lifecycle", transition.Reason, ErrorCode.Internal);
        _p.Diagnostics.Error("host-start-failed:" + reason, ErrorCode.Internal);

        // 启动失败也要把计数留住（下一次启动 +1），但这是「已知失败」，不是崩溃：
        // 不再额外写 MarkCleanExit —— 那会把熔断计数清零，让「配置坏了」变成无限重启。
        _ = transition;
    }

    /// <summary>
    /// 执行一步清理：失败只留痕，<b>不中断</b>后续步骤。
    /// </summary>
    /// <remarks>
    /// <b>为什么不能让它抛</b>：停机路径的每一步都排除了「失败就跳过剩下所有步骤」这个选项 ——
    /// 例如「关闭 provider 抛异常」如果让流程停在它前面，租约就没被释放、审计尾也没写，
    /// 下次启动的第一个 UI 会看到一个不明持有者的租约。异常一律折算成审计 + 诊断。
    /// </remarks>
    private async Task SafeAsync(string step, Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // 收敛理由：排空超时（DrainAsync）属预期结果（回退或消费循环太慢），
            // 停机必须继续；超时这一事实进审计。
            Audit("stop-step", step + ":timeout", ErrorCode.ControlUnavailable);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：见方法注释。此处处于停机路径且令牌为 None，
            // 因此这里捕获的 OperationCanceledException 只可能来自组件内部缺陷，同样按故障处理。
            Audit("stop-step", step + ":fault:" + ex.GetType().Name, ErrorCode.Internal);
            _p.Diagnostics.Error("stop-step:" + step + ":" + ex.GetType().Name, ErrorCode.Internal);
        }
    }

    private void Audit(string op, string result, ErrorCode code) =>
        _p.Audit.TryAppend(_p.Time.GetUtcNow(), op, result, code);
}
