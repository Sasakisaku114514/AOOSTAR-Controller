using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace AOOSTAR.AgentService.Smart;

/// <summary>
/// <see cref="ICdiProcessLauncher"/> 的生产实现：计划任务提供 Session 0 窗口站，
/// 启动脚本用 <c>Process.Start(UseShellExecute=false)</c> 回传精确 PID，随后只等待/清理该 PID。
/// </summary>
/// <remarks>
/// 不能按进程名轮询：CDI 可能在首次轮询前已经退出，而用户自装的同名实例又会把等待变成假成功。
/// 也不能按名字强杀：那会杀用户自己的 CrystalDiskInfo。这里在任务启动前删除旧 PID 文件，
/// 由任务内脚本记录刚创建子进程的 PID；清理前再次核对模块路径等于本次运行目录的 exe。
/// </remarks>
public sealed class SystemCdiProcessLauncher : ICdiProcessLauncher
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan MaximumCleanupReserve = TimeSpan.FromMilliseconds(1500);

    private const string TaskPrefix = "AOOSTARCdiRun-";
    private const string LauncherScriptName = "run-cdi.cmd";
    private const string PidFileName = "run-cdi.pid";

    private readonly ICdiTaskPlatform _platform;

    /// <summary>生产构造；平台抽象仅用于确定性测试，不启动真实 CDI。</summary>
    public SystemCdiProcessLauncher() : this(new WindowsCdiTaskPlatform())
    {
    }

    internal SystemCdiProcessLauncher(ICdiTaskPlatform platform) => _platform = platform;

    /// <inheritdoc />
    public async Task<CdiProcessRunResult> RunAsync(
        string executablePath,
        string arguments,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        var started = Stopwatch.StartNew();
        var cleanupReserve = TimeSpan.FromTicks(Math.Min(MaximumCleanupReserve.Ticks, timeout.Ticks / 4));
        var executionTimeout = timeout - cleanupReserve;
        var taskName = TaskPrefix + Guid.NewGuid().ToString("N")[..8];
        var scriptPath = Path.Combine(workingDirectory, LauncherScriptName);
        var pidPath = Path.Combine(workingDirectory, PidFileName);
        ICdiProcessHandle? ownedProcess = null;
        CdiProcessRunResult? result = null;
        var createAttempted = false;
        var processLaunchAccepted = false;
        var scriptWriteAttempted = false;
        var pidFileDeleted = false;
        var processIdentityRejected = false;
        var processExitConfirmed = false;
        int? pid = null;

        try
        {
            // PID 文件必须先删：旧文件会让本次运行误杀上一轮遗留 PID（PID 还可能已被复用）。
            if (!_platform.DeleteFile(pidPath))
            {
                return CdiProcessRunResult.LaunchFailed("pid-file-delete-failed");
            }

            // 只有旧 PID 文件确认删除后，finally 才可以读取 PID；否则可能把上一轮复用的 PID 当成本轮子进程。
            pidFileDeleted = true;
            scriptWriteAttempted = true;
            File.WriteAllText(scriptPath, BuildLauncherScript(executablePath, arguments, workingDirectory, pidPath));

            createAttempted = true;
            var create = await _platform.RunToolAsync("schtasks.exe",
                "/create /tn " + taskName + " /tr \"" + scriptPath + "\" /sc once /st 00:00 /ru SYSTEM /f",
                Remaining(executionTimeout, started), ct).ConfigureAwait(false);
            if (!create.Success)
            {
                result = CdiProcessRunResult.LaunchFailed("schtasks-create-failed:" + create.Error);
            }
            else
            {
                var run = await _platform.RunToolAsync("schtasks.exe", "/run /tn " + taskName,
                    Remaining(executionTimeout, started), ct).ConfigureAwait(false);
                if (!run.Success)
                {
                    result = CdiProcessRunResult.LaunchFailed("schtasks-run-failed:" + run.Error);
                }
                else
                {
                    processLaunchAccepted = true;
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(Remaining(executionTimeout, started));

                    try
                    {
                        while (true)
                        {
                            deadline.Token.ThrowIfCancellationRequested();
                            pid ??= _platform.TryReadPid(pidPath);
                            if (pid is null)
                            {
                                // 任务已接受但脚本还没写下 PID：继续等，不能按名字猜进程。
                                await _platform.DelayAsync(PollInterval, deadline.Token).ConfigureAwait(false);
                                continue;
                            }

                            var open = _platform.TryOpenOwnedProcess(pid.Value, executablePath, out ownedProcess);
                            if (open == CdiOwnedProcessOpenResult.AlreadyExited)
                            {
                                // 进程在首次轮询前退出也是正常结束；退出码不参与 CDI 成功判定。
                                processIdentityRejected = true;
                                processExitConfirmed = true;
                                result = CdiProcessRunResult.Exited(0);
                                break;
                            }

                            if (open != CdiOwnedProcessOpenResult.Opened)
                            {
                                processIdentityRejected = true;
                                result = CdiProcessRunResult.LaunchFailed("owned-process-" + open.ToString().ToLowerInvariant());
                                break;
                            }

                            if (ownedProcess!.HasExited)
                            {
                                processExitConfirmed = true;
                                result = CdiProcessRunResult.Exited(0);
                                break;
                            }

                            await _platform.DelayAsync(PollInterval, deadline.Token).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        if (ct.IsCancellationRequested)
                        {
                            throw;
                        }

                        result = CdiProcessRunResult.TimedOut();
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or NotSupportedException or Win32Exception or InvalidOperationException)
        {
            result = CdiProcessRunResult.LaunchFailed("launcher-io-failed:" + ex.GetType().Name);
        }
        finally
        {
            var cleanupFailures = new List<string>();
            CdiToolResult? endResult = null;
            var processKilled = false;

            if (createAttempted)
            {
                // 创建命令超时也可能已经成功；一律尝试结束和删除任务，避免遗留 SYSTEM 计划任务。
                endResult = await RunCleanupToolAsync(_platform, "schtasks.exe", "/end /tn " + taskName,
                    cleanupReserve / 3).ConfigureAwait(false);
            }

            try
            {
                ICdiProcessHandle? cleanupProcess = ownedProcess;
                if (cleanupProcess is null && pidFileDeleted && !processIdentityRejected)
                {
                    // 取消/异常可能发生在首次打开进程之前；仍只认脚本写下的精确 PID 和模块路径。
                    pid ??= _platform.TryReadPid(pidPath);
                    if (pid is int ownedPid)
                    {
                        var open = _platform.TryOpenOwnedProcess(ownedPid, executablePath, out cleanupProcess);
                        if (open == CdiOwnedProcessOpenResult.AlreadyExited)
                        {
                            processExitConfirmed = true;
                        }
                        else if (open != CdiOwnedProcessOpenResult.Opened)
                        {
                            cleanupFailures.Add("owned-process-" + open.ToString().ToLowerInvariant());
                        }
                    }
                }

                if (cleanupProcess is not null)
                {
                    try
                    {
                        if (processExitConfirmed || TryCheckExited(cleanupProcess, cleanupFailures))
                        {
                            processExitConfirmed = true;
                        }
                        else
                        {
                            try
                            {
                                cleanupProcess.KillTree();
                                processKilled = true;
                            }
                            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception
                                                           or NotSupportedException or UnauthorizedAccessException
                                                           or IOException)
                            {
                                cleanupFailures.Add("owned-process-kill-failed:" + ex.GetType().Name);
                            }

                            try
                            {
                                if (cleanupProcess.WaitForExit((int)(cleanupReserve / 3).TotalMilliseconds))
                                {
                                    processExitConfirmed = true;
                                }
                                else
                                {
                                    cleanupFailures.Add("owned-process-wait-timeout");
                                    processExitConfirmed = TryCheckExited(cleanupProcess, cleanupFailures);
                                }
                            }
                            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception
                                                           or NotSupportedException or UnauthorizedAccessException
                                                           or IOException)
                            {
                                cleanupFailures.Add("owned-process-wait-failed:" + ex.GetType().Name);
                            }
                        }
                    }
                    finally
                    {
                        if (!ReferenceEquals(cleanupProcess, ownedProcess))
                        {
                            TryDisposeProcess(cleanupProcess);
                        }
                    }
                }

                if (pid is not null && !processExitConfirmed)
                {
                    cleanupFailures.Add("owned-process-exit-unconfirmed");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or NotSupportedException or Win32Exception or InvalidOperationException)
            {
                cleanupFailures.Add("cleanup-process-failed:" + ex.GetType().Name);
            }
            finally
            {
                TryDisposeProcess(ownedProcess);

                // /end 对自然退出的任务可返回“任务未运行”；若进程是被强杀的或身份不明，则必须报告。
                if (endResult is { Success: false } && (!processExitConfirmed || processKilled))
                {
                    cleanupFailures.Add("schtasks-end-failed:" + endResult.Error);
                }

                if (createAttempted)
                {
                    var deleteResult = await RunCleanupToolAsync(_platform, "schtasks.exe",
                        "/delete /tn " + taskName + " /f", cleanupReserve / 3).ConfigureAwait(false);
                    if (!deleteResult.Success)
                    {
                        cleanupFailures.Add("schtasks-delete-failed:" + deleteResult.Error);
                    }
                }

                if (scriptWriteAttempted)
                {
                    TryDeleteCleanupFile(_platform, scriptPath, "script-file-delete-failed", cleanupFailures);
                }

                // 即使 pid=null，脚本也可能已经创建了一个身份未写入的 CDI；不得把残留输出留给下一轮。
                var ownedOutput = Path.Combine(workingDirectory, "DiskInfo.txt");
                if (pid is null)
                {
                    TryDeleteCleanupFile(_platform, ownedOutput, "output-file-delete-failed", cleanupFailures);
                }

                // PID 是下轮唯一的安全线索：只有已确认退出的本轮进程，且其它清理均未失败时才删除。
                // 身份不明、仍存活或清理失败时保留它，绝不复用 PID 去杀一个可能已被系统回收的进程。
                if (processExitConfirmed && cleanupFailures.Count == 0 && pidFileDeleted && pid is not null)
                {
                    TryDeleteCleanupFile(_platform, pidPath, "pid-file-delete-failed", cleanupFailures);
                }

                // 取消仍原样上抛；非取消路径把清理失败显式返回，避免把残留误报为成功/超时。
                if (result is not null && cleanupFailures.Count > 0 && !ct.IsCancellationRequested)
                {
                    var cleanupReason = string.Join(';', cleanupFailures);
                    result = CdiProcessRunResult.CleanupFailed(result.Failure is null
                        ? cleanupReason
                        : result.Failure + ";" + cleanupReason);
                }

                if (processLaunchAccepted && pid is null && result is not null && !ct.IsCancellationRequested)
                {
                    // 任务已接受却始终没有精确 PID：不能把超时/退出当成身份已闭环的成功运行。
                    result = CdiProcessRunResult.CleanupFailed(result.Failure is null
                        ? "owned-process-pid-missing"
                        : result.Failure + ";owned-process-pid-missing");
                }
            }
        }

        return result!;
    }

    private static async Task<CdiToolResult> RunCleanupToolAsync(
        ICdiTaskPlatform platform,
        string fileName,
        string arguments,
        TimeSpan timeout)
    {
        try
        {
            // 清理不使用调用方 token；外部取消也必须尽力完成，但不能改写调用的取消语义。
            return await platform.RunToolAsync(fileName, arguments, timeout, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException
                                       or NotSupportedException or Win32Exception or InvalidOperationException)
        {
            return new CdiToolResult(false, ex.GetType().Name);
        }
    }

    private static bool TryCheckExited(ICdiProcessHandle process, List<string> failures)
    {
        try
        {
            return process.HasExited;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException
                                       or UnauthorizedAccessException or IOException)
        {
            failures.Add("owned-process-state-failed:" + ex.GetType().Name);
            return false;
        }
    }

    private static void TryDisposeProcess(ICdiProcessHandle? process)
    {
        try
        {
            process?.Dispose();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // 句柄释放失败不能阻止剩余清理，更不能改写调用方取消语义。
        }
    }

    private static bool TryDeleteCleanupFile(
        ICdiTaskPlatform platform,
        string path,
        string failure,
        List<string> failures)
    {
        try
        {
            if (platform.DeleteFile(path))
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or InvalidOperationException or Win32Exception)
        {
            failures.Add(failure + ":" + ex.GetType().Name);
            return false;
        }

        failures.Add(failure);
        return false;
    }

    private static async Task<CdiToolResult> RunToolAsync(
        string fileName,
        string arguments,
        TimeSpan timeout,
        CancellationToken ct)
    {
        if (timeout <= TimeSpan.Zero)
        {
            return new CdiToolResult(false, "budget-expired");
        }

        try
        {
            using var p = Process.Start(new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (p is null)
            {
                return new CdiToolResult(false, "start-returned-null");
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);
            var stdout = p.StandardOutput.ReadToEndAsync(deadline.Token);
            var stderr = p.StandardError.ReadToEndAsync(deadline.Token);
            try
            {
                // WaitForExitAsync 的完成才是退出事实；旧实现忽略 int WaitForExit 的 bool 返回值，
                // 会把仍然运行的 schtasks 当成成功或失败继续往下走。
                await p.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                var error = (await stderr.ConfigureAwait(false)).Trim();
                _ = await stdout.ConfigureAwait(false);
                return p.ExitCode == 0
                    ? new CdiToolResult(true, string.Empty)
                    : new CdiToolResult(false, error.Length > 0
                        ? error
                        : "exit=" + p.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested)
                {
                    throw;
                }

                KillTree(p);
                var exited = p.WaitForExit(500);
                return new CdiToolResult(false, exited ? "tool-timeout" : "tool-timeout-kill-failed");
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException
                                       or IOException or UnauthorizedAccessException)
        {
            return new CdiToolResult(false, ex.GetType().Name);
        }
    }

    private static TimeSpan Remaining(TimeSpan timeout, Stopwatch started) =>
        timeout - started.Elapsed > TimeSpan.Zero ? timeout - started.Elapsed : TimeSpan.Zero;

    private static string BuildLauncherScript(
        string executablePath,
        string arguments,
        string workingDirectory,
        string pidPath)
    {
        // 计划任务只启动 cmd；cmd 再直接调用 PowerShell。PowerShell 内使用 Process.Start
        // （UseShellExecute=false），既保留任务窗口站，又能取得刚创建 CDI 的精确 PID。
        var command = "$ErrorActionPreference='Stop';"
            + "$psi=[System.Diagnostics.ProcessStartInfo]::new();"
            + "$psi.FileName=" + Quote(executablePath) + ";"
            + "$psi.Arguments=" + Quote(arguments) + ";"
            + "$psi.WorkingDirectory=" + Quote(workingDirectory) + ";"
            + "$psi.UseShellExecute=$false;$psi.CreateNoWindow=$true;"
            + "$p=[System.Diagnostics.Process]::Start($psi);"
            + "if($null -eq $p){exit 2};"
            + "Set-Content -LiteralPath " + Quote(pidPath) + " -Value $p.Id -Encoding ascii;"
            + "try{$p.WaitForExit();$code=$p.ExitCode}finally{$p.Dispose()};exit $code;";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
        return "@echo off" + Environment.NewLine
            + "powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand "
            + encoded + Environment.NewLine;
    }

    private static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // 进程已自行退出：无需处理。
        }
    }

    internal sealed class WindowsCdiTaskPlatform(Func<int, Process>? getProcessById = null) : ICdiTaskPlatform
    {
        private readonly Func<int, Process> _getProcessById = getProcessById ?? Process.GetProcessById;

        public Task<CdiToolResult> RunToolAsync(
            string fileName,
            string arguments,
            TimeSpan timeout,
            CancellationToken ct) =>
            SystemCdiProcessLauncher.RunToolAsync(fileName, arguments, timeout, ct);

        public Task DelayAsync(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);

        public int? TryReadPid(string path)
        {
            try
            {
                return int.TryParse(File.ReadAllText(path).Trim(), out var pid) && pid > 0 ? pid : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        public CdiOwnedProcessOpenResult TryOpenOwnedProcess(
            int pid,
            string expectedPath,
            out ICdiProcessHandle? process)
        {
            process = null;
            Process candidate;
            try
            {
                candidate = _getProcessById(pid);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                return CdiOwnedProcessOpenResult.AlreadyExited;
            }
            catch (Exception ex) when (ex is Win32Exception or NotSupportedException or UnauthorizedAccessException)
            {
                return CdiOwnedProcessOpenResult.AccessDenied;
            }

            try
            {
                try
                {
                    var actualPath = candidate.MainModule?.FileName;
                    if (actualPath is null
                        || !string.Equals(Path.GetFullPath(actualPath), Path.GetFullPath(expectedPath),
                            StringComparison.OrdinalIgnoreCase))
                    {
                        candidate.Dispose();
                        return CdiOwnedProcessOpenResult.PathMismatch;
                    }

                    process = new WindowsCdiProcessHandle(candidate);
                    return CdiOwnedProcessOpenResult.Opened;
                }
                catch
                {
                    candidate.Dispose();
                    throw;
                }
            }
            catch (Exception ex) when (ex is Win32Exception or NotSupportedException or UnauthorizedAccessException)
            {
                return CdiOwnedProcessOpenResult.AccessDenied;
            }
        }

        public bool DeleteFile(string path)
        {
            try
            {
                File.Delete(path);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    private sealed class WindowsCdiProcessHandle(Process process) : ICdiProcessHandle
    {
        public bool HasExited => process.HasExited;

        public bool WaitForExit(int milliseconds) => process.WaitForExit(milliseconds);

        public void KillTree() => SystemCdiProcessLauncher.KillTree(process);

        public void Dispose() => process.Dispose();
    }
}

internal sealed record CdiToolResult(bool Success, string Error);

internal enum CdiOwnedProcessOpenResult
{
    Opened,
    AlreadyExited,
    PathMismatch,
    AccessDenied,
}

internal interface ICdiProcessHandle : IDisposable
{
    bool HasExited { get; }

    bool WaitForExit(int milliseconds);

    void KillTree();
}

internal interface ICdiTaskPlatform
{
    Task<CdiToolResult> RunToolAsync(string fileName, string arguments, TimeSpan timeout, CancellationToken ct);

    Task DelayAsync(TimeSpan delay, CancellationToken ct);

    int? TryReadPid(string path);

    CdiOwnedProcessOpenResult TryOpenOwnedProcess(int pid, string expectedPath, out ICdiProcessHandle? process);

    bool DeleteFile(string path);
}
