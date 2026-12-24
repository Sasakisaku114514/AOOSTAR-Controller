using System.Globalization;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Audit;
using AOOSTAR.Infrastructure.Heartbeat;
using AOOSTAR.AgentService.Host;

namespace AOOSTAR.AgentService.Composition;

/// <summary>
/// 控制台诊断（<b>服务模式与控制台模式共用</b>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>服务模式黑洞警告（M4-C 裁决，B5/B6）</b>：服务进程没有控制台，本实现的服务模式输出
/// 是一个黑洞 —— 写入全部「成功」，但没有任何读者。在那之前<b>服务排障依赖
/// <c>--console</c> 模式</b>（同一套装配与宿主复现问题）。M7 安装器落地文件/事件日志实现后
/// 必须替换本类；替换点就是 <see cref="IHostDiagnostics"/> 接口，业务代码零改动。
/// </para>
/// <para>
/// <b>为什么不接 Windows 事件日志</b>：<c>EventLog</c> 写入要求先注册 source（需要管理员，
/// 且属于安装器的职责）。M4-C 没有安装器，硬接的结果是「注册失败 → 一条日志也写不出来」。
/// 因此这里只写 stdout/stderr；事件日志留到 M7 安装器里注册 source 后替换本实现
/// （<see cref="IHostDiagnostics"/> 的存在就是为了让这次替换不碰业务代码）。
/// </para>
/// <para>
/// <b>写入内容必须是脱敏安全的</b>：本类只被宿主调用，文案由固定串 + 枚举名 + 异常类型名组成。
/// 唯一可能带路径的是异常消息，而服务进程的路径全在 <c>%ProgramData%\AOOSTARController</c> /
/// <c>%ProgramFiles%\AOOSTARController</c> 之下（不含用户名）。控制台模式下路径里可能有调试用的临时目录，
/// 那是开发场景，不是交付形态。
/// </para>
/// </remarks>
public sealed class ConsoleDiagnostics : IHostDiagnostics
{
    private readonly TimeProvider _time;
    private readonly TextWriter _out;
    private readonly TextWriter _error;
    private readonly object _gate = new();

    /// <summary>创建诊断通道。</summary>
    /// <param name="time">时钟（时间戳与其余日志同源）。</param>
    /// <param name="output">常规输出；<c>null</c> = <see cref="Console.Out"/>。</param>
    /// <param name="error">错误输出；<c>null</c> = <see cref="Console.Error"/>。</param>
    public ConsoleDiagnostics(TimeProvider time, TextWriter? output = null, TextWriter? error = null)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
        _out = output ?? Console.Out;
        _error = error ?? Console.Error;
    }

    /// <inheritdoc />
    public void Info(string message) => Write(_out, "info", message);

    /// <inheritdoc />
    public void Warn(string message) => Write(_error, "warn", message);

    /// <inheritdoc />
    public void Error(string message, ErrorCode code) =>
        Write(_error, "error", "code=" + (int)code + ":" + message);

    /// <inheritdoc />
    public void Metric(string name, double value, string? note = null) =>
        Write(
            _out,
            "metric",
            name + "=" + value.ToString("0.###", CultureInfo.InvariantCulture) +
            (note is null ? string.Empty : ":" + note));

    private void Write(TextWriter writer, string level, string message)
    {
        var stamp = _time.GetUtcNow().ToUniversalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

        lock (_gate)
        {
            // 并发写同一个 TextWriter 会交错半行，锁一次保证一行完整可 grep。
            writer.WriteLine(stamp + " [" + level + "] " + message);
            writer.Flush();
        }
    }
}

/// <summary>同时写控制台与持久文件的服务诊断通道。</summary>
public sealed class FileDiagnostics : IHostDiagnostics
{
    private readonly TimeProvider _time;
    private readonly IHostDiagnostics _inner;
    private readonly string _path;
    private readonly object _gate = new();

    public FileDiagnostics(TimeProvider time, IHostDiagnostics inner, string path)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _time = time;
        _inner = inner;
        _path = path;
    }

    public void Info(string message) => Write("info", message, _inner.Info);

    public void Warn(string message) => Write("warn", message, _inner.Warn);

    public void Error(string message, ErrorCode code) =>
        Write("error", "code=" + (int)code + ":" + message, _ => _inner.Error(message, code));

    public void Metric(string name, double value, string? note = null) =>
        Write("metric", name + "=" + value.ToString("0.###", CultureInfo.InvariantCulture)
            + (note is null ? string.Empty : ":" + note), _ => _inner.Metric(name, value, note));

    private void Write(string level, string message, Action<string> consoleWrite)
    {
        var stamp = _time.GetUtcNow().ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
        var line = stamp + " [" + level + "] " + message.Replace("\r\n", " ").Replace("\r", " ").Replace("\n", " ");
        lock (_gate)
        {
            consoleWrite(message);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.AppendAllText(_path, line + Environment.NewLine, new System.Text.UTF8Encoding(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                consoleWrite("diagnostic-file-unavailable:" + ex.GetType().Name + ":" + _path);
            }
        }
    }
}

/// <summary>
/// 审计链门面：把 <see cref="AuditWriter"/> 的 fail-closed 异常收敛成返回值。
/// </summary>
/// <remarks>
/// <b>为什么宿主侧不复用协议层那套 fail-closed</b>：协议层可以「审计不可用 → 拒绝这次写」，
/// 因为写还没发生。而宿主记的是已经发生的事实（服务启动、熔断、管道故障），
/// 没有「拒绝」这个选项；能做的只有「留诊断 + 继续」。这条差异必须写在类型里，
/// 否则下一个人会以为「宿主也不该在审计不可用时继续」。
/// </remarks>
public sealed class ServiceAuditSink : IAuditSink
{
    /// <summary>审计主体名（SDS §7：服务链的 <c>actor</c>）。</summary>
    public const string Actor = "service";

    private readonly AuditWriter _writer;
    private readonly IHostDiagnostics _diagnostics;

    /// <summary>按审计写入器创建。</summary>
    public ServiceAuditSink(AuditWriter writer, IHostDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(diagnostics);

        _writer = writer;
        _diagnostics = diagnostics;
    }

    /// <summary>审计链健康状态（B7）：最近一次失败原因 + 最近一次核对结论。</summary>
    /// <remarks>
    /// 存在的理由：「审计不可用」在服务形态下必须有一个可读的状态位。
    /// 否则它只表现为「写类 op 都返回 1013」——用户看不到原因，运维也只能靠时间点猜。
    /// 写类 op 的拒绝本身在协议层（每次 <see cref="AuditWriter.Append"/> 都 fail-closed），
    /// 本状态不参与放行判断，只做可见性。
    /// </remarks>
    public AuditChainHealth Health { get; } = new();

    /// <inheritdoc />
    public bool TryAppend(DateTimeOffset now, string op, string result, ErrorCode code)
    {
        try
        {
            _writer.Append(now, Actor, op, result, code);

            // 这一次真的落盘了：清掉旧的不可用标记。否则一次瞬时故障会让状态永久显示"不可用"。
            Health.MarkAvailable();
            return true;
        }
        catch (AuditUnavailableException ex)
        {
            // 收敛理由：审计头不可写（HKLM 无权限）或日志不可写（磁盘满）是**预期内的运行状态**。
            // 写类 op 的 fail-closed 由协议层负责；宿主这里只能留诊断，并且绝不能让
            // 「记不上一条启动日志」阻止服务启动（否则一次 ACL 误配就让整机不可用）。
            // 但状态位必须留下：B7 起「头缺失 + 链已有日志」也走这条路径，运维要能看见理由串。
            Health.MarkUnavailable("audit-unavailable:" + op + ":" + ex.Message);
            _diagnostics.Error("audit-unavailable:" + op, ErrorCode.AuditUnavailable);
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：审计写入器的其它缺陷（参数类型不支持、序列化失败）同样不得穿透到
            // 生命周期里 —— 那会把一次日志缺陷升级成「服务启不来」。留类型名便于定位。
            _diagnostics.Error("audit-fault:" + op + ":" + ex.GetType().Name, ErrorCode.Internal);
            return false;
        }
    }
}

/// <summary>
/// 审计链健康状态（B7）：<b>只做可见性，不参与放行判断</b>。
/// </summary>
/// <remarks>
/// 写类 op 的 fail-closed 落在 <see cref="AuditWriter.Append"/>（每次写都判），
/// 不在这个状态上——把它当"总开关"会出现「一次失败 → 永久拒绝写」或
/// 「一次成功 → 忽略下一次失败」两种错误方向。
/// </remarks>
public sealed class AuditChainHealth
{
    private readonly object _sync = new();
    private string? _unavailableReason;
    private AuditVerificationStatus? _lastVerification;

    /// <summary>最近一次审计不可用的原因（<c>null</c> = 最近一次写入成功）。</summary>
    public string? UnavailableReason
    {
        get
        {
            lock (_sync)
            {
                return _unavailableReason;
            }
        }
    }

    /// <summary>当前是否可用（最近一次写入成功 / 尚未写过）。</summary>
    public bool IsAvailable => UnavailableReason is null;

    /// <summary>最近一次 <see cref="AuditWriter.Verify"/> 的结论；从未核对为 <c>null</c>。</summary>
    public AuditVerificationStatus? LastVerificationStatus
    {
        get
        {
            lock (_sync)
            {
                return _lastVerification;
            }
        }
    }

    internal void MarkUnavailable(string reason)
    {
        lock (_sync)
        {
            _unavailableReason = reason;
        }
    }

    internal void MarkAvailable()
    {
        lock (_sync)
        {
            _unavailableReason = null;
        }
    }

    internal void MarkVerification(AuditVerificationStatus status)
    {
        lock (_sync)
        {
            _lastVerification = status;
        }
    }
}

/// <summary>心跳文件的门面（<c>HeartbeatWriter</c> 已经不抛，这里只做接口适配）。</summary>
public sealed class FileHeartbeatSink : IHeartbeatSink
{
    private readonly HeartbeatWriter _writer;

    /// <summary>按写入器创建。</summary>
    public FileHeartbeatSink(HeartbeatWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        _writer = writer;
    }

    /// <inheritdoc />
    public bool TryWrite(DateTimeOffset now, out string? failureReason)
    {
        var result = _writer.Write(now);
        failureReason = result.FailureReason;
        return result.Success;
    }
}
