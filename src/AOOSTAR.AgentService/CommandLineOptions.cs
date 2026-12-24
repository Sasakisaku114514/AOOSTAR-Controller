namespace AOOSTAR.AgentService;

/// <summary>宿主运行模式（SDS §5.4 的「服务」，加一条一等公民的控制台路径）。</summary>
public enum HostMode
{
    /// <summary>Windows 服务（由 SCM 启动，走 <c>StartServiceCtrlDispatcherW</c>）。</summary>
    Service = 0,

    /// <summary>控制台（前台进程，<c>Ctrl+C</c> 停止）。</summary>
    Console = 1,
}

/// <summary>
/// 命令行解析结果（<b>纯逻辑</b>，可单测）。
/// </summary>
/// <param name="Mode">运行模式。</param>
/// <param name="ShowHelp">是否请求帮助。</param>
/// <param name="ShowVersion">是否请求版本。</param>
/// <param name="Error">解析错误（非 <c>null</c> 时调用方应以退出码 1 退出）。</param>
public sealed record CommandLineOptions(HostMode Mode, bool ShowHelp, bool ShowVersion, string? Error)
{
    /// <summary>服务名（与安装脚本 <c>sc create</c> 的名字必须一致）。</summary>
    public const string ServiceName = "AOOSTARControllerAgentService";

    /// <summary>逐行帮助文本。</summary>
    public const string HelpText =
        """
        AOOSTARController.AgentService — 风扇与功耗控制的服务宿主

        用法:
          AOOSTARController.AgentService              以 Windows 服务方式运行（由 SCM 启动）
          AOOSTARController.AgentService --console    前台控制台模式（Ctrl+C 优雅停止）
          AOOSTARController.AgentService -c           同上
          AOOSTARController.AgentService --version    显示版本
          AOOSTARController.AgentService --help       显示本帮助

        退出码:
          0  正常
          1  配置错误 / 装配失败 / 启动方式错误
          2  已进入只读安全模式（崩溃熔断，连续 3 次未就绪就退出）

        说明:
          控制台模式是一等公民：目标机可能没有 .NET 运行时（用私有运行时目录），
          USB/远程调试与端到端测试都依赖它。两者走同一套宿主与装配，只有入口不同。
          控制台模式下除了 Ctrl+C，还可以输入 q 回车停止（SSH 无 pty 或自动化脚本用）。
        """;

    /// <summary>解析命令行。</summary>
    /// <remarks>
    /// 未知参数一律<b>报错而不是忽略</b>：<c>--consle</c> 这种拼写错误如果被静默忽略，
    /// 进程会以服务模式启动、在控制台里立刻因为「不是 SCM 启动」而退出 ——
    /// 现场很难从这条线索反推到自己拼错了参数。
    /// </remarks>
    public static CommandLineOptions Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var mode = HostMode.Service;
        var help = false;
        var version = false;

        foreach (var arg in args)
        {
            switch (arg)
            {
                case "--console":
                case "-c":
                    mode = HostMode.Console;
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
                    return new CommandLineOptions(
                        mode,
                        ShowHelp: false,
                        ShowVersion: false,
                        Error: "未知参数：" + arg);
            }
        }

        return new CommandLineOptions(mode, help, version, Error: null);
    }
}
