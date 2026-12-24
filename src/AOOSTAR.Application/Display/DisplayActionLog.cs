using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Display;

/// <summary>
/// 显示/触控的<b>操作日志</b>（<c>ui-actions.log</c>，SDS §10 / #72.4）。
/// </summary>
/// <remarks>
/// <para>
/// <b>语义是操作日志，不是审计</b>：无哈希链、不参与 <c>AuditHead</c> 对账、<b>fail-open</b>。
/// 写失败只累计 <see cref="Failures"/>，<b>绝不上抛</b>——磁盘满或目录只读时切屏功能仍须可用。
/// 把日志做成 fail-closed 会让"日志写不进去"变成"用户关不掉自带屏"，
/// 而这台机器的用户可能就是靠关屏才能看见外接屏的人。
/// </para>
/// <para>
/// <b>字段白名单（多一个都不行）</b>：<c>ts/actor/action/code/rc/targets/mode/touchDevices/rollback/durMs</c>。
/// 白名单是硬约束而不是风格偏好：这张日志会被用户按"导出诊断"直接发出来，
/// 一旦某天有人顺手加了 <c>devicePath</c>，序列号就随诊断包出厂了。
/// </para>
/// <para>
/// <b>禁止写</b>：设备路径（<c>\\?\HID#VID_...</c>，含序列号）、用户名、机器名、显示器序列号、
/// 显示器句柄数值。前两类在这里做兜底过滤（调用方本就不该传），后两类在数据模型里压根不存在。
/// </para>
/// <para>
/// <b>为什么不用现成的 logger</b>：服务/UI 的日志是分级的（Info/Warn/Error）且会被轮转策略吞掉级别；
/// 本日志要的是"一行一个动作、字段固定、可被 <c>jq</c> 直接处理"。
/// 复用 logger 就等于把字段集合交给"谁都可以加一行日志"的代码去漂移。
/// </para>
/// <para>
/// <b>并发形态</b>：UI 与 <c>AOOSTAR.DisplayWatchdog</c> 会<b>同时</b>写同一个文件（<c>actor=ui|watchdog</c>）。
/// 单靠 OS 追加原子性不够——一份 <c>FileShare.Read</c> 的句柄会让另一方的打开直接抛 <c>IOException</c>，
/// 表现为"日志静默丢行、watchdog 的行永远不存在"。因此这里是
/// <c>Local\AOOSTARController.UiActionsLog</c> 进程间互斥体 + <c>FileShare.ReadWrite</c> 两层：
/// 前者避免两行交错，后者保证已经持有句柄的读端（诊断工具、tail）不会把写端拒之门外。
/// </para>
/// </remarks>
public sealed class DisplayActionLog
{
    /// <summary>单行字节上限（SDS §10）。超过就降级裁剪，绝不写出半行 JSON。</summary>
    public const int MaxLineBytes = 4096;

    /// <summary>单卷上限（1 MB，SDS §10「轮转 1 MB × 5」）。写前检查长度。</summary>
    public const int MaxFileBytes = 1024 * 1024;

    /// <summary>
    /// 分卷数：<c>.log.1</c> … <c>.log.4</c>，连同当前卷共 <b>5</b> 份（即"1 MB × 5"）。
    /// </summary>
    public const int VolumeCount = 4;

    /// <summary>分卷保留天数（超过即在轮转时删除）。</summary>
    public const int VolumeRetentionDays = 30;

    /// <summary>字段文本的默认裁剪长度（字符）。</summary>
    private const int DefaultMaxText = 256;

    /// <summary>数组字段的默认保留条数。</summary>
    private const int DefaultMaxItems = 32;

    /// <summary>
    /// 进程间写锁的名字。<c>Local\</c>（会话内）而不是 <c>Global\</c>：
    /// 操作日志是<b>会话私有</b>的显示状态记录，不同会话各写各的文件（<c>%LocalAppData%</c> 已按用户隔离）。
    /// 用 Global 会让另一个会话的写者把本会话的切屏日志阻塞到超时。
    /// </summary>
    private const string MutexName = @"Local\AOOSTARController.UiActionsLog";

    /// <summary>
    /// 等锁上限。<b>200 ms 是硬上限</b>：日志是 fail-open 的附属品，
    /// 绝不能因为"另一个进程正在写一行"就把用户点按钮的动作卡住——拿不到锁就无锁直写并计数。
    /// </summary>
    private const int MutexWaitMs = 200;

    /// <summary>
    /// 需要整条替换成 <c>&lt;redacted&gt;</c> 的路径前缀（SDS #72.4 ③：<b>两类</b>都必须覆盖）。
    /// </summary>
    /// <remarks>
    /// 370 实测同时存在 <c>\\?\HID#…</c>（物理 HID）与 <c>\??\VIRTUAL_DIGITIZER</c>（虚拟数字化仪）。
    /// 只 redact 前者会让远程注入设备的路径原样进诊断包——那串里有会话相关的设备实例标识。
    /// <c>\\?\DISPLAY#…</c> 是显示器接口路径（含 EDID 派生的实例串），同样不该出厂。
    /// </remarks>
    private static readonly string[] DevicePathPrefixes =
    {
        @"\\?\HID#",
        @"\\?\DISPLAY#",
        @"\\?\",
        @"\??\",
    };

    private readonly string _path;
    private readonly TimeProvider _time;
    private int _failures;
    private int _unguardedWrites;

    /// <summary>构造。</summary>
    /// <param name="path">日志文件路径（通常 <c>%LocalAppData%\AOOSTARController\ui-actions.log</c>）。</param>
    /// <param name="time">时钟（测试用 <c>FakeTimeProvider</c>；生产为系统时钟）。</param>
    /// <remarks>构造期<b>不碰磁盘</b>：路径非法/目录不存在都不能在启动期炸掉设置页。</remarks>
    public DisplayActionLog(string path, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        _path = path;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>写入失败次数（fail-open 的唯一可观测痕迹，供测试与诊断页读取）。</summary>
    public int Failures => Volatile.Read(ref _failures);

    /// <summary>
    /// 没拿到进程间写锁、于是<b>无锁直写</b>的次数（不作为失败计数）。
    /// </summary>
    /// <remarks>
    /// 单独计数而不是并进 <see cref="Failures"/>：无锁直写<b>成功了</b>，只是失去了"两行不交错"的保证。
    /// 把它算作失败会让诊断页在正常的并发写场景下长期显示"日志不可用"，从而掩盖真正的 IO 失败。
    /// </remarks>
    public int UnguardedWrites => Volatile.Read(ref _unguardedWrites);

    /// <summary>
    /// 追加一行操作日志。
    /// </summary>
    /// <param name="actor">动作发起者：<c>ui</c> / <c>watchdog</c>。</param>
    /// <param name="action">动作（枚举名或固定串，见 <see cref="DisplaySessionService"/> 的常量）。</param>
    /// <param name="code">结果码（写枚举名）。</param>
    /// <param name="rc">原生返回码；没有就传 <c>null</c>（<b>不参与</b>成功判定）。</param>
    /// <param name="targets">涉及的显示器 GDI 名（<c>\\.\DISPLAYn</c>）。</param>
    /// <param name="mode">模式串（<c>宽x高@刷新</c>）；无则 <c>null</c>。</param>
    /// <param name="touchDevices">仅"设备名 + 是否物理 HID"，<b>不含路径</b>。</param>
    /// <param name="rollback">本次动作是否含回滚（<b>回滚成立</b>才为 <c>true</c>）。</param>
    /// <param name="durMs">动作耗时（毫秒）。</param>
    public void Write(
        string actor,
        string action,
        DisplayCode code,
        int? rc,
        IReadOnlyList<string> targets,
        string? mode,
        IReadOnlyList<string> touchDevices,
        bool rollback,
        long durMs)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(touchDevices);

        try
        {
            var line = BuildLine(actor, action, code, rc, targets, mode, touchDevices, rollback, durMs, DefaultMaxText, DefaultMaxItems);

            // 两级降级：先砍文本与条数，仍超限再砍到最小值。最小形态（固定字段 + 16 字符）
            // 必然远小于 4 KiB，所以这里不需要"实在放不下就放弃"的分支。
            if (Encoding.UTF8.GetByteCount(line) > MaxLineBytes)
            {
                line = BuildLine(actor, action, code, rc, targets, mode, touchDevices, rollback, durMs, 64, 8);
            }

            if (Encoding.UTF8.GetByteCount(line) > MaxLineBytes)
            {
                line = BuildLine(actor, action, code, rc, targets, mode, touchDevices, rollback, durMs, 16, 1);
            }

            Append(line);
        }
        catch (Exception)
        {
            // fail-open：日志失败绝不可阻断切屏（SDS §10「操作日志」条）。这里不是空 catch——
            // 每次失败都计数，诊断页与测试能看出"日志不可用"，而切屏照常完成。
            Interlocked.Increment(ref _failures);
        }
    }

    private void Append(string line)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var bytes = Encoding.UTF8.GetBytes(line + "\n");

        var guard = TryEnterWriteLock();
        try
        {
            RotateIfNeeded();

            // FileShare.ReadWrite（SDS §10）：写的时候允许别人同时读（诊断工具/tail），
            // 也允许另一个写者打开——真正的互斥由上面的命名互斥体负责。
            using var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            stream.Write(bytes, 0, bytes.Length);
        }
        finally
        {
            if (guard is not null)
            {
                // ReleaseMutex 必须显式调：Mutex.Dispose 只释放句柄、<b>不</b>释放所有权，
                // 漏掉这一步会让本进程下一次写入一直等到 200 ms 超时（表现为日志越写越慢）。
                guard.ReleaseMutex();
                guard.Dispose();
            }
        }
    }

    /// <summary>
    /// 尝试拿进程间写锁；拿不到返回 <c>null</c>（调用方随即无锁直写，绝不阻塞切屏）。
    /// </summary>
    /// <remarks>
    /// <b>创建互斥体本身也可能失败</b>（权限/名字被占用的极端形态）：那同样退化为无锁直写并计数，
    /// 而不是让一次"日志锁不可用"变成"切屏失败"。
    /// </remarks>
    private Mutex? TryEnterWriteLock()
    {
        Mutex mutex;
        try
        {
            mutex = new Mutex(initiallyOwned: false, MutexName);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _unguardedWrites);
            return null;
        }

        bool acquired;
        try
        {
            acquired = mutex.WaitOne(MutexWaitMs);
        }
        catch (AbandonedMutexException)
        {
            // 上一个持有者线程在持锁时退出了。内核把所有权直接交给等待者——
            // 这不是"没拿到锁"，而是<b>拿到了</b>，而且此时继续写是安全的（文件句柄已随进程释放）。
            acquired = true;
        }

        if (acquired)
        {
            return mutex;
        }

        Interlocked.Increment(ref _unguardedWrites);
        mutex.Dispose();
        return null;
    }

    /// <summary>
    /// 写前检查长度，超 1 MB 就整卷后移（<c>.log</c>→<c>.log.1</c>…），并清理过期分卷。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么从高到低搬</b>：<c>.log.3→.log.4</c> 必须在 <c>.log.2→.log.3</c> 之前完成，
    /// 否则后者会把还没搬走的那一份覆盖掉，一份分卷会凭空消失。
    /// </para>
    /// <para>
    /// <b>为什么清理只在轮转时做</b>：分卷只会在轮转时产生，没有轮转就没有新文件，
    /// 旧分卷的年龄增长不影响任何正确性。放在每次写入里做会变成"每写一行多 4 次 stat"，
    /// 而这条路径要保证的是"绝不给切屏添延迟"。
    /// </para>
    /// <para>
    /// <b>超过 5 份怎么办</b>：最老的一份直接被删，而不是无限增长——
    /// 上限是产品承诺（1 MB × 5），用户按"导出诊断"打包时不该被一堆历史日志拖住。
    /// </para>
    /// </remarks>
    private void RotateIfNeeded()
    {
        var info = new FileInfo(_path);
        if (!info.Exists || info.Length < MaxFileBytes)
        {
            return;
        }

        CleanupExpiredVolumes();

        var oldest = VolumePath(VolumeCount);
        if (File.Exists(oldest))
        {
            File.Delete(oldest);
        }

        for (var index = VolumeCount - 1; index >= 1; index--)
        {
            var source = VolumePath(index);
            if (!File.Exists(source))
            {
                continue;
            }

            File.Move(source, VolumePath(index + 1), overwrite: true);
        }

        File.Move(_path, VolumePath(1), overwrite: true);
    }

    /// <summary>删除超过 <see cref="VolumeRetentionDays"/> 天的分卷（按最后写入时间，不看创建时间）。</summary>
    /// <remarks>
    /// 用最后写入时间而不是创建时间：分卷是被 <c>File.Move</c> 搬过来的，
    /// 创建时间会跟着搬运变化，按它判定会把"刚搬过来的旧卷"当成新卷。
    /// </remarks>
    private void CleanupExpiredVolumes()
    {
        var thresholdUtc = _time.GetUtcNow().UtcDateTime.AddDays(-VolumeRetentionDays);

        for (var index = 1; index <= VolumeCount; index++)
        {
            var volume = VolumePath(index);
            if (!File.Exists(volume))
            {
                continue;
            }

            if (File.GetLastWriteTimeUtc(volume) < thresholdUtc)
            {
                File.Delete(volume);
            }
        }
    }

    private string VolumePath(int index) => _path + "." + index.ToString(CultureInfo.InvariantCulture);

    private string BuildLine(
        string actor,
        string action,
        DisplayCode code,
        int? rc,
        IReadOnlyList<string> targets,
        string? mode,
        IReadOnlyList<string> touchDevices,
        bool rollback,
        long durMs,
        int maxText,
        int maxItems)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("ts", _time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
            writer.WriteString("actor", Clean(actor, maxText));
            writer.WriteString("action", Clean(action, maxText));
            writer.WriteString("code", code.ToString());

            if (rc.HasValue)
            {
                writer.WriteNumber("rc", rc.Value);
            }
            else
            {
                writer.WriteNull("rc");
            }

            WriteArray(writer, "targets", targets, maxText, maxItems);

            if (mode is null)
            {
                writer.WriteNull("mode");
            }
            else
            {
                writer.WriteString("mode", Clean(mode, maxText));
            }

            WriteArray(writer, "touchDevices", touchDevices, maxText, maxItems);
            writer.WriteBoolean("rollback", rollback);
            writer.WriteNumber("durMs", durMs);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteArray(Utf8JsonWriter writer, string name, IReadOnlyList<string> values, int maxText, int maxItems)
    {
        writer.WriteStartArray(name);
        var count = Math.Min(values.Count, maxItems);
        for (var index = 0; index < count; index++)
        {
            writer.WriteStringValue(Clean(values[index], maxText));
        }

        writer.WriteEndArray();
    }

    /// <summary>
    /// 脱敏 + 裁剪一个字段值。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 设备路径整条替换成 <c>&lt;redacted&gt;</c>，而不是"删掉路径部分、保留设备名"——
    /// 后者会留下 <c>VID_0484&amp;PID_5750&amp;Col01</c> 这种仍可唯一定位硬件的片段。
    /// GDI 名（<c>\\.\DISPLAY1</c>）<b>保留</b>：它是 targets 字段的语义内容，
    /// 不含用户、机器或序列号信息（SDS §10 白名单明确允许这个形态）。
    /// </para>
    /// <para>
    /// <b>用户名不止出现在开头</b>：<c>C:\Users\example\AppData\Local\AOOSTARController\ui-actions.log</c>
    /// 这种"路径中段含用户名"的形态，只做整串等值比较是拦不住的，
    /// 而它恰恰是最常见的形态（任何一段路径都可能被顺手塞进 <c>mode</c> 或 <c>action</c>）。
    /// 因此这里按分隔符切段逐段比对。
    /// </para>
    /// </remarks>
    private static string Clean(string value, int maxText)
    {
        var text = value.Trim();

        foreach (var prefix in DevicePathPrefixes)
        {
            if (text.StartsWith(prefix, StringComparison.Ordinal))
            {
                return "<redacted>";
            }
        }

        if (IsIdentity(text) || ContainsIdentitySegment(text))
        {
            return "<redacted>";
        }

        return text.Length <= maxText ? text : text[..maxText] + "…";
    }

    /// <summary>是否恰好是当前的用户名/机器名（只做全等比较，避免把正常文案里的子串打掉）。</summary>
    private static bool IsIdentity(string text) =>
        string.Equals(text, Environment.UserName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(text, Environment.MachineName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 是否有一段路径（按 <c>\</c> 或 <c>/</c> 切）恰好是用户名/机器名。
    /// </summary>
    /// <remarks>
    /// 逐段比对而不是"子串包含"：<c>example</c> 是用户名时，<c>example-tools</c> 这样的正常产品名
    /// 不该被误伤；反过来 <c>C:\Users\example\…</c> 里的那一段会被准确命中。
    /// </remarks>
    private static bool ContainsIdentitySegment(string text)
    {
        if (text.IndexOf('\\') < 0 && text.IndexOf('/') < 0)
        {
            return false;
        }

        var segments = text.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            if (string.Equals(segment, Environment.UserName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(segment, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
