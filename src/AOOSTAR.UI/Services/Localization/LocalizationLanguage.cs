using System.Globalization;

namespace AOOSTAR.UI.Services.Localization;

/// <summary>
/// 支持的语言清单与"该用哪门语言"的判定（UI 2.0 §4.4 的优先级链）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么单独一个类型</b>：优先级链要能被纯逻辑用例逐分支断言（存过的值 / 系统语言 / 默认），
/// 而它跟 WPF 资源字典、磁盘文件都没有关系。放进 <c>App</c> 或存储实现里，
/// 每个分支都得先造一个 <c>Application</c> 才能测。
/// </para>
/// <para>
/// <b>系统语言只在"认识"时才采用</b>：<c>CurrentUICulture</c> 可能是 <c>fr-FR</c>，而我们只有
/// 两份字典——认不出来的语言一律回 <see cref="Chinese"/>，而不是给一个半英文的界面。
/// 判定按"主语言"匹配（<c>en-US → en</c>、<c>zh-CN → zh-Hans</c>）：这是 Windows 上最常见的形态，
/// 只认完整标记会让"英文 Windows"永远显示中文。
/// </para>
/// </remarks>
public static class LocalizationLanguage
{
    /// <summary>简体中文（默认语言）。</summary>
    public const string Chinese = "zh-Hans";

    /// <summary>英文。</summary>
    public const string English = "en";

    /// <summary>Русский（2026-11-23 四语言批 B2-B4，人工翻译）。</summary>
    public const string Russian = "ru";

    /// <summary>Deutsch（2026-11-23 四语言批 B2-B4，人工翻译）。</summary>
    public const string German = "de";

    /// <summary>日本語（2026-11-23 四语言批 B2-B4，人工翻译）。</summary>
    public const string Japanese = "ja";

    /// <summary>
    /// 繁體中文（2026-11-23 四语言批 B1）：字典由简体经 LCMapString 字形转换 + 台版用语映射
    /// 生成（<c>tools/gen_zh_hant.ps1</c>，键集与 zh-Hans 一致）。
    /// </summary>
    public const string ChineseTraditional = "zh-Hant";

    /// <summary>优先级链的兜底语言。</summary>
    public const string Default = Chinese;

    /// <summary>支持的语言（顺序 = 设置页下拉框的顺序）。</summary>
    public static IReadOnlyList<string> Supported { get; } = [Chinese, English, ChineseTraditional, Japanese, German, Russian];

    /// <summary>
    /// 验收/诊断用的语言覆盖变量（M11-P0 D7）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>它不在产品优先级链上</b>：链是 <c>ui-prefs → HKLM InstallLanguage → 系统 → zh-Hans</c>
    /// （2026-12-03 补回 HKLM 一级）。这个变量与
    /// <c>selftest=</c> / <c>ipcprobe=</c> / <c>uicap=</c> 同性质——都是给验收用的进程级开关。
    /// 存在的理由：M11 各批的验收是"en 下无中文"，没有它就只能靠人眼看截图。
    /// </para>
    /// <para>
    /// <b>认不出就当作没设</b>：环境变量可能被别的程序或用户环境误设，一次误设让 UI 起不来
    /// 是最坏的失败形态；静默忽略则退回到正常的链，用户看不出异常。
    /// </para>
    /// </remarks>
    public const string OverrideVariable = "AOOSTAR_UI_LANG";


    /// <summary>把任意标记规范成支持的语言；认不出返回 <c>null</c>。</summary>
    /// <param name="tag">语言标记（可带大小写、下划线、地区后缀）。</param>
    /// <returns>规范标记，或 <c>null</c>。</returns>
    public static string? Normalize(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return null;
        }

        var trimmed = tag.Trim().Replace('_', '-');

        foreach (var supported in Supported)
        {
            if (string.Equals(supported, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return supported;
            }
        }

        // 地区后缀：en-US / en-GB → en；zh-CN / zh-Hans-CN / zh → zh-Hans。
        var dash = trimmed.IndexOf('-');
        var primary = (dash < 0 ? trimmed : trimmed[..dash]).ToLowerInvariant();
        return primary switch
        {
            "en" => English,
            "de" => German,
            "ru" => Russian,
            "ja" => Japanese,
            "zh" => trimmed.Contains("hant", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Contains("tw", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Contains("hk", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Contains("mo", StringComparison.OrdinalIgnoreCase)
                ? ChineseTraditional
                : Chinese,
            _ => null,
        };
    }

    /// <summary>当前进程的系统界面语言（不在支持列表内时 <c>null</c>）。</summary>
    /// <returns>规范标记或 <c>null</c>。</returns>
    public static string? FromSystem() => Normalize(CultureInfo.CurrentUICulture.Name)
        ?? Normalize(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);

    /// <summary>读 <see cref="OverrideVariable"/>；未设/认不出时 <c>null</c>（不抛）。</summary>
    /// <returns>规范标记或 <c>null</c>。</returns>
    public static string? FromEnvironment() => FromRaw(Environment.GetEnvironmentVariable(OverrideVariable));

    /// <summary>把"原始覆盖值"规范成支持的语言；空/认不出 → <c>null</c>。</summary>
    /// <param name="raw">环境变量原文（用例直接喂值，不碰进程环境）。</param>
    /// <returns>规范标记或 <c>null</c>。</returns>
    /// <remarks>
    /// 单独一个纯函数是为了让"认不出要忽略"这条规则能被用例逐值钉住：
    /// 直接读进程环境会让用例之间互相污染（并行跑时改 <c>Environment</c> 是全局副作用）。
    /// </remarks>
    public static string? FromRaw(string? raw) => Normalize(raw);

    /// <summary>
    /// 优先级链：用户存过的选择 → 系统界面语言（仅当认识）→ <see cref="Default"/>。
    /// </summary>
    /// <param name="stored">磁盘上的 <c>language</c> 字段；<c>null</c>/空/无法识别都视为"没选过"。</param>
    /// <param name="systemUi">系统界面语言；<c>null</c> 表示不参与（用例用它把分支钉死）。</param>
    /// <returns>规范标记，必定属于 <see cref="Supported"/>。</returns>
    public static string Resolve(string? stored, CultureInfo? systemUi) =>
        Resolve(stored, installer: null, systemUi);

    /// <summary>
    /// 三参链：用户显式 &gt; 安装器默认 &gt; 系统 UI 语言 &gt; zh-Hans（2026-12-03）。
    /// </summary>
    /// <param name="installer">安装器写入 HKLM 的 <c>InstallLanguage</c>；无法识别按没选过。</param>
    public static string Resolve(string? stored, string? installer, CultureInfo? systemUi)
    {
        var chosen = Normalize(stored);
        if (chosen is not null)
        {
            return chosen;
        }

        chosen = Normalize(installer);
        if (chosen is not null)
        {
            return chosen;
        }

        if (systemUi is not null)
        {
            var system = Normalize(systemUi.Name) ?? Normalize(systemUi.TwoLetterISOLanguageName);
            if (system is not null)
            {
                return system;
            }
        }

        return Default;
    }
}
