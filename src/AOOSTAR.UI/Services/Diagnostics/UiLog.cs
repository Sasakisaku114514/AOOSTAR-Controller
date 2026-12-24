using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;

namespace AOOSTAR.UI.Services.Diagnostics;

/// <summary>
/// 界面进程的运行期日志：内存环形缓冲 + 逐日文件，为「诊断报告」提供事实来源。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么界面需要自己的日志</b>（2026-11-05 用户要求）：服务端审计只记录协议层发生了什么，
/// 记不到「用户点了三次都没反应」「曲线应用失败后界面显示了什么」。没有界面侧留痕，
/// 真机问题只能靠复述，而用户的复述永远缺少排障需要的那几个数字。
/// </para>
/// <para>
/// <b>为什么不引日志框架</b>：只需要「最近的 N 条 + 落盘」，Serilog/NLog 会带来依赖、配置与
/// 额外的启动开销；本类 100 行以内，行为完全可控（也符合仓库"不引第三方依赖"的约束）。
/// </para>
/// <para>
/// <b>写入必须永不抛</b>：日志失败不能影响正在进行的 UI 操作——所有 IO 异常在内部吞掉并降级
/// 为内存记录。这里不是"隐藏错误"，而是"日志系统自己的错误不该变成用户的错误"。
/// </para>
/// </remarks>
public static class UiLog
{
    /// <summary>内存中保留的最大条数（够覆盖一次真机测试会话）。</summary>
    public const int Capacity = 2000;

    private static readonly object Gate = new();
    private static readonly object FileGate = new();
    private static readonly Queue<UiLogEntry> Entries = new(Capacity);
    private static string? _logFilePath;

    /// <summary>记录一条普通事件。</summary>
    public static void Write(string module, string message) => Append("info", module, message, exception: null);

    /// <summary>记录一条错误（带异常时连同类型与前几层堆栈一起留存）。</summary>
    public static void Error(string module, string message, Exception? exception = null)
        => Append("error", module, message, exception);

    /// <summary>取快照（按时间正序）。</summary>
    public static IReadOnlyList<UiLogEntry> Snapshot(int max = 500)
    {
        lock (Gate)
        {
            var all = Entries.ToArray();
            return max >= all.Length ? all : all[^max..];
        }
    }

    /// <summary>当天日志文件路径（首次访问时创建目录；失败返回 <c>null</c>）。</summary>
    public static string? CurrentLogFilePath()
    {
        lock (Gate)
        {
            if (_logFilePath is not null)
            {
                return _logFilePath;
            }
        }

        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AOOSTARController",
                "logs");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "ui-" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log");
            lock (Gate)
            {
                _logFilePath = path;
            }

            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>当天路径与缓存不同则重算（跨天/首次）；失败返回 <c>null</c>。</summary>
    private static string? TodayPathIfChanged(string? cached)
    {
        string expected = "ui-" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log";
        if (cached is not null && string.Equals(Path.GetFileName(cached), expected, StringComparison.Ordinal))
        {
            return cached;
        }

        lock (Gate)
        {
            _logFilePath = null;
        }

        return CurrentLogFilePath();
    }

    private static void Append(string level, string module, string message, Exception? exception)
    {
        var entry = new UiLogEntry(DateTimeOffset.Now, level, module, message, Describe(exception));

        string? path;
        lock (Gate)
        {
            Entries.Enqueue(entry);
            while (Entries.Count > Capacity)
            {
                _ = Entries.Dequeue();
            }

            path = _logFilePath;
        }

        // 跨天换文件：路径只在首次算一次，长驻进程过了零点仍会写昨天的文件。
        // 文件名与内容日期不符会误导看报告的人，所以这里按"今天"重算一次。
        path = TodayPathIfChanged(path);
        if (path is null)
        {
            return;
        }

        // 文件写失败不升级：内存里已经留下了这条记录，报告仍能产出。
        // FileGate 防并发追加丢行（AppendAllText 以 FileShare.Read 打开，两线程同时写会 IOException）。
        try
        {
            lock (FileGate)
            {
                File.AppendAllText(path, entry.ToLine() + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine("ui-log-write-failed:" + ex.GetType().Name);
        }
    }

    private static string? Describe(Exception? exception)
    {
        if (exception is null)
        {
            return null;
        }

        // 只留前 5 层：完整堆栈对定位"哪个类哪个方法"足够，再深只是框架内部帧。
        var lines = (exception.StackTrace ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var head = string.Join(" <- ", lines.Take(5));
        string text = exception.GetType().Name + ": " + exception.Message;
        return head.Length == 0 ? text : text + " @ " + head;
    }
}

/// <summary>一条界面日志。</summary>
/// <param name="At">本地时间（报告给人看，不用 UTC）。</param>
/// <param name="Level"><c>info</c> / <c>error</c>。</param>
/// <param name="Module">来源模块（<c>power.apply</c> / <c>fan.curve</c> / <c>ipc</c> …）。</param>
/// <param name="Message">人能读的一句话（不含用户隐私数据）。</param>
/// <param name="Exception">异常摘要（类型 + 消息 + 前 5 层堆栈）；无异常为 <c>null</c>。</param>
public readonly record struct UiLogEntry(
    DateTimeOffset At,
    string Level,
    string Module,
    string Message,
    string? Exception)
{
    /// <summary>单行形态（文件与报告共用，字段顺序固定便于 grep）。</summary>
    public string ToLine()
    {
        // 插值必须一次成串（string.Create 的 handler 重载不接受拼接表达式），
        // 异常摘要再追加——它是可选的第二段。
        string head = string.Create(
            CultureInfo.InvariantCulture,
            $"{At:yyyy-MM-dd HH:mm:ss.fff} [{Level}] {Module} :: {Message}");
        return Exception is { Length: > 0 } detail ? head + " || " + detail : head;
    }
}
