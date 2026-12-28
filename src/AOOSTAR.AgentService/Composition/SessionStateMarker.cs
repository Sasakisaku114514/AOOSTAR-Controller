using System.Globalization;
using System.Text;
using System.Text.Json;
using AOOSTAR.AgentService.Host;
using AOOSTAR.Domain;

namespace AOOSTAR.AgentService.Composition;

/// <summary>上次会话的状态仅用于诊断和功耗恢复判断。启动时单独读取当前风扇状态。</summary>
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
            _diagnostics.Warn("session-state-unreadable:" + ex.GetType().Name);
            return null;
        }
    }
}
