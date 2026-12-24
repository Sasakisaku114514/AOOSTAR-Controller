using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AOOSTAR.AgentService.Safety;

/// <summary>
/// 崩溃熔断（SDS §5.4「崩溃熔断：启动计数落盘，连续崩溃 3 次 → SafeMode 只读」）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么只能靠「上次有没有走到 running」判定</b>：真正的崩溃（<c>Environment.FailFast</c>、
/// 栈溢出、访问冲突、被 SCM <c>TerminateProcess</c>）<b>不可捕获</b>；进程没有机会写任何
/// 「我崩了」的标记。唯一可靠的事实是「<c>MarkRunning()</c> 有没有被调过」：
/// 启动时先把计数 +1 落盘，走到就绪就清零；没清零就说明上一次启动没走完。
/// </para>
/// <para>
/// <b>为什么成功就绪后必须清零并落盘</b>：只清内存不清文件时，正常运行一年后第 3 次重启
/// 会读到一年前遗留的计数（或者一直累加），于是「重启三次」被误判成「崩溃三次」——
/// 熔断把一个正常运行的系统锁成只读，这是把安全机制变成故障源的典型形态。
/// </para>
/// <para>
/// <b>目录不可写 / 文件读不出来 → 直接进 SafeMode</b>：这里刻意选「数不清」而不是「数错」。
/// 计数丢失意味着下一次是真的第 N 次崩溃时我们会放行它；而少一次崩溃统计的代价是
/// 一次「本可以避免的硬件写入」。反过来，误判进 SafeMode 的代价是「风扇不响应手动设置」，
/// 用户看得见、可恢复（删除文件即重置）。两者相权，选可见、可恢复的那一边。
/// </para>
/// <para>
/// <b>文件格式与原子性</b>：写 <c>{state}.tmp</c>（<c>FileOptions.WriteThrough</c> +
/// <c>Flush(flushToDisk: true)</c>）→ <c>File.Move(overwrite: true)</c>。
/// 崩溃发生在写临时文件中间时，目标文件仍是上一版（合法的旧计数），不会出现半截 JSON。
/// </para>
/// </remarks>
public sealed class CrashCircuitBreaker
{
    /// <summary>连续多少次「未就绪就退出」进入安全模式（SDS §5.4 的 3 次）。</summary>
    public const int SafeModeThreshold = 3;

    /// <summary>计数文件名（落在宿主状态目录下，生产 = <c>%ProgramData%\AOOSTARController</c>）。</summary>
    public const string FileName = "startup-count.json";

    private const int FormatVersion = 1;

    private static readonly JsonWriterOptions WriterOptions = new() { Indented = false };

    private readonly string _directory;
    private readonly string _path;
    private readonly string _tempPath;
    private readonly TimeProvider _time;
    private readonly Action<string>? _diagnose;

    /// <summary>创建熔断器（<b>不读盘、不写盘</b>；真正的判定在 <see cref="BeginStartup"/>）。</summary>
    /// <param name="stateDirectory">
    /// 计数文件所在目录，例如 <c>%ProgramData%\AOOSTARController</c>。<b>必须可注入</b>：
    /// 硬编码 <c>%ProgramData%</c> 会让测试要么需要管理员权限，要么互相踩文件。
    /// </param>
    /// <param name="time">时钟（只用于记录 <c>updatedAt</c>，不参与判定）。</param>
    /// <param name="diagnose">诊断钩子（只收固定串 + 异常类型名，不含用户输入）。</param>
    public CrashCircuitBreaker(string stateDirectory, TimeProvider time, Action<string>? diagnose = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        ArgumentNullException.ThrowIfNull(time);

        _directory = Path.GetFullPath(stateDirectory);
        _path = Path.Combine(_directory, FileName);
        _tempPath = _path + ".tmp";
        _time = time;
        _diagnose = diagnose;
    }

    /// <summary>计数文件的完整路径（诊断用）。</summary>
    public string StateFilePath => _path;

    /// <summary>当前累计的「未就绪就退出」次数。</summary>
    public int ConsecutiveFailures { get; private set; }

    /// <summary>是否应进入安全模式。</summary>
    public bool IsSafeMode { get; private set; }

    /// <summary>进入安全模式的原因；正常时为 <c>null</c>。</summary>
    public string? Reason { get; private set; }

    /// <summary>计数是否落盘成功（<c>false</c> 时一定已进 SafeMode，除 <see cref="MarkRunning"/> 的失败重试）。</summary>
    public bool IsPersisted { get; private set; } = true;

    /// <summary>
    /// 启动第一步：读上次计数 → +1 → 落盘。
    /// </summary>
    /// <returns><see langword="true"/> = 必须进入只读安全模式。</returns>
    /// <remarks>
    /// <b>为什么门限判定用 <c>&gt;= 3</c> 而不是 <c>&gt; 3</c></b>：第 3 次启动时，
    /// 前两次已经崩掉、这一次也还没走到就绪 —— 即「连续三次启动都没成功」这一事实已经成立，
    /// 此时再放行一次就等于允许第三次写入。第 4 次才拦已经晚了。
    /// </remarks>
    public bool BeginStartup()
    {
        var read = TryReadCount();
        if (read.Error is { } readError)
        {
            EnterSafeMode("startup-count-unreadable:" + readError);
            return true;
        }

        var next = unchecked(read.Count + 1);
        ConsecutiveFailures = next;

        var writeError = TryWriteCount(next);
        if (writeError is not null)
        {
            EnterSafeMode("startup-count-unwritable:" + writeError);
            return true;
        }

        if (next >= SafeModeThreshold)
        {
            Reason = "crash-loop:consecutive=" + next.ToString(CultureInfo.InvariantCulture);
            IsSafeMode = true;
            _diagnose?.Invoke("circuit-open:" + Reason);
            return true;
        }

        IsSafeMode = false;
        Reason = null;
        return false;
    }

    /// <summary>
    /// 成功就绪：清零并落盘（<b>必须落盘</b>，否则「重启 3 次」会被误判成「崩溃 3 次」）。
    /// </summary>
    public void MarkRunning()
    {
        ConsecutiveFailures = 0;
        IsSafeMode = false;
        Reason = null;

        var error = TryWriteCount(0);
        if (error is not null)
        {
            // 已经就绪，不能因为「记不住」而把服务拽回只读：那会让一次磁盘抖动变成一次降级。
            // 代价是下一次启动可能读到旧计数并提前熔断 —— 所以必须留下可查的痕迹 + 指标。
            IsPersisted = false;
            _diagnose?.Invoke("startup-count-reset-failed:" + error);
        }
        else
        {
            IsPersisted = true;
        }
    }

    /// <summary>
    /// 优雅退出：清零并落盘。启动阶段被正常停止（Ctrl+C / SCM 停止）时调用，
    /// 避免「用户在启动过程中按了两次 Ctrl+C」被算成两次崩溃。
    /// </summary>
    public void MarkCleanExit()
    {
        ConsecutiveFailures = 0;

        var error = TryWriteCount(0);
        if (error is not null)
        {
            _diagnose?.Invoke("startup-count-clean-exit-failed:" + error);
            return;
        }

        IsPersisted = true;
    }

    private void EnterSafeMode(string reason)
    {
        IsSafeMode = true;
        Reason = reason;
        IsPersisted = false;
        _diagnose?.Invoke("circuit-open:" + reason);
    }

    private (int Count, string? Error) TryReadCount()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return (0, null);
            }

            var text = File.ReadAllText(_path, Encoding.UTF8);
            using var document = JsonDocument.Parse(text);

            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (0, "root-not-object");
            }

            if (!document.RootElement.TryGetProperty("consecutiveFailures", out var value) ||
                value.ValueKind != JsonValueKind.Number ||
                !value.TryGetInt32(out var count) ||
                count < 0)
            {
                return (0, "field-invalid");
            }

            // 版本不认识时按「读不出来」处理：新版可能换了字段语义，
            // 用旧字段名解释新文件等于猜一个安全阈值。
            if (document.RootElement.TryGetProperty("version", out var version) &&
                version.ValueKind == JsonValueKind.Number &&
                version.TryGetInt32(out var versionNumber) &&
                versionNumber != FormatVersion)
            {
                return (0, "version-unsupported:" + versionNumber.ToString(CultureInfo.InvariantCulture));
            }

            return (count, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return (0, ex.GetType().Name + ":" + ex.Message);
        }
    }

    private string? TryWriteCount(int count)
    {
        try
        {
            Directory.CreateDirectory(_directory);

            var buffer = BuildDocument(count);
            using (var stream = new FileStream(
                       _tempPath,
                       FileMode.Create,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 256,
                       FileOptions.WriteThrough))
            {
                stream.Write(buffer);
                stream.Flush(flushToDisk: true);
            }

            File.Move(_tempPath, _path, overwrite: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDeleteTemp();
            return ex.GetType().Name + ":" + ex.Message;
        }
    }

    private byte[] BuildDocument(int count)
    {
        using var buffer = new MemoryStream(256);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", FormatVersion);
            writer.WriteNumber("consecutiveFailures", count);
            writer.WriteString("updatedAt", _time.GetUtcNow().ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private void TryDeleteTemp()
    {
        try
        {
            File.Delete(_tempPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 收敛理由：临时文件残留不影响正确性（下次 FileMode.Create 会覆盖它），
            // 但在某些 ACL 下删不掉属正常现象。这里不做任何补偿动作。
        }
    }
}
