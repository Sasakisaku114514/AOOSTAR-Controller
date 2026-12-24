using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AOOSTAR.Domain;

namespace AOOSTAR.Infrastructure.Audit;

/// <summary>
/// 审计哈希链写入器（SDS §7）：<c>{chain}-YYYYMM.log</c> 行式 JSON，
/// <c>hash = SHA256(UTF8(prevHash) ‖ UTF8(CanonicalJson(record)))</c>，写后同步审计头。
/// </summary>
/// <remarks>
/// <para>
/// <b>两阶段提交（head 先、文件后）</b>：
/// </para>
/// <list type="number">
/// <item>算好 <c>seq</c> / <c>prevHash</c> / <c>hash</c>，先 <see cref="IAuditHeadStore.Set"/>。
/// 这一步失败 → 直接抛 <see cref="AuditUnavailableException"/>，<b>文件一个字节都没动</b>，
/// 即「head 写失败该条不落盘」，不留下「有记录但头没推进」的歧义状态。</item>
/// <item>head 提交成功后再追加一行；追加失败 → 补偿把 head 回退到旧值再抛。
/// 补偿也失败时 head 领先文件，下次 <see cref="Verify"/> 报
/// <see cref="AuditVerificationStatus.TruncatedTail"/>——失败方向是「多报一次篡改」，不是「悄悄放过」。</item>
/// </list>
/// <para>
/// 为什么不是「文件先、head 后」：那样 head 失败就得回滚文件（截断日志），
/// 而截断只会写、不会擦除，残留的字节让「尾截断检测」无法自证；head 是更大的原子单位。
/// </para>
/// <para>
/// <b>链跨文件连续</b>：<c>prevHash</c> 只来自审计头，绝不从文件首条反推——
/// 反推等于让攻击者从任意一条中间记录重新起链。分文件只是按月切卷，不影响链。
/// </para>
/// <para>
/// <b>头缺失 ≠ 首写</b>（B7）：头读不到、或读到的 <c>seq</c> 为 0（等价于没有有效头）时，
/// 本类先确认链上是否已有完整记录。
/// 有记录就拒绝写（<see cref="AuditUnavailableException"/>，理由串
/// <c>audit-head-missing-but-log-present:{chain}:seq={n}</c>），<b>绝不</b>写 genesis。
/// 理由：能从日志恢复 seq/hash 就等于「删掉注册表头即可洗掉篡改证据」——
/// 恢复出来的链看起来完整，而「头被人动过」这件事再也无法自证。
/// </para>
/// <para>
/// 单写者：同一 <see cref="AuditWriter"/> 的 <see cref="Append"/> / <see cref="Verify"/> 由内部锁串行；
/// 跨进程不共享一条链（服务 <c>svc</c> / Guardian <c>guardian</c> 各一条，SDS §7 规则 1）。
/// </para>
/// </remarks>
public sealed class AuditWriter
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
    };

    private readonly object _sync = new();
    private readonly string _chainName;
    private readonly string _logDirectory;
    private readonly IAuditHeadStore _headStore;
    private readonly IAuditVolumeSource _volumes;

    // 核对快路径的缓存：上一次确认过的「链尾所在卷」。只在 _sync 内读写；
    // 该卷消失或它的尾 seq 落后于 head 就丢掉缓存、走一次全量重扫。
    // 只缓存路径而不缓存 seq：seq 每次都要重新读文件尾（32 KiB）才能回答「文件是否追平 head」——
    // 同链的另一个进程可能刚好往同一卷追加过，信缓存就等于漏掉它。
    private string? _tailCachePath;

    /// <summary>
    /// 链级命名互斥体：把「读 head → 算 hash → 写 head → 追加文件」变成跨实例/跨进程的原子段。
    /// </summary>
    /// <remarks>
    /// 实例内的 <c>lock</c> 只能挡住同一个对象；同进程两个 <see cref="AuditWriter"/>（或两个进程）
    /// 各自读 head 再写，就会算出同一个 <c>seq</c>，链立刻变成 <c>TamperedMiddle</c>。
    /// <c>Local\</c> 前缀已覆盖「同机多进程」——审计链是机器级的，不需要跨机器（也不该跨机器：
    /// 跨机器共享日志目录本身就已失去防篡改前提）。
    /// </remarks>
    private readonly Mutex _chainMutex;

    /// <summary>拿不到链锁时的等待上限：超过按 fail-closed 处理（写类 op 被拒绝）。</summary>
    private static readonly TimeSpan ChainMutexTimeout = TimeSpan.FromSeconds(5);

    private const string ChainMutexPrefix = @"Local\AOOSTARController.Audit.";

    /// <summary>按链名、日志目录与头存储创建；目录不存在时创建。</summary>
    /// <param name="chainName">链名，只允许 <c>[A-Za-z0-9-]</c>（会拼进文件名与注册表路径）。</param>
    /// <param name="logDirectory">日志目录，例如 <c>%ProgramData%\AOOSTARController\audit</c>。</param>
    /// <param name="headStore">审计头存储（生产 = 注册表）。</param>
    /// <param name="volumes">分卷枚举口；默认按 <c>{chain}-*.log</c> 枚举真实目录（测试注入计数实现）。</param>
    public AuditWriter(string chainName, string logDirectory, IAuditHeadStore headStore, IAuditVolumeSource? volumes = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chainName);
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);
        ArgumentNullException.ThrowIfNull(headStore);

        foreach (var ch in chainName)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '-')
            {
                throw new ArgumentException($"链名只允许 [A-Za-z0-9-]，实际 \"{chainName}\"。", nameof(chainName));
            }
        }

        _chainName = chainName;
        _logDirectory = Path.GetFullPath(logDirectory);
        _headStore = headStore;
        _volumes = volumes ?? new DirectoryAuditVolumeSource();

        Directory.CreateDirectory(_logDirectory);

        _chainMutex = new Mutex(initiallyOwned: false, ChainMutexPrefix + chainName);
    }

    /// <summary>链名（<c>svc</c> / <c>guardian</c>）。</summary>
    public string ChainName => _chainName;

    /// <summary>日志目录。</summary>
    public string LogDirectory => _logDirectory;

    /// <summary>
    /// 追加一条审计。全成或全不成：head 与文件要么一起前进，要么都不动。
    /// </summary>
    /// <param name="now">记录时刻（由调用方给出，本类不读时钟；写入前统一转 UTC）。</param>
    /// <param name="actor">行为主体（<c>service</c> / <c>guardian</c> / 用户名）。</param>
    /// <param name="op">操作名（例如 <c>fan.set</c>）。</param>
    /// <param name="result">结果（<c>ok</c> / <c>denied</c> / 说明）。</param>
    /// <param name="code">错误码。</param>
    /// <param name="args">参数（会被规范化后计入哈希）。</param>
    /// <returns>落盘后的完整记录（含 <c>hash</c>）。</returns>
    /// <exception cref="AuditUnavailableException">审计头不可读写或日志不可写；调用方必须拒绝写类 op。</exception>
    public AuditRecord Append(
        DateTimeOffset now,
        string actor,
        string op,
        string result,
        ErrorCode code,
        IReadOnlyDictionary<string, object?>? args = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(op);

        lock (_sync)
        {
            using var lease = EnterChainLock();

            var (headFound, previousSeq, previousHash) = ReadHeadLocked();

            // 头缺失有两种含义，**必须分开**（B7，2026-11-16）：真首写 vs 头被人删了。
            // 旧行为把两者都当首写（seq=1 + genesis）——那等于「删掉注册表头即可洗掉篡改证据」：
            // 历史日志还在，新记录却从 seq=1 重新起链，370 现场（svc 链 seq 2565 → 1）就是这一形态。
            // 因此这里先问「该链是否已有完整记录」：有记录就拒绝写并报错，绝不写 genesis。
            if (!headFound)
            {
                ThrowIfChainAlreadyHasRecordsLocked();

                // 真首写：头与文件都还没有，没有可对账的尾部——跳过 Reconcile 的那次目录枚举
                // （上面的判据已经确认过"尾窗口内没有完整记录"）。缓存必须清掉：上一次会话的卷
                // 可能已被清理，信它会把 head 对到一个不存在的尾。
                _tailCachePath = null;
            }
            else
            {
                // seq=0 的头等价于「没有有效头」（B7 复核）：它既是补偿路径 TryRollbackHead
                // 在真首写落盘失败后留下的合法形态，也可能是有人直接写了 40 字节全零。
                // 二者不可区分，所以必须与「头缺失」走同一条判据：链上已有完整记录就拒绝。
                // 不判的话 ReconcileHeadWithTail 的 `tail.Seq >= headSeq(=0)` 恒成立，
                // 下一条会写 seq=1 + genesis 与历史重号——与 370 现场完全同形。
                if (previousSeq == 0)
                {
                    ThrowIfChainAlreadyHasRecordsLocked();
                }

                // 先与文件尾部对账（2026-11-13 审核 P1-5 的实质）：head 是**先**提交的，
                // 上一次进程若在"head 已写、文件未落盘"之间崩掉，head 就领先文件一条。
                // 不对账就续写，新记录的 prevHash 会指向文件里根本不存在的上一条，
                // 链从那一刻起永久判 TamperedMiddle——一次断电毁掉整条链的可证明性。
                (previousSeq, previousHash) = ReconcileHeadWithTail(previousSeq, previousHash);
            }

            var draft = new AuditRecord(
                Seq: previousSeq + 1,
                Ts: now.ToUniversalTime(),
                Actor: actor,
                Op: op,
                Args: args ?? AuditRecord.EmptyArgs,
                Result: result,
                Code: code,
                PrevHash: previousHash,
                Hash: string.Empty);

            var record = draft with { Hash = ComputeHash(previousHash, draft) };

            // 第一阶段：head 提交。失败 → 该条不落盘（文件未动）。
            try
            {
                _headStore.Set(_chainName, record.Seq, record.Hash);
            }
            catch (Exception ex)
            {
                throw new AuditUnavailableException(
                    ErrorCode.AuditUnavailable,
                    $"审计头写入失败，seq={record.Seq} 的审计未落盘：{ex.Message}",
                    ex);
            }

            // 第二阶段：落盘。
            try
            {
                AppendLineLocked(record);
            }
            catch (Exception ex)
            {
                TryRollbackHead(previousSeq, previousHash);
                throw new AuditUnavailableException(
                    ErrorCode.AuditUnavailable,
                    $"审计日志写入失败（已回退审计头），seq={record.Seq}：{ex.Message}",
                    ex);
            }

            // 刚写进去的就是该卷的尾：把快路径缓存指向它，下一次追加不必再枚举 + 逐卷扫描。
            _tailCachePath = PathFor(record.Ts);

            return record;
        }
    }

    /// <summary>
    /// 全量核对：把所有分卷文件逐行读出，<b>按 seq 归并</b>后重算哈希，再与审计头对账。
    /// 覆盖「删中间行 / 改一行 / 截断尾部 / 头不一致 / 文件缺失」五类。
    /// 落卷月份与 <c>Ts</c> 不符只进 <see cref="AuditVerification.Warnings"/>，不影响结论（SDS §7 规则 7）。
    /// </summary>
    public AuditVerification Verify()
    {
        lock (_sync)
        {
            using var lease = EnterChainLock();

            var (hasHead, headSeq, headHash) = ReadHeadLocked();
            var files = EnumerateChainFiles();
            var warnings = new List<string>();

            if (files.Length == 0)
            {
                if (hasHead && headSeq > 0)
                {
                    return new AuditVerification(
                        AuditVerificationStatus.MissingFile,
                        headSeq,
                        $"审计头 seq={headSeq}，但目录 {_logDirectory} 中没有 {_chainName}-*.log。",
                        warnings);
                }

                return new AuditVerification(AuditVerificationStatus.Ok, null, "空链。", warnings);
            }

            var rows = ReadAllRows(files, warnings);
            if (rows.Failure is { } failure)
            {
                return failure with { Warnings = warnings };
            }

            if (rows.Rows.Count == 0)
            {
                return hasHead && headSeq > 0
                    ? new AuditVerification(
                        AuditVerificationStatus.MissingFile,
                        headSeq,
                        "日志文件为空但审计头已推进。",
                        warnings)
                    : new AuditVerification(AuditVerificationStatus.Ok, null, "空链。", warnings);
            }

            // 按 seq 归并，文件归属与字典序都不参与判定：时钟回拨时 seq 较大的记录会落进较早月份的文件，
            // 按文件名读就会把「正常记录」误判成 seq 乱序（TamperedMiddle 假阳性）。
            // seq 全局唯一且单调，是唯一可靠的链顺序。
            var sorted = rows.Rows;
            sorted.Sort(static (left, right) => left.Record.Seq.CompareTo(right.Record.Seq));

            long expectedSeq = 1;
            var previousHash = AuditRecord.GenesisPrevHash;

            foreach (var row in sorted)
            {
                var record = row.Record;

                if (record.Seq != expectedSeq)
                {
                    // seq 断号 / 重号 = 中间有整行被拿走或复制了一份。这是「删中间行」的指纹。
                    return new AuditVerification(
                        AuditVerificationStatus.TamperedMiddle,
                        record.Seq,
                        $"{Describe(row)}: 期望 seq={expectedSeq}，实际 {record.Seq}（中间记录缺失、重复或乱序）。",
                        warnings);
                }

                if (!string.Equals(record.PrevHash, previousHash, StringComparison.OrdinalIgnoreCase))
                {
                    return new AuditVerification(
                        AuditVerificationStatus.TamperedMiddle,
                        record.Seq,
                        $"{Describe(row)}: seq={record.Seq} 的 prevHash 与上一条的 hash 不连续（链被切断）。",
                        warnings);
                }

                var recomputed = ComputeHash(previousHash, record);
                if (!string.Equals(recomputed, record.Hash, StringComparison.OrdinalIgnoreCase))
                {
                    // 内容被改：seq 与前后链都在，但这一行的哈希对不上。
                    return new AuditVerification(
                        AuditVerificationStatus.TamperedRow,
                        record.Seq,
                        $"{Describe(row)}: seq={record.Seq} 的 hash 与内容不符（重算 {recomputed}，记录 {record.Hash}）。",
                        warnings);
                }

                previousHash = record.Hash;
                expectedSeq++;
            }

            var lastSeq = sorted[^1].Record.Seq;
            var lastHash = sorted[^1].Record.Hash;

            if (!hasHead)
            {
                return new AuditVerification(
                    AuditVerificationStatus.HeadMismatch,
                    lastSeq,
                    $"文件已写到 seq={lastSeq}，但审计头缺失（头被删除或被换掉）。",
                    warnings);
            }

            if (headSeq > lastSeq)
            {
                // 头比文件多 = 尾部被截断（删了最后几行）。
                return new AuditVerification(
                    AuditVerificationStatus.TruncatedTail,
                    lastSeq + 1,
                    $"审计头 seq={headSeq}，文件最后 seq={lastSeq}（尾部被截断）。",
                    warnings);
            }

            if (headSeq < lastSeq)
            {
                return new AuditVerification(
                    AuditVerificationStatus.HeadMismatch,
                    headSeq,
                    $"审计头 seq={headSeq} 落后于文件 last seq={lastSeq}（头被回滚或文件被追加）。",
                    warnings);
            }

            if (!string.Equals(headHash, lastHash, StringComparison.OrdinalIgnoreCase))
            {
                return new AuditVerification(
                    AuditVerificationStatus.HeadMismatch,
                    headSeq,
                    $"审计头 hash 与文件最后一条不符（head={headHash}，file={lastHash}）。",
                    warnings);
            }

            return new AuditVerification(
                AuditVerificationStatus.Ok,
                null,
                $"链完整，共 {lastSeq} 条。",
                warnings);
        }
    }

    /// <summary>
    /// 读出全部链文件的行（保留文件与行号，仅用于错误定位）。
    /// </summary>
    /// <remarks>
    /// 回读顺序由调用方按 <c>seq</c> 重排决定，<b>这里不做任何顺序假设</b>——
    /// 尤其不能假设「文件名排序 = 时间排序」，时钟回拨会打破它。
    /// <para>
    /// 顺带收集「落卷月份 ≠ Ts 的 UTC 月份」警告（SDS §7 规则 7）：同一 (文件, 月份) 只报一次，
    /// 免得时钟整体偏移时刷出上万条。
    /// </para>
    /// </remarks>
    private (List<AuditRow> Rows, AuditVerification? Failure) ReadAllRows(string[] files, List<string> warnings)
    {
        var rows = new List<AuditRow>();
        var warned = new HashSet<string>(StringComparer.Ordinal);

        for (var fileIndex = 0; fileIndex < files.Length; fileIndex++)
        {
            var file = files[fileIndex];
            var fileMonth = MonthOfFileName(file);
            var lines = ReadLines(file).ToArray();
            var lastContentIndex = -1;
            for (var i = 0; i < lines.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(lines[i]))
                {
                    lastContentIndex = i;
                }
            }

            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var lineNumber = i + 1;

                if (string.IsNullOrWhiteSpace(line))
                {
                    // 空行不是内容，不算篡改（编辑器保存可能补一个换行）。
                    continue;
                }

                if (!TryParseLine(line, out var record, out var detail))
                {
                    // 尾行半截（断电/强杀）不是篡改：只有"最后一卷的最后一条非空行"按截断报，
                    // 中间行坏仍然判 TamperedRow——自愈不能掩盖真篡改（2026-11-13 审核 P1-5）。
                    if (fileIndex == files.Length - 1 && i == lastContentIndex)
                    {
                        warnings.Add($"truncated-tail:file={Path.GetFileName(file)};line={lineNumber}");
                        return (rows, new AuditVerification(
                            AuditVerificationStatus.TruncatedTail,
                            null,
                            $"{Path.GetFileName(file)} 尾部有一行不完整（{detail}），按截断处理；下一次追加会先截掉它。",
                            warnings));
                    }

                    // 解析不出 seq，只能按位置报：FirstBadSeq 为 null。
                    return (rows, new AuditVerification(
                        AuditVerificationStatus.TamperedRow,
                        null,
                        $"{Path.GetFileName(file)} 第 {lineNumber} 行无法解析（{detail}）。"));
                }

                // 落卷月份与记录时间不符：只记警告，不影响 Status（SDS §7 规则 7）。
                if (fileMonth is { } month)
                {
                    var recordMonth = record.Ts.ToString("yyyyMM", CultureInfo.InvariantCulture);
                    if (!string.Equals(month, recordMonth, StringComparison.Ordinal)
                        && warned.Add($"{Path.GetFileName(file)}|{recordMonth}"))
                    {
                        warnings.Add(
                            $"month-mismatch:file={Path.GetFileName(file)};tsMonth={recordMonth};firstSeq={record.Seq}");
                    }
                }

                rows.Add(new AuditRow(file, lineNumber, record));
            }
        }

        return (rows, null);
    }

    /// <summary>从 <c>{chain}-YYYYMM.log</c> 取月份；形状不认识则返回 null（不产生警告）。</summary>
    private string? MonthOfFileName(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var prefix = _chainName + "-";
        if (!name.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var month = name[prefix.Length..];
        return month.Length == 6 && month.All(char.IsAsciiDigit) ? month : null;
    }

    /// <summary>
    /// 进入链级临界区。拿不到（超时）→ <see cref="AuditUnavailableException"/>（fail-closed）。
    /// </summary>
    private MutexLease EnterChainLock()
    {
        try
        {
            if (_chainMutex.WaitOne(ChainMutexTimeout))
            {
                return new MutexLease(_chainMutex);
            }
        }
        catch (AbandonedMutexException)
        {
            // 前持有者在追加中途崩溃：内核已把所有权移交本线程 → 视为拿到。
            // 头/文件是否错配交由 Verify 判定，这里不该假装失败。
            return new MutexLease(_chainMutex);
        }

        throw new AuditUnavailableException(
            ErrorCode.AuditUnavailable,
            $"等待链 {_chainName} 的写锁超过 {ChainMutexTimeout.TotalSeconds:0} s，拒绝本次审计（fail-closed）。");
    }

    /// <summary>链锁租约：<c>Dispose</c> 释放一次持有。</summary>
    private readonly struct MutexLease : IDisposable
    {
        private readonly Mutex _mutex;

        internal MutexLease(Mutex mutex) => _mutex = mutex;

        public void Dispose()
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // 非属主线程释放：内核拒绝，句柄关闭后由系统回收，不会永久占锁。
            }
        }
    }

    private static string Describe(AuditRow row) => $"{Path.GetFileName(row.FilePath)} 第 {row.LineNumber} 行";

    /// <summary>一行审计记录及其物理位置。</summary>
    private readonly record struct AuditRow(string FilePath, int LineNumber, AuditRecord Record);

    /// <summary>
    /// 链哈希：<c>SHA256(UTF8(prevHash) ‖ UTF8(CanonicalJson(record)))</c>，小写十六进制（SDS §7 规则 4）。
    /// </summary>
    public static string ComputeHash(string prevHash, AuditRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(prevHash);

        var payload = CanonicalJson.Serialize(record.ToHashPayload());

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(Encoding.UTF8.GetBytes(prevHash));
        sha.AppendData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    private (bool Found, long Seq, string Hash) ReadHeadLocked()
    {
        try
        {
            if (_headStore.TryGet(_chainName, out var seq, out var hash))
            {
                return (true, seq, hash);
            }

            return (false, 0, AuditRecord.GenesisPrevHash);
        }
        catch (AuditUnavailableException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new AuditUnavailableException(
                ErrorCode.AuditUnavailable,
                $"读取链 {_chainName} 的审计头失败：{ex.Message}",
                ex);
        }
    }

    /// <summary>
    /// 头缺失（或头为 <c>seq=0</c>）时判定「这次是不是真首写」；已有历史记录 → <see cref="AuditUnavailableException"/>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么偏要在这里拒绝，而不是「从日志恢复 seq/hash 接着写」</b>：那正是攻击者想要的。
    /// 头是链上唯一的、日志之外的可信锚点；能从日志重建头，就等于头可以随便删——
    /// 删掉后重建出来的链「看起来完整」，而「这条链的头被人动过」这个事实再也无法自证。
    /// 因此头缺失 + 有日志 = 明确的「审计不可用」：拒绝一切写类 op，交给人看日志。
    /// </para>
    /// <para>
    /// 判据用「<b>尾窗口内</b>是否已有一条完整记录」而不是「文件是否存在」：崩溃留下的空卷 / 半行不算历史，
    /// 允许在该卷上做真首写（否则一次断电会让链永远写不进去）。注意这只是每卷末尾 32 KiB 的窗口
    /// （见 <see cref="ReadLastCompleteRecord"/>），<b>不是全量校验</b>：更早的记录若被整卷删光，
    /// 这里看不到——那种形态由 <see cref="Verify"/> 报。
    /// </para>
    /// </remarks>
    private void ThrowIfChainAlreadyHasRecordsLocked()
    {
        if (FindLatestLoggedSeqLocked() is { } tailSeq)
        {
            // 理由串是 370 排障的入口：一眼能看出「头没了但日志写到第几条」。
            throw new AuditUnavailableException(
                ErrorCode.AuditUnavailable,
                $"audit-head-missing-but-log-present:{_chainName}:seq={tailSeq}");
        }
    }

    /// <summary>读链上已有的最大 seq；各卷尾窗口内都没有完整记录（含空目录 / 空卷 / 仅半行）返回 <c>null</c>。</summary>
    /// <remarks>
    /// 逐卷只读尾部窗口，取全链最大 seq（与 <see cref="ReconcileHeadWithTail"/> 同口径）：
    /// 文件名排序不代表链顺序，时钟回拨会让最新记录落进更早命名的卷。
    /// </remarks>
    private long? FindLatestLoggedSeqLocked()
    {
        try
        {
            long? latest = null;
            foreach (var file in EnumerateChainFiles())
            {
                if (ReadLastCompleteRecord(file) is { } record && (latest is null || record.Seq > latest))
                {
                    latest = record.Seq;
                }
            }

            return latest;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 读不了日志 = 判不出「真首写 or 头被删」。方向只能是拒绝（fail-closed）：
            // 猜错的代价是永久分叉，报错的代价是一次可人工处置的写拒绝。
            throw new AuditUnavailableException(
                ErrorCode.AuditUnavailable,
                $"审计链 {_chainName} 的头缺失，且无法读取日志判断是否为首次写入：{ex.Message}",
                ex);
        }
    }

    private void TryRollbackHead(long seq, string hash)
    {
        // 补偿路径也可能撞上「头缺失」：把 seq=0 写进头等于伪造「空链」，
        // 下一次 Append 会据此重新从 seq=1 起链——正是 B7 要堵住的分叉形态。
        // 判不出历史时同样不写（宁可头继续缺失，让 Verify 报 HeadMismatch）。
        if (seq == 0)
        {
            try
            {
                if (FindLatestLoggedSeqLocked() is not null)
                {
                    return;
                }
            }
            catch (AuditUnavailableException)
            {
                return;
            }
        }

        try
        {
            _headStore.Set(_chainName, seq, hash);
        }
        catch (Exception)
        {
            // 补偿失败：head 领先文件，Verify 会报 TruncatedTail（方向安全，不吞掉原始失败）。
        }
    }

    private void AppendLineLocked(AuditRecord record)
    {
        var path = PathFor(record.Ts);
        var line = JsonSerializer.Serialize(ToJson(record), JsonOptions) + "\n";
        var bytes = Utf8NoBom.GetBytes(line);

        // 单次打开 + 写 + 长度校验（2026-11-13 审核 P1-5）：
        // File.AppendAllText 是"打开→写→关"，中途被强杀会留半行，而且它拿不到写入前的长度、
        // 失败时也没法回退。这里先记录起点，写后核对长度，失败把文件截回起点。
        using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);

        // 上一次崩溃留下的半行必须先截掉：直接在它后面追加会把坏行变成"中间行"，
        // Verify 从此永久判 TamperedRow，自愈路径彻底消失（SDS §7 的"可证明完整"就没了）。
        TruncateTrailingPartialLine(stream);

        var start = stream.Length;
        try
        {
            stream.Seek(0, SeekOrigin.End);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
            if (stream.Length != start + bytes.Length)
            {
                throw new IOException("audit-append-length-mismatch");
            }
        }
        catch
        {
            try
            {
                stream.SetLength(start);
                stream.Flush(flushToDisk: true);
            }
            catch (IOException)
            {
                // 回退失败：调用方会看到原始异常，Verify 下次仍按尾部截断归类（不自愈也不误判篡改）。
            }

            throw;
        }
    }

    /// <summary>head 领先文件时把它回退到文件里最后一条完整记录；一致或落后则不动。</summary>
    /// <param name="headSeq">当前 head 的 seq。</param>
    /// <param name="headHash">当前 head 的 hash。</param>
    /// <returns>续写应使用的 (seq, hash)。</returns>
    /// <remarks>
    /// 只在"head &gt; 文件尾"（追加中途崩溃）时回退；head 落后于文件不做处理——
    /// 按写入顺序（先 head 后文件）那意味着有人在文件里塞了记录，属篡改，交给 Verify 报。
    /// </remarks>
    private (long Seq, string Hash) ReconcileHeadWithTail(long headSeq, string headHash)
    {
        try
        {
            // 快路径（N11）：绝大多数追加只关心「文件尾是否已经追平 head」，而答案就在
            // 上一拍记下的那一卷末尾。全量枚举 + 逐卷读尾的代价随卷数线性增长（2 年 = 24 卷），
            // 每次写都付一遍会让审计延迟成为写类 op 的尾巴，超时还被判成「审计不可用」。
            if (_tailCachePath is { } cachedPath)
            {
                var cachedTail = TryReadTail(cachedPath);
                if (cachedTail is { } cached && cached.Seq >= headSeq)
                {
                    return (headSeq, headHash);
                }
            }

            var files = EnumerateChainFiles();
            if (files.Length == 0)
            {
                _tailCachePath = null;
                return (headSeq, headHash);
            }

            // **不能只取 files[^1]**（2026-11-13 复核）：分卷文件名按 Ordinal 排序，正常月份递增，
            // 但时钟回拨后最新一条可能落在更早命名的卷里；那时取"最后一卷"会把 head 回退到旧记录，
            // 下一次分配 seq 重号，链永久 TamperedMiddle——自愈反而变成更坏的故障。
            // 这里逐卷只读尾部窗口，取全链最大 seq。
            AuditRecord? tail = null;
            string? tailPath = null;
            foreach (var file in files)
            {
                var candidate = ReadLastCompleteRecord(file);
                if (candidate is { } record && (tail is null || record.Seq > tail.Seq))
                {
                    tail = record;
                    tailPath = file;
                }
            }

            // 缓存只记"确认过的那一卷"；文件被删/全卷不可读时清空，下一次追加会重新扫。
            _tailCachePath = tailPath;

            if (tail is null || tail.Seq >= headSeq)
            {
                return (headSeq, headHash);
            }

            _headStore.Set(_chainName, tail.Seq, tail.Hash);
            return (tail.Seq, tail.Hash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 对账失败不能以裸 IOException 逃出 Append：消费方只捕 AuditUnavailableException，
            // 否则"拒绝写"会退化成"未知异常"，调用方的错误处理全部失配。
            // 因此读异常一律 fail-closed：审计读不了时继续写就是在赌链不会断，而断链是永久性的。
            throw new AuditUnavailableException(
                ErrorCode.AuditUnavailable,
                $"审计链 {_chainName} 的链头对账失败：{ex.Message}",
                ex);
        }
    }

    /// <summary>读某一卷的尾部记录；卷已不存在时返回 <c>null</c>（调用方改走全量重扫）。</summary>
    /// <remarks>
    /// 只吞"文件不存在"这一种：那是正常的卷轮换/清理，重扫一遍即可。
    /// 其它 IO 故障上抛，由调用方收敛成 <see cref="AuditUnavailableException"/>。
    /// </remarks>
    private static AuditRecord? TryReadTail(string path)
    {
        try
        {
            return ReadLastCompleteRecord(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>只读一个卷的尾部窗口，返回其中最后一条完整记录；没有完整行返回 null。</summary>
    /// <remarks>
    /// 每次追加都全量读卷是 O(卷大小)（1 Hz 链会把大卷反复读穿）；这里只读末尾 32 KiB，
    /// 足够覆盖一条记录（args 再大也远小于这个窗口）。
    /// </remarks>
    private static AuditRecord? ReadLastCompleteRecord(string path)
    {
        const int Window = 32 * 1024;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long length = stream.Length;
        if (length == 0)
        {
            return null;
        }

        int take = (int)Math.Min(Window, length);
        byte[] buffer = new byte[take];
        stream.Seek(length - take, SeekOrigin.Begin);
        int read = 0;
        while (read < take)
        {
            int n = stream.Read(buffer, read, take - read);
            if (n <= 0)
            {
                break;
            }

            read += n;
        }

        string text = Utf8NoBom.GetString(buffer, 0, read);
        string[] lines = text.Split('\n');
        AuditRecord? last = null;

        // 最后一段是半行（或空串）时跳过；中间解析不了的也跳过，只认能完整解析的。
        for (int i = 0; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
            {
                continue;
            }

            if (TryParseLine(lines[i], out var parsed, out _))
            {
                last = parsed;
            }
        }

        return last;
    }

    /// <summary>把文件末尾"没有换行结尾的残行"截掉；文件本就以换行结尾时不动。</summary>
    /// <remarks>
    /// 只处理最后一小段（8 KiB）：残行是写入中断产生的，长度不会超过一条记录；
    /// 全文件扫描在大卷上是纯浪费。文件为空或没有换行时整体截空。
    /// </remarks>
    private static void TruncateTrailingPartialLine(FileStream stream)
    {
        var length = stream.Length;
        if (length == 0)
        {
            return;
        }

        const int Window = 8192;
        var take = (int)Math.Min(Window, length);
        var buffer = new byte[take];
        stream.Seek(length - take, SeekOrigin.Begin);
        var read = 0;
        while (read < take)
        {
            var n = stream.Read(buffer, read, take - read);
            if (n <= 0)
            {
                break;
            }

            read += n;
        }

        for (var i = read - 1; i >= 0; i--)
        {
            if (buffer[i] == (byte)'\n')
            {
                var keep = length - read + i + 1;
                if (keep < length)
                {
                    stream.SetLength(keep);
                }

                return;
            }
        }

        // 尾部 8 KiB 内没有换行：**不要**把文件截成 0（2026-11-13 复核：一条 ≥8 KiB 的残行
        // 会把整个卷清空——那是丢审计，比留一条坏行严重得多）。只有一个空文件才整体截空；
        // 否则保守不动，让 Verify 按 TruncatedTail 报出来交给人处理。
        if (length <= read)
        {
            stream.SetLength(0);
        }
    }

    /// <summary>按 UTC 年月分卷：<c>{chain}-YYYYMM.log</c>。</summary>
    private string PathFor(DateTimeOffset utcTimestamp) =>
        Path.Combine(
            _logDirectory,
            $"{_chainName}-{utcTimestamp.ToString("yyyyMM", CultureInfo.InvariantCulture)}.log");

    private static Dictionary<string, object?> ToJson(AuditRecord record) =>
        new(StringComparer.Ordinal)
        {
            ["seq"] = record.Seq,
            ["ts"] = record.Ts.ToString("o", CultureInfo.InvariantCulture),
            ["actor"] = record.Actor,
            ["op"] = record.Op,
            ["args"] = record.Args,
            ["result"] = record.Result,
            ["code"] = record.Code.ToString(),
            ["prevHash"] = record.PrevHash,
            ["hash"] = record.Hash,
        };

    private string[] EnumerateChainFiles() => _volumes.EnumerateChainFiles(_logDirectory, _chainName);

    private static IEnumerable<string> ReadLines(string path)
    {
        // FileShare.ReadWrite：写入方随时可能追加，核对不能被它挡住，也不能挡住它。
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Utf8NoBom);
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }

    private static bool TryParseLine(string line, out AuditRecord record, out string detail)
    {
        record = null!;
        detail = string.Empty;

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                detail = "不是 JSON 对象";
                return false;
            }

            if (!TryGet(root, "seq", out var seqElement) || !seqElement.TryGetInt64(out var seq))
            {
                detail = "缺少或非法的 seq";
                return false;
            }

            if (!TryGet(root, "ts", out var tsElement) || tsElement.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(
                    tsElement.GetString(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var ts))
            {
                detail = "缺少或非法的 ts";
                return false;
            }

            if (!TryGet(root, "actor", out var actorElement) || actorElement.ValueKind != JsonValueKind.String)
            {
                detail = "缺少 actor";
                return false;
            }

            if (!TryGet(root, "op", out var opElement) || opElement.ValueKind != JsonValueKind.String)
            {
                detail = "缺少 op";
                return false;
            }

            if (!TryGet(root, "result", out var resultElement) || resultElement.ValueKind != JsonValueKind.String)
            {
                detail = "缺少 result";
                return false;
            }

            if (!TryGet(root, "code", out var codeElement) || codeElement.ValueKind != JsonValueKind.String
                || !Enum.TryParse<ErrorCode>(codeElement.GetString(), ignoreCase: false, out var code))
            {
                detail = "缺少或非法的 code";
                return false;
            }

            if (!TryGet(root, "prevHash", out var prevElement) || prevElement.ValueKind != JsonValueKind.String)
            {
                detail = "缺少 prevHash";
                return false;
            }

            if (!TryGet(root, "hash", out var hashElement) || hashElement.ValueKind != JsonValueKind.String)
            {
                detail = "缺少 hash";
                return false;
            }

            if (!TryGet(root, "args", out var argsElement) || argsElement.ValueKind != JsonValueKind.Object)
            {
                detail = "缺少 args";
                return false;
            }

            var args = ToCanonicalValue(argsElement) as IReadOnlyDictionary<string, object?>
                       ?? AuditRecord.EmptyArgs;

            record = new AuditRecord(
                seq,
                ts,
                actorElement.GetString()!,
                opElement.GetString()!,
                args,
                resultElement.GetString()!,
                code,
                prevElement.GetString()!,
                hashElement.GetString()!);
            return true;
        }
        catch (JsonException ex)
        {
            detail = ex.Message;
            return false;
        }
        catch (InvalidOperationException ex)
        {
            detail = ex.Message;
            return false;
        }
        catch (FormatException ex)
        {
            detail = ex.Message;
            return false;
        }
    }

    private static bool TryGet(JsonElement element, string name, out JsonElement value) =>
        element.TryGetProperty(name, out value);

    /// <summary>
    /// 把 JSON 值转成规范化输入能吃的对象图：整数 → <see cref="long"/>，带小数 → <see cref="double"/>。
    /// </summary>
    /// <remarks>
    /// 往返一致性靠这一点：写入时 double 用 <c>"R"</c>，读回时按「有没有小数点」还原成 long/double，
    /// 两边算出的规范串相同（<c>1.0</c> 与 <c>1</c> 的规范形式都是 <c>1</c>）。
    /// </remarks>
    private static object? ToCanonicalValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.TryGetInt64(out var integer) ? integer : element.GetDouble(),
        JsonValueKind.Object => element.EnumerateObject()
            .ToDictionary(property => property.Name, property => ToCanonicalValue(property.Value), StringComparer.Ordinal),
        JsonValueKind.Array => element.EnumerateArray().Select(ToCanonicalValue).ToArray(),
        _ => null,
    };
}
