using System.Runtime.InteropServices;
using AOOSTAR.AgentService.Host;

namespace AOOSTAR.AgentService.ServiceControl;

/// <summary>
/// SCM 交互的 Win32 薄壳（<b>无可测逻辑</b>；所有状态判定都在 <see cref="HostStateMachine"/>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不用 <see cref="System.ServiceProcess.ServiceBase"/></b>：它不暴露
/// <c>SERVICE_CONTROL_PRESHUTDOWN</c>（控制码 15，需要 <c>SERVICE_ACCEPT_PRESHUTDOWN</c>），
/// 而 <c>SERVICE_CONTROL_SHUTDOWN</c> 的默认窗口只有约 5 s —— 不够一次
/// 「<c>SetDefault</c> + 读回校验」（SDS §6.3/§6.4 要求的是「写进去 + 读回确认」，
/// 目标机上一路 <c>SetDefault</c> 就可能接近 1 s，两路加上读回很容易超）。
/// 自己实现 SCM 交互后，PRESHUTDOWN 由我们显式接受，shutdown 窗口由
/// <c>PreshutdownTimeout</c> 承担，而不是被 5 s 的 SHUTDOWN 窗口卡死。
/// </para>
/// <para>
/// <b>薄壳的边界</b>：本类只做三件事 —— ①把 SCM 的控制码翻译成
/// <see cref="IAgentHost"/> 的调用；②按 <see cref="HostStateMachine"/> 的状态上报
/// <c>SERVICE_STATUS</c>（<c>dwControlsAccepted</c> / <c>dwWaitHint</c> 全部由状态算出）；
/// ③持有必须活到进程结束的委托与字符串指针。任何业务判定都不在这里。
/// </para>
/// <para>
/// <b>为什么「按当前状态给 dwControlsAccepted」是要命的细节</b>：如果启动阶段就报
/// <c>SERVICE_ACCEPT_STOP</c>，SCM 会把 STOP 投递进来，而此时控制循环、审计、设备都还没就绪 ——
/// 收到之后无事可做，SCM 等不到 STOPPED 就把进程强杀，强杀会把「正写到一半」留在硬件上。
/// 反过来一直报 0，用户点停止会拿到错误 1051（服务无法接受控制消息）——
/// 这是<b>明确失败</b>，比「接受了却什么也没发生」更容易被现场理解。
/// </para>
/// </remarks>
public sealed partial class ServiceControlDispatcher
{
    // ── SERVICE_STATUS.dwCurrentState ───────────────────────────────────────────────
    private const uint ServiceStateStopped = 0x0000_0001;
    private const uint ServiceStateStartPending = 0x0000_0002;
    private const uint ServiceStateStopPending = 0x0000_0003;
    private const uint ServiceStateRunning = 0x0000_0004;

    /// <summary><c>SERVICE_WIN32_OWN_PROCESS</c>。</summary>
    private const uint ServiceTypeWin32OwnProcess = 0x0000_0010;

    /// <summary><c>ERROR_SERVICE_SPECIFIC_ERROR</c>：<c>dwServiceSpecificExitCode</c> 才是有意义的退出码。</summary>
    private const uint ErrorServiceSpecificError = 1066;

    /// <summary><c>ERROR_FAILED_SERVICE_CONTROLLER_CONNECT</c>：进程不是由 SCM 启动的。</summary>
    public const int ErrorFailedServiceControllerConnect = 1063;

    // ── SERVICE_CONTROL_* ───────────────────────────────────────────────────────────
    /// <summary><c>SERVICE_CONTROL_STOP</c>(1)。</summary>
    public const uint ControlStop = 0x0000_0001;

    /// <summary><c>SERVICE_CONTROL_INTERROGATE</c>(4)。</summary>
    public const uint ControlInterrogate = 0x0000_0004;

    /// <summary><c>SERVICE_CONTROL_SHUTDOWN</c>(5)。</summary>
    public const uint ControlShutdown = 0x0000_0005;

    /// <summary><c>SERVICE_CONTROL_POWEREVENT</c>(13)。</summary>
    public const uint ControlPowerEvent = 0x0000_000D;

    /// <summary><c>SERVICE_CONTROL_PRESHUTDOWN</c>(15)：<see cref="System.ServiceProcess.ServiceBase"/> 不暴露它。</summary>
    public const uint ControlPreShutdown = 0x0000_000F;

    // ── PBT_* ──────────────────────────────────────────────────────────────────────
    /// <summary><c>PBT_APMSUSPEND</c>。</summary>
    public const uint PowerEventSuspend = 0x0000_0004;

    /// <summary><c>PBT_APMRESUMEAUTOMATIC</c>。</summary>
    public const uint PowerEventResumeAutomatic = 0x0000_0012;

    /// <summary>电源事件处理的上界（SCM 的处理器线程不能被永久占住）。</summary>
    private static readonly TimeSpan PowerEventTimeout = TimeSpan.FromSeconds(15);

    private readonly string _serviceName;
    private readonly Func<IAgentHost> _hostFactory;
    private readonly TimeProvider _time;
    private readonly TimeSpan _stopGrace;
    private readonly TimeSpan _preShutdownGrace;
    private readonly HostStateMachine _state = new();

    private readonly TaskCompletionSource _stopRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>电源事件串行门：SCM 回调、停止与最终释放都不得并发遗留重建。</summary>
    private readonly SemaphoreSlim _powerEventGate = new(1, 1);

    /// <summary>停机关联令牌：RequestStop 与 ServiceMain 退出都会取消在飞电源事件。</summary>
    private readonly CancellationTokenSource _lifetimeCts = new();
    private int _powerEventsClosed;

    // 必须活到进程结束：SCM 在整个服务生命周期内持有这些指针/委托。
    private readonly ServiceMainDelegate _serviceMain;
    private readonly HandlerExDelegate _handler;
    private IntPtr _serviceNamePtr;
    private IntPtr _serviceMainPtr;
    private IntPtr _handlerPtr;

    private IntPtr _statusHandle;
    private IAgentHost? _host;
    private CancellationTokenSource? _startCts;
    private int _exitCode;

    /// <summary>
    /// 测试钩子：每次将要推送 <c>SERVICE_STATUS</c> 时触发（状态、退出码、checkPoint）。
    /// </summary>
    /// <remarks>
    /// 进程不是由 SCM 启动时 <see cref="PushStatus"/> 会在 Win32 调用前提前返回，
    /// 钩子放在守卫之前，让测试进程也能观察到「将要上报什么」。
    /// </remarks>
    internal Action<uint, int, uint>? StatusPushedForTest { get; set; }

    /// <summary>停止请求已投出（<see cref="RequestStop"/> 被触发过；测试同步点）。</summary>
    internal Task StopRequestedForTest => _stopRequested.Task;

    /// <summary>测试把电源事件预算设为 <see cref="TimeSpan.Zero"/>，无需等待真实 15 s。</summary>
    internal TimeSpan PowerEventTimeoutForTest { get; set; } = PowerEventTimeout;

    /// <summary>测试同步点：电源事件即将等待串行门时触发。</summary>
    internal Action? PowerEventWaitingForTest { get; set; }

    /// <summary>创建薄壳。</summary>
    /// <param name="serviceName">SCM 里注册的服务名（必须与 <c>sc create</c> 时一致）。</param>
    /// <param name="hostFactory">宿主工厂（每次进程只调用一次；装配失败应抛 <see cref="HostConfigurationException"/>）。</param>
    /// <param name="stopGrace">停止时等待回退/排空的上界。</param>
    /// <param name="preShutdownGrace">PRESHUTDOWN 时等待回退的上界。</param>
    /// <param name="time">时钟（<c>START_PENDING</c> 周期重报的节拍源；默认系统时钟）。</param>
    public ServiceControlDispatcher(
        string serviceName,
        Func<IAgentHost> hostFactory,
        TimeSpan? stopGrace = null,
        TimeSpan? preShutdownGrace = null,
        TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        ArgumentNullException.ThrowIfNull(hostFactory);

        _serviceName = serviceName;
        _hostFactory = hostFactory;
        _time = time ?? TimeProvider.System;
        _stopGrace = stopGrace ?? AgentHostOptions.Default.StopGrace;
        _preShutdownGrace = preShutdownGrace ?? AgentHostOptions.Default.PreShutdownGrace;

        // 显式保存委托实例：只存函数指针的话，GC 之后 SCM 回调会打到已回收的 thunk 上。
        _serviceMain = ServiceMain;
        _handler = HandleControl;
    }

    /// <summary>最近一次上报给 SCM 的退出码（诊断用）。</summary>
    public int ExitCode => Volatile.Read(ref _exitCode);

    /// <summary>
    /// 进入 SCM 分发循环（<b>阻塞</b>，必须在主线程调用）。
    /// </summary>
    /// <returns>进程退出码（0 正常 / 1 失败 / 2 只读安全模式）。</returns>
    public int Run()
    {
        _serviceMainPtr = Marshal.GetFunctionPointerForDelegate(_serviceMain);
        _handlerPtr = Marshal.GetFunctionPointerForDelegate(_handler);
        _serviceNamePtr = Marshal.StringToHGlobalUni(_serviceName);

        // SERVICE_TABLE_ENTRYW 就是两个指针（LPWSTR + 函数指针），最后一项全零作为结束哨兵。
        var entrySize = IntPtr.Size * 2;
        var table = Marshal.AllocHGlobal(entrySize * 2);

        try
        {
            Marshal.WriteIntPtr(table, 0, _serviceNamePtr);
            Marshal.WriteIntPtr(table, IntPtr.Size, _serviceMainPtr);
            Marshal.WriteIntPtr(table, entrySize, IntPtr.Zero);
            Marshal.WriteIntPtr(table, entrySize + IntPtr.Size, IntPtr.Zero);

            if (!StartServiceCtrlDispatcherW(table))
            {
                var error = Marshal.GetLastWin32Error();
                Console.Error.WriteLine(
                    error == ErrorFailedServiceControllerConnect
                        ? "AOOSTAR.AgentService: 本进程不是由服务控制管理器启动的。" +
                          "若要前台运行请加 --console（Win32=" + error + "）"
                        : "AOOSTAR.AgentService: StartServiceCtrlDispatcher 失败（Win32=" + error + "）");

                // 退出码固定 1：这不是「配置错误」，而是「启动方式错误」，
                // 但两者对运维的处置相同（改启动方式/配置后重试）。
                Volatile.Write(ref _exitCode, 1);
                return 1;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(table);
            Marshal.FreeHGlobal(_serviceNamePtr);
            _serviceNamePtr = IntPtr.Zero;
        }

        return ExitCode;
    }

    /// <summary>服务主函数（SCM 在分发线程上调用；<b>不得抛</b>）。</summary>
    private void ServiceMain(uint argumentCount, IntPtr arguments)
    {
        _statusHandle = RegisterServiceCtrlHandlerExW(_serviceName, _handlerPtr, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            Console.Error.WriteLine("AOOSTAR.AgentService: RegisterServiceCtrlHandlerEx 失败（Win32=" + error + "）");
            Volatile.Write(ref _exitCode, 1);
            return;
        }

        Report(ServiceStateStartPending, exitCode: 0);

        IAgentHost? host = null;
        try
        {
            host = _hostFactory();
            _host = host;

            var startCode = RunStartPhase(host);

            if (startCode is 0 or 2)
            {
                RunStopPhase(host);
            }

            _state.TryCompleteStop();
            Volatile.Write(ref _exitCode, startCode);
            Report(ServiceStateStopped, startCode);
        }
        catch (OperationCanceledException)
        {
            // 启动阶段被取消（例如 SHUTDOWN 抢先）：按正常停止收敛。
            Volatile.Write(ref _exitCode, 0);
            Report(ServiceStateStopped, 0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：ServiceMain 抛出会让 SCM 收到一个「失败且无状态」的服务，
            // 现场只能看到「进程退出了」。这里把类型写进 stderr 并按失败上报。
            Console.Error.WriteLine("AOOSTAR.AgentService: ServiceMain 异常：" + ex.GetType().Name + ":" + ex.Message);
            Volatile.Write(ref _exitCode, 1);
            _state.TryFailStart("service-main-fault:" + ex.GetType().Name);
            Report(ServiceStateStopped, 1);
        }
        finally
        {
            // 先关电源事件入口并等待在飞任务收敛，再释放宿主；否则 Dispose 会与重建并发。
            ClosePowerEvents();

            if (host is not null)
            {
                try
                {
                    host.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // 收敛理由：已经在退出路径上，没有更好的处置；留痕即可。
                    Console.Error.WriteLine("AOOSTAR.AgentService: 宿主释放失败：" + ex.GetType().Name);
                }
            }

            _startCts?.Dispose();
            _startCts = null;
            _powerEventGate.Dispose();
            _lifetimeCts.Dispose();
        }
    }

    /// <summary>
    /// 启动阶段：入口上报 → <b>周期重报</b> → <c>StartAsync</c> → 就绪/失败上报。返回退出码。
    /// </summary>
    /// <remarks>
    /// <b>为什么启动期必须周期重报（A1）</b>：provider 的 <c>OpenBudget</c> 是 60 s，
    /// 而 <see cref="HostStateMachine.StartPendingWaitHint"/> 是 30 s。只在入口报一次的话，
    /// Open 用 31–60 s 的「慢但正常」的机器会被 SCM 在 30 s 强杀 → 熔断 +1 →
    /// 三次重启进只读安全模式，可用机器被锁成只读。重报每
    /// <see cref="StartPendingReporter.Interval"/> 一次并推进 checkPoint（SCM 标准模式），
    /// 就绪后立即停止。
    /// </remarks>
    internal int RunStartPhase(IAgentHost host)
    {
        // ServiceMain 也会赋（工厂路径）；直调测试路径没有 ServiceMain，这里保证 _host 就绪。
        _host = host;

        Report(ServiceStateStartPending, exitCode: 0);

        _startCts = new CancellationTokenSource();

        using var reporter = new StartPendingReporter(_time, OnStartPendingTick);
        reporter.Start();

        try
        {
            var startCode = host.StartAsync(_startCts.Token).GetAwaiter().GetResult();

            if (startCode is not (0 or 2))
            {
                // 启动失败：已经由宿主写进审计与诊断；这里只负责把 STOPPED + 退出码报给 SCM。
                Volatile.Write(ref _exitCode, startCode);
                Report(ServiceStateStopped, startCode);
                return startCode;
            }

            // 状态机跟着宿主的结论走：只有它能算出 dwControlsAccepted。
            var transition = startCode == 2 ? _state.TryEnterSafeMode() : _state.TryStart();
            if (!transition.Allowed)
            {
                Console.Error.WriteLine("AOOSTAR.AgentService: 状态机拒绝迁移：" + transition.Reason);
            }

            Report(ServiceStateRunning, exitCode: 0);
            return startCode;
        }
        finally
        {
            // 就绪（或失败）后必须停掉重报：RUNNING 之后 waitHint 归零，
            // 多余的报告只会推高 checkPoint 而没有对应的状态变化。
            reporter.Stop();
        }
    }

    /// <summary>START_PENDING 的周期重报：推进 checkPoint 并重发挂起状态。</summary>
    private void OnStartPendingTick()
    {
        _state.AdvanceCheckPoint();
        PushStatus(ServiceStateStartPending, Volatile.Read(ref _exitCode));
    }

    /// <summary>
    /// 停止阶段：等停止请求 → 报 STOP_PENDING → <b>关键节点重报</b> → <c>StopAsync</c>。
    /// </summary>
    /// <remarks>
    /// <b>为什么停机也要重报（B2）</b>：停机最坏 ≈ 26 s（排空 0.5 s + 回退读回 +
    /// 关闭 provider 的 10 s 预算 + 租约/审计/心跳收尾）。只报一次 STOP_PENDING 的话，
    /// SCM 在窗口尾部会把「正常但偏慢」的停机当成挂死强杀 —— 而那时安全回退早已完成，
    /// 被跳过的恰是租约释放与审计尾。宿主在「排空完成」「设备关闭完成」两个关键节点发
    /// <see cref="IAgentHost.StopProgress"/>，这里借它重报 STOP_PENDING 并推进 checkPoint
    /// （每次新报告都会重置 SCM 的强杀计时）。
    /// </remarks>
    internal void RunStopPhase(IAgentHost host)
    {
        // 等 STOP / SHUTDOWN / PRESHUTDOWN 收敛出的停止请求（SCM 在控制处理器线程上投递）。
        _stopRequested.Task.GetAwaiter().GetResult();

        var stopping = _state.TryStop();
        if (stopping.Allowed)
        {
            Report(ServiceStateStopPending, exitCode: 0);
        }

        void OnStopProgress(string stage)
        {
            _state.AdvanceCheckPoint();
            PushStatus(ServiceStateStopPending, Volatile.Read(ref _exitCode));
        }

        host.StopProgress += OnStopProgress;
        try
        {
            host.StopAsync(_stopGrace, CancellationToken.None).GetAwaiter().GetResult();
        }
        finally
        {
            host.StopProgress -= OnStopProgress;
        }
    }

    /// <summary>
    /// 控制处理器（SCM 在<b>独立线程</b>上调用；<b>绝不允许抛</b>）。
    /// </summary>
    /// <returns>固定 <c>NO_ERROR</c>。</returns>
    private uint HandleControl(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        try
        {
            switch (control)
            {
                case ControlInterrogate:
                    // INTERROGATE 的语义就是「把你的状态再说一遍」，不改变任何东西。
                    ReportCurrent();
                    break;

                case ControlStop:
                case ControlShutdown:
                    RequestStop();
                    break;

                case ControlPreShutdown:
                    OnPreShutdown();
                    break;

                case ControlPowerEvent:
                    OnPowerEvent(eventType);
                    break;

                default:
                    // PAUSE_CONTINUE / PARAMCHANGE / SESSIONCHANGE 等未在 dwControlsAccepted 里接受，
                    // 理论上不会到达；到了也不做事（状态机不提供这些迁移）。
                    break;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：控制处理器抛出会被 SCM 视为服务缺陷并直接终止进程 ——
            // 那会让「一次电源事件处理失败」升级成「服务消失」，Guardian 随即抢硬件。
            // 这里必须兜住并留痕。
            Console.Error.WriteLine("AOOSTAR.AgentService: 控制码 " + control + " 处理异常：" + ex.GetType().Name);
        }

        return 0;
    }

    /// <summary>请求停止（STOP/SHUTDOWN 控制码与 PRESHUTDOWN 收敛共用此入口；internal 供测试直调）。</summary>
    internal void RequestStop()
    {
        // 启动阶段收到停止（控制台路径或 SHUTDOWN 抢先）：取消启动，让 StartAsync 尽快收敛。
        if (_startCts is { } startCts)
        {
            TryCancel(startCts);
        }

        CancelLifetime();
        _stopRequested.TrySetResult();
    }

    /// <summary>
    /// PRESHUTDOWN 处理（SCM 在控制处理器线程上调用；internal 供测试直调）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>清理完成后必须收敛到停止路径（A2）</b>：早期实现只做
    /// <see cref="IAgentHost.PreShutdownAsync"/> 就返回，宿主保持 RUNNING、依赖 OS 强杀 ——
    /// 后果是系统关机被拖满整个 preshutdown 窗口，且 <c>StopAsync</c> 的收尾
    /// （审计 <c>service-stop</c> 尾、设备 <c>CloseAsync</c>、控制/采样/tick 停止）全部被跳过：
    /// 控制循环与采样会在「系统正在关机」期间继续跑。触发 <see cref="RequestStop"/>
    /// 之后与 STOP 走同一条路径，自然得到 STOP_PENDING → 完整收尾 → STOPPED。
    /// </para>
    /// <para>
    /// <b>入口先查停止是否已在进行（B4）</b>：STOP 与 PRESHUTDOWN 同时到达时（系统关机前
    /// 用户恰好点了停止），两条路径并发交错会让 <c>PreShutdownAsync</c> 的回退与
    /// <c>StopAsync</c> 的设备关闭互相踩踏 —— 后者拿到已关闭的会话会失败留痕。
    /// 停止请求已被受理（<see cref="RequestStop"/> 触发过；ServiceMain 正在或即将走停止路径）
    /// 或状态机已离开运行态时直接返回。宿主内部还有第二道闸（<c>AgentHost</c> 的生命周期门），
    /// 兜住「检查通过之后 STOP 才到」的窗口。
    /// </para>
    /// </remarks>
    internal void OnPreShutdown()
    {
        if (_host is null)
        {
            return;
        }

        if (_stopRequested.Task.IsCompleted || _state.State is HostState.StopPending or HostState.Stopped)
        {
            // 停止已在进行：回退/租约释放会由停止路径完成，这里再插一手只会交错。
            return;
        }

        try
        {
            _host.PreShutdownAsync(_preShutdownGrace, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：关机路径不能因为回退失败而让 SCM 认为「服务无法关机」——
            // 那会导致 SCM 强杀进程，反而让审计尾写不出去。失败留痕即可。
            Console.Error.WriteLine("AOOSTAR.AgentService: PRESHUTDOWN 处理失败：" + ex.GetType().Name);
        }

        RequestStop();
    }

    /// <summary>电源事件入口（internal 供测试直调；生产由 SCM 控制处理器调用）。</summary>
    internal void OnPowerEvent(uint eventType)
    {
        if (_host is not { } host || Volatile.Read(ref _powerEventsClosed) != 0)
        {
            return;
        }

        PowerEventKind kind;
        switch (eventType)
        {
            case PowerEventSuspend:
                kind = PowerEventKind.Suspend;
                break;
            case PowerEventResumeAutomatic:
                kind = PowerEventKind.Resume;
                break;
            default:
                // PBT_APMRESUMESUSPEND / PBT_APMPOWERSTATUSCHANGE 等：SDS 只要求处理两个。
                // 忽略是安全的（挂起路径已经交还固件，唤醒路径的重建可以等下一次真正的唤醒事件）。
                return;
        }

        HandlePowerEventAsync(host, kind).GetAwaiter().GetResult();
    }

    private async Task HandlePowerEventAsync(IAgentHost host, PowerEventKind kind)
    {
        var entered = false;
        try
        {
            PowerEventWaitingForTest?.Invoke();
            await _powerEventGate.WaitAsync(_lifetimeCts.Token).ConfigureAwait(false);
            entered = true;

            if (_stopRequested.Task.IsCompleted || _lifetimeCts.IsCancellationRequested)
            {
                return;
            }

            using var eventCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            var task = host.OnPowerEventAsync(kind, eventCts.Token);
            try
            {
                await task.WaitAsync(PowerEventTimeoutForTest).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException)
            {
                Console.Error.WriteLine(
                    "AOOSTAR.AgentService: 电源事件超过 " + PowerEventTimeoutForTest.TotalSeconds + " s 未完成：" + kind);
            }

            // 超时只负责发起取消，不负责遗弃任务：必须 await 到宿主/设备重建真正收敛才能返回。
            TryCancel(eventCts);
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (eventCts.IsCancellationRequested)
            {
                Console.Error.WriteLine("AOOSTAR.AgentService: 电源事件已取消并收敛：" + kind);
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            // STOP/SHUTDOWN 正在收敛：在飞事件由链接令牌取消，当前回调等它结束后返回。
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：宿主实现缺陷不能让 SCM 处理器线程抛出；留痕后释放串行门。
            Console.Error.WriteLine("AOOSTAR.AgentService: 电源事件失败：" + ex.GetType().Name);
        }
        finally
        {
            if (entered)
            {
                _powerEventGate.Release();
            }
        }
    }

    private void CancelLifetime()
    {
        try
        {
            _lifetimeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // ServiceMain 已退出。
        }
        catch (AggregateException)
        {
            // 某个取消回调自身失败不能阻止停止；令牌仍已进入取消态。
        }
    }

    private static void TryCancel(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (AggregateException)
        {
            // 回调失败不改变令牌的取消态；调用方仍会 await 原任务以确认收敛。
        }
    }

    private void ClosePowerEvents()
    {
        Interlocked.Exchange(ref _powerEventsClosed, 1);
        CancelLifetime();

        // 拿到门即证明没有在飞事件；门前的等待者会被 _lifetimeCts 取消。
        _powerEventGate.Wait();
        _powerEventGate.Release();
    }

    /// <summary>按当前状态重发一次状态（INTERROGATE 的应答）。</summary>
    private void ReportCurrent()
    {
        if (_statusHandle == IntPtr.Zero)
        {
            return;
        }

        var state = _state.State switch
        {
            HostState.Running or HostState.SafeMode => ServiceStateRunning,
            HostState.StopPending => ServiceStateStopPending,
            HostState.Stopped => ServiceStateStopped,
            _ => ServiceStateStartPending,
        };

        PushStatus(state, Volatile.Read(ref _exitCode));
    }

    private void Report(uint currentState, int exitCode) => PushStatus(currentState, exitCode);

    /// <summary>
    /// 上报状态：<c>dwControlsAccepted</c> 与 <c>dwWaitHint</c> <b>全部来自状态机</b>。
    /// </summary>
    private void PushStatus(uint currentState, int exitCode)
    {
        // 测试钩子在 Win32 守卫之前：进程不是由 SCM 启动时（_statusHandle 为零）
        // 后面的调用会提前返回，测试进程靠它观察「将要上报什么」。
        StatusPushedForTest?.Invoke(currentState, exitCode, unchecked((uint)_state.CheckPoint));

        if (_statusHandle == IntPtr.Zero)
        {
            return;
        }

        var status = new ServiceStatus
        {
            ServiceType = ServiceTypeWin32OwnProcess,
            CurrentState = currentState,
            ControlsAccepted = _state.ControlsAccepted,
            Win32ExitCode = exitCode == 0 ? 0u : ErrorServiceSpecificError,
            ServiceSpecificExitCode = unchecked((uint)exitCode),
            CheckPoint = unchecked((uint)_state.CheckPoint),
            WaitHint = unchecked((uint)_state.WaitHint.TotalMilliseconds),
        };

        if (!SetServiceStatus(_statusHandle, ref status))
        {
            var error = Marshal.GetLastWin32Error();
            Console.Error.WriteLine("AOOSTAR.AgentService: SetServiceStatus 失败（Win32=" + error + "）");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ServiceMainDelegate(uint argumentCount, IntPtr arguments);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint HandlerExDelegate(uint control, uint eventType, IntPtr eventData, IntPtr context);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool StartServiceCtrlDispatcherW(IntPtr serviceTable);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr RegisterServiceCtrlHandlerExW(
        string serviceName,
        IntPtr handler,
        IntPtr context);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetServiceStatus(IntPtr statusHandle, ref ServiceStatus status);
}

/// <summary>
/// 挂起阶段的周期重报器（A1）：启动期间每 ~10 s 触发一次回调。
/// </summary>
/// <remarks>
/// <b>为什么它必须是独立的小类</b>：节拍源是 <see cref="TimeProvider"/>，
/// 测试用假时钟就能确定地推进 N 个周期并数回调次数（真实时钟下这是「等 30 s 才能验证」的死路）。
/// 回调本身（重报 + checkPoint++）由调用方给出，本类只管节拍与启停。
/// </remarks>
internal sealed class StartPendingReporter : IDisposable
{
    /// <summary>重报间隔：10 s（<see cref="HostStateMachine.StartPendingWaitHint"/> 30 s 的 1/3）。</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    private readonly TimeProvider _time;
    private readonly Action _onTick;
    private readonly TimeSpan _interval;
    private readonly object _gate = new();
    private ITimer? _timer;

    /// <summary>创建重报器（不启动）。</summary>
    /// <param name="time">节拍源。</param>
    /// <param name="onTick">每个周期触发一次。</param>
    /// <param name="interval">周期；默认 <see cref="Interval"/>。</param>
    public StartPendingReporter(TimeProvider time, Action onTick, TimeSpan? interval = null)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(onTick);

        _time = time;
        _onTick = onTick;
        _interval = interval ?? Interval;
    }

    /// <summary>开始重报（幂等）。</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_timer is not null)
            {
                return;
            }

            _timer = _time.CreateTimer(_ => _onTick(), state: null, _interval, _interval);
        }
    }

    /// <summary>停止重报（幂等）。</summary>
    public void Stop()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    /// <inheritdoc />
    public void Dispose() => Stop();
}
