using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using AOOSTAR.AgentService.Composition;
using AOOSTAR.AgentService.Host;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure;

namespace AOOSTAR.AgentService.Smart;

/// <summary>
/// <c>smart.detail</c> 的生产实现：把内置 CrystalDiskInfo 复制到可写目录、校验、跑一次
/// <c>/CopyExit</c>、读回 <c>DiskInfo.txt</c> 并解析成一块盘的明细（SDS §3.2）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不在安装目录里直接跑</b>：安装根是只读的（Program Files），而 CDI 会在退出时
/// <b>回写</b> <c>DiskInfo.ini</c>（记住窗口位置、语言），它还会把 <c>DiskInfo.txt</c> 落在
/// 工作目录。直接跑会让"修复安装"的哈希校验永久失败，而且路径里的空格/中文
/// （<c>C:\Program Files\...</c>）在某些 CDI 版本里会被拆参。因此运行目录固定在
/// <c>%ProgramData%\AOOSTARController\cdi-run\</c>，每次缺文件时从安装目录<b>重新复制</b>——
/// 复制的产物可以在下次修复安装时被干净地覆盖，安装目录本身永远不被写。
/// </para>
/// <para>
/// <b>为什么每次执行前都重算 SHA256 并验证 Authenticode</b>（而不是启动时算一次）：
/// 运行目录位于 <c>%ProgramData%</c> 下， Provision 会断开继承并把写权限收紧到服务身份/系统/管理员，
/// 但校验仍是使用前的最后一道闸。SHA256 锁定随包字节，WinVerifyTrust 验证真实信任链与
/// <c>CN=CrystalMark Inc.</c> 签名者；校验不持有文件流，并紧邻启动，避免自校验窗口。
/// </para>
/// <para>
/// <b>超时预算是 8 s 的<b>总</b>预算（不是"排队 8 s + 执行 8 s"）</b>：SDS §3.1 的客户端超时是 15 s，
/// 若排队与执行各允许 8 s，最坏响应会到 16 s —— 客户端先判超时、服务端却成功，
/// 现场只会看到一条"请求超时"而审计里是 <c>ok</c>。因此这里把
/// <see cref="ProtocolOps.SmartDetailServerTimeout"/> 当总预算：排队最多 8 s（超了回
/// <see cref="ErrorCode.DeviceBusy"/>），拿锁后只把<b>剩余</b>时间给子进程。
/// 排队把预算耗尽（剩余 &lt; <see cref="MinimumProcessBudget"/>）同样回 <c>DeviceBusy</c>：
/// 那不是"CDI 慢"，而是"这一拍排不上队"，两者对 UI 的处置不同（前者等下次，后者立刻重试）。
/// </para>
/// <para>
/// <b>为什么不合并并发请求的结果</b>：SDS §3.2 写的是"并发请求合并等待同一结果"。合并只有在
/// <b>同一个盘</b>时才正确——两条不同 SN 的请求共享一次输出，会把 A 盘的 SMART 回给 B 盘，
/// 而且这种错配在响应里完全看不出来（<c>serialMatched=true</c> 照样成立）。按盘身份建缓存又要
/// 引入 TTL，与"不做 TTL 缓存"的裁决直接冲突。因此这里选择<b>串行 + 排队上限</b>：
/// 同一时刻只有一个 CDI 进程，第二个请求排队，排不上就 <c>DeviceBusy</c>（SDS 明确认可的码）。
/// </para>
/// </remarks>
public sealed class CrystalDiskInfoRunner : ISmartDetailPort, IDisposable
{
    /// <summary>随包的可执行文件名（标准版，SDS §2 的 <c>DiskInfo64.exe</c> 在本包内为 <c>DiskInfo64S.exe</c>）。</summary>
    public const string ExecutableFileName = "DiskInfo64S.exe";

    /// <summary>
    /// 内置 exe 的 SHA256（小写十六进制，SDS §3.2 的"内置清单"在本批次里就是这个常量）。
    /// </summary>
    /// <remarks>
    /// <b>改动它等于改动"我们允许执行什么"</b>：CDI 升级必须同时更新本常量、随包文件与解析器样本，
    /// 三者不同步时的现象是"详情卡永远显示不可用"（回 <see cref="ErrorCode.CdiMissing"/>）——
    /// 这是刻意的 fail-closed，不是缺陷。
    /// </remarks>
    public const string ExpectedExecutableSha256 = "66508998c0a38da89ae1441b49ba8ec88e26fa7aae28bf5fa9db18d7e8f8cbfe";

    /// <summary>CDI <c>/CopyExit</c> 的落盘文件名（大小写敏感：CDI 自己写的是这个）。</summary>
    public const string OutputFileName = "DiskInfo.txt";

    /// <summary>运行目录名（位于 <c>%ProgramData%\AOOSTARController</c> 下）。</summary>
    public const string RunDirectoryName = "cdi-run";

    /// <summary>跑 CDI 的命令行（SDS §3.2 第 2 步）。</summary>
    private const string CopyExitArgument = "/CopyExit";

    /// <summary>读回输出的重试次数与间隔（SDS §3.2 第 4 步：等 CDI 释放句柄）。</summary>
    private const int ReadRetryCount = 3;

    private static readonly TimeSpan ReadRetryDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// 排队之后至少还要留给子进程的时间。低于它就当作"这一拍排不上队"（<c>DeviceBusy</c>），
    /// 而不是起一个注定被强杀的进程（那会回 <c>CdiTimeout</c>，让 UI 去等下一次刷新）。
    /// </summary>
    private static readonly TimeSpan MinimumProcessBudget = TimeSpan.FromSeconds(1);

    private static readonly string[] RequiredDirectories = ["CdiResource", "Smart"];

    private readonly HostPaths _paths;
    private readonly ICdiParser _parser;
    private readonly ICdiProcessLauncher _launcher;
    private readonly TimeProvider _time;
    private readonly IAuditSink? _audit;
    private readonly IHostDiagnostics? _diagnostics;
    private readonly ICdiTrustPolicy _trustPolicy;
    private readonly string _expectedSha256;
    private readonly string? _toolSourceOverride;
    private readonly TimeSpan _budget;

    /// <summary>single-flight 闸门：同一时刻只允许一个 CDI 进程（SDS §3.2）。</summary>
    private readonly SemaphoreSlim _gate = new(initialCount: 1, maxCount: 1);

    /// <summary>运行目录准备的临界区（复制与哈希校验只做一次，失败结果也缓存一拍）。</summary>
    private readonly object _provisionLock = new();

    private string? _executableVersion;
    private string? _provisionedSourceDirectory;
    private IReadOnlyList<string>? _requiredFiles;
    private string? _provisionFailure;
    private bool _provisioned;
    private bool _disposed;

    /// <summary>按宿主路径、解析器与进程启动器创建。</summary>
    /// <param name="paths">宿主路径（<c>DataRoot</c> 决定运行目录，<c>InstallRoot</c> 是工具来源的兜底）。</param>
    /// <param name="parser">文本解析器（测试注入假实现，见 <see cref="ICdiParser"/> 的 remarks）。</param>
    /// <param name="launcher">进程启动器（测试注入假实现）。</param>
    /// <param name="time">时钟（审计时间戳；与宿主同源）。</param>
    /// <param name="audit">审计入口；<c>null</c> = 不审计（仅单元测试用，生产必须传）。</param>
    /// <param name="expectedSha256">期望的 exe 哈希（<c>null</c> = <see cref="ExpectedExecutableSha256"/>）。</param>
    /// <param name="toolSourceDirectory">
    /// 工具来源目录（<c>null</c> = 按 <see cref="ResolveToolSourceDirectory"/> 探测）。
    /// 生产不传；测试用它指向临时目录，避免依赖安装布局。
    /// </param>
    /// <param name="serverTimeout">
    /// 总预算（<c>null</c> = <see cref="ProtocolOps.SmartDetailServerTimeout"/>）。
    /// 生产不传；测试把它压到几百毫秒，让"排队超时"与"进程超时"两条分支在毫秒级可验，
    /// 而不是让用例真的等 8 s（那会让全量测试从秒级变成分钟级）。
    /// </param>
    /// <param name="trustPolicy">
    /// 执行信任策略（<c>null</c> = Windows WinVerifyTrust + ACL 生产策略）。
    /// 测试注入放行自制假 exe；生产不允许绕过签名。
    /// </param>
    /// <param name="diagnostics">宿主诊断；<c>null</c> = 仅审计（单元测试用）。</param>
    public CrystalDiskInfoRunner(
        HostPaths paths,
        ICdiParser parser,
        ICdiProcessLauncher launcher,
        TimeProvider time,
        IAuditSink? audit = null,
        string? expectedSha256 = null,
        string? toolSourceDirectory = null,
        TimeSpan? serverTimeout = null,
        ICdiTrustPolicy? trustPolicy = null,
        IHostDiagnostics? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(parser);
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(time);

        _paths = paths;
        _parser = parser;
        _launcher = launcher;
        _time = time;
        _audit = audit;
        _diagnostics = diagnostics;
        _trustPolicy = trustPolicy ?? new WindowsCdiTrustPolicy();
        _expectedSha256 = string.IsNullOrWhiteSpace(expectedSha256) ? ExpectedExecutableSha256 : expectedSha256;
        _toolSourceOverride = toolSourceDirectory;
        _budget = serverTimeout ?? ProtocolOps.SmartDetailServerTimeout;
    }

    /// <summary>运行目录（<c>%ProgramData%\AOOSTARController\cdi-run</c>）；测试用它断言"复制到哪里"。</summary>
    public string RunDirectory => Path.Combine(_paths.DataRoot, RunDirectoryName);

    /// <summary>运行目录里那份 <c>DiskInfo64S.exe</c> 的完整路径。</summary>
    public string ExecutablePath => Path.Combine(RunDirectory, ExecutableFileName);

    /// <inheritdoc />
    public async Task<SmartDetailResult> ReadAsync(string? serial, string? model, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var started = Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(serial) && string.IsNullOrWhiteSpace(model))
        {
            // 分派器已按 Malformed 拦过"两个都不给"；走到这里说明是装配缺陷，
            // 但仍然不能猜"第 1 块盘"——那等于把错配藏起来。
            return Fail(ErrorCode.CdiNoMatch, "no-identity", started, matched: null, queuedMs: 0);
        }

        var budget = _budget;
        var acquired = await _gate.WaitAsync(budget, ct).ConfigureAwait(false);
        if (!acquired)
        {
            // SDS §3.2：排队超过 8 s 直接拒绝，不把 4 个管道实例耗在互相等待上。
            return Fail(ErrorCode.DeviceBusy, "queue-timeout", started, matched: null, queuedMs: elapsedMs(started));
        }

        var queuedMs = elapsedMs(started);
        try
        {
            var remaining = budget - started.Elapsed;

            // 剩余预算连"起一个进程并等它跑完"都不够时不再启动：那会得到一条 CdiTimeout，
            // 让 UI 以为 CDI 慢，而真实情况是这一拍排不上队。
            // 下限随预算缩放（1 s 或预算的 1/4，取小）：否则把预算压到毫秒级做测试时，
            // 连"没人排队的第一条请求"都会被判成排队过期。
            var minimum = TimeSpan.FromTicks(Math.Min(MinimumProcessBudget.Ticks, budget.Ticks / 4));
            if (remaining < minimum)
            {
                return Fail(ErrorCode.DeviceBusy, "queue-expired", started, matched: null, queuedMs: queuedMs);
            }

            return await RunOnceAsync(serial, model, remaining, started, queuedMs, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _diagnostics?.Error("smart-detail-fault:" + ex.GetType().Name, ErrorCode.Internal);
            return Fail(ErrorCode.CdiMissing, "runner-fault:" + ex.GetType().Name, started, matched: null, queuedMs: queuedMs);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>拿锁之后的一次完整执行：准备 → 校验/启动/读回（output-missing 至多两轮）→ 解析 → 匹配。</summary>
    private async Task<SmartDetailResult> RunOnceAsync(
        string? serial,
        string? model,
        TimeSpan processBudget,
        Stopwatch started,
        long queuedMs,
        CancellationToken ct)
    {
        // attempt 与结果两条（与 gpu.rescan 同口径）：只留结果的话，
        // "这次读盘到底起过进程没有"在失败时无法回答；只留 attempt 的话，成败无从得知。
        Audit("attempt", ErrorCode.Ok);

        if (!EnsureProvisioned(out var provisionReason))
        {
            return Fail(ErrorCode.CdiMissing, provisionReason!, started, matched: null, queuedMs: queuedMs);
        }

        var executionStarted = Stopwatch.StartNew();
        var outputPath = Path.Combine(RunDirectory, OutputFileName);
        var minimum = TimeSpan.FromTicks(Math.Min(MinimumProcessBudget.Ticks, processBudget.Ticks / 4));
        byte[]? bytes = null;

        // 真机首轮约 1.2 s output-missing；只对这一形态重试一次。两轮共享 processBudget，
        // 任何超时/启动失败/解析空都不重试，单次请求最多两个进程周期。
        for (var cycle = 0; cycle < 2; cycle++)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = processBudget - executionStarted.Elapsed;
            if (remaining < minimum)
            {
                return Fail(ErrorCode.CdiParseEmpty, "output-missing-budget-expired;attempts=" + cycle,
                    started, matched: null, queuedMs: queuedMs);
            }

            // 已有 CDI 实例在跑（用户自己开着 CrystalDiskInfo，或上一次运行残留）→ 单实例互斥会让
            // 本次进程秒退。直接回 DeviceBusy，绝不去杀用户实例；每轮都复核，避免重试期间有新实例。
            if (IsForeignOrStaleCdiRunning())
            {
                return Fail(ErrorCode.DeviceBusy, "cdi-already-running", started, matched: null, queuedMs: queuedMs);
            }

            // 删旧输出是启动前置条件，不是“尽力清理”：删不掉就必须 fail-closed，
            // 否则本次进程即使没落盘，也可能把上一轮报告当成本次结果。
            if (!TryDeleteFile(outputPath))
            {
                return Fail(ErrorCode.CdiMissing, "output-delete-failed", started, matched: null, queuedMs: queuedMs);
            }

            var validation = ValidateExecutableForRun();
            if (!validation.IsTrusted)
            {
                return Fail(ErrorCode.CdiMissing, validation.Reason, started, matched: null, queuedMs: queuedMs);
            }

            remaining = processBudget - executionStarted.Elapsed;
            if (remaining < minimum)
            {
                return Fail(ErrorCode.DeviceBusy, "run-budget-expired", started, matched: null, queuedMs: queuedMs);
            }

            // 签名校验紧邻启动，且校验内部不持有文件流；进程启动器只接收本次精确 exe 路径。
            var run = await _launcher.RunAsync(
                ExecutablePath,
                CopyExitArgument,
                RunDirectory,
                remaining,
                ct).ConfigureAwait(false);

            if (run.Failure?.StartsWith("cleanup-failed:", StringComparison.Ordinal) == true)
            {
                _diagnostics?.Error("smart-detail-cleanup-failed:" + run.Failure, ErrorCode.CdiMissing);
            }

            if (run.Outcome == CdiProcessOutcome.TimedOut)
            {
                _ = TryDeleteFile(outputPath);
                return Fail(ErrorCode.CdiTimeout, "process-timeout;attempts=" + (cycle + 1),
                    started, matched: null, queuedMs: queuedMs);
            }

            if (run.Outcome == CdiProcessOutcome.LaunchFailed)
            {
                return Fail(ErrorCode.CdiMissing, "process-launch-failed:" + (run.Failure ?? "unknown"),
                    started, matched: null, queuedMs: queuedMs);
            }

            bytes = await ReadOutputAsync(outputPath, processBudget - executionStarted.Elapsed, ct).ConfigureAwait(false);
            if (bytes is not null)
            {
                break;
            }
        }

        if (bytes is null)
        {
            // exe 在、签名/哈希通过、进程也退出了，但两轮都没有内容：问题在 CDI 输出侧。
            return Fail(ErrorCode.CdiParseEmpty, "output-missing;attempts=2", started, matched: null, queuedMs: queuedMs);
        }

        // 读到即删；失败同样 fail-closed，不给下一轮留下可误读的旧报告。
        if (!TryDeleteFile(outputPath))
        {
            return Fail(ErrorCode.CdiMissing, "output-cleanup-failed", started, matched: null, queuedMs: queuedMs);
        }

        IReadOnlyList<CdiDiskInfo> disks;
        try
        {
            disks = _parser.Parse(bytes);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：解析器契约是"解析不出就返回空集合"。真抛了属于实现缺陷，
            // 对客户端而言仍然是"这次没解析出来"，回 ParseEmpty 而不是 Internal——
            // Internal 会让 UI 显示"服务内部错误"，把用户引向重启服务这条无效路径。
            return Fail(ErrorCode.CdiParseEmpty, "parse-fault:" + ex.GetType().Name, started, matched: null, queuedMs: queuedMs);
        }

        if (disks.Count == 0)
        {
            return Fail(ErrorCode.CdiParseEmpty, "parse-empty", started, matched: null, queuedMs: queuedMs);
        }

        var (disk, serialMatched) = _parser.Match(disks, serial, model);
        if (disk is null)
        {
            // 诊断：no-match 时审计里必须能看出"我们拿什么去匹配的"，否则只能靠猜。
            // SN 只记长度（不把完整序列号写进审计），model 记前 48 字符（型号不是敏感信息）。
            // 2026-11-25 204 实测：disks=2 却 no-match，没有这两个字段无从判断是"没传"还是"传错"。
            var modelHint = string.IsNullOrWhiteSpace(model)
                ? "<null>"
                : (model.Length > 48 ? model[..48] + "..." : model);
            return Fail(ErrorCode.CdiNoMatch,
                $"no-match:disks={disks.Count};serialLen={serial?.Length ?? 0};model='{modelHint}'",
                started, matched: false, queuedMs: queuedMs);
        }

        var data = new SmartDetailData(
            serialMatched,
            disk.Model,
            disk.Firmware,
            disk.Serial,
            disk.Interface,
            disk.PowerOnHours,
            disk.PowerCycles,
            disk.HostReadBytes,
            disk.HostWrittenBytes,
            disk.TemperatureCelsius,
            disk.HealthLabel,
            disk.HealthPercent,
            disk.LifeRemainingPercent,
            disk.UnsafeShutdowns,
            disk.MediaErrors,
            // 完整 SMART 属性表（SDS 2026-11-24-smart-attr-table §3）：非空才映射，
            // 空段传 null——线路上"没有属性表"与"空数组"不是同一句话（与解析层口径一致）。
            disk.Attributes is { Count: > 0 }
                ? disk.Attributes.Select(a => new SmartAttributeDto(a.Id, a.Name, a.RawValue)).ToArray()
                : null,
            disk.TransferMode);

        Audit(
            $"ok:durationMs={elapsedMs(started)};queuedMs={queuedMs};exe={_executableVersion ?? "unknown"};snHit={serialMatched.ToString().ToLowerInvariant()}",
            ErrorCode.Ok);

        return SmartDetailResult.Ok(data);
    }

    /// <summary>每次启动前复核 SHA256 与 Authenticode/ACL；任何不确定都 fail-closed。</summary>
    private CdiTrustResult ValidateExecutableForRun()
    {
        string? hash;
        try
        {
            hash = HashFile(ExecutablePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new CdiTrustResult(false, "pre-run-hash-read-failed:" + ex.GetType().Name);
        }

        if (!string.Equals(hash, _expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new CdiTrustResult(false, "pre-run-exe-sha256-mismatch");
        }

        try
        {
            return _trustPolicy.Validate(ExecutablePath, RunDirectory, _provisionedSourceDirectory!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or InvalidOperationException or PrivilegeNotHeldException)
        {
            return new CdiTrustResult(false, "pre-run-trust-failed:" + ex.GetType().Name);
        }
    }

    /// <summary>失败路径：留审计（含耗时 / exe 版本 / SN 是否命中）并返回结论。</summary>
    /// <param name="code">错误码。</param>
    /// <param name="reason">原因标识（进审计，不回显）。</param>
    /// <param name="started">本次调用的计时器。</param>
    /// <param name="matched">
    /// SN 是否命中：<c>true</c>/<c>false</c> 是已判定的事实；<c>null</c> = 还没走到匹配那一步
    /// （<b>不得</b>写成 <c>false</c>：那会让人以为"匹配过了但没中"）。
    /// </param>
    /// <param name="queuedMs">排队耗时（0 = 未排队）。</param>
    private SmartDetailResult Fail(ErrorCode code, string reason, Stopwatch started, bool? matched, long queuedMs)
    {
        var snHit = matched switch
        {
            true => "true",
            false => "false",
            null => "n/a",
        };

        Audit(
            $"failed:{reason};code={(int)code};durationMs={elapsedMs(started)};queuedMs={queuedMs};exe={_executableVersion ?? "unknown"};snHit={snHit}",
            code);

        return SmartDetailResult.Failed(code, reason);
    }

    /// <summary>写一条审计。<b>永不抛</b>：本 op 是只读的，审计不可用不该让它变成失败。</summary>
    /// <remarks>
    /// 与写类 op 的 fail-closed 刻意不同：那些 op 在审计失败时必须拒绝（因为写已经发生且没留痕）；
    /// 本 op 不改任何现场，能做的与 <c>ServiceAuditSink</c> 一致——留诊断、继续。
    /// 审计串里<b>不含 SN</b>（SDS §3.2：只记命中布尔），也不含 Model（同属可识别信息）。
    /// </remarks>
    private void Audit(string result, ErrorCode code)
    {
        if (_audit is null)
        {
            return;
        }

        try
        {
            _audit.TryAppend(_time.GetUtcNow(), ProtocolOps.SmartDetail, result, code);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：见上方 remarks——只读 op 不能因为审计通道故障而失败。
        }
    }

    /// <summary>
    /// 确保运行目录可用：校验完整来源布局 → 建目录并收紧 ACL → 补齐资源 → 校验 exe 哈希。
    /// </summary>
    /// <param name="reason">失败原因（成功时为 <c>null</c>）。</param>
    /// <returns>可以执行时返回 <c>true</c>。</returns>
    /// <remarks>
    /// <b>失败结果会被缓存到进程内</b>：目录不可写、exe 缺失这类形态在服务生命周期内不会自愈，
    /// 每次请求都重试复制只会让 8 s 预算耗在文件系统上。缓存只到进程结束——
    /// 重装/修复后重启服务即可恢复（与安装器的进程重启语义一致）。
    /// </remarks>
    private bool EnsureProvisioned(out string? reason)
    {
        lock (_provisionLock)
        {
            if (_provisioned && _provisionFailure is not null)
            {
                reason = _provisionFailure;
                return false;
            }

            if (_provisioned
                && _provisionedSourceDirectory is not null
                && _requiredFiles is not null
                && HasCompleteLayout(RunDirectory, _provisionedSourceDirectory, _requiredFiles))
            {
                try
                {
                    // CDI/调用方可能在上一轮改过 ACL；布局完整也必须重新收紧后再放行。
                    _trustPolicy.PrepareRuntimeDirectory(RunDirectory);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                               or InvalidOperationException or PrivilegeNotHeldException)
                {
                    _provisionFailure = "run-directory-unavailable:" + ex.GetType().Name;
                    reason = _provisionFailure;
                    return false;
                }

                reason = null;
                return true;
            }

            reason = Provision();
            _provisionFailure = reason;
            _provisioned = true;
            return reason is null;
        }
    }

    /// <summary>真正做复制与校验（调用方持 <see cref="_provisionLock"/>）。</summary>
    private string? Provision()
    {
        var runDirectory = RunDirectory;

        var source = _toolSourceOverride is null ? ResolveToolSourceDirectory() : _toolSourceOverride;
        if (source is null)
        {
            return "tool-source-missing";
        }

        var requiredFiles = GetRequiredFiles(source);
        if (requiredFiles is null)
        {
            return "tool-source-layout-incomplete";
        }

        _requiredFiles = requiredFiles;
        try
        {
            Directory.CreateDirectory(runDirectory);
            _trustPolicy.PrepareRuntimeDirectory(runDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or InvalidOperationException or PrivilegeNotHeldException)
        {
            return "run-directory-unavailable:" + ex.GetType().Name;
        }

        _provisionedSourceDirectory = source;

        // 已经就绪就**不再整树覆盖**（2026-11-23 370 实证）：服务重启后 _provisioned 归零，
        // 若首次请求又把 exe/ini 覆盖一遍，正好撞上"上一次请求的 CDI 还在启动/运行"或
        // 文件句柄未释放，会让新进程起不来（output-missing/≈1.3 s）。就绪判据不能只看
        // exe 哈希和任意 language 文件：Smart 全树、dialog、dll、language 都必须与来源布局一致。
        if (HasCompleteLayout(runDirectory, source, requiredFiles))
        {
            string? currentHash;
            try
            {
                currentHash = HashFile(ExecutablePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return "run-exe-hash-failed:" + ex.GetType().Name;
            }

            if (string.Equals(currentHash, _expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                _executableVersion = TryReadVersion(ExecutablePath);
                return null;
            }
        }

        try
        {
            CopyTree(source, runDirectory);

            // 包内刻意不含 Smart（防本机 SMART 历史泄漏），但 CDI 需要一个可写的历史目录：
            // 这里补一个空目录，首次取数时它自己往里写 CSV。
            Directory.CreateDirectory(Path.Combine(runDirectory, "Smart"));

            // 新建的子目录/文件此时才存在；必须再次收紧，不能只保护复制前的根目录。
            _trustPolicy.PrepareRuntimeDirectory(runDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or InvalidOperationException or PrivilegeNotHeldException)
        {
            return "copy-failed:" + ex.GetType().Name;
        }

        if (!HasCompleteLayout(runDirectory, source, requiredFiles))
        {
            return "run-layout-incomplete";
        }

        string? actual;
        try
        {
            actual = HashFile(ExecutablePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "hash-read-failed:" + ex.GetType().Name;
        }

        if (actual is null)
        {
            return "run-exe-missing";
        }

        if (!string.Equals(actual, _expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            // 不执行任何东西：这是"运行目录里的那份 exe 不是我们随包的那一份"的唯一判据。
            return "exe-sha256-mismatch";
        }

        _executableVersion = TryReadVersion(ExecutablePath);
        return null;
    }

    /// <summary>
    /// 工具来源目录：安装后 UI 目录下的 <c>tools\cdi</c>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 服务进程位于 <c>&lt;InstallRoot&gt;\service\agent\</c>，UI 的工具在
    /// <c>&lt;InstallRoot&gt;\ui\tools\cdi\</c>——因此"上两级 + <c>ui\tools\cdi</c>"是生产形态。
    /// 另外两种候选只用于：开发机把服务跑在 <c>bin\</c> 里、或安装布局被改过。
    /// 候选的顺序固定（先近后远），命中条件是<b>exe 存在</b>而不是"目录存在"：
    /// 空目录会让复制"成功"却得到一个没有 exe 的运行目录，错误码会从 CdiMissing 变成
    /// 更难解释的 process-launch-failed。
    /// </para>
    /// <para>
    /// <b>绝不从 <c>%ProgramData%</c> 找来源</b>：那等于允许"谁能写 ProgramData，谁就能决定我们执行什么"。
    /// </para>
    /// </remarks>
    private string? ResolveToolSourceDirectory()
    {
        var baseDirectory = AppContext.BaseDirectory;

        string[] candidates =
        [
            Path.Combine(baseDirectory, "..", "..", "ui", "tools", "cdi"),
            Path.Combine(_paths.InstallRoot, "ui", "tools", "cdi"),
            Path.Combine(baseDirectory, "..", "tools", "cdi"),
            Path.Combine(baseDirectory, "tools", "cdi"),
        ];

        foreach (var candidate in candidates)
        {
            string full;
            try
            {
                full = Path.GetFullPath(candidate);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (File.Exists(Path.Combine(full, ExecutableFileName)))
            {
                return full;
            }
        }

        return null;
    }

    /// <summary>来源必须具备完整可运行布局；返回需逐一复制/复核的相对文件清单。</summary>
    private static IReadOnlyList<string>? GetRequiredFiles(string sourceDirectory)
    {
        try
        {
            if (!File.Exists(Path.Combine(sourceDirectory, ExecutableFileName)))
            {
                return null;
            }

            (string Directory, string Pattern)[] requiredDirectories =
            [
                // 不再要求 Smart/*.ini：打包规则刻意排除 tools\cdi\Smart\**（本机 SMART 历史不许进包），
                // 两条要求互相矛盾会让**生产包 100% 判 layout-incomplete**——
                // 2026-11-25 在 204 实测：审计 reason=tool-source-layout-incomplete、UI 显示"SMART 读取组件缺失"。
                // Smart 只是 CDI 的历史记录目录，缺失不影响取数；运行目录里的空 Smart 由 Provision 建。
                ("CdiResource/dialog", "*.html"),
                ("CdiResource/dll", "*.dll"),
                ("CdiResource/language", "*.lang"),
            ];
            foreach (var (relativeDirectory, pattern) in requiredDirectories)
            {
                var directory = Path.Combine(sourceDirectory, relativeDirectory.Replace('/', Path.DirectorySeparatorChar));
                if (!Directory.Exists(directory) || !Directory.EnumerateFiles(directory, pattern, SearchOption.AllDirectories).Any())
                {
                    return null;
                }
            }

            var files = Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName)
                .OfType<string>()
                .ToList();
            foreach (var directory in RequiredDirectories)
            {
                var fullDirectory = Path.Combine(sourceDirectory, directory);

                // 目录可能不存在（Smart 就是典型：打包刻意排除它）。这里必须判存在，
                // 否则 EnumerateFiles 抛 DirectoryNotFoundException（IOException 子类）→
                // 整个 GetRequiredFiles 返回 null → 又变回 layout-incomplete。
                if (!Directory.Exists(fullDirectory))
                {
                    continue;
                }

                files.AddRange(Directory.EnumerateFiles(fullDirectory, "*", SearchOption.AllDirectories)
                    .Select(path => Path.GetRelativePath(sourceDirectory, path)));
            }

            return files;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>每个必要文件都存在且长度与可信来源一致；缺任何一个都要重新 Provision。</summary>
    private static bool HasCompleteLayout(string runDirectory, string sourceDirectory, IReadOnlyList<string> requiredFiles)
    {
        try
        {
            return requiredFiles.All(relative =>
            {
                var target = Path.Combine(runDirectory, relative);
                var source = Path.Combine(sourceDirectory, relative);
                return File.Exists(target) && new FileInfo(target).Length == new FileInfo(source).Length;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>把工具目录整棵树复制到运行目录（覆盖同名文件，保证"损坏即修复"）。</summary>
    /// <remarks>
    /// <b>为什么每次覆盖而不是"缺了才复制"</b>：CDI 退出时会回写 <c>DiskInfo.ini</c>。
    /// 只补缺失文件的话，一份被改坏的 ini（例如被手动改成 <c>Language=zh-CN</c> 且输出格式变了）
    /// 会永久留着，而每次运行都会复制 exe 让它"看起来正常"。整树覆盖把 ini 也拉回随包状态。
    /// </remarks>
    /// <param name="insideResourceTree">
    /// 是否已进入白名单目录内部。<b>白名单只作用于顶层</b>：CdiResource 自身顶层没有文件，
    /// 资源全在 dll/dialog/language 三个子目录里——若白名单在每层生效，运行目录的
    /// CdiResource 会是空的，CDI 找不到 language/English.lang 就既不产出文件也不退出，
    /// 100% 触发 8 s 超时（2026-11-23 370 真机复现，评审 P0）。
    /// </param>
    private static void CopyTree(string sourceDirectory, string targetDirectory, bool insideResourceTree = false)
    {
        Directory.CreateDirectory(targetDirectory);

        foreach (var file in Directory.EnumerateFiles(sourceDirectory))
        {
            File.Copy(file, Path.Combine(targetDirectory, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var directory in Directory.EnumerateDirectories(sourceDirectory))
        {
            var name = Path.GetFileName(directory);

            // 顶层只复制已知资源目录：来源目录里的其它东西（日志、用户 ini 备份）不该被带进运行目录。
            if (!insideResourceTree && !RequiredDirectories.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            CopyTree(directory, Path.Combine(targetDirectory, name), insideResourceTree: true);
        }
    }

    /// <summary>
    /// 处理同名 CrystalDiskInfo 进程（单实例互斥）：**我们自己运行目录那份**的残留直接清掉，
    /// 用户自装的 CDI 则不碰（返回 true 让调用方回 DeviceBusy）。
    /// </summary>
    /// <returns><c>true</c> = 有"别人的"实例在跑，本次应放弃。</returns>
    /// <remarks>
    /// <b>为什么必须清残留</b>：2026-11-23 370 实证——安装器启动的 UI 实例若恢复上次页面
    /// 会自动打开存储详情，触发一次 smart.detail；它的 CDI 若在超时/异常路径没退干净，
    /// 后续请求启动的新 CDI 会被单实例互斥顶掉、秒退，表现为 output-missing/≈1.2 s。
    /// 只按"路径属于我们的 RunDirectory"来判定，杀错用户进程的风险为零。
    /// </remarks>
    private bool IsForeignOrStaleCdiRunning()
    {
        var name = Path.GetFileNameWithoutExtension(ExecutablePath);
        var ourExe = Path.GetFullPath(ExecutablePath);
        try
        {
            foreach (var p in System.Diagnostics.Process.GetProcessesByName(name))
            {
                using (p)
                {
                    string? path = null;
                    try
                    {
                        path = p.MainModule?.FileName;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                    {
                        // 跨会话/权限读不到模块路径：保守当作"别人的"。
                        return true;
                    }

                    if (path is not null
                        && string.Equals(Path.GetFullPath(path), ourExe, StringComparison.OrdinalIgnoreCase))
                    {
                        // 我们自己的残留：清掉（它占着互斥，不杀就必然秒退）。
                        try
                        {
                            p.Kill(entireProcessTree: true);
                            if (!p.WaitForExit(500))
                            {
                                return true;
                            }
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                        {
                            // 已自己退出：忽略。
                        }

                        continue;
                    }

                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // 枚举失败时不能假设“没有实例”；保守拒绝，避免误起第二个 CDI。
            return true;
        }
    }

    /// <summary>算 SHA256（小写十六进制）；文件不存在返回 <c>null</c>。</summary>
    private static string? HashFile(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static string? TryReadVersion(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return string.IsNullOrWhiteSpace(info.FileVersion) ? info.ProductVersion : info.FileVersion;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>读回 <c>DiskInfo.txt</c>（<c>FileShare.ReadWrite</c>，3 × 100 ms 重试等句柄释放）。</summary>
    /// <remarks>
    /// <b>为什么必须允许别人同时写</b>：CDI 退出后句柄释放与文件系统标注之间有几十毫秒的窗口，
    /// <c>FileShare.None</c> 在这段时间里会拿到共享冲突（<c>IOException</c>），
    /// 而那与"文件不存在"在错误码上是两件完全不同的事——用 <c>ReadWrite</c> 打开可以
    /// 直接读到内容，重试只是兜住"还没刷盘"的极端情形。
    /// </remarks>
    private async Task<byte[]?> ReadOutputAsync(string path, TimeSpan budget, CancellationToken ct)
    {
        if (budget <= TimeSpan.Zero)
        {
            return null;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(budget);
        for (var attempt = 0; attempt < ReadRetryCount; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var buffer = new MemoryStream(capacity: (int)Math.Min(stream.Length, 1024 * 1024));
                await stream.CopyToAsync(buffer, deadline.Token).ConfigureAwait(false);
                return buffer.ToArray();
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null;
            }
            catch (FileNotFoundException)
            {
                // 进程刚退出、还没落盘：按重试处理。
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
            catch (IOException)
            {
                // 共享冲突 / 文件被占用：按重试处理。
            }

            if (attempt < ReadRetryCount - 1)
            {
                try
                {
                    await Task.Delay(ReadRetryDelay, deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return null;
                }
            }
        }

        return null;
    }

    /// <summary>删除本轮输出；不存在视为成功，任何真实删除失败都必须阻止启动/解析。</summary>
    private static bool TryDeleteFile(string path)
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

    private static long elapsedMs(Stopwatch stopwatch) => (long)stopwatch.Elapsed.TotalMilliseconds;

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _gate.Dispose();
    }
}
