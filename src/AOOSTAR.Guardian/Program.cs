using System.Reflection;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure;
using AOOSTAR.Infrastructure.Devices;
using AOOSTAR.Infrastructure.Heartbeat;

namespace AOOSTAR.Guardian;

/// <summary>
/// Guardian 进程入口（M5 计划 §2.2 交付物 10；SDS §5.5）。
/// </summary>
/// <remarks>
/// <para>
/// <b>双模与服务同构</b>：控制台模式是一等公民（目标机没有 .NET 运行时，USB/远程调试与
/// 端到端测试都靠前台进程），两条路径走<b>同一套</b>装配（<see cref="GuardianProcess"/>），
/// 只有控制通道（SCM 控制码 vs stdin 的 q）不同。
/// </para>
/// <para>
/// <b>停机语义（计划 §4 决策 9）</b>：停 tick → 释放已持有的设备锁 → 释放 Guardian.Alive →
/// 写 guardian-stop 审计尾。没有设备回退（Guardian 不持设备，除非正在回退，
/// 而回退内部的锁由回退线程自己释放）。
/// </para>
/// <para>
/// <b>退出码</b>：0 正常；1 配置错误 / 装配失败 / 启动方式错误。
/// </para>
/// </remarks>
internal static class Program
{
    /// <summary>本服务在 SCM 里的名字（安装脚本 <c>sc create</c> 必须一致）。</summary>
    public const string ServiceName = "AOOSTARControllerGuardian";

    /// <summary>被监控的服务名（与 AgentService 安装名一致，<c>sc start</c> 的目标）。</summary>
    public const string TargetServiceName = "AOOSTARControllerAgentService";

    private static int Main(string[] args)
    {
        UseUtf8Console();

        var console = false;
        var help = false;
        var version = false;

        foreach (var arg in args)
        {
            switch (arg)
            {
                case "--console":
                case "-c":
                    console = true;
                    break;

                case "--help":
                case "-h":
                case "-?":
                    help = true;
                    break;

                case "--version":
                case "-v":
                    version = true;
                    break;

                default:
                    // 未知参数一律报错而不是忽略：与服务侧同理，拼写错误静默忽略会让进程
                    // 以服务模式启动、在控制台里立刻退出，现场难以反推。
                    Console.Error.WriteLine("AOOSTAR.Guardian: 未知参数：" + arg);
                    Console.Error.WriteLine(HelpText);
                    return 1;
            }
        }

        if (help)
        {
            Console.Out.WriteLine(HelpText);
            return 0;
        }

        if (version)
        {
            Console.Out.WriteLine(VersionText());
            return 0;
        }

        return console ? RunConsole() : RunService();
    }

    private const string HelpText =
        """
        AOOSTAR.Guardian — 看门狗进程（监控 AOOSTARController 服务并在判死时回退 + 拉起）

        用法:
          AOOSTAR.Guardian              以 Windows 服务方式运行（由 SCM 启动）
          AOOSTAR.Guardian --console    前台控制台模式（Ctrl+C 或输入 q 回车停止）
          AOOSTAR.Guardian -c           同上
          AOOSTAR.Guardian --version    显示版本
          AOOSTAR.Guardian --help       显示本帮助

        退出码:
          0  正常
          1  配置错误 / 装配失败 / 启动方式错误
        """;

    /// <summary>服务模式：把控制权交给 SCM（本调用阻塞到服务停止）。</summary>
    private static int RunService()
    {
        GuardianProcess process;
        try
        {
            process = GuardianProcess.Build();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // 装配失败在进 SCM 分发循环之前发生：以普通进程身份打印并退出码 1，
            // SCM 会把这次启动记为失败（熔断计数由服务自身的 startup-count 机制负责，与本进程无关）。
            Console.Error.WriteLine("AOOSTAR.Guardian: 配置错误：" + ex.Message);
            return 1;
        }

        var dispatcher = new GuardianServiceDispatcher(
            ServiceName,
            runtimeFactory: () => process.Runtime,

            // 停机序列（决策 9）：tick 已由 dispatcher 停掉，这里释放互斥体 + 写审计尾。
            onStopping: _ => process.WriteStopTail(),
            onStopped: _ => process.DisposeResources());

        return dispatcher.Run();
    }

    /// <summary>前台控制台模式：Ctrl+C 或 stdin 的 q 触发优雅停止。</summary>
    private static int RunConsole()
    {
        GuardianProcess process;
        try
        {
            process = GuardianProcess.Build();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // 装配失败（审计目录不可用 / 双实例）→ 退出码 1。
            Console.Error.WriteLine("AOOSTAR.Guardian: 配置错误：" + ex.Message);
            return 1;
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            // 取消默认的「立即终止」，走优雅停止（停 tick + 释放互斥体 + 审计尾）。
            e.Cancel = true;
            Console.Out.WriteLine("AOOSTAR.Guardian: 收到 Ctrl+C，开始优雅停止…");
            cts.Cancel();
        };

        try
        {
            try
            {
                process.Runtime.StartAsync(cts.Token).GetAwaiter().GetResult();
            }
            catch
            {
                // 停机尾对称（M5 批次 2 独立审核修订 7）：StartAsync 失败时 tick 可能已启动
                // 一瞬（或从未启动），但审计链在装配时已开头——链停在无尾状态会让下次核对报警。
                // 与服务模式的停机路径同款语义：先补尾再上抛（DisposeResources 由 finally 兜底）。
                process.WriteStopTail();
                throw;
            }

            Console.Out.WriteLine(
                "AOOSTAR.Guardian: 就绪（监控 " + TargetServiceName + "，tick " +
                process.Runtime.TickPeriod.TotalSeconds + " s）。按 Ctrl+C 或输入 q 回车停止。");

            // 第二条停止通道：stdin 的 q/quit/exit（SSH 无 pty 或自动化脚本用，与服务侧同理）。
            _ = Task.Run(() => WatchStopCommands(cts));

            try
            {
                Task.Delay(Timeout.InfiniteTimeSpan, cts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                // Ctrl+C / q 的正常出口。
            }

            Console.Out.WriteLine("AOOSTAR.Guardian: 正在停止…");
            process.Runtime.StopAsync().GetAwaiter().GetResult();
            process.WriteStopTail();
            Console.Out.WriteLine("AOOSTAR.Guardian: 已停止。");
            return 0;
        }
        finally
        {
            process.DisposeResources();
        }
    }

    /// <summary>
    /// 从 stdin 读停止命令（q / quit / exit）。EOF 不算停止请求（与服务侧同理：
    /// <c>&lt; /dev/null</c> 启动时 EOF 立即到达，当停止会让进程一起来就退出）。
    /// </summary>
    private static void WatchStopCommands(CancellationTokenSource cts)
    {
        try
        {
            while (!cts.IsCancellationRequested)
            {
                var line = Console.In.ReadLine();
                if (line is null)
                {
                    return;
                }

                var command = line.Trim();
                if (command.Equals("q", StringComparison.OrdinalIgnoreCase) ||
                    command.Equals("quit", StringComparison.OrdinalIgnoreCase) ||
                    command.Equals("exit", StringComparison.OrdinalIgnoreCase))
                {
                    Console.Out.WriteLine("AOOSTAR.Guardian: 收到停止命令（" + command + "），开始优雅停止…");
                    cts.Cancel();
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // 收敛理由：没有可用 stdin（服务模式、句柄已关闭）时这条通道天然不可用，忽略。
        }
    }

    /// <summary>把控制台输出固定成 UTF-8（与服务侧同理：现场按 UTF-8 抓日志）。</summary>
    private static void UseUtf8Console()
    {
        try
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
        {
            // 收敛理由：没有真实控制台（服务模式）时不设即可。
        }
    }

    private static string VersionText()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        var version = string.IsNullOrWhiteSpace(informational)
            ? assembly.GetName().Version?.ToString() ?? "unknown"
            : informational;

        return "AOOSTAR.Guardian " + version + " (pid " + Environment.ProcessId + ")";
    }
}

/// <summary>
/// Guardian 的装配与进程级资源（服务模式与控制台模式共用的唯一装配点）。
/// </summary>
/// <remarks>
/// <para>
/// <b>Guardian 依赖少，自检相应从简</b>（对照服务的全量装配自检）：必检项只有
/// 「审计目录可用」（AuditWriter 构造时创建，失败即抛）与「心跳路径可解析」；
/// 心跳文件不存在是正常态（服务还没写过），不构成配置错误。
/// </para>
/// <para>
/// <b>Global 名的回退</b>：与服务的 Alive 互斥体同一套取舍——<c>Global\</c> 需要
/// SeCreateGlobalPrivilege，服务模式（LocalSystem）恒有；控制台模式可能没有，
/// 回退到会话本地名保证「非特权环境也能跑起来」，代价是跨会话探测不到（弱信号降级）+ 诊断留痕。
/// 双实例防护不回退：Global 名被占（连打开都被拒）时直接失败，绝不静默换本地名共存。
/// </para>
/// </remarks>
internal sealed class GuardianProcess
{
    private readonly GuardianAliveMutex _aliveMutex;
    private readonly DeviceAccessMutex _deviceLock;

    /// <summary>
    /// 按给定装配件创建（M5 批次 2 独立审核修订 C 的接缝）：internal 供测试注入
    /// 临时目录路径、内存审计头存储与本地名互斥体，直接钉死 <see cref="WriteStopTail"/>
    /// 的停机尾语义（生产入口一律走 <see cref="Build"/>）。
    /// </summary>
    internal GuardianProcess(
        HostPaths paths,
        GuardianAliveMutex aliveMutex,
        DeviceAccessMutex deviceLock,
        GuardianAuditSink audit,
        GuardianRuntime runtime)
    {
        Paths = paths;
        _aliveMutex = aliveMutex;
        _deviceLock = deviceLock;
        Audit = audit;
        Runtime = runtime;
    }

    /// <summary>路径集（自检与诊断用）。</summary>
    public HostPaths Paths { get; }

    /// <summary>审计链。</summary>
    public GuardianAuditSink Audit { get; }

    /// <summary>运行时（tick 循环宿主）。</summary>
    public GuardianRuntime Runtime { get; }

    /// <summary>装配 + 自检。失败抛异常（入口折成退出码 1）。</summary>
    /// <param name="warnSink">
    /// 诊断回调（N32）；<c>null</c> = 生产默认通道（stderr + <c>logs\guardian.log</c>）。
    /// <b>不能命名为 <c>warn</c></b>：本方法体内已有同名局部变量，会 CS0136。
    /// </param>
    /// <remarks>
    /// 控制台模式下 stderr 有终端接着，服务模式下没有——所以默认通道除了 stderr 还要落盘，
    /// 否则"判死过几次、为什么回退失败"在服务模式下完全不可考。
    /// </remarks>
    public static GuardianProcess Build(Action<string>? warnSink = null)
    {
        var paths = HostPaths.Default;
        var time = TimeProvider.System;
        var warn = CreateWarnSink(warnSink, time, Console.Error, GuardianWarnLog.For(paths));

        // ── Guardian.Alive（服务每拍探测它；缺席只告警，绝不反向拉起——单向性）。
        var aliveMutex = CreateAliveMutex(warn);

        // ── 设备锁（回退时抢；同一实例同时交给回退执行器与停机尾的兜底释放，见 WriteStopTail）。
        var deviceLock = CreateDeviceLock(warn);

        // ── 审计链（guardian 独立链；目录不可用 = 配置错误，构造时即抛）。
        var audit = new GuardianAuditSink(paths, warn);

        // ── 存活判定：服务 Alive 互斥体（Global 名；UAE 按在场处理）+ 心跳读数。
        var reader = new HeartbeatReader(paths.HeartbeatFile);
        var probe = new LivenessProbe(
            reader.Read,
            () => GuardianAliveMutex.Exists(ServiceAliveMutex.GlobalMutexName));

        var machine = new GuardianStateMachine();
        var fallback = new FallbackExecutor(
            deviceLock,
            new GuardianCapabilityGate(paths, warn),
            () => new GuardianDeviceStack());
        var status = new ServiceControllerStatusQuery();
        var restarter = new ServiceRestarter(new ServiceControllerStartAttempt(), status);

        var runtime = new GuardianRuntime(new GuardianRuntimeParts
        {
            Time = time,
            Probe = probe,
            Machine = machine,
            Fallback = fallback,
            Restarter = restarter,
            Audit = audit,
            Status = status,
            TargetServiceName = Program.TargetServiceName,
            Warn = warn,
        });

        return new GuardianProcess(paths, aliveMutex, deviceLock, audit, runtime);
    }

    /// <summary>
    /// 写 guardian-stop 审计尾。<b>必须在 tick 已停之后调用</b>（顺序语义见调用方注释）；
    /// 设备锁的释放也在这里——若回退线程因实现缺陷没还锁，停机路径兜底归还。
    /// </summary>
    public void WriteStopTail()
    {
        if (_deviceLock.IsHeld && !_deviceLock.TryRelease())
        {
            Console.Error.WriteLine("AOOSTAR.Guardian: 停机时设备锁释放失败（非属主线程），锁将随进程退出由内核回收。");
        }

        Audit.TryAppend(
            TimeProvider.System.GetUtcNow(),
            "guardian-stop",
            "Guardian 已停止（tick 已停、互斥体待释放）",
            ErrorCode.Ok);
    }

    /// <summary>释放 Guardian.Alive 与设备锁句柄（审计尾之后；服务下一拍将探测到 Guardian 缺席 → 告警）。</summary>
    public void DisposeResources()
    {
        _deviceLock.Dispose();
        _aliveMutex.Dispose();
    }

    /// <summary>
    /// 组装诊断通道：注入了 <paramref name="warnSink"/> 就整条交给它，否则 stderr + 文件双写（N32）。
    /// </summary>
    /// <param name="warnSink">调用方注入的诊断回调；<c>null</c> = 走默认通道。</param>
    /// <param name="time">时钟（时间戳用；测试注入假时钟）。</param>
    /// <param name="console">stderr（控制台模式下有人看，服务模式下被 SCM 丢弃）。</param>
    /// <param name="log">落盘通道。</param>
    /// <remarks>
    /// <b>本方法是"注没注入"的唯一判定点</b>：<see cref="Build"/> 只调它一次，默认分支写哪儿由
    /// 调用方（<see cref="Build"/> 传 <see cref="GuardianWarnLog.For"/>）决定——两条分支因此都能
    /// 单点钉住，不必整个跑 <see cref="Build"/>（那会创建 <c>Global\</c> 互斥体、在真实
    /// <c>%ProgramData%</c> 下建审计目录并写 HKLM 审计头，单测不该碰这些）。
    /// <para>
    /// <b>注入时不再落盘</b>：注入方（测试/自检）自己决定去哪，双写会让"注入的通道到底有没有被用上"
    /// 变成不可判定的问题——而且测试不该往真实的 <c>%ProgramData%</c> 里写东西。
    /// </para>
    /// </remarks>
    internal static Action<string> CreateWarnSink(
        Action<string>? warnSink,
        TimeProvider time,
        TextWriter console,
        GuardianWarnLog log)
    {
        if (warnSink is not null)
        {
            return warnSink;
        }

        return message =>
        {
            // 时间戳用 ISO 8601 往返格式（与审计链 <c>ts</c> 同口径）：只写 HH:mm:ss.fff 时
            // 跨天的日志无法定位到哪一天，"最近一次故障前后"这种问题就答不上来。
            string line = time.GetUtcNow().ToString(
                "o",
                System.Globalization.CultureInfo.InvariantCulture) + " [warn] " + message;
            console.WriteLine(line);
            log.Append(line);
        };
    }

    private static GuardianAliveMutex CreateAliveMutex(Action<string> warn)
    {
        try
        {
            return new GuardianAliveMutex();
        }
        catch (UnauthorizedAccessException)
        {
            // 与服务装配同一套双实例防护：Global 对象存在但打不开 = 已有实例，绝不静默换名共存。
            if (GuardianAliveMutex.Exists(GuardianAliveMutex.GlobalMutexName))
            {
                throw new InvalidOperationException(
                    "已有 Guardian 实例在运行（" + GuardianAliveMutex.GlobalMutexName +
                    " 已存在但无权打开）：拒绝回退会话本地名（双实例是部署错误）。");
            }

            warn("alive-mutex-fallback:local-name（Global\\ 需 SeCreateGlobalPrivilege，服务将探测不到本 Guardian）");
            return new GuardianAliveMutex("AOOSTAR.Guardian.Alive");
        }
    }

    private static DeviceAccessMutex CreateDeviceLock(Action<string> warn)
    {
        try
        {
            return new DeviceAccessMutex();
        }
        catch (UnauthorizedAccessException)
        {
            // 回退只在「对象不存在且无权创建」时发生（控制台开发场景）；
            // 服务模式（LocalSystem）恒走 Global。跨进程互斥降级必须可见。
            warn("device-lock-fallback:local-name（Global\\ 需 SeCreateGlobalPrivilege，与服务互斥降级）");
            return new DeviceAccessMutex("AOOSTAR.DeviceAccess");
        }
    }
}
