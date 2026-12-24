using System.Globalization;
using System.Text;
using System.Text.Json;
using AOOSTAR.AgentService.Host;
using AOOSTAR.Domain;

namespace AOOSTAR.AgentService.Composition;

/// <summary>
/// 上次会话控制状态的落盘标记（SDS §6.1 第 5 步的判据来源，见
/// <see cref="ISessionStateMarker"/> 的类型注释）。
/// </summary>
/// <remarks>
/// <para>
/// <b>写入时机</b>：每次控制状态迁移（<c>ControlWorker.AfterHandle</c> → <see cref="Record"/>）
/// 与停机时。迁移是低频事件（分钟级），因此这里用「临时文件 + 原子替换」而不做任何批量优化 ——
/// 简单到可以被逐行审计，对一个安全相关的判据比吞吐重要。
/// </para>
/// <para>
/// <b>失败不抛</b>：写不进去的后果是「下次启动读到旧值」，而旧值最坏也只是「多执行一次
/// <c>SetDefault</c>」（幂等）。为这条标记让停机失败是本末倒置。
/// </para>
/// </remarks>
public sealed class FileSessionStateMarker : ISessionStateMarker
{
    private readonly string _path;
    private readonly string _tempPath;
    private readonly TimeProvider _time;
    private readonly IHostDiagnostics _diagnostics;
    private readonly ControlState? _previousState;

    /// <summary>按标记文件路径创建（构造时读一次「上次状态」并固化）。</summary>
    /// <param name="path">标记文件，例如 <c>%ProgramData%\AOOSTARController\last-session.json</c>。</param>
    /// <param name="time">时钟（记录 <c>at</c>）。</param>
    /// <param name="diagnostics">诊断（读取失败要留痕）。</param>
    public FileSessionStateMarker(string path, TimeProvider time, IHostDiagnostics diagnostics)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(diagnostics);

        _path = Path.GetFullPath(path);
        _tempPath = _path + ".tmp";
        _time = time;
        _diagnostics = diagnostics;
        _previousState = ReadPreviousState();
    }

    /// <inheritdoc />
    /// <remarks>
    /// 本值<b>在构造时固化</b>，不随后续 <see cref="Record"/> 变化：它的语义是「上一次会话」，
    /// 而不是「最近一次迁移」。若让它跟着变，启动路径里任何一次迁移都会改写判据来源，
    /// 于是「要不要恢复」这个问题在不同代码位置的答案会不一致。
    /// </remarks>
    public ControlState? PreviousState => _previousState;

    /// <inheritdoc />
    public void Record(ControlState state)
    {
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            using var buffer = new MemoryStream(128);
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("state", state.ToString());
                writer.WriteString("at", _time.GetUtcNow().ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
                writer.WriteEndObject();
            }

            using (var stream = new FileStream(
                       _tempPath,
                       FileMode.Create,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 128,
                       FileOptions.WriteThrough))
            {
                buffer.Position = 0;
                buffer.CopyTo(stream);
                stream.Flush(flushToDisk: true);
            }

            File.Move(_tempPath, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 收敛理由：见类型注释（最坏是多恢复一次，SetDefault 幂等）。
            _diagnostics.Warn("session-state-record-failed:" + ex.GetType().Name);
        }
    }

    private ControlState? ReadPreviousState()
    {
        try
        {
            if (!File.Exists(_path))
            {
                // 没有标记 = 未知。宿主会因此执行一次 RestoreAll（安全方向）。
                return null;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(_path, Encoding.UTF8));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("state", out var value) ||
                value.ValueKind != JsonValueKind.String)
            {
                _diagnostics.Warn("session-state-unreadable:field-missing");
                return null;
            }

            return Enum.TryParse<ControlState>(value.GetString(), ignoreCase: false, out var state)
                ? state
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 收敛理由：读不出来按「未知」处理 —— 未知会让宿主执行一次幂等的 SetDefault，
            // 这是唯一可以放心 fail-safe 的方向。
            _diagnostics.Warn("session-state-unreadable:" + ex.GetType().Name);
            return null;
        }
    }
}
