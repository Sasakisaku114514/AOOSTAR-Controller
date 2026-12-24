using System.Globalization;

namespace AOOSTAR.UI.Services.Localization;

/// <summary>
/// 界面语言的唯一入口（UI 2.0 §4.1，B0-3）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么要有接口而不是直接 static 方法</b>：语言切换要能被用例观察（<see cref="LanguageChanged"/>）、
/// 也要能在无 <c>Application</c> 的纯逻辑用例里注入两份内存字典。把"取文案"抽成接口之后，
/// 视图模型与 XAML 标记扩展都只依赖这一层，将来换实现（例如服务端下发文案）不用改调用点。
/// </para>
/// <para>
/// <b>缺失键绝不返回空白</b>：空白会让界面上"什么都不显示"，是最难查的一类缺陷——
/// 没有异常、没有日志，只有一个看起来"设计如此"的空格。回落链是
/// 当前语言 → <see cref="LocalizationLanguage.English"/> → 键名本身。键名上屏虽然难看，
/// 但它能一眼指出"哪个键没翻译"，比空白有用得多。
/// </para>
/// </remarks>
public interface ILocalizer
{
    /// <summary>取一条文案；缺失时按 当前语言 → 英文 → 键名 回落，<b>不返回空白</b>。</summary>
    /// <param name="key">字典键，如 <c>S.Nav.Fan</c>。</param>
    /// <returns>文案；三级回落都用尽时返回 <paramref name="key"/> 本身。</returns>
    string Get(string key);

    /// <summary>当前语言对应的区域（<c>zh-Hans</c> / <c>en</c>）。</summary>
    CultureInfo Current { get; }

    /// <summary>语言切换完成（资源字典已换槽位）。</summary>
    /// <remarks>
    /// <b>事件在槽位替换之后触发</b>：订阅方常常顺手查一次 <c>Application.TryFindResource</c>，
    /// 先触发再换槽位会让它们拿到上一门语言。
    /// </remarks>
    event EventHandler? LanguageChanged;

    /// <summary>切换语言并替换资源字典槽位。</summary>
    /// <param name="tag">语言标记（<c>zh-Hans</c> / <c>en</c>，大小写不敏感）。</param>
    /// <exception cref="ArgumentException">不支持的语言标记。</exception>
    void SetLanguage(string tag);
}
