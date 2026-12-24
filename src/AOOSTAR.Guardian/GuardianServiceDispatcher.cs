using System.Runtime.InteropServices;

namespace AOOSTAR.Guardian;

/// <summary>
/// Guardian 的 SCM 交互薄壳（M5 计划 §2.2 交付物 10；结构与服务的 <c>ServiceControlDispatcher</c> 同型，
/// 停机语义按 §4 决策 9 简化：无设备回退、无租约，只有「停 tick → 释放互斥体 → 审计尾」）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么自己实现 SCM 交互而不是 <see cref="System.ServiceProcess.ServiceBase"/></b>：
/// 与服务侧同一理由——ServiceBase 不暴露 <c>SERVICE_CONTROL_PRESHUTDOWN</c>（控制码 15）。
/// Guardian 必须显式接受 PRESHUTDOWN：系统关机时要走完整的「停 tick + 释放互斥体 + 审计尾」，
/// 不能被 5 s 的 SHUTDOWN 窗口截断（截断 = 审计尾丢失 = 链停在无尾状态，下次核对报警）。
/// </para>
/// <para>
/// <b>为什么不需要 HostStateMachine / 周期重报</b>：服务的复杂度来自「启动可达 60 s、停机可达 26 s」，
/// 而 Guardian 的启动（建互斥体 + 自检 + 建循环）与停机（停 tick + 释放 + 追加一行审计）都是
/// 亚秒级操作，SCM 的默认窗口绰绰有余。状态就三态：StartPending → Running → StopPending/Stopped。
/// </para>
/// </remarks>
public sealed partial class GuardianServiceDispatcher
{
    // ── SERVICE_STATUS.dwCurrentState ───────────────────────────────────────────────
    private const uint ServiceStateStopped = 0x0000_0001;
    private const uint ServiceStateStartPending = 0x0000_0002;
    private const uint ServiceStateStopPending = 0x0000_0003;
    private const uint ServiceStateRunning = 0x0000_0004;

    /// <summary><c>SERVICE_WIN32_OWN_PROCESS</c>。</summary>
    private const uint ServiceTypeWin32OwnProcess = 0x0000_0010;

    /// <summary><c>ERROR_SERVICE_SPECIFIC_ERROR</c>：<c>dwServiceSpecificExitCode</c> 才有意义。</summary>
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

    /// <summary><c>SERVICE_CONTROL_PRESHUTDOWN</c>(15)：ServiceBase 不暴露它（见类型注释）。</summary>
    public const uint ControlPreShutdown = 0x0000_000F;

    private readonly string _serviceName;
    private readonly Func<GuardianRuntime> _runtimeFactory;
    private readonly Action<GuardianRuntime>? _onStopping;
    private readonly Action<GuardianRuntime>? _onStopped;

    private readonly TaskCompletionSource _stopRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // 必须活到进程结束：SCM 在整个服务生命周期内持有这些指针/委托。
    private readonly ServiceMainDelegate _serviceMain;
    private readonly HandlerExDelegate _handler;
    private IntPtr _serviceNamePtr;
    private IntPtr _serviceMainPtr;
    private IntPtr _handlerPtr;

    private IntPtr _statusHandle;
    private int _exitCode;

    /// <summary>
    /// 最近一次上报给 SCM 的状态（INTERROGATE 重发用；初始 = StartPending，首条 Report 前
    /// SCM 不可能派发控制码）。volatile：控制处理器在 SCM 的独立线程上读。
    /// </summary>
    private uint _lastReportedState = ServiceStateStartPending;

    /// <summary>最近一次上报给 SCM 的退出码（诊断用）。</summary>
    public int ExitCode => Volatile.Read(ref _exitCode);

    /// <summary>测试钩子：每次将要推送 SERVICE_STATUS 时触发（状态、退出码）。</summary>
    internal Action<uint, int>? StatusPushedForTest { get; set; }

    /// <summary>创建薄壳。</summary>
    /// <param name="serviceName">SCM 里注册的服务名（必须与 <c>sc create</c> 时一致）。</param>
    /// <param name="runtimeFactory">运行时工厂（ServiceMain 里调用；装配失败应抛）。</param>
    /// <param name="onStopping">
    /// 停止序列的第一步（在 STOP_PENDING 上报之后、<see cref="GuardianRuntime.StopAsync"/> 之前调用）：
    /// 宿主用它释放互斥体与写审计尾——这两个动作必须发生在「tick 已停、进程还在」的窗口内，
    /// 由宿主而非本类完成，因为它们依赖装配时创建的资源。
    /// </param>
    /// <param name="onStopped">运行时已完全停止后的最后一步（兜底收尾，如 Dispose 组合件）。</param>
    public GuardianServiceDispatcher(
        string serviceName,
        Func<GuardianRuntime> runtimeFactory,
        Action<GuardianRuntime>? onStopping = null,
        Action<GuardianRuntime>? onStopped = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        ArgumentNullException.ThrowIfNull(runtimeFactory);

        _serviceName = serviceName;
        _runtimeFactory = runtimeFactory;
        _onStopping = onStopping;
        _onStopped = onStopped;

        // 显式保存委托实例：只存函数指针的话，GC 之后 SCM 回调会打到已回收的 thunk 上。
        _serviceMain = ServiceMain;
        _handler = HandleControl;
    }

    /// <summary>
    /// 进入 SCM 分发循环（<b>阻塞</b>，必须在主线程调用）。
    /// </summary>
    /// <returns>进程退出码（0 正常 / 1 失败）。</returns>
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
                        ? "AOOSTAR.Guardian: 本进程不是由服务控制管理器启动的。" +
                          "若要前台运行请加 --console（Win32=" + error + "）"
                        : "AOOSTAR.Guardian: StartServiceCtrlDispatcher 失败（Win32=" + error + "）");

                // 退出码固定 1：这是「启动方式错误」，运维处置与配置错误相同。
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
            Console.Error.WriteLine("AOOSTAR.Guardian: RegisterServiceCtrlHandlerEx 失败（Win32=" + error + "）");
            Volatile.Write(ref _exitCode, 1);
            return;
        }

        Report(ServiceStateStartPending, exitCode: 0);
        RunServiceLifecycle();
    }

    /// <summary>
    /// 服务生命周期的可测入口：启动、等待停止、<b>无条件清理</b>、最终 STOPPED。
    /// </summary>
    /// <remarks>
    /// 启动失败时 timer/循环可能已部分建立，审计链与互斥体也已由装配阶段创建。因此清理不能只挂在
    /// 正常停止分支：必须先取消并 Stop runtime，再写停机尾，最后释放资源。每一步独立兜底，
    /// 前一步失败不得跳过后续步骤；最终 STOPPED 也必须在清理尝试之后上报。
    /// </remarks>
    internal void RunServiceLifecycle()
    {
        GuardianRuntime? runtime = null;
        using var cts = new CancellationTokenSource();
        var exitCode = 0;
        var stopPendingReported = false;

        try
        {
            runtime = _runtimeFactory();
            runtime.StartAsync(cts.Token).GetAwaiter().GetResult();

            Report(ServiceStateRunning, exitCode: 0);

            // 等停止请求（STOP / SHUTDOWN / PRESHUTDOWN 收敛到同一条路）。
            _stopRequested.Task.GetAwaiter().GetResult();

            Report(ServiceStateStopPending, exitCode: 0);
            stopPendingReported = true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：ServiceMain 抛出会让 SCM 收到一个「失败且无状态」的服务；
            // 这里把类型写进 stderr，并在 finally 完成与成功停止等价的清理后按失败上报。
            Console.Error.WriteLine("AOOSTAR.Guardian: ServiceMain 异常：" + ex.GetType().Name + ":" + ex.Message);
            exitCode = 1;
        }
        finally
        {
            try
            {
                TryCancel(cts);

                if (runtime is not null)
                {
                    if (!stopPendingReported)
                    {
                        Report(ServiceStateStopPending, exitCode);
                    }

                    try
                    {
                        runtime.StopAsync().GetAwaiter().GetResult();
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        exitCode = 1;
                        Console.Error.WriteLine("AOOSTAR.Guardian: 停止运行时失败：" + ex.GetType().Name);
                    }

                    // 停机序列（计划 §4 决策 9）：tick 已停 → 释放互斥体 + 审计尾 → 释放其余资源。
                    // 顺序不可换：审计尾必须写在「不再有任何 tick 会追加审计」之后。
                    try
                    {
                        _onStopping?.Invoke(runtime);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        exitCode = 1;
                        Console.Error.WriteLine("AOOSTAR.Guardian: 停机尾处理失败：" + ex.GetType().Name);
                    }

                    try
                    {
                        _onStopped?.Invoke(runtime);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        exitCode = 1;
                        Console.Error.WriteLine("AOOSTAR.Guardian: 停机资源释放失败：" + ex.GetType().Name);
                    }
                }
            }
            finally
            {
                Volatile.Write(ref _exitCode, exitCode);
                Report(ServiceStateStopped, exitCode);
            }
        }
    }

    /// <summary>
    /// 控制处理器（SCM 在<b>独立线程</b>上调用；<b>绝不允许抛</b>）。
    /// </summary>
    /// <returns>固定 <c>NO_ERROR</c>。</returns>
    private uint HandleControl(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        // eventType / eventData / context：本服务未接受任何带参控制码，忽略。
        _ = eventType;
        _ = eventData;
        _ = context;

        try
        {
            switch (control)
            {
                case ControlInterrogate:
                    // INTERROGATE 的语义就是「把你的状态再说一遍」，不改变任何东西。
                    // 重发最近一次上报的状态而不是无脑 RUNNING（M5 批次 2 独立审核修订 4，
                    // 与服务侧 ReportCurrent 同款）：START_PENDING / STOP_PENDING 期间被
                    // INTERROGATE 不得误报 RUNNING，否则 SCM 的状态视图会跳变。
                    // 停机重报（CheckPoint/WaitHint 递进）等真机数据——批次 4 视数据决定是否补充。
                    Report(Volatile.Read(ref _lastReportedState), Volatile.Read(ref _exitCode));
                    break;

                case ControlStop:
                case ControlShutdown:
                case ControlPreShutdown:
                    // PRESHUTDOWN 与 STOP 收敛到同一条停止路径（见类型注释）：
                    // 停 tick + 释放互斥体 + 审计尾，无需设备回退。
                    RequestStop();
                    break;

                default:
                    // PAUSE_CONTINUE / PARAMCHANGE 等未接受的控制码：理论上不会到达，到了不做事。
                    break;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：控制处理器抛出会被 SCM 视为服务缺陷并直接终止进程；
            // 兜住并留痕。
            Console.Error.WriteLine("AOOSTAR.Guardian: 控制码 " + control + " 处理异常：" + ex.GetType().Name);
        }

        return 0;
    }

    /// <summary>请求停止（STOP/SHUTDOWN/PRESHUTDOWN 收敛入口；internal 供测试直调）。</summary>
    internal void RequestStop() => _stopRequested.TrySetResult();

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
            // 取消回调失败不改变令牌取消态，后续 Stop/审计尾/释放仍必须继续。
        }
    }

    private void Report(uint currentState, int exitCode)
    {
        Volatile.Write(ref _lastReportedState, currentState);
        StatusPushedForTest?.Invoke(currentState, exitCode);

        if (_statusHandle == IntPtr.Zero)
        {
            return;
        }

        var status = new ServiceStatus
        {
            ServiceType = ServiceTypeWin32OwnProcess,
            CurrentState = currentState,
            ControlsAccepted = currentState == ServiceStateRunning ? ControlStop | ControlPreShutdown : 0,
            Win32ExitCode = exitCode == 0 ? 0u : ErrorServiceSpecificError,
            ServiceSpecificExitCode = unchecked((uint)exitCode),
            CheckPoint = 0,
            WaitHint = 0,
        };

        if (!SetServiceStatus(_statusHandle, ref status))
        {
            var error = Marshal.GetLastWin32Error();
            Console.Error.WriteLine("AOOSTAR.Guardian: SetServiceStatus 失败（Win32=" + error + "）");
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
