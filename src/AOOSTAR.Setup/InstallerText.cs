// 安装器文案表（M11-G G1a 基建）：把"会显示给人看的那句话"从 Program.cs 的字面量搬进
// 嵌入式资源 Text/setup.<lang>.json，运行期按 key 取。本次提交**只建通道**，不改任何现有文案
// （第 2–5 批才逐页搬，见 SDS §2.4）。
//
// **硬约束（source-link 的代价，改动前必读）**：
//   本文件会被 tests/AOOSTAR.Tools.Tests 以 <Compile Include> 链进测试程序集，因此
//   **不得引用** Program 的任何成员（SafeLog / Native / SetupUi / InstallOutput）。
//   需要日志出口就注入 LogSink（宿主在 Program 里接到 SafeLog），默认落 Debug.WriteLine。
//
// 三条不可动摇的口径（SDS §2.2）：
//   1. **绝不抛**：Load 失败只降级到 FallbackChrome 并记一条日志。安装/卸载不能因为文案缺失而崩；
//      失败时**保留上一次成功的表**——宁可继续显示上一种语言，也不要整屏退化。
//   2. 缺键显形：返回 ⟦key⟧，比空白或旧文案更容易在截图与日志里被认出来（风险 R1 的探测器）。
//   3. chrome 永不空字：标题栏露出 ⟦setup.window.title⟧ 比"文案没跟上"更糟，
//      所以表里没有就用 FallbackChrome（那批键为什么写成 \uXXXX 见 FallbackChrome.cs 头注释）。
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace AOOSTAR.Setup;

/// <summary>
/// 安装器文案表：嵌入式 JSON（<c>AOOSTAR.Setup.Text.setup.&lt;lang&gt;.json</c>）+ 命名占位符替换。
/// 静态入口是有意的——安装器是单窗口单语言进程，一个语言一份表，没有多实例需求。
/// </summary>
internal static class InstallerText
{
    /// <summary>缺省语言；也是 Load 失败或从未被调用时 <see cref="CurrentLang"/> 保持的值。</summary>
    public const string DefaultLang = "zh-Hans";

    // 资源名前缀与后缀：csproj 用 LogicalName 把名字钉死成同一个（G3 加语言时不会命名漂移）。
    private const string ResourcePrefix = "AOOSTAR.Setup.Text.setup.";
    private const string ResourceSuffix = ".json";

    // ⟦ / ⟧：缺键的可见标记（U+27E6 / U+27E7）。不用中文标点，避免与译文混淆。
    private const string MissingOpen = "\u27E6";
    private const string MissingClose = "\u27E7";

    private static readonly object Gate = new();

    // 缺键日志按 key 去重：同一句文案会被反复取（重绘一次就可能取一次），
    // 不去重会把日志淹没在同一个 key 上，等于没有日志（SDS §2.2）。
    private static readonly HashSet<string> ReportedMissing = new(StringComparer.Ordinal);

    private static Dictionary<string, string>? _strings;
    private static string _currentLang = DefaultLang;

    /// <summary>当前生效的语言代码；只有 Load 成功才会改，失败保持上一次（初始 <see cref="DefaultLang"/>）。</summary>
    public static string CurrentLang => Volatile.Read(ref _currentLang);

    /// <summary>最近一次 Load 的失败原因；成功时归 <c>null</c>。失败页要显示"文案没加载上"时读它。</summary>
    public static string? LastLoadError { get; private set; }

    /// <summary>表是否已加载（Load 成功过）。未加载时 T 只认 chrome 兜底，其余一律显形。</summary>
    public static bool IsLoaded => Volatile.Read(ref _strings) is not null;

    /// <summary>
    /// 日志出口。默认（<c>null</c>）落 <see cref="Debug.WriteLine"/>；宿主可在启动时接到 SafeLog。
    /// 为什么是注入而不是直接调 SafeLog：本文件被链进测试程序集，那里没有 Program。
    /// </summary>
    internal static Action<string>? LogSink { get; set; }

    /// <summary>
    /// 从嵌入资源加载 <paramref name="langCode"/> 的文案表。<b>绝不抛</b>：资源缺失、读取失败、
    /// JSON 语法错、表里一条都没有——全部只降级到 <see cref="FallbackChrome"/> 并写 <see cref="LastLoadError"/>。
    /// </summary>
    /// <param name="langCode">BCP-47 语言代码（<c>zh-Hans</c> / <c>de</c> / <c>ru</c>…）；空值按缺省语言处理。</param>
    public static void Load(string langCode)
    {
        string lang = NormalizeLang(langCode);

        // 先读成字符串再解析：让资源读取失败与 JSON 解析失败走同一个降级出口（LoadFromJson）。
        string json;
        try
        {
            Assembly assembly = typeof(InstallerText).Assembly;
            string resourceName = ResourcePrefix + lang + ResourceSuffix;
            using Stream? stream = assembly.GetManifestResourceStream(resourceName);
            if (stream is null)
            {
                Fail(resourceName, "resource not found");
                return;
            }

            // 文件按约定带 UTF-8 BOM；StreamReader 默认 detectEncodingFromByteOrderMarks=true，
            // 这里只需保证写出侧不额外加 BOM（我们只读，参数仅表达"按 UTF-8 解码"）。
            using StreamReader reader = new(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            json = reader.ReadToEnd();
        }
        catch (Exception ex)
        {
            Fail(ResourcePrefix + lang + ResourceSuffix, ex.GetType().Name + ": " + ex.Message);
            return;
        }

        LoadFromJson(lang, json);
    }

    /// <summary>
    /// 直接装一张 JSON 表：<see cref="Load"/> 的"解析 + 落地"半边，测试用它喂合成表
    /// （占位符替换等用例需要带 <c>{name}</c> 的模板，而示例 5 条里没有）。
    /// 生产代码不该直接调它——语言与资源名必须由 <see cref="Load"/> 那一对参数决定。
    /// </summary>
    /// <param name="langCode">语言代码；成功后成为 <see cref="CurrentLang"/>。</param>
    /// <param name="json">文案表 JSON；格式同 Text/setup.zh-Hans.json。</param>
    internal static void LoadFromJson(string langCode, string json)
    {
        string lang = NormalizeLang(langCode);

        Dictionary<string, string> table;
        try
        {
            table = ParseStrings(json);
        }
        catch (Exception ex)
        {
            Fail(ResourcePrefix + lang + ResourceSuffix, ex.GetType().Name + ": " + ex.Message);
            return;
        }

        if (table.Count == 0)
        {
            // 空表比"读不到文件"更糟：加载"成功"却让整屏退化成 ⟦key⟧。按失败处理。
            Fail(ResourcePrefix + lang + ResourceSuffix, "no strings");
            return;
        }

        Volatile.Write(ref _strings, table);
        Volatile.Write(ref _currentLang, lang);
        LastLoadError = null;
        // 缺键台账按 key 去重是为了不淹没日志，但它的生命周期只属于"当前这张表"：
        // 成功换表后旧表缺过的键在新表里可能已经有字，继续压着会吞掉新表第一次缺键的证据。
        lock (Gate)
        {
            ReportedMissing.Clear();
        }

        Log("installer-text-load-ok lang=" + lang + " keys=" + table.Count);
    }

    /// <summary>
    /// 取一条文案。<paramref name="args"/> 里的命名占位符按 <c>{Name}</c> 做**大小写精确**替换；
    /// 表里没有该 key（也不是 chrome 键）时返回 <c>⟦key⟧</c>，并按 key 去重记一条
    /// <c>installer-text-missing</c>。
    /// </summary>
    /// <param name="key">键名（如 <c>setup.window.title</c>）。</param>
    /// <param name="args">命名占位符；值为 <c>null</c> 时替换成空串（不抛）。</param>
    public static string T(string key, params (string Name, object? Value)[] args)
    {
        if (!TryResolve(key, out string template))
        {
            return ReportMissing(key);
        }

        return Format(template, args);
    }

    /// <summary>
    /// 查表（含 chrome 兜底），返回**未替换占位符**的模板。失败页据此判断"有 key 才结构化渲染"，
    /// 否则回退到 ps1 的原文输出（SDS §3.4）——这里必须和 <see cref="T"/> 用同一套解析，
    /// 否则会出现"结构化判断说没有、渲染时却有字"的错位。
    /// </summary>
    /// <param name="key">键名。</param>
    /// <param name="value">命中的模板；未命中为 <see cref="string.Empty"/>。</param>
    public static bool TryGet(string key, out string value) => TryResolve(key, out value);

    /// <summary>
    /// 恢复到"Load 从未被调用"的初始态（表、语言、失败原因、缺键台账、日志出口全清）。
    /// 只给测试用：静态状态必须在用例之间可复位，否则执行顺序一变就红得莫名其妙。
    /// </summary>
    internal static void Reset()
    {
        Volatile.Write(ref _strings, null);
        Volatile.Write(ref _currentLang, DefaultLang);
        LastLoadError = null;
        lock (Gate)
        {
            ReportedMissing.Clear();
        }

        LogSink = null;
    }

    private static bool TryResolve(string key, out string value)
    {
        if (!string.IsNullOrEmpty(key))
        {
            Dictionary<string, string>? table = Volatile.Read(ref _strings);
            if (table is not null && table.TryGetValue(key, out string? hit))
            {
                value = hit;
                return true;
            }

            // chrome 兜底优先于"显形"（口径 3）：这批键是标题栏、按钮、失败页标题与卸载结论，
            // 露 ⟦⟧ 比旧语言更糟。
            if (FallbackChrome.TryGet(key, out string chrome))
            {
                value = chrome;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static string Format(string template, (string Name, object? Value)[]? args)
    {
        if (args is null || args.Length == 0)
        {
            return template;
        }

        string text = template;
        foreach ((string name, object? value) in args)
        {
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            // 用 string.Replace 而不是 string.Format：string.Format 遇到没传的占位符会抛
            // FormatException，而这里的契约是"绝不抛"；未匹配的 {x} 原样留在文本里，
            // 反而能在截图里看见"模板与参数不匹配"。
            text = text.Replace("{" + name + "}", value?.ToString() ?? string.Empty, StringComparison.Ordinal);
        }

        return text;
    }

    private static string ReportMissing(string key)
    {
        string reported = string.IsNullOrEmpty(key) ? "(null)" : key;

        bool first;
        lock (Gate)
        {
            first = ReportedMissing.Add(reported);
        }

        if (first)
        {
            Log("installer-text-missing key=" + reported);
        }

        return MissingOpen + reported + MissingClose;
    }

    private static void Fail(string resourceName, string reason)
    {
        // 表保持原样（可能是上一次成功的语言，也可能是 null → 全走兜底）。
        LastLoadError = reason;
        Log("installer-text-load-failed resource=" + resourceName + " :: " + reason);
    }

    private static Dictionary<string, string> ParseStrings(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("strings", out JsonElement strings)
            || strings.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("root.strings is not an object");
        }

        Dictionary<string, string> table = new(StringComparer.Ordinal);
        foreach (JsonProperty entry in strings.EnumerateObject())
        {
            // 非字符串值（有人写了个对象/数组进去）跳过：少一条会以 ⟦key⟧ 显形，
            // 比整张表加载失败——也就是整屏退化——代价小得多。
            if (entry.Value.ValueKind == JsonValueKind.String)
            {
                table[entry.Name] = entry.Value.GetString() ?? string.Empty;
            }
        }

        return table;
    }

    private static string NormalizeLang(string? langCode)
    {
        if (string.IsNullOrWhiteSpace(langCode))
        {
            return DefaultLang;
        }

        string lang = langCode.Trim().Replace('_', '-');

        // 资源名（= 文件名）大小写敏感，而 BCP-47 的脚本子标签只有 zh-Hans 这一种写法会出现在
        // 资源名里（其余语言都是小写主标签）。只归一这一个已知值，不对其它写法做 casing 猜测——
        // 猜错会让 "de-DE" 去找一个不存在的 setup.DE-de.json。
        return string.Equals(lang, DefaultLang, StringComparison.OrdinalIgnoreCase) ? DefaultLang : lang;
    }

    private static void Log(string message)
    {
        Action<string>? sink = LogSink;
        if (sink is null)
        {
            Debug.WriteLine("[installer-text] " + message);
            return;
        }

        try
        {
            sink(message);
        }
        catch
        {
            // 日志本身不能反过来打断安装流程（与 Program.SafeLog 的空 catch 同口径）。
        }
    }
}
