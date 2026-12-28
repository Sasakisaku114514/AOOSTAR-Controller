using System.Globalization;
using System.Text;
using AOOSTAR.Domain.Power;

namespace AOOSTAR.Adapters.Smu;

/// <summary>写事务的落盘 pending：<c>%ProgramData%\AOOSTARController\power-write.pending</c>。</summary>
/// <remarks>
/// <para>
/// <b>为什么必须落盘</b>：SDS §8.3「限值不持久化」指的是<b>功耗限值</b>；pending 是<b>元数据</b>，
/// 它要回答的是"上一次进程有没有写了一半就死了"。只存在内存里的话，强杀/断电后下一次启动
/// 会认为"从没写过"，把固件里残留的中间态当成干净状态继续写。
/// </para>
/// <para>
/// <b>写序（每次事务都覆盖写 + 原子替换）</b>：首笔写前 <see cref="BeginTransition"/> 覆盖为
/// <c>state=begun</c>（写前快照 <c>before</c>）；事务全部成功 <see cref="MarkCommitted"/> 改成
/// <c>state=committed</c> + <c>target</c>；状态已知（<c>Rejected</c> 且未写入 / 回滚成功 / 恢复成功）
/// 时 <see cref="Delete"/>。
/// </para>
/// <para>
/// <b>为什么必须覆盖（v1 的"已存在即 return true 不覆盖"作废）</b>：沿用旧语义时，第二次事务崩在
/// <c>begun</c> 后文件仍是上一次的 <c>committed</c> + 旧目标，下个进程<b>不封印</b>并在未知状态上继续写。
/// 这是最危险的一类错误（SDS v1.2 §8.7.1 "为什么必须覆盖"）。
/// </para>
/// <para>
/// <b>兼容</b>：无 <c>state</c> 的 v1 文件按 <c>Begun</c>；v1 的 <c>stapm/fast/slow</c> 恰是首笔写前值，
/// 可当 <c>before</c> 用于封印态恢复。
/// </para>
/// </remarks>
public sealed class PowerSealStore : IPowerSealInspector
{
    private const string HeaderV2 = "aoostar-power-write-pending/v2";
    private const string HeaderV1 = "aoostar-power-write-pending/v1";

    private const string StateCommitted = "committed";

    private readonly object _sync = new();

    /// <summary>按路径创建（测试注入临时目录）。</summary>
    /// <param name="path">pending 文件完整路径。</param>
    /// <exception cref="ArgumentException">路径为空。</exception>
    public PowerSealStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        FilePath = path;
    }

    /// <summary>生产路径：<c>%ProgramData%\AOOSTARController\power-write.pending</c>。</summary>
    public static PowerSealStore Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "AOOSTARController",
        "power-write.pending"));

    /// <summary>pending 文件路径。</summary>
    public string FilePath { get; }

    /// <summary>pending 是否存在（存在 ≠ 未完成：还要看 <see cref="Read"/> 的 state）。</summary>
    public bool Exists()
    {
        lock (_sync)
        {
            return File.Exists(FilePath);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// 判据见 <see cref="IPowerSealInspector"/>：Exists=false 或读时 <see cref="FileNotFoundException"/>
    /// → <see cref="PowerTransactionState.Absent"/>；读不出来 → <see cref="PowerTransactionState.Unreadable"/>；
    /// 解析失败 → <see cref="PowerTransactionState.Begun"/>。
    /// </remarks>
    public PowerSealSnapshot Read()
    {
        lock (_sync)
        {
            string content;
            try
            {
                // 不用 File.Exists 做唯一判据：Exists 与 Read 之间文件可能被删（竞态），
                // 那条路径必须落回 Absent 而不是 Unreadable。
                content = File.ReadAllText(FilePath);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return new PowerSealSnapshot(PowerTransactionState.Absent, null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return new PowerSealSnapshot(PowerTransactionState.Unreadable, null);
            }

            return Parse(content);
        }
    }

    /// <summary>
    /// 覆盖写 <c>state=begun</c> + 本次写前快照（原子替换）。原"已存在即返回 true 不覆盖"已作废。
    /// </summary>
    /// <param name="before">本次事务的写前三元组（last-known-good，仅 <c>Begun</c> 恢复用）。</param>
    /// <param name="at">事务开始时刻（UTC）。</param>
    /// <returns>落盘成功返回 true；目录/ACL/磁盘失败返回 false（调用方必须因此拒写）。</returns>
    public bool BeginTransition(PowerLimitTriple before, DateTimeOffset at, bool reductionOnly = false)
    {
        var record = FormatTransition(before, at, reductionOnly);
        lock (_sync)
        {
            try
            {
                AtomicFile.Write(FilePath, record);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return false;
            }
        }
    }

    private static string FormatTransition(PowerLimitTriple before, DateTimeOffset at, bool reductionOnly)
    {
        var builder = new StringBuilder();
        builder.Append(HeaderV2).Append('\n');
        builder.Append("state=begun\n");
        if (reductionOnly) builder.Append("reductionOnly=1\n");
        builder.Append("begunAt=").Append(FormatTime(at)).Append('\n');
        AppendTriple(builder, "before", before);
        return builder.ToString();
    }

    // Automatic reconciliation accepts only the exact v2 record written by BeginTransition.
    internal bool TryGetPendingReduction(out PowerLimitTriple before, out string record)
    {
        before = default;
        lock (_sync)
        {
            if (!TryReadContent(out record)) return false;
            var fields = ParseFields(record, out _);
            return fields.TryGetValue("begunAt", out var stamp)
                && DateTimeOffset.TryParseExact(stamp, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
                && TryReadTriple(fields, "before.", out before)
                && record == FormatTransition(before, at, true);
        }
    }

    internal bool ConfirmUnchangedReduction(string record, PowerLimitTriple observed, DateTimeOffset at)
    {
        lock (_sync)
        {
            return TryReadContent(out var current) && current == record &&
                MarkCommitted(observed, at, reductionOnly: true);
        }
    }

    /// <summary>
    /// 改成 <c>state=committed</c> + 本次写入目标（原子替换）。
    /// </summary>
    /// <param name="target">本次事务的写入目标三元组。</param>
    /// <param name="at">提交时刻（UTC）。</param>
    /// <returns>落盘成功返回 true；失败返回 false（调用方须把"没记下来"当异常报告）。</returns>
    public bool MarkCommitted(PowerLimitTriple target, DateTimeOffset at, bool reductionOnly = false)
    {
        lock (_sync)
        {
            string? begunAt = null;
            PowerLimitTriple? before = null;

            // 尽力保留 begun 阶段的诊断字段（before / begunAt）。读不出来不算失败：
            // 硬件已经写成功，"记下这次提交"比"补齐诊断字段"重要得多。
            if (TryReadContent(out var content))
            {
                var fields = ParseFields(content, out _);
                begunAt = fields.TryGetValue("begunAt", out var value) ? value : null;
                if (TryReadTriple(fields, "before.", out var parsed))
                {
                    before = parsed;
                }
            }

            var builder = new StringBuilder();
            builder.Append(HeaderV2).Append('\n');
            builder.Append("state=committed\n");
            if (reductionOnly) builder.Append("reductionOnly=1\n");
            if (begunAt is not null)
            {
                builder.Append("begunAt=").Append(begunAt).Append('\n');
            }

            builder.Append("committedAt=").Append(FormatTime(at)).Append('\n');
            if (before is { } beforeValue)
            {
                AppendTriple(builder, "before", beforeValue);
            }

            AppendTriple(builder, "target", target);

            try
            {
                AtomicFile.Write(FilePath, builder.ToString());
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return false;
            }
        }
    }

    /// <summary>读 pending 里的写前快照（封印态恢复的目标，SDS v1.2 §8.7.4 <c>Begun</c> 行）。</summary>
    /// <param name="before">解析到的写前三元组。</param>
    /// <returns>文件存在且 <c>before</c> 三个分量都可解析返回 true。</returns>
    public bool TryReadBefore(out PowerLimitTriple before)
    {
        before = default;
        lock (_sync)
        {
            if (!TryReadContent(out var content))
            {
                return false;
            }

            var fields = ParseFields(content, out _);
            if (TryReadTriple(fields, "before.", out before))
            {
                return true;
            }

            // v1 兼容：写前快照就是 <c>stapm/fast/slow</c> 三个裸键（v1 的 before 恰是首笔写前值）。
            return TryReadTriple(fields, string.Empty, out before);
        }
    }

    /// <summary>把可疑 pending 改名隔离，保留证据（不删），返回隔离后的文件名；文件不存在返回 null。</summary>
    /// <remarks>
    /// <b>为什么不是 Delete</b>（2026-11-13 审核复核）：删掉之后下次启动 <see cref="Read"/> 变
    /// <c>Absent</c>，<c>RestoreAsync</c> 会把它当成"从没写过"并返回成功——一次篡改会被洗成
    /// "一切正常"，既没证据也没人知道。改名隔离让文件留在盘上可取走分析，同时让状态回到 Absent
    /// （不会每次启动都撞同一道闸）。删除/改名失败不抛：调用方只记审计，结论仍是"拒写"。
    /// </remarks>
    public string? Quarantine(string reason)
    {
        lock (_sync)
        {
            if (!File.Exists(FilePath))
            {
                return null;
            }

            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var suffix = string.IsNullOrWhiteSpace(reason) ? string.Empty : "-" + reason;
            var target = FilePath + ".rejected-" + stamp + suffix;
            try
            {
                File.Move(FilePath, target, overwrite: true);
                return target;
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    /// <summary>删除 pending（恢复成功 / 状态已知时调用）。文件不存在视为成功。</summary>
    /// <returns>删除成功或本来就不存在返回 true。</returns>
    public bool Delete()
    {
        lock (_sync)
        {
            try
            {
                if (!File.Exists(FilePath))
                {
                    return true;
                }

                File.Delete(FilePath);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return false;
            }
        }
    }

    /// <summary>读取 pending 原文（诊断/测试用；不存在或读不出返回 <c>null</c>）。</summary>
    public string? ReadAllText()
    {
        lock (_sync)
        {
            return TryReadContent(out var content) ? content : null;
        }
    }

    private bool TryReadContent(out string content)
    {
        try
        {
            content = File.ReadAllText(FilePath);
            return true;
        }
        // FileNotFoundException / DirectoryNotFoundException 都派生自 IOException（缺失也归"读不到"）。
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            content = string.Empty;
            return false;
        }
    }

    private static PowerSealSnapshot Parse(string content)
    {
        var fields = ParseFields(content, out var header);

        // 未识别的头部：文件存在但内容不是我们的格式 ⇒ 按"损坏"处理（Begun，可走 before 收敛）。
        if (!string.Equals(header, HeaderV2, StringComparison.Ordinal)
            && !string.Equals(header, HeaderV1, StringComparison.Ordinal))
        {
            return new PowerSealSnapshot(PowerTransactionState.Begun, null);
        }

        var reduced = fields.TryGetValue("reductionOnly", out var marker) && marker == "1";
        var committed = fields.TryGetValue("state", out var state)
                        && string.Equals(state, StateCommitted, StringComparison.Ordinal);

        if (!committed)
        {
            // v1（无 state）/ state=begun / 未知 state 一律按 Begun：未知状态必须保守。
            return new PowerSealSnapshot(PowerTransactionState.Begun, null) { ReductionOnly = reduced };
        }

        // committed 但 target 解析不出来 = 截断/损坏 ⇒ 按 Begun（状态未知，不能当作"上次成功"）。
        return TryReadTriple(fields, "target.", out var target)
            ? new PowerSealSnapshot(PowerTransactionState.Committed, target) { ReductionOnly = reduced }
            : new PowerSealSnapshot(PowerTransactionState.Begun, null) { ReductionOnly = reduced };
    }

    /// <summary>逐键解析（对追加字段前向兼容）；首行是 header。</summary>
    private static Dictionary<string, string> ParseFields(string content, out string header)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        header = string.Empty;
        var first = true;

        foreach (var line in content.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (first)
            {
                header = trimmed;
                first = false;
                continue;
            }

            var eq = trimmed.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            fields[trimmed[..eq]] = trimmed[(eq + 1)..];
        }

        return fields;
    }

    private static bool TryReadTriple(
        Dictionary<string, string> fields,
        string prefix,
        out PowerLimitTriple triple)
    {
        triple = default;
        if (!TryReadNumber(fields, prefix + "stapm", out var stapm)
            || !TryReadNumber(fields, prefix + "fast", out var fast)
            || !TryReadNumber(fields, prefix + "slow", out var slow))
        {
            return false;
        }

        triple = new PowerLimitTriple(stapm, fast, slow);
        return true;
    }

    private static bool TryReadNumber(Dictionary<string, string> fields, string key, out double value)
    {
        value = 0;
        return fields.TryGetValue(key, out var text)
               && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private static void AppendTriple(StringBuilder builder, string prefix, PowerLimitTriple triple)
    {
        builder.Append(prefix).Append(".stapm=").Append(FormatNumber(triple.StapmW)).Append('\n');
        builder.Append(prefix).Append(".fast=").Append(FormatNumber(triple.FastW)).Append('\n');
        builder.Append(prefix).Append(".slow=").Append(FormatNumber(triple.SlowW)).Append('\n');
    }

    private static string FormatNumber(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static string FormatTime(DateTimeOffset at) =>
        at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
