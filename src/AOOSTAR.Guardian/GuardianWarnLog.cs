using System.Globalization;
using System.IO;
using System.Text;
using AOOSTAR.Infrastructure;

namespace AOOSTAR.Guardian;

/// <summary>
/// Guardian 的诊断日志文件（N32）：<c>%ProgramData%\AOOSTARController\logs\guardian.log</c>，单文件 1 MB、共 3 份。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么 Guardian 也要落盘</b>：它跑在服务控制管理器下，stderr 没有终端接着。
/// "回退失败""互斥体回退到本地名"这类结论只出现在事件日志里的一条退出码，
/// 事后无法回答"哪一拍判死、判了几次"。落盘是唯一留痕手段。
/// </para>
/// <para>
/// <b>为什么要自己滚</b>：Guardian 是常驻进程（2 s 一拍，一天上万条），
/// 不滚的文件几个月就能吃掉几百 MB；而引一个日志框架只为一个追加写，不值得。
/// 1 MB × 3 的窗口足够覆盖"最近一次故障前后"，也符合仓库"不引第三方依赖"的约束。
/// </para>
/// <para>
/// <b>写入永不抛</b>：日志失败不能把 tick 循环带崩——回退与拉起的正确性远比留痕重要。
/// 所有 IO 异常在内部吞掉。
/// </para>
/// </remarks>
internal sealed class GuardianWarnLog
{
    /// <summary>单份日志的上限（1 MB）。</summary>
    internal const long MaxBytes = 1024 * 1024;

    /// <summary>保留的文件份数（当前 + 2 份历史）。</summary>
    internal const int MaxFiles = 3;

    private readonly object _gate = new();
    private readonly string _path;

    /// <summary>按文件路径构造（目录在首次写入时创建）。</summary>
    /// <param name="path">日志文件绝对路径。</param>
    internal GuardianWarnLog(string path) => _path = path;

    /// <summary>生产路径：<c>&lt;DataRoot&gt;\logs\guardian.log</c>（目录由 <see cref="HostPaths.LogDirectory"/> 派生）。</summary>
    /// <param name="paths">宿主路径集。</param>
    internal static GuardianWarnLog For(HostPaths paths) =>
        new(Path.Combine(paths.LogDirectory, "guardian.log"));

    /// <summary>当前日志文件路径（诊断与用例用）。</summary>
    internal string FilePath => _path;

    /// <summary>追加一行；任何 IO 失败都静默降级。</summary>
    /// <param name="line">已带时间戳的一行（不含换行）。</param>
    internal void Append(string line)
    {
        try
        {
            lock (_gate)
            {
                EnsureDirectory();

                // 先判大小再写：写进去再滚会让单份文件超限，滚出来的历史也超限。
                if (Length() + Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length > MaxBytes)
                {
                    Rotate();
                }

                File.AppendAllText(_path, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 留痕失败不是 Guardian 的职责范围：tick 循环必须继续。
        }
    }

    private void EnsureDirectory()
    {
        string? directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    private long Length()
    {
        var info = new FileInfo(_path);
        return info.Exists ? info.Length : 0;
    }

    /// <summary>
    /// 轮转：<c>guardian.2.log</c> 丢弃，<c>.1</c> → <c>.2</c>，当前 → <c>.1</c>。
    /// </summary>
    /// <remarks>
    /// 序号越大越旧，与常见的 <c>.1 = 最新历史</c> 习惯一致（看日志时先看 <c>.1</c>）。
    /// </remarks>
    private void Rotate()
    {
        if (!File.Exists(_path))
        {
            return;
        }

        string oldest = ArchivePath(MaxFiles - 1);
        if (File.Exists(oldest))
        {
            File.Delete(oldest);
        }

        for (var index = MaxFiles - 2; index >= 1; index--)
        {
            string source = ArchivePath(index);
            if (File.Exists(source))
            {
                File.Move(source, ArchivePath(index + 1), overwrite: true);
            }
        }

        File.Move(_path, ArchivePath(1), overwrite: true);
    }

    /// <summary>第 <paramref name="index"/> 份历史文件的路径（0 = 当前文件）。</summary>
    /// <param name="index">序号（1 起）。</param>
    internal string ArchivePath(int index)
    {
        if (index == 0)
        {
            return _path;
        }

        string directory = Path.GetDirectoryName(_path) ?? string.Empty;
        string name = Path.GetFileNameWithoutExtension(_path)
            + "." + index.ToString(CultureInfo.InvariantCulture)
            + Path.GetExtension(_path);
        return Path.Combine(directory, name);
    }
}
