using System.Reflection;
using AOOSTAR.AgentService.Composition;
using AOOSTAR.AgentService.Host;
using AOOSTAR.AgentService.ServiceControl;

namespace AOOSTAR.AgentService;

/// <summary>
/// 进程入口（SDS §5.4；<b>唯一</b>入口，不在此文件外另建第二个 Main）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么控制台模式是一等公民而不是调试补丁</b>：目标机没有 .NET 运行时（用私有运行时目录
/// + 已签名 <c>dotnet.exe</c> 加载我们的 DLL），USB/远程调试与端到端测试都只能靠
/// 「起一个前台进程并继承 stdout」。因此两条路径走<b>同一套</b>装配与宿主，
/// 只有入口、控制通道（SCM 控制码 vs <c>Ctrl+C</c>）与退出方式不同。
/// </para>
/// <para>
/// <b>退出码</b>：<c>0</c> 正常；<c>1</c> 配置错误 / 装配失败 / 启动方式错误；
/// <c>2</c> 已进入只读安全模式（崩溃熔断）。这些值在 SCM 里以
/// <c>ERROR_SERVICE_SPECIFIC_ERROR</c> 的 <c>dwServiceSpecificExitCode</c> 出现，
/// 因此可以直接被安装脚本与运维读懂。
/// </para>
/// </remarks>
internal static class Program
{
    private static int Main(string[] args)
    {
        UseUtf8Console();
        var options = CommandLineOptions.Parse(args);

        if (options.Error is { } parseError)
        {
            Console.Error.WriteLine("AOOSTAR.AgentService: " + parseError);
            Console.Error.WriteLine();
            Console.Out.WriteLine(CommandLineOptions.HelpText);
            return 1;
        }

        if (options.ShowHelp)
        {
            Console.Out.WriteLine(CommandLineOptions.HelpText);
            return 0;
        }

        if (options.ShowVersion)
        {
            Console.Out.WriteLine(VersionText());
            return 0;
        }

        return options.Mode == HostMode.Console ? RunConsole() : RunService();
    }

    /// <summary>
    /// 把控制台输出固定成 UTF-8。
    /// </summary>
    /// <remarks>
    /// <b>为什么必须显式设</b>：中文 Windows 的默认控制台代码页是 936（GBK），而现场
    /// 「把输出贴进工单 / 用 SSH 抓日志」几乎都是按 UTF-8 解码的 —— 不设就会得到一屏乱码，
    /// 而被乱码掩掉的往往正是那条关键诊断。设失败（没有控制台句柄，例如服务模式）时忽略。
    /// </remarks>
    private static void UseUtf8Console()
    {
        try
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            Console.InputEncoding = System.Text.Encoding.UTF8;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
        {
            // 收敛理由：没有真实控制台（服务模式、重定向到已关闭的句柄）时不设即可，
            // 输出仍然可用（只是编码取决于宿主）。这不是错误。
        }
    }

    /// <summary>服务模式：把控制权交给 SCM（本调用阻塞到服务停止）。</summary>
    private static int RunService() =>
        new ServiceControlDispatcher(CommandLineOptions.ServiceName, CreateHost).Run();

    /// <summary>前台控制台模式：<c>Ctrl+C</c> 触发优雅停止。</summary>
    private static int RunConsole()
    {
        ServiceComposition composition;
        try
        {
            composition = ServiceComposition.Build();
        }
        catch (HostConfigurationException ex)
        {
            // 配置错误 → 退出码 1（与「驱动不可用」的只读降级严格区分）。
            Console.Error.WriteLine("AOOSTAR.AgentService: 配置错误：" + ex.Message);
            return 1;
        }

        // 装配自检：缺一个依赖就 FailFast 并点名（生产入口才这么做，测试用 Missing 断言）。
        composition.VerifyWiringOrFailFast();

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            // 取消默认的「立即终止」，走优雅停止：停机路径要做 SetDefault + 读回 + 审计尾。
            e.Cancel = true;
            Console.Out.WriteLine("AOOSTAR.AgentService: 收到 Ctrl+C，开始优雅停止…");
            cts.Cancel();
        };

        var host = composition.CreateHost();

        try
        {
            int startCode;
            try
            {
                startCode = host.StartAsync(cts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                // 启动阶段就被 Ctrl+C 打断：没有「就绪」可报告，正常退出。
                Console.Out.WriteLine("AOOSTAR.AgentService: 启动已取消。");
                return 0;
            }

            if (startCode is not (0 or 2))
            {
                Console.Error.WriteLine("AOOSTAR.AgentService: 启动失败，退出码 " + startCode + "。");
                return startCode;
            }

            Console.Out.WriteLine(
                startCode == 2
                    ? "AOOSTAR.AgentService: 已进入只读安全模式（崩溃熔断，连续 3 次未就绪就退出）。按 Ctrl+C 停止。"
                    : "AOOSTAR.AgentService: 就绪（只读降级也是正常运行态）。按 Ctrl+C 停止。");

            // 第二条停止通道：stdin 里的 q/quit/exit。
            // 存在的理由不是「方便」：SSH 没有 pty 时收不到 Ctrl+C，自动化脚本也无法向子进程发控制台事件
            // （本机实测 GenerateConsoleCtrlEvent 在当前会话里连 PowerShell 都不响应）。
            // 没有这条通道，控制台模式在这些场景里就只剩 taskkill —— 而强杀会把硬件留在软件占空比上。
            var inputProbe = Task.Run(() => WatchStopCommands(cts));

            try
            {
                Task.Delay(Timeout.InfiniteTimeSpan, cts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                // Ctrl+C / q 的正常出口。
            }

            _ = inputProbe;

            Console.Out.WriteLine("AOOSTAR.AgentService: 正在停止…");
            host.StopAsync(AgentHostOptions.Default.StopGrace, CancellationToken.None).GetAwaiter().GetResult();
            Console.Out.WriteLine("AOOSTAR.AgentService: 已停止（退出码 " + startCode + "）。");
            return startCode;
        }
        finally
        {
            host.DisposeAsync().AsTask().GetAwaiter().GetResult();
            composition.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>
    /// 从 stdin 读停止命令（<c>q</c> / <c>quit</c> / <c>exit</c>）。
    /// </summary>
    /// <remarks>
    /// <b>EOF 不算停止请求</b>：控制台模式经常被以 <c>&lt; /dev/null</c>（或任何立即关闭的管道）启动，
    /// 把 EOF 当停止会让进程一起来就退出 —— 那看起来像「启动失败」，而真相是「没人给它输入」。
    /// 只有明确的一行命令才触发停止。
    /// </remarks>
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
                if (!IsStopCommand(command))
                {
                    continue;
                }

                Console.Out.WriteLine("AOOSTAR.AgentService: 收到停止命令（" + command + "），开始优雅停止…");
                cts.Cancel();
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // 收敛理由：没有可用 stdin（服务模式、句柄已关闭）时这条通道天然不可用，
            // 它只是一个便利通道，不能因此影响 Ctrl+C 与主循环。
        }
    }

    private static bool IsStopCommand(string command) =>
        command.Equals("q", StringComparison.OrdinalIgnoreCase) ||
        command.Equals("quit", StringComparison.OrdinalIgnoreCase) ||
        command.Equals("exit", StringComparison.OrdinalIgnoreCase);

    /// <summary>装配 + 自检 + 建宿主（服务模式在 <c>ServiceMain</c> 里调用）。</summary>
    private static IAgentHost CreateHost()
    {
        var composition = ServiceComposition.Build();
        composition.VerifyWiringOrFailFast();

        return composition.CreateHost();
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

        return "AOOSTAR.AgentService " + version + " (pid " + Environment.ProcessId + ")";
    }
}
