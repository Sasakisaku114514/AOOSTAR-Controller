// 子进程执行器（N19）：把"跑一个子进程并按行读输出"从 Program 里摘出来。
//
// 为什么摘出来：超时/取消要能被真实断言（起一个长睡子进程、200 ms 后 Kill），而 Program 里
// 的 RunStreaming 依赖窗口、安装输出缓冲等一堆宿主状态，没法在单测里跑。
//
// **硬约束（source-link 的代价，改动前必读）**：
//   本文件会被 tests/AOOSTAR.Tools.Tests 以 <Compile Include> 链进测试程序集。
//   因此它**只允许**依赖 System.Diagnostics.Process 与调用方注入的委托（onLine），
//   **不得引用** Program 的私有嵌套类型（Native / SafeLog / SetupUi / InstallOutput）或
//   Program 的任何静态成员——测试程序集里没有 Program，引用一个就编译不过。
//   需要日志、进度解析、输出累积之类的事，一律由调用方在 onLine 里做。
//
// 超时**不在这里判**：Kill 由调用方在"等够了"之后主动调用（SDS §2.4）。
// 放在这里做超时会逼本文件引入计时策略与错误文案，而那些都属于宿主的口径。
using System.Diagnostics;
using System.Text;

namespace AOOSTAR.Setup;

/// <summary>一次子进程执行的结果：退出码 + 合并后的输出（stdout 原序，stderr 附在末尾）。</summary>
internal readonly record struct ProcessRunResult(int Code, string Output);

/// <summary>
/// 执行子进程并支持外部中断。<see cref="Kill"/> 可在另一个线程上调用（超时由调用方计时）。
/// </summary>
internal interface IProcessRunner
{
    /// <summary>
    /// 同步跑完 <paramref name="exe"/>（阻塞到进程退出）。每读到一行 stdout 就回调
    /// <paramref name="onLine"/>（在读取线程上，调用方自行加锁）。
    /// </summary>
    /// <param name="exe">可执行文件，例如 <c>cmd.exe</c>。</param>
    /// <param name="args">整串参数（不做二次拆分，与 <see cref="ProcessStartInfo.Arguments"/> 同义）。</param>
    /// <param name="workingDir">工作目录；子进程里的相对路径以它为基准。</param>
    /// <param name="onLine">逐行回调（不含行尾换行符）。</param>
    ProcessRunResult Run(string exe, string args, string workingDir, Action<string> onLine);

    /// <summary>杀掉当前子进程（及其子进程树）。进程已退出时是空操作。</summary>
    void Kill();
}

/// <summary><see cref="IProcessRunner"/> 的默认实现：单个 <see cref="Process"/> + 异步读流。</summary>
/// <remarks>
/// <b>一个实例只服务一次 <see cref="Run"/></b>：<see cref="Kill"/> 是粘性的（杀过就一直杀），
/// 输出缓冲也按单次执行累积。调用方每次执行新建一个实例即可（Setup 的 RunStreaming 就是这么做的）。
/// </remarks>
internal sealed class ProcessRunner : IProcessRunner
{
    private readonly object _gate = new();
    private readonly StringBuilder _output = new();
    private Process? _process;
    private bool _killed;

    /// <inheritdoc />
    public ProcessRunResult Run(string exe, string args, string workingDir, Action<string> onLine)
    {
        ArgumentException.ThrowIfNullOrEmpty(exe);
        ArgumentNullException.ThrowIfNull(onLine);

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        using Process process = Process.Start(psi)
            ?? throw new InvalidOperationException("进程启动失败：" + exe);

        try
        {
            lock (_output)
            {
                _ = _output.Clear();
            }

            // Kill 可能比 Run 早到（调用方计时到点、子进程还没起来）：记下意图，起来就杀掉。
            lock (_gate)
            {
                if (_killed)
                {
                    TryKill(process);
                }
                else
                {
                    _process = process;
                }
            }

            // stderr 必须异步读到底：两根管道都不读会互相等死锁（旧实现的注释里踩过这个坑）。
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();

            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null)
                {
                    return; // 流结束标记
                }

                lock (_output)
                {
                    _ = _output.AppendLine(e.Data);
                }

                onLine(e.Data);
            };

            process.BeginOutputReadLine();
            string stderr = stderrTask.GetAwaiter().GetResult();
            process.WaitForExit();

            string stdout;
            lock (_output)
            {
                stdout = _output.ToString();
            }

            string combined = stdout +
                (stderr.Length > 0 ? Environment.NewLine + "[stderr]" + Environment.NewLine + stderr : "");
            return new ProcessRunResult(process.ExitCode, combined);
        }
        finally
        {
            // 先摘掉引用再 Dispose：否则 Kill 晚到一步就会打在已释放的 Process 上。
            lock (_gate)
            {
                if (ReferenceEquals(_process, process))
                {
                    _process = null;
                }
            }
        }
    }

    /// <inheritdoc />
    public void Kill()
    {
        Process? target;
        lock (_gate)
        {
            _killed = true;
            target = _process;
        }

        if (target is not null)
        {
            TryKill(target);
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            // 整棵树：Setups 调的是 cmd.exe /c install.cmd，真正干活的是它的孙进程
            // （powershell.exe → install.ps1）。只杀 cmd 会留下孤儿安装脚本继续改文件。
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException
                                       or System.ComponentModel.Win32Exception)
        {
            // 已经退出 / 已经释放 / 没权限：都只可能是"目标不在了"，不是本函数的失败。
        }
    }
}
