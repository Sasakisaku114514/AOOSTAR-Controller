using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AOOSTAR.Application.Protocol;

namespace AOOSTAR.UI.Services;

/// <summary>
/// SMART 详情（<c>smart.detail</c>）的持久缓存：下次进存储页时不闪"加载中"，
/// 直接用上次读到的值渲染，再在后台静默刷新一次（2026-11-30 用户要求）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么必须落盘</b>：CDI 子进程一次要几秒，冷启动时用户点开详情看到的是转圈。
/// 而 SMART 的事实粒度是小时级（通电时间、磨损值），上次的读数在几十秒内几乎不会过期。
/// </para>
/// <para>
/// <b>失效策略</b>：缓存只是"先显示"，每次进页仍会后台刷新一次（按盘一次/会话）。
/// 文件损坏、版本不符、字段缺失一律当"没有缓存"——缓存是显示优化，不能变成故障源。
/// </para>
/// </remarks>
public interface ISmartDetailCacheStore
{
    /// <summary>读全部缓存条目（键 = 盘的稳定标识，见 <see cref="SmartDetailCacheKeys.For"/>）。</summary>
    IReadOnlyDictionary<string, SmartDetailData> Load();

    /// <summary>覆盖写全部条目（实现须容忍写失败：缓存写不进去不影响功能）。</summary>
    void Save(IReadOnlyDictionary<string, SmartDetailData> entries);
}

/// <summary>缓存键约定：优先 SN（唯一且跨重启稳定），退化到型号，再退化到分区序号。</summary>
public static class SmartDetailCacheKeys
{
    /// <summary>由 SMART 描述符层字段推导稳定键。</summary>
    /// <param name="serial">序列号（可能为 "—" / 空）。</param>
    /// <param name="model">型号（可能为 "—" / 空）。</param>
    /// <param name="index">分区序号（最后兜底）。</param>
    public static string For(string? serial, string? model, int index)
    {
        if (Normalize(serial) is { Length: > 0 } s)
        {
            return "sn:" + s;
        }

        if (Normalize(model) is { Length: > 0 } m)
        {
            return "model:" + m;
        }

        return "index:" + index.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 播种（描述符层 SN）与落盘（CDI SN）两侧必须走同一套归一化：
    /// 大小写、<c>\0</c>、零宽字符的差异不该造出两个键，否则刷新结果永远写不回播种键。
    /// </summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value == "—")
        {
            return null;
        }

        var chars = value.Where(c => c != '\0' && c != '\u200B' && c != '\u200C' && c != '\u200D' && c != '\uFEFF');
        var cleaned = new string(chars.ToArray()).Trim().ToUpperInvariant();
        return cleaned.Length == 0 ? null : cleaned;
    }
}

/// <summary>磁盘上的缓存文件（JSON）。写失败只记日志，不抛给调用方。</summary>
public sealed class SmartDetailCacheFile : ISmartDetailCacheStore
{
    private const int FormatVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;

    /// <summary>用默认路径构造（<c>%LocalAppData%\AOOSTARController\smart-cache.json</c>）。</summary>
    public SmartDetailCacheFile()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AOOSTARController",
            "smart-cache.json"))
    {
    }

    /// <summary>用指定路径构造（用例用临时目录）。</summary>
    public SmartDetailCacheFile(string path) => _path = path;

    /// <summary>默认缓存文件路径（诊断与用例共用同一口径）。</summary>
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AOOSTARController",
        "smart-cache.json");

    /// <inheritdoc />
    public IReadOnlyDictionary<string, SmartDetailData> Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return new Dictionary<string, SmartDetailData>(StringComparer.Ordinal);
            }

            var payload = JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(_path), JsonOptions);
            if (payload is null || payload.Version != FormatVersion || payload.Entries is null)
            {
                return new Dictionary<string, SmartDetailData>(StringComparer.Ordinal);
            }

            return payload.Entries;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 损坏/无权限都当"没有缓存"：这一步失败不该让存储页打不开。
            Diagnostics.UiLog.Write("storage.cache.read-failed", ex.GetType().Name + ": " + ex.Message);
            return new Dictionary<string, SmartDetailData>(StringComparer.Ordinal);
        }
    }

    /// <inheritdoc />
    public void Save(IReadOnlyDictionary<string, SmartDetailData> entries)
    {
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var payload = new CacheFile
            {
                Version = FormatVersion,
                SavedAt = DateTimeOffset.UtcNow,
                Entries = new Dictionary<string, SmartDetailData>(entries, StringComparer.Ordinal),
            };

            // 先写临时文件再替换：写到一半掉电也不会留下半个 JSON（下次读会当损坏）。
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(payload, JsonOptions));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 缓存写失败不影响正确性：下次仍然会重新读一次 SMART。
            Diagnostics.UiLog.Write("storage.cache.write-failed", ex.GetType().Name + ": " + ex.Message);
        }
    }

    private sealed class CacheFile
    {
        public int Version { get; set; }

        public DateTimeOffset SavedAt { get; set; }

        public Dictionary<string, SmartDetailData>? Entries { get; set; }
    }
}
