using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using AOOSTAR.Domain;
using AOOSTAR.UI.Services.Diagnostics;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.Services.Fan;

/// <summary>
/// 配置库里的一条命名曲线（<b>只描述"用户存下来的一条曲线"</b>，不参与下发）。
/// </summary>
/// <remarks>
/// <para>
/// <b>与 <see cref="FanCurveProfile"/> 的分工</b>：那个类型还带滞回与最低启动占空比，
/// 属于"整机策略"；本产品当前协议（<c>fan.curve</c>）只接受点集，滞回由服务端按档位固定。
/// 库里若也存滞回，界面就会显示两个用户改不了的字段——"界面上配了、实际没生效"的假配置。
/// 故这里只存点集，与协议同形。
/// </para>
/// <para>
/// <b>为什么是 record</b>：条目是不可变快照。覆盖保存时构造新实例而不是改字段，
/// 列表里的旧实例不会在用户没察觉的情况下变值（下拉框选中项指向的就是它）。
/// </para>
/// </remarks>
/// <param name="Id">稳定标识（GUID 字符串）；覆盖保存按它匹配。</param>
/// <param name="Name">显示名（1–24 个字符，去首尾空格，忽略大小写唯一）。</param>
/// <param name="Points">曲线点（已过生产限值校验）。</param>
/// <param name="CreatedAt">创建时间。</param>
/// <param name="UpdatedAt">最后修改时间（覆盖保存时推进）。</param>
public sealed record FanCurveProfileEntry(
    string Id,
    string Name,
    IReadOnlyList<FanCurvePoint> Points,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>整库快照。</summary>
/// <param name="Version">Schema 版本（当前 <see cref="CurrentVersion"/>）。</param>
/// <param name="Entries">条目（按写入顺序）。</param>
/// <param name="SkippedEntries">读取时因单条损坏/重复被跳过的条数（用于状态行提示）。</param>
public sealed record FanCurveProfileLibrary(
    int Version,
    IReadOnlyList<FanCurveProfileEntry> Entries,
    int SkippedEntries = 0)
{
    /// <summary>当前 Schema 版本。读到更高版本时整库按"不支持"处理，不猜测字段含义。</summary>
    public const int CurrentVersion = 1;

    /// <summary>配置库容量上限：只在新增加时判定，读取不截断。</summary>
    /// <remarks>
    /// 20 份是"够用且还能一眼扫完"的量：5 寸屏的下拉列表超过一屏半就难以定位，
    /// 而每条曲线只有 3–8 个点，容量限制的真实目的是防误触反复"另存为"把库塞满。
    /// <b>读取不按上限截断</b>：手改/旧版本留下的 21 条应当原样呈现，
    /// 由用户在界面上删掉多余的；读的时候悄悄丢一条，等于让用户的配置凭空消失。
    /// </remarks>
    public const int MaxProfiles = 20;

    /// <summary>名称最大长度（按 Unicode 码位计，一个 emoji 算 1 个字符）。</summary>
    public const int MaxNameLength = 24;

    /// <summary>空库（文件缺失 / 损坏 / 版本不支持都用它，调用方不必区分）。</summary>
    public static FanCurveProfileLibrary Empty { get; } =
        new(CurrentVersion, Array.Empty<FanCurveProfileEntry>());
}

/// <summary>写入结果：区分"存下去了"与两种失败（库读不出 / 磁盘写不进）。</summary>
public enum FanCurveProfileWriteStatus
{
    /// <summary>已落盘。</summary>
    Saved,

    /// <summary>库文件存在但读不出（IO 失败 / 解析失败 / 版本不支持），本次拒绝改写。</summary>
    LibraryUnreadable,

    /// <summary>库读到了，但写盘失败（目录不可写、磁盘满、文件被占用）。</summary>
    WriteFailed,
}

/// <summary>写入结果（<see cref="Entry"/> 只在保存成功时有值）。</summary>
/// <param name="Status">结果。</param>
/// <param name="Entry">落库后的条目（时间戳已归一）。</param>
public sealed record FanCurveProfileWriteResult(FanCurveProfileWriteStatus Status, FanCurveProfileEntry? Entry)
{
    /// <summary>是否落盘成功。</summary>
    public bool IsSaved => Status == FanCurveProfileWriteStatus.Saved;

    /// <summary>成功结果。</summary>
    /// <param name="entry">落库后的条目。</param>
    public static FanCurveProfileWriteResult Ok(FanCurveProfileEntry? entry = null) => new(FanCurveProfileWriteStatus.Saved, entry);

    /// <summary>库文件读不出，本次未改写。</summary>
    public static FanCurveProfileWriteResult Unreadable() => new(FanCurveProfileWriteStatus.LibraryUnreadable, null);

    /// <summary>写盘失败。</summary>
    public static FanCurveProfileWriteResult NotWritten() => new(FanCurveProfileWriteStatus.WriteFailed, null);
}

/// <summary>
/// 曲线配置库的持久化端口（命名保存 / 覆盖 / 删除）。
/// </summary>
/// <remarks>
/// <para>
/// <b>与 <see cref="IFanCurveStore"/> 为什么是两个端口</b>：那个端口只有一个槽位，
/// 存的是"上次应用成功的点集"，专供重启后重放；本端口管的是"用户存下来的多个候选"，
/// 选中一条<b>不会</b>写硬件，也<b>不会</b>写 hardware 重放文件。
/// </para>
/// <para>
/// <b>为什么读分成两条路</b>：页面加载可以"读不懂就当没有"（少一个可选菜单不致命），
/// 但写操作不能——把"读失败"当成空库写回去，会一次性抹掉用户的全部配置。
/// </para>
/// </remarks>
public interface IFanCurveProfileStore
{
    /// <summary>供页面加载：文件缺失 / 损坏 / 版本不支持都返回空库（不抛）。</summary>
    FanCurveProfileLibrary Read();

    /// <summary>
    /// 供写操作：只有"文件不存在"或"读成功"才返回 <c>true</c>；
    /// 文件存在但读不出（IO / 解析 / 版本）返回 <c>false</c>，调用方必须放弃本次写入。
    /// </summary>
    /// <param name="library">读到的库；返回 <c>false</c> 时是空库。</param>
    bool TryReadForMutation(out FanCurveProfileLibrary library);

    /// <summary>按 <see cref="FanCurveProfileEntry.Id"/> 覆盖或新增。</summary>
    /// <exception cref="ArgumentException">名称不合规 / 重名 / 库已满 / 点集不合法。</exception>
    FanCurveProfileWriteResult Save(FanCurveProfileEntry entry);

    /// <summary>按 Id 删除（不存在视为成功）。</summary>
    /// <param name="id">条目 Id。</param>
    FanCurveProfileWriteResult Delete(string id);
}

/// <summary>
/// 配置库校验失败的原因：**字典键 + 参数**，不是渲染好的句子（M11-B1）。
/// </summary>
/// <remarks>
/// <b>为什么不能直接返回中文</b>：校验发生在服务层，那里没有语言服务；把句子直接拼好，
/// 界面切到英文之后这些提示仍然全是中文——而它们正是"保存失败"时用户唯一能看到的原因。
/// 键 + 参数交给视图模型渲染，语言随界面。
/// </remarks>
/// <param name="Key">字典键。</param>
/// <param name="Args">命名占位参数。</param>
internal readonly record struct ProfileIssue(string Key, (string Name, object? Value)[] Args)
{
    /// <summary>构造一条校验失败原因。</summary>
    /// <param name="key">字典键。</param>
    /// <param name="args">命名占位参数。</param>
    internal static ProfileIssue Of(string key, params (string Name, object? Value)[] args) => new(key, args);

    /// <summary>折成待渲染文案（视图模型直接塞进 <c>L10n</c>）。</summary>
    internal L10n ToL10n() => new(Key, Args);
}

/// <summary>
/// 配置库拒绝写入（名称/点集/重名/库满）。
/// </summary>
/// <remarks>
/// <b>为什么继承 <see cref="ArgumentException"/></b>：这个方法此前抛的就是它，调用方与用例
/// 都按 <c>ArgumentException</c> 接。换个平行类型会让"忘了改的调用点"从编译期错误退化成运行时行为变化。
/// </remarks>
public sealed class FanCurveProfileRejectedException : ArgumentException
{
    /// <summary>构造。</summary>
    /// <param name="issue">校验失败原因（键 + 参数）。</param>
    /// <param name="paramName">出错的参数名。</param>
    internal FanCurveProfileRejectedException(ProfileIssue issue, string paramName)
        : base(issue.Key, paramName) => Issue = issue;

    /// <summary>校验失败原因（键 + 参数）。</summary>
    internal ProfileIssue Issue { get; }
}

/// <summary>名称与点集的入库判据（存储与视图模型共用一份，避免两处口径漂移）。</summary>
internal static class FanCurveProfileRules
{
    /// <summary>文件名非法字符：这些字符会破坏路径或导出，早期就拒绝。</summary>
    private const string InvalidNameChars = "\\/:*?\"<>|";

    /// <summary>曲线温度下界（℃）：设计文档 §2.1 的自定义曲线范围。</summary>
    private const double MinProfileTempC = 10;

    /// <summary>曲线温度上界（℃）。</summary>
    private const double MaxProfileTempC = 100;

    /// <summary>相邻点的最小温差（℃）：设计文档 §2.1。</summary>
    private const double MinTempGapC = 1;

    /// <summary>去空格并校验名称；成功返回规范化后的名称。</summary>
    /// <param name="name">原始名称。</param>
    /// <param name="normalized">去首尾空格后的名称。</param>
    /// <param name="issue">失败原因（键 + 参数，由调用方按当前语言渲染）。</param>
    public static bool TryNormalizeName(string? name, out string normalized, out ProfileIssue? issue)
    {
        normalized = (name ?? string.Empty).Trim();
        issue = null;

        if (normalized.Length == 0)
        {
            issue = ProfileIssue.Of("S.Fan.Profile.NameEmpty");
            return false;
        }

        // 按码位计数：一个 emoji 在 UTF-16 里占 2 个 char，按 Length 计会让"12 个表情"被误判成超长。
        if (normalized.EnumerateRunes().Count() > FanCurveProfileLibrary.MaxNameLength)
        {
            issue = ProfileIssue.Of("S.Fan.Profile.NameTooLong", ("max", FanCurveProfileLibrary.MaxNameLength));
            return false;
        }

        foreach (var rune in normalized.EnumerateRunes())
        {
            // Control/Format 在界面上不可见（含零宽字符），Surrogate/PrivateUse 无法可靠显示：
            // 允许它们等于允许两条"看起来同名"的配置，或者一个永远念不出来的名字。
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control
                or UnicodeCategory.Format
                or UnicodeCategory.Surrogate
                or UnicodeCategory.PrivateUse)
            {
                issue = ProfileIssue.Of("S.Fan.Profile.NameControlChars");
                return false;
            }

            if (rune.IsBmp && InvalidNameChars.Contains((char)rune.Value, StringComparison.Ordinal))
            {
                issue = ProfileIssue.Of("S.Fan.Profile.NameInvalidChars");
                return false;
            }
        }

        // 落单的代理项（半个 emoji）会被 EnumerateRunes 折成替换符，必须按 UTF-16 再扫一遍。
        for (var i = 0; i < normalized.Length; i++)
        {
            if (char.IsHighSurrogate(normalized[i])
                && i + 1 < normalized.Length
                && char.IsLowSurrogate(normalized[i + 1]))
            {
                i++;
                continue;
            }

            if (char.IsSurrogate(normalized[i]))
            {
                issue = ProfileIssue.Of("S.Fan.Profile.NameUnrecognized");
                return false;
            }
        }

        return true;
    }

    /// <summary>点集入库判据：与下发前同一道 <see cref="FanCurve.TryCreate"/>，外加设计文档 §2.1 的范围。</summary>
    /// <param name="points">点集。</param>
    /// <param name="issue">失败原因（键 + 参数）。</param>
    public static bool TryValidatePoints(IReadOnlyList<FanCurvePoint>? points, out ProfileIssue? issue)
    {
        issue = null;
        if (points is null)
        {
            issue = ProfileIssue.Of("S.Fan.Profile.NoPoints");
            return false;
        }

        if (!FanCurve.TryCreate(
                FanCurvePresets.ProductionLimits,
                FanCurvePresets.MaxSlopePerDegree,
                points,
                out _,
                out var errors))
        {
            // 错误原文是"第 i 点…超出限值范围"这类诊断句式，拼成一句给用户看即可：
            // 用户改的是整条曲线，逐条列错误只会把卡片撑爆。
            // 诊断原文来自 Application 层（`第 i 点…超出限值范围`），仍是要翻译的文案（记 A2/E2）：
            // 外层先按当前语言渲染，detail 暂照原样嵌入——否则用户连"哪一条不合法"都看不到。
            issue = ProfileIssue.Of("S.Fan.Profile.CurveInvalid", ("detail", string.Join("；", errors)));
            return false;
        }

        for (var i = 0; i < points.Count; i++)
        {
            var point = points[i];
            if (point.TempC < MinProfileTempC || point.TempC > MaxProfileTempC)
            {
                issue = ProfileIssue.Of(
                    "S.Fan.Profile.TempOutOfRange",
                    ("min", MinProfileTempC),
                    ("max", MaxProfileTempC));
                return false;
            }

            if (i > 0 && point.TempC - points[i - 1].TempC < MinTempGapC)
            {
                issue = ProfileIssue.Of("S.Fan.Profile.TempGapTooSmall", ("gap", MinTempGapC));
                return false;
            }

            // 15 % 是实测转速地板（设备下限却是 1 %），低于它只会落在同一个转速地板上。
            if (point.DutyPercent < FanCurvePresets.MinStartupPercent)
            {
                issue = ProfileIssue.Of(
                    "S.Fan.Profile.DutyTooLow",
                    ("min", FanCurvePresets.MinStartupPercent));
                return false;
            }
        }

        var last = points[^1];
        if (last.TempC != MaxProfileTempC || last.DutyPercent != 100.0)
        {
            issue = ProfileIssue.Of("S.Fan.Profile.LastPoint");
            return false;
        }

        return true;
    }
}

/// <summary>
/// 配置库的 JSON 文件实现：<c>%LOCALAPPDATA%\AOOSTARController\fan-profiles.json</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是用户级目录</b>：这是"我怎么调风扇"的偏好，跟着人走；机器级 <c>settings.json</c>
/// 由服务（SYSTEM）读写，放一起会让普通权限的界面进程写不进去。
/// </para>
/// <para>
/// <b>为什么与 <c>fan-curve.json</c> 分文件</b>：那份是"重启后重放"的单槽位事实，
/// 这份是"用户存下来的候选"。混在一起会让"删除一条没用过的配置"和"取消重放"变成同一件事。
/// </para>
/// <para>
/// <b>为什么读失败一律回空库、但不许写回</b>：页面少一个可选菜单不致命，可让一条手改坏的
/// JSON 挡住风扇页代价太大；反过来，把"读不懂"当"空库"写回去会一次性抹掉全部配置，
/// 故写路径必须先确认库真的读得懂（见 <see cref="TryReadForMutation"/>）。
/// </para>
/// </remarks>
public sealed class JsonFileFanCurveProfileStore : IFanCurveProfileStore
{
    private const string LogModule = "fan.profiles";

    /// <summary>
    /// 序列化选项：缩进 + 不转义中文。
    /// </summary>
    /// <remarks>
    /// <b>为什么不转义</b>：这份文件是给人排障/手工备份用的，<c>\u591c\u95f4</c> 这种形式
    /// 让"打开看一眼"失去意义。它只落在本机用户目录，不存在嵌入 HTML 的转义风险。
    /// </remarks>
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _sync = new();
    private readonly string _path;

    /// <summary>构造（生产路径）。</summary>
    public JsonFileFanCurveProfileStore()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AOOSTARController",
            "fan-profiles.json"))
    {
    }

    /// <summary>构造（显式路径；测试注入临时文件）。</summary>
    /// <param name="path">JSON 文件路径。</param>
    public JsonFileFanCurveProfileStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
    }

    /// <summary>库文件路径。</summary>
    public string FilePath => _path;

    /// <inheritdoc />
    public FanCurveProfileLibrary Read()
    {
        lock (_sync)
        {
            return ReadCore(out _);
        }
    }

    /// <inheritdoc />
    public bool TryReadForMutation(out FanCurveProfileLibrary library)
    {
        lock (_sync)
        {
            library = ReadCore(out var status);
            if (status is LibraryReadStatus.Ok or LibraryReadStatus.Missing)
            {
                return true;
            }

            library = FanCurveProfileLibrary.Empty;
            return false;
        }
    }

    /// <inheritdoc />
    public FanCurveProfileWriteResult Save(FanCurveProfileEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (!FanCurveProfileRules.TryNormalizeName(entry.Name, out var name, out var nameIssue))
        {
            throw new FanCurveProfileRejectedException(nameIssue!.Value, nameof(entry));
        }

        if (!FanCurveProfileRules.TryValidatePoints(entry.Points, out var pointIssue))
        {
            throw new FanCurveProfileRejectedException(pointIssue!.Value, nameof(entry));
        }

        lock (_sync)
        {
            var library = ReadCore(out var status);
            switch (status)
            {
                case LibraryReadStatus.Unreadable:
                case LibraryReadStatus.UnsupportedVersion:
                    // 读不懂就别写：覆盖会把"可能是更高版本/正在被别的进程写"的库抹成空库。
                    return FanCurveProfileWriteResult.Unreadable();

                case LibraryReadStatus.Corrupt:
                    // 用户显式保存时留档再重写：否则一次手改坏文件会让配置库永久不可用。
                    // 只有"能定位但解析失败"才走这里；IO 读失败连证据都不可信，直接拒绝。
                    if (!TryArchiveCorruptFile())
                    {
                        return FanCurveProfileWriteResult.Unreadable();
                    }

                    library = FanCurveProfileLibrary.Empty;
                    break;
            }

            var entries = library.Entries.ToList();
            var index = entries.FindIndex(item => string.Equals(item.Id, entry.Id, StringComparison.Ordinal));

            // 重名校验排除自身：覆盖保存时"名字没改"不能把自己判成重名。
            var duplicate = entries.Exists(item =>
                !string.Equals(item.Id, entry.Id, StringComparison.Ordinal)
                && string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (duplicate)
            {
                throw new FanCurveProfileRejectedException(
                    ProfileIssue.Of("S.Fan.Profile.DuplicateName", ("name", name)),
                    nameof(entry));
            }

            FanCurveProfileEntry stored;
            if (index >= 0)
            {
                // 覆盖：CreatedAt 归第一位作者，UpdatedAt 取"调用方给的时间"与"上一版 + 1 tick"的较大者。
                // 后者是为了让"同一毫秒内连点两次保存"仍能看出先后——界面上没有别的字段能区分两版。
                var previous = entries[index];
                stored = entry with
                {
                    Name = name,
                    CreatedAt = previous.CreatedAt,
                    UpdatedAt = Later(entry.UpdatedAt, previous.UpdatedAt),
                };
                entries[index] = stored;
            }
            else
            {
                if (entries.Count >= FanCurveProfileLibrary.MaxProfiles)
                {
                    throw new FanCurveProfileRejectedException(
                        ProfileIssue.Of("S.Fan.Profile.LibraryFull", ("max", FanCurveProfileLibrary.MaxProfiles)),
                        nameof(entry));
                }

                var createdAt = entry.CreatedAt == default ? DateTimeOffset.Now : entry.CreatedAt;
                stored = entry with
                {
                    Id = string.IsNullOrWhiteSpace(entry.Id) ? Guid.NewGuid().ToString("D") : entry.Id,
                    Name = name,
                    CreatedAt = createdAt,

                    // 新建条目允许 createdAt == updatedAt（刚存下来就是这个状态）；
                    // 严格递增只对"覆盖"有意义，那里才需要区分两版。
                    UpdatedAt = entry.UpdatedAt < createdAt ? createdAt : entry.UpdatedAt,
                };
                entries.Add(stored);
            }

            if (!WriteLibrary(entries))
            {
                return FanCurveProfileWriteResult.NotWritten();
            }

            return FanCurveProfileWriteResult.Ok(stored);
        }
    }

    /// <inheritdoc />
    public FanCurveProfileWriteResult Delete(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        lock (_sync)
        {
            var library = ReadCore(out var status);
            if (status is LibraryReadStatus.Unreadable
                or LibraryReadStatus.UnsupportedVersion
                or LibraryReadStatus.Corrupt)
            {
                // 删除同样会重写整库：读不懂时写回等于抹掉其余条目。
                // 损坏文件不在这里留档——用户没有表达"重建"的意图，删一条不该顺手清空整库。
                return FanCurveProfileWriteResult.Unreadable();
            }

            var entries = library.Entries
                .Where(item => !string.Equals(item.Id, id, StringComparison.Ordinal))
                .ToList();

            if (entries.Count == library.Entries.Count)
            {
                return FanCurveProfileWriteResult.Ok();
            }

            return WriteLibrary(entries)
                ? FanCurveProfileWriteResult.Ok()
                : FanCurveProfileWriteResult.NotWritten();
        }
    }

    /// <summary>读取结果状态（写路径据此决定"能否安全重写整库"）。</summary>
    private enum LibraryReadStatus
    {
        /// <summary>文件不存在。</summary>
        Missing,

        /// <summary>读到了。</summary>
        Ok,

        /// <summary>IO 失败（不存在之外的原因）。</summary>
        Unreadable,

        /// <summary>JSON 解析失败。</summary>
        Corrupt,

        /// <summary>版本不是当前版本。</summary>
        UnsupportedVersion,
    }

    private FanCurveProfileLibrary ReadCore(out LibraryReadStatus status)
    {
        if (!File.Exists(_path))
        {
            status = LibraryReadStatus.Missing;
            return FanCurveProfileLibrary.Empty;
        }

        StoreDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<StoreDocument>(File.ReadAllText(_path), SerializerOptions);
        }
        catch (JsonException)
        {
            status = LibraryReadStatus.Corrupt;
            UiLog.Write(LogModule, "配置库解析失败（按空库显示）"); // i18n:ignore 仅诊断日志，不进界面文案账
            return FanCurveProfileLibrary.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            status = LibraryReadStatus.Unreadable;
            UiLog.Write(LogModule, "配置库读取失败（按空库显示）：" + ex.GetType().Name); // i18n:ignore 仅诊断日志，不进界面文案账
            return FanCurveProfileLibrary.Empty;
        }

        if (document is null)
        {
            status = LibraryReadStatus.Corrupt;
            return FanCurveProfileLibrary.Empty;
        }

        if (document.Version != FanCurveProfileLibrary.CurrentVersion)
        {
            // 不猜字段含义：未来版本可能改了点的语义（例如加了滞回），按当前规则读会读出一条错曲线。
            status = LibraryReadStatus.UnsupportedVersion;
            UiLog.Write(LogModule, "配置库版本不支持（" + document.Version + "）"); // i18n:ignore 仅诊断日志，不进界面文案账
            return FanCurveProfileLibrary.Empty;
        }

        status = LibraryReadStatus.Ok;

        var entries = new List<FanCurveProfileEntry>();
        var skipped = 0;
        foreach (var item in document.Profiles ?? [])
        {
            if (!TryCreateEntry(item, out var entry))
            {
                // 单条坏了只丢这一条：整库清空会让"手改坏一行"变成"所有配置消失"。
                skipped++;
                continue;
            }

            if (entries.Exists(existing => string.Equals(existing.Id, entry.Id, StringComparison.Ordinal))
                || entries.Exists(existing => string.Equals(existing.Name, entry.Name, StringComparison.OrdinalIgnoreCase)))
            {
                // Id / 名称重复只可能来自手工编辑；保留先出现的那条，保证界面上的"唯一"承诺成立。
                UiLog.Write(LogModule, "配置库存在重复条目，已跳过「" + entry.Name + "」"); // i18n:ignore 仅诊断日志，不进界面文案账
                skipped++;
                continue;
            }

            entries.Add(entry);
        }

        if (skipped > 0)
        {
            UiLog.Write(LogModule, "配置库有 " + skipped + " 条无法识别的条目已跳过"); // i18n:ignore 仅诊断日志，不进界面文案账
        }

        return new FanCurveProfileLibrary(FanCurveProfileLibrary.CurrentVersion, entries, skipped);
    }

    private static bool TryCreateEntry(StoreEntry? item, out FanCurveProfileEntry entry)
    {
        entry = null!;

        if (item is null || string.IsNullOrWhiteSpace(item.Id))
        {
            return false;
        }

        if (!FanCurveProfileRules.TryNormalizeName(item.Name, out var name, out _))
        {
            return false;
        }

        var points = (item.Points ?? [])
            // 数组里混入 null 只可能来自手工编辑：跳过它，不让整条配置作废。
            .Where(point => point is not null)
            .Select(point => new FanCurvePoint(point.TempC, point.Percent))
            .ToArray();

        if (!FanCurveProfileRules.TryValidatePoints(points, out _))
        {
            return false;
        }

        var createdAt = item.CreatedAt ?? item.UpdatedAt ?? DateTimeOffset.Now;
        var updatedAt = item.UpdatedAt ?? createdAt;
        entry = new FanCurveProfileEntry(item.Id, name, points, createdAt, updatedAt);
        return true;
    }

    /// <summary>把整库写回文件；失败返回 <c>false</c>（调用方必须把结论带给用户）。</summary>
    private bool WriteLibrary(IReadOnlyList<FanCurveProfileEntry> entries)
    {
        var document = new StoreDocument
        {
            Version = FanCurveProfileLibrary.CurrentVersion,
            Profiles = entries
                .Select(entry => new StoreEntry
                {
                    Id = entry.Id,
                    Name = entry.Name,
                    Points = entry.Points
                        .Select(point => new StorePoint { TempC = point.TempC, Percent = point.DutyPercent })
                        .ToList(),
                    CreatedAt = entry.CreatedAt,
                    UpdatedAt = entry.UpdatedAt,
                })
                .ToList(),
        };

        try
        {
            AtomicWrite(_path, JsonSerializer.Serialize(document, SerializerOptions));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 写失败必须回传：界面上说"已保存"而磁盘上什么都没有，是最坏的一种谎报。
            UiLog.Write(LogModule, "配置库写入失败：" + ex.GetType().Name); // i18n:ignore 仅诊断日志，不进界面文案账
            return false;
        }
    }

    /// <summary>把损坏的文件改名留证（<c>fan-profiles.corrupt-yyyyMMddHHmmss.json</c>）。</summary>
    /// <returns>改名成功为 <c>true</c>；失败时调用方必须放弃写入，保住原文件。</returns>
    private bool TryArchiveCorruptFile()
    {
        try
        {
            var target = BuildCorruptFilePath();
            File.Move(_path, target);
            UiLog.Write(LogModule, "配置库文件已损坏，已留档为 " + Path.GetFileName(target)); // i18n:ignore 仅诊断日志，不进界面文案账
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            UiLog.Write(LogModule, "配置库损坏文件留档失败：" + ex.GetType().Name); // i18n:ignore 仅诊断日志，不进界面文案账
            return false;
        }
    }

    private string BuildCorruptFilePath()
    {
        var stamp = DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var directory = Path.GetDirectoryName(_path) ?? string.Empty;
        var baseName = Path.GetFileNameWithoutExtension(_path);
        var candidate = Path.Combine(directory, baseName + ".corrupt-" + stamp + ".json");

        // 同一秒内连点两次保存：再留一份带随机后缀的档，而不是覆盖上一份证据。
        return File.Exists(candidate)
            ? Path.Combine(directory, baseName + ".corrupt-" + stamp + "-" + Guid.NewGuid().ToString("N")[..8] + ".json")
            : candidate;
    }

    /// <summary>严格递增的时间戳（至少比重一版晚 1 tick）。</summary>
    private static DateTimeOffset Later(DateTimeOffset candidate, DateTimeOffset previous) =>
        candidate > previous ? candidate : previous.AddTicks(1);

    /// <summary>
    /// 原子替换写（临时文件 → flush → <see cref="File.Replace(string,string,string?,bool)"/>）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么自备而不是复用 <c>PowerPresetStore.AtomicWrite</c></b>：那是功耗模块的私有方法，
    /// 把它提成公共工具会让两个业务目录互相依赖。约 30 行的写序复制换取模块独立，值得。
    /// 写序与它一致：同目录临时文件（跨卷时 Replace 会失败）+ WriteThrough + 目标不存在时 Move。
    /// </para>
    /// <para>
    /// <b>临时文件名带随机后缀</b>：固定 <c>.tmp</c> 在多实例/多线程同时写时会互相截断，
    /// 表现为"保存了但读到半份 JSON"；每次写用独立名字，冲突退化成"谁最后 Replace 谁赢"。
    /// </para>
    /// </remarks>
    private static void AtomicWrite(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var moved = false;
        try
        {
            using (var stream = new FileStream(
                       temp,
                       FileMode.Create,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 4096,
                       FileOptions.WriteThrough))
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(path))
            {
                File.Replace(temp, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, path);
            }

            moved = true;
        }
        finally
        {
            if (!moved)
            {
                TryDelete(temp);
            }
        }
    }

    /// <summary>尽力删除临时文件（不掩盖调用方正在处理的真实异常）。</summary>
    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 清理失败不影响判定：临时文件带随机后缀，不会挡住下一次写。
        }
    }

    /// <summary>文件根对象（字段名即 Schema，见设计文档 §2.2）。</summary>
    private sealed class StoreDocument
    {
        [JsonPropertyName("version")]
        public int Version { get; set; }

        [JsonPropertyName("profiles")]
        public List<StoreEntry>? Profiles { get; set; }
    }

    /// <summary>文件里的一条配置。</summary>
    private sealed class StoreEntry
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("points")]
        public List<StorePoint>? Points { get; set; }

        [JsonPropertyName("createdAt")]
        public DateTimeOffset? CreatedAt { get; set; }

        [JsonPropertyName("updatedAt")]
        public DateTimeOffset? UpdatedAt { get; set; }
    }

    /// <summary>文件里的一个曲线点（字段名沿用设计文档的 <c>tempC</c>/<c>percent</c>）。</summary>
    private sealed class StorePoint
    {
        [JsonPropertyName("tempC")]
        public double TempC { get; set; }

        [JsonPropertyName("percent")]
        public double Percent { get; set; }
    }
}
