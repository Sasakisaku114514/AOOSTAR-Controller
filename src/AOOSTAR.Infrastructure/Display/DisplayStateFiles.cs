using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AOOSTAR.Application.Display;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Heartbeat;

namespace AOOSTAR.Infrastructure.Display;

/// <summary><c>pending-topology.json</c> 的读取结论（SDS #80.3 / #80.10）。</summary>
public enum PendingState
{
    /// <summary>没有残留文件（正常启动路径）。</summary>
    Missing = 0,

    /// <summary>文件在，但读不懂/被截断/CRC 不符/版本不符 → <b>只告警不动手</b>（#80.10）。</summary>
    Corrupted = 1,

    /// <summary>文件有效，且 <c>deadlineUtc</c> 已过、<c>phase != committed</c> → 需要回滚。</summary>
    Expired = 2,

    /// <summary>文件有效且未过期（倒计时进行中，另一个进程正在跑这条链）。</summary>
    Live = 3,
}

/// <summary><see cref="DisplayStateFiles.ReadPending()"/> 的结果。</summary>
/// <param name="State">结论。</param>
/// <param name="Pending">解析出的内容（<see cref="PendingState.Missing"/> / 损坏时为 <c>null</c>）。</param>
/// <param name="Diagnostic">可复制的判定依据（不含设备路径）。</param>
public readonly record struct PendingReadResult(PendingState State, PendingTopology? Pending, string Diagnostic);

/// <summary>
/// 显示状态文件（SDS #80.3 / #80.4 / #80.2）：<c>pending-topology.json</c>、
/// <c>display-backup.json</c>、<c>watchdog-heartbeat.bin</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么这三份文件必须住在同一个类里</b>：它们的字段必须同源——<c>pending</c> 里的
/// <c>paths[]/modes[]</c> 就是回滚要回灌的那份配置，<c>backup</c> 是同一份快照的跨重启形态。
/// 拆成三个类之后，"两边各自序列化一遍"迟早漂移，而漂移的表现是<b>回滚后配置与原样不同</b>
/// （旋转/缩放悄悄回到默认），用户只会看到"恢复了个寂寞"。
/// </para>
/// <para>
/// <b>原子替换 = 同目录 temp + <c>File.Move(overwrite: true)</c></b>：断电/崩溃时读者要么看到旧文件、
/// 要么看到新文件，永远不会看到半截 JSON。半截 JSON 在 <c>pending</c> 上的后果是
/// "看门狗以为没有变更"或"以为有变更但配置是空的"，两者都会导致回滚方向错误。
/// </para>
/// <para>
/// <b>CRC 覆盖的是字段的二进制规范序，不是 JSON 文本</b>：JSON 文本的键序与转义随序列化器实现变化，
/// 拿文本算 CRC 会把"换了个序列化器"变成"文件损坏"——那是最难查的一类假故障。
/// </para>
/// <para>
/// <b>全部方法不抛异常</b>（除参数校验）：盘满/目录只读/文件被占用都折成 <c>false</c> 或
/// <see cref="PendingState.Corrupted"/>，由调用方转成 <see cref="DisplayCode"/>。
/// </para>
/// </remarks>
public sealed class DisplayStateFiles
{
    /// <summary><c>pending-topology.json</c>（SDS #80.3）。</summary>
    public const string PendingFileName = "pending-topology.json";

    /// <summary><c>display-backup.json</c>（SDS #80.4）。</summary>
    public const string BackupFileName = "display-backup.json";

    /// <summary><c>watchdog-heartbeat.bin</c>（SDS #80.2，与 SDS §7 的 16 字节布局一致）。</summary>
    public const string WatchdogHeartbeatFileName = "watchdog-heartbeat.bin";

    /// <summary>schema 版本（#80.3 钉死为 1）。</summary>
    public const int SchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,

        // 不写 BOM、不转义非 ASCII：文件是给人看的诊断件，内容全是 ASCII 字段值 + 中文只在注释里。
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly TimeProvider _time;

    /// <summary>按目录创建；目录不存在时<b>不</b>在构造期创建（构造期碰盘会让启动路径多一个失败面）。</summary>
    /// <param name="directory">例如 <c>%LocalAppData%\AOOSTARController</c>。</param>
    /// <param name="time">时钟（测试用 <c>FakeTimeProvider</c>；生产传 <c>null</c>）。</param>
    public DisplayStateFiles(string directory, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        DirectoryPath = System.IO.Path.GetFullPath(directory);
        PendingPath = System.IO.Path.Combine(DirectoryPath, PendingFileName);
        BackupPath = System.IO.Path.Combine(DirectoryPath, BackupFileName);
        WatchdogHeartbeatPath = System.IO.Path.Combine(DirectoryPath, WatchdogHeartbeatFileName);
        _time = time ?? TimeProvider.System;
    }

    /// <summary><c>%LocalAppData%\AOOSTARController</c>（SDS #80.3 规定的落盘位置）。</summary>
    /// <remarks>
    /// 用 <c>LocalApplicationData</c> 而不是 <c>ApplicationData</c>：漫游配置下
    /// <c>ApplicationData</c> 会被同步到域控，一份"本机显示拓扑"跟着用户跑到另一台机器上毫无意义。
    /// </remarks>
    public static string DefaultDirectory =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AOOSTARController");

    /// <summary>目录。</summary>
    public string DirectoryPath { get; }

    /// <summary><c>pending-topology.json</c> 的完整路径。</summary>
    public string PendingPath { get; }

    /// <summary><c>display-backup.json</c> 的完整路径。</summary>
    public string BackupPath { get; }

    /// <summary><c>watchdog-heartbeat.bin</c> 的完整路径。</summary>
    public string WatchdogHeartbeatPath { get; }

    // ── pending ──────────────────────────────────────────────────────────────

    /// <summary>
    /// 原子写入 <c>pending-topology.json</c>（覆盖旧的）。
    /// </summary>
    /// <param name="pending">内容；<see cref="PendingTopology.Crc32"/> 由本方法重算后写入。</param>
    /// <param name="error">失败原因（成功时为 <c>null</c>）。</param>
    /// <remarks>
    /// <see cref="PendingTopology.Crc32"/> 一律以本方法重算的值为准：调用方手里的那份可能来自上一轮，
    /// 直接写进去会让文件"自带正确校验值但内容已被改过"，CRC 就失去意义了。
    /// </remarks>
    public bool TryWritePending(PendingTopology pending, out string? error)
    {
        ArgumentNullException.ThrowIfNull(pending);

        if (pending.Kind == PendingKind.Mode && pending.ModeTarget is not { } modeTarget)
        {
            // 模式 pending 没有"回到哪个模式"就等于没有回滚依据：写下去只会在超时后
            // 让看门狗拿着一份空依据去动屏幕。宁可写失败，让调用方中止这次变更。
            error = "模式 pending 缺少目标屏/旧模式，拒绝写入";
            return false;
        }

        var crc = ComputeCrc(pending);
        var document = new PendingDocument
        {
            V = pending.Version,
            TsUtc = pending.TimestampUtc,
            DeadlineUtc = pending.DeadlineUtc,
            Phase = PhaseToText(pending.Phase),
            UiPid = pending.UiPid,
            UiSessionId = pending.UiSessionId,
            TopologyKind = pending.Topology.ToString(),

            // 拓扑 pending 不写 kind（保持 v1 旧文件的字节形态与 CRC 输入），
            // 只有模式 pending 才需要判别符——理由见 PendingKind 的类型注释。
            Kind = pending.Kind == PendingKind.Mode ? KindToText(pending.Kind) : null,
            ModeTarget = pending.ModeTarget is { } target
                ? new PendingModeTargetDocument
                {
                    GdiDeviceName = target.GdiDeviceName,
                    Width = target.Width,
                    Height = target.Height,
                }
                : null,
            Paths = pending.Paths,
            Modes = pending.Modes,
            Crc32 = crc.ToString("x8", System.Globalization.CultureInfo.InvariantCulture),
        };

        byte[] bytes;
        try
        {
            bytes = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
        }
        catch (Exception exception) when (exception is NotSupportedException or InvalidOperationException)
        {
            // 记录里有序列化器不支持的成员（例如未来加了自定义类型）：属于编程错误，
            // 但仍不抛给调用方——拓扑链的失败语义只允许 Code。
            error = "序列化 pending 失败：" + exception.GetType().Name;
            return false;
        }

        return TryWriteAtomic(PendingPath, bytes, out error);
    }

    /// <summary>读 <c>pending-topology.json</c>（用本类时钟判定 <c>deadlineUtc</c>）。</summary>
    public PendingReadResult ReadPending() => ReadPending(_time.GetUtcNow());

    /// <summary>读 <c>pending-topology.json</c>，按 <paramref name="now"/> 判定是否过期。</summary>
    /// <remarks>
    /// 时钟由调用方给出：UI 与看门狗<b>读同一个 <c>deadlineUtc</c> 字段</b>，
    /// 各自"现在的时刻"必须显式传入（#80.3：不各写魔法数）。
    /// </remarks>
    public PendingReadResult ReadPending(DateTimeOffset now)
    {
        if (!TryReadAllBytes(PendingPath, out var bytes, out var readError))
        {
            return new PendingReadResult(PendingState.Missing, null, readError);
        }

        PendingDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<PendingDocument>(bytes, JsonOptions);
        }
        catch (JsonException)
        {
            return new PendingReadResult(PendingState.Corrupted, null, "pending 不是合法 JSON");
        }

        if (document is null)
        {
            return new PendingReadResult(PendingState.Corrupted, null, "pending 内容为空");
        }

        if (document.Paths is null || document.Modes is null)
        {
            return new PendingReadResult(PendingState.Corrupted, null, "pending 的 paths/modes 缺失");
        }

        if (document.V != SchemaVersion)
        {
            return new PendingReadResult(
                PendingState.Corrupted,
                null,
                $"pending schema 版本不符：v={document.V}（期望 {SchemaVersion}）");
        }

        if (!TryParsePhase(document.Phase, out var phase) || !TryParseTopology(document.TopologyKind, out var topology))
        {
            return new PendingReadResult(PendingState.Corrupted, null, "pending 含非法枚举值");
        }

        // 缺 kind = v1 的拓扑 pending（向后兼容的唯一判据，见 PendingKind 的类型注释）。
        var kind = PendingKind.Topology;
        if (!string.IsNullOrEmpty(document.Kind) && !TryParseKind(document.Kind, out kind))
        {
            return new PendingReadResult(PendingState.Corrupted, null, "pending 含非法 kind 值");
        }

        PendingModeTarget? modeTarget = null;
        if (kind == PendingKind.Mode)
        {
            // 缺字段 / 宽高非正 → 损坏，不猜。拿一个 0×0 或空 GDI 名去 SetMode
            // 只会得到一次无意义的写库尝试，还挡着后续所有显示操作。
            if (document.ModeTarget is not { } target
                || string.IsNullOrWhiteSpace(target.GdiDeviceName)
                || target.Width <= 0
                || target.Height <= 0)
            {
                return new PendingReadResult(PendingState.Corrupted, null, "模式 pending 缺少目标屏/旧模式");
            }

            modeTarget = new PendingModeTarget(target.GdiDeviceName, target.Width, target.Height);
        }

        if (!uint.TryParse(document.Crc32, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var storedCrc))
        {
            return new PendingReadResult(PendingState.Corrupted, null, "pending 的 crc32 字段不可解析");
        }

        var pending = new PendingTopology(
            document.V,
            document.TsUtc,
            document.DeadlineUtc,
            phase,
            document.UiPid,
            document.UiSessionId,
            topology,
            document.Paths,
            document.Modes,
            storedCrc)
        {
            Kind = kind,
            ModeTarget = modeTarget,
        };

        var computed = ComputeCrc(pending);
        if (computed != storedCrc)
        {
            // 只告警不动手（#80.10）：拿一份"校验不过"的配置去 SetDisplayConfig，
            // 等于把截断的文件变成一套真实的显示设置。
            return new PendingReadResult(
                PendingState.Corrupted,
                null,
                $"pending crc32 不符：stored=0x{storedCrc:x8} computed=0x{computed:x8}");
        }

        if (phase != PendingPhase.Committed && now > pending.DeadlineUtc)
        {
            return new PendingReadResult(
                PendingState.Expired,
                pending,
                $"pending 已过期：deadlineUtc={pending.DeadlineUtc:O} now={now:O} phase={phase}");
        }

        return new PendingReadResult(PendingState.Live, pending, $"phase={phase} deadlineUtc={pending.DeadlineUtc:O}");
    }

    /// <summary>删除 <c>pending-topology.json</c>（不存在也算成功：清理是幂等的）。</summary>
    /// <param name="error">失败原因。</param>
    public bool TryDeletePending(out string? error)
    {
        try
        {
            if (File.Exists(PendingPath))
            {
                File.Delete(PendingPath);
            }

            error = null;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error = "删除 pending 失败：" + exception.GetType().Name;
            return false;
        }
    }

    /// <summary>
    /// 构造一份"待写入"的 pending（CRC 占位 0，由 <see cref="TryWritePending"/> 重算）。
    /// </summary>
    /// <param name="backup">快照（paths/modes 原序）。</param>
    /// <param name="phase">阶段。</param>
    /// <param name="now">写入时刻。</param>
    /// <param name="deadline">超时界线（提交时刻 + 20 s）。</param>
    /// <param name="uiPid">UI 进程号。</param>
    /// <param name="uiSessionId">UI 会话号。</param>
    public static PendingTopology CreatePending(
        DisplayConfigBackup backup,
        PendingPhase phase,
        DateTimeOffset now,
        DateTimeOffset deadline,
        int uiPid,
        int uiSessionId)
    {
        ArgumentNullException.ThrowIfNull(backup);

        return new PendingTopology(
            SchemaVersion,
            now,
            deadline,
            phase,
            uiPid,
            uiSessionId,
            backup.Topology,
            backup.Paths,
            backup.Modes,
            0);
    }

    /// <summary>
    /// 构造一份"待写入"的<b>模式</b> pending（CRC 占位 0，由 <see cref="TryWritePending"/> 重算）。
    /// </summary>
    /// <param name="modeTarget">目标屏 + 改之前的宽×高。</param>
    /// <param name="topology">写入时的拓扑形态（只用于文案/证据，回滚不依赖它）。</param>
    /// <param name="phase">阶段。</param>
    /// <param name="now">写入时刻。</param>
    /// <param name="deadline">超时界线（与拓扑 pending 同一个 20 s 口径）。</param>
    /// <param name="uiPid">UI 进程号。</param>
    /// <param name="uiSessionId">UI 会话号。</param>
    /// <remarks>
    /// <b>paths/modes 留空是刻意的</b>：模式回滚只回滚那一个 mode，不碰拓扑。
    /// 把快照整套塞进来会让"看门狗拿到了 paths"这件事变得含混——任何一段代码都可以
    /// 顺手拿它去 <c>RestoreSnapshot</c>，而那会把用户的布局一起退回去。
    /// 空数组 + <see cref="PendingKind.Mode"/> 让"这份 pending 只能按模式回滚"成为结构事实。
    /// </remarks>
    public static PendingTopology CreateModePending(
        PendingModeTarget modeTarget,
        TopologyKind topology,
        PendingPhase phase,
        DateTimeOffset now,
        DateTimeOffset deadline,
        int uiPid,
        int uiSessionId) =>
        new(
            SchemaVersion,
            now,
            deadline,
            phase,
            uiPid,
            uiSessionId,
            topology,
            Array.Empty<PathSnapshot>(),
            Array.Empty<ModeSnapshot>(),
            0)
        {
            Kind = PendingKind.Mode,
            ModeTarget = modeTarget,
        };

    // ── backup ───────────────────────────────────────────────────────────────

    /// <summary>原子写入 <c>display-backup.json</c>（幂等：同内容重复写不报错）。</summary>
    /// <param name="backup">快照（paths/modes <b>原序、不裁剪</b>）。</param>
    /// <param name="error">失败原因。</param>
    /// <remarks>
    /// <c>crc32</c> 由本方法按 <see cref="ComputeCrc(DisplayConfigBackup)"/> 重算后写入，
    /// 与 pending <b>同一规范</b>（同样的字段序、同样的 CRC32 算法）。
    /// </remarks>
    public bool TryWriteBackup(DisplayConfigBackup backup, out string? error)
    {
        ArgumentNullException.ThrowIfNull(backup);

        var document = new BackupDocument
        {
            V = SchemaVersion,
            CapturedAt = backup.CapturedAt,
            TopologyKind = backup.Topology.ToString(),
            Paths = backup.Paths,
            Modes = backup.Modes,
            Crc32 = ComputeCrc(backup).ToString("x8", System.Globalization.CultureInfo.InvariantCulture),
        };

        byte[] bytes;
        try
        {
            bytes = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
        }
        catch (Exception exception) when (exception is NotSupportedException or InvalidOperationException)
        {
            error = "序列化 backup 失败：" + exception.GetType().Name;
            return false;
        }

        return TryWriteAtomic(BackupPath, bytes, out error);
    }

    /// <summary>读 <c>display-backup.json</c>；不存在/损坏/CRC 不符/版本不符 → <c>null</c>。</summary>
    public DisplayConfigBackup? ReadBackup()
    {
        if (!TryReadAllBytes(BackupPath, out var bytes, out _))
        {
            return null;
        }

        try
        {
            var document = JsonSerializer.Deserialize<BackupDocument>(bytes, JsonOptions);
            if (document is null || document.V != SchemaVersion
                || document.Paths is null || document.Modes is null)
            {
                return null;
            }

            if (!TryParseTopology(document.TopologyKind, out var topology))
            {
                return null;
            }

            if (!uint.TryParse(document.Crc32, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var storedCrc))
            {
                return null;
            }

            var backup = new DisplayConfigBackup(document.Paths, document.Modes, topology, document.CapturedAt);
            if (ComputeCrc(backup) != storedCrc)
            {
                // 校验不过 = 等价于没有备份：拿半截配置回灌会把用户的屏幕换成另一副样子。
                return null;
            }

            return backup;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ── watchdog 心跳 ────────────────────────────────────────────────────────

    /// <summary>读看门狗心跳（16 字节定长，SDS §7 布局）；不存在/CRC 不符 → <c>null</c>。</summary>
    public HeartbeatSnapshot? ReadWatchdogHeartbeat() =>
        HeartbeatFile.TryRead(WatchdogHeartbeatPath, out var snapshot) ? snapshot : null;

    /// <summary>原子写一次看门狗心跳。</summary>
    /// <param name="now">写入时刻。</param>
    /// <param name="sequence">序号（看门狗自己保证单调；本类不改写它）。</param>
    /// <param name="error">失败原因。</param>
    public bool TryWriteWatchdogHeartbeat(DateTimeOffset now, uint sequence, out string? error)
    {
        var buffer = new byte[HeartbeatFile.Size];
        HeartbeatFile.Encode(now.ToUnixTimeMilliseconds(), sequence, buffer);
        return TryWriteAtomic(WatchdogHeartbeatPath, buffer, out error);
    }

    // ── 内部 ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// CRC32 的输入是字段的<b>二进制规范序</b>（小端、定长、按声明顺序）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 时间戳取 Unix 毫秒：JSON 的 <c>DateTimeOffset</c> 往返保留 ticks，但毫秒足以表达
    /// "20 s 截止时刻"，而 ms 是唯一不会因序列化器精度差异而漂移的刻度。
    /// </para>
    /// <para>
    /// <b>新字段必须一并写进 CRC</b>（M6x 审核 P1-2）：<c>pixelRate/hSync/totalSize</c> 与
    /// path 的刷新率有理数都是回灌的输入，漏进 CRC 就等于"手改这几个字段不会被发现"——
    /// 而它们改错的表现是 87 或静默换模式，比文件截断更难查。
    /// </para>
    /// </remarks>
    internal static uint ComputeCrc(PendingTopology pending)
    {
        ArgumentNullException.ThrowIfNull(pending);

        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(pending.Version);
            writer.Write(pending.TimestampUtc.ToUnixTimeMilliseconds());
            writer.Write(pending.DeadlineUtc.ToUnixTimeMilliseconds());
            writer.Write((int)pending.Phase);
            writer.Write(pending.UiPid);
            writer.Write(pending.UiSessionId);
            writer.Write((int)pending.Topology);
            WritePaths(writer, pending.Paths);
            WriteModes(writer, pending.Modes);

            // 模式字段<b>只对模式 pending</b>进 CRC：拓扑 pending 的 CRC 输入必须与 v1 逐字节一致，
            // 否则升级后盘上那份旧 pending（用户正黑屏，靠它回滚）会被判成 Corrupted 并归档。
            // 反过来，模式 pending 把 kind 也写进 CRC：手改 kind 会同时改变校验输入，逃不掉。
            if (pending.Kind == PendingKind.Mode)
            {
                var modeTarget = pending.ModeTarget ?? default;
                writer.Write((int)pending.Kind);
                writer.Write(modeTarget.GdiDeviceName ?? string.Empty);
                writer.Write(modeTarget.Width);
                writer.Write(modeTarget.Height);
            }
        }

        return Crc32.Compute(stream.GetBuffer().AsSpan(0, (int)stream.Length));
    }

    /// <summary>
    /// <c>display-backup.json</c> 的 CRC32（与 pending <b>同一规范</b>：同样的 paths/modes 字段序）。
    /// </summary>
    /// <remarks>
    /// 备份文件跨重启生效，是"恢复上次显示配置"唯一的输入。没有 CRC 时，一份被截断的备份
    /// 会被当成合法快照回灌，用户看到的是"点了恢复，屏幕变成了另一副样子"。校验不过就返回
    /// <c>null</c>（等价于"没有备份"），绝不拿半截内容去 <c>SetDisplayConfig</c>。
    /// </remarks>
    internal static uint ComputeCrc(DisplayConfigBackup backup)
    {
        ArgumentNullException.ThrowIfNull(backup);

        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(SchemaVersion);
            writer.Write(backup.CapturedAt.ToUnixTimeMilliseconds());
            writer.Write((int)backup.Topology);
            WritePaths(writer, backup.Paths);
            WriteModes(writer, backup.Modes);
        }

        return Crc32.Compute(stream.GetBuffer().AsSpan(0, (int)stream.Length));
    }

    private static void WritePaths(BinaryWriter writer, IReadOnlyList<PathSnapshot> paths)
    {
        writer.Write(paths.Count);
        foreach (var path in paths)
        {
            writer.Write(path.AdapterId.AdapterDeviceName ?? string.Empty);
            writer.Write(path.AdapterId.HighPart);
            writer.Write(path.AdapterId.LowPart);
            writer.Write(path.TargetId);
            writer.Write(path.SourceId);
            writer.Write(path.TargetModeInfoIdx);
            writer.Write(path.SourceModeInfoIdx);
            writer.Write(path.Rotation);
            writer.Write(path.Scaling);
            writer.Write(path.ScanLineOrdering);

            // 刷新率两套值都进 CRC：取整值管展示，有理数管回灌，改任何一个都必须被发现。
            writer.Write(path.RefreshNum);
            writer.Write(path.RefreshDen);
            writer.Write(path.RefreshRate.Width);
            writer.Write(path.RefreshRate.Height);
            writer.Write(path.RefreshRate.RefreshHz);
            writer.Write(path.RefreshRate.BitsPerPel);
            writer.Write(path.Active);
            writer.Write(path.PathFlags);
        }
    }

    private static void WriteModes(BinaryWriter writer, IReadOnlyList<ModeSnapshot> modes)
    {
        writer.Write(modes.Count);
        foreach (var mode in modes)
        {
            writer.Write(mode.InfoType);
            writer.Write(mode.Id);
            writer.Write(mode.AdapterId.AdapterDeviceName ?? string.Empty);
            writer.Write(mode.AdapterId.HighPart);
            writer.Write(mode.AdapterId.LowPart);
            writer.Write(mode.Width);
            writer.Write(mode.Height);
            writer.Write(mode.PixelFormat);
            writer.Write(mode.PositionX);
            writer.Write(mode.PositionY);
            writer.Write(mode.TargetWidth);
            writer.Write(mode.TargetHeight);
            writer.Write(mode.VsyncNum);
            writer.Write(mode.VsyncDen);
            writer.Write(mode.PixelRate);
            writer.Write(mode.HSyncNum);
            writer.Write(mode.HSyncDen);
            writer.Write(mode.VideoStandard);
            writer.Write(mode.ScanLineOrdering);
            writer.Write(mode.TotalWidth);
            writer.Write(mode.TotalHeight);
        }
    }

    private static bool TryWriteAtomic(string path, byte[] bytes, out string? error)
    {
        var tempPath = path + ".tmp";
        try
        {
            var directory = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                System.IO.Directory.CreateDirectory(directory);
            }

            using (var stream = new FileStream(
                tempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            // 同目录 rename：跨卷 Move 会退化成"复制+删除"，那就不是原子替换了。
            File.Move(tempPath, path, overwrite: true);
            error = null;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 把"临时文件没清掉"也写进返回值：残留的 .tmp 会让下一次原子替换的目标被占用，
            // 属于必须能被看见的次要失败（吞掉它就变成"第二次也失败，但不知道原因"）。
            error = $"原子写入 {System.IO.Path.GetFileName(path)} 失败：{exception.GetType().Name}{TryDeleteTemp(tempPath)}";
            return false;
        }
    }

    /// <summary>清理临时文件；返回可拼接的诊断片段（成功时为空串）。</summary>
    private static string TryDeleteTemp(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }

            return string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"；残留临时文件清理失败：{exception.GetType().Name}";
        }
    }

    private static bool TryReadAllBytes(string path, out byte[] bytes, out string diagnostic)
    {
        try
        {
            bytes = File.ReadAllBytes(path);
            diagnostic = string.Empty;
            return true;
        }
        catch (FileNotFoundException)
        {
            bytes = Array.Empty<byte>();
            diagnostic = "文件不存在";
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            bytes = Array.Empty<byte>();
            diagnostic = "目录不存在";
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            bytes = Array.Empty<byte>();
            diagnostic = "读取失败：" + exception.GetType().Name;
            return false;
        }
    }

    private static string PhaseToText(PendingPhase phase) => phase switch
    {
        PendingPhase.AboutToApply => "aboutToApply",
        PendingPhase.Applied => "applied",
        PendingPhase.Committed => "committed",

        // 枚举之外的取值说明调用方传了未定义值：写盘时按最保守的阶段处理（看门狗会回滚），
        // 但正常路径不可能到这里（写方是同一个枚举）。
        _ => "aboutToApply",
    };

    private static bool TryParsePhase(string? text, out PendingPhase phase)
    {
        switch (text)
        {
            case "aboutToApply":
                phase = PendingPhase.AboutToApply;
                return true;
            case "applied":
                phase = PendingPhase.Applied;
                return true;
            case "committed":
                phase = PendingPhase.Committed;
                return true;
            default:
                phase = PendingPhase.AboutToApply;
                return false;
        }
    }

    private static bool TryParseTopology(string? text, out TopologyKind topology) =>
        Enum.TryParse(text, ignoreCase: false, out topology) && Enum.IsDefined(topology);

    private static string KindToText(PendingKind kind) => kind switch
    {
        PendingKind.Mode => "mode",
        _ => "topology",
    };

    private static bool TryParseKind(string? text, out PendingKind kind)
    {
        switch (text)
        {
            case "topology":
                kind = PendingKind.Topology;
                return true;
            case "mode":
                kind = PendingKind.Mode;
                return true;
            default:
                kind = PendingKind.Topology;
                return false;
        }
    }

    private sealed class PendingDocument
    {
        [JsonPropertyName("v")]
        public int V { get; set; }

        [JsonPropertyName("tsUtc")]
        public DateTimeOffset TsUtc { get; set; }

        [JsonPropertyName("deadlineUtc")]
        public DateTimeOffset DeadlineUtc { get; set; }

        [JsonPropertyName("phase")]
        public string Phase { get; set; } = "aboutToApply";

        [JsonPropertyName("uiPid")]
        public int UiPid { get; set; }

        [JsonPropertyName("uiSessionId")]
        public int UiSessionId { get; set; }

        [JsonPropertyName("topologyKind")]
        public string TopologyKind { get; set; } = nameof(AOOSTAR.Domain.TopologyKind.Unknown);

        /// <summary>
        /// 变更种类（<c>"mode"</c>）；<b>缺字段 = 拓扑变更</b>（v1 旧文件）。
        /// </summary>
        /// <remarks>
        /// 用 <see cref="JsonIgnoreCondition.WhenWritingNull"/> 让拓扑 pending 的 JSON 与 v1 完全一致：
        /// 字段集合保持可读、CRC 输入保持可对齐，升级前后互读都不会被当成损坏。
        /// </remarks>
        [JsonPropertyName("kind")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Kind { get; set; }

        /// <summary>模式 pending 的回滚依据；拓扑 pending 不写。</summary>
        [JsonPropertyName("modeTarget")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public PendingModeTargetDocument? ModeTarget { get; set; }

        [JsonPropertyName("paths")]
        public IReadOnlyList<PathSnapshot> Paths { get; set; } = Array.Empty<PathSnapshot>();

        [JsonPropertyName("modes")]
        public IReadOnlyList<ModeSnapshot> Modes { get; set; } = Array.Empty<ModeSnapshot>();

        [JsonPropertyName("crc32")]
        public string Crc32 { get; set; } = "00000000";
    }

    /// <summary>模式 pending 的 JSON 形态（与 <see cref="PendingModeTarget"/> 逐字段对应）。</summary>
    internal sealed class PendingModeTargetDocument
    {
        [JsonPropertyName("gdiDeviceName")]
        public string GdiDeviceName { get; set; } = string.Empty;

        [JsonPropertyName("width")]
        public int Width { get; set; }

        [JsonPropertyName("height")]
        public int Height { get; set; }
    }

    private sealed class BackupDocument
    {
        [JsonPropertyName("v")]
        public int V { get; set; }

        [JsonPropertyName("capturedAt")]
        public DateTimeOffset CapturedAt { get; set; }

        [JsonPropertyName("topologyKind")]
        public string TopologyKind { get; set; } = nameof(AOOSTAR.Domain.TopologyKind.Unknown);

        [JsonPropertyName("paths")]
        public IReadOnlyList<PathSnapshot> Paths { get; set; } = Array.Empty<PathSnapshot>();

        [JsonPropertyName("modes")]
        public IReadOnlyList<ModeSnapshot> Modes { get; set; } = Array.Empty<ModeSnapshot>();

        /// <summary>
        /// 内容校验值（与 pending 同规范）。默认 <c>00000000</c> 只用于"缺字段"的旧文件——
        /// 那种文件一定校验不过，于是被当成"没有备份"，而不是被当成合法快照。
        /// </summary>
        [JsonPropertyName("crc32")]
        public string Crc32 { get; set; } = "00000000";
    }
}
