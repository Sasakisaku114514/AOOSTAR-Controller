using System.Globalization;

namespace AOOSTAR.UI.Services.Localization;

/// <summary>
/// 数值格式的唯一入口（UI 2.0 §4.1，B0-3）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么必须走 Culture</b>：<c>fr-FR</c> 的小数点是 <c>,</c>、<c>de-DE</c> 的小数点是 <c>,</c>、
/// 还有空格做千位分隔的区域。写死 <c>ToString("F1")</c> 在那些机器上会把 <c>58.3</c> 显示成系统想要的
/// <c>58,3</c>——那正是对的；写死 <c>InvariantCulture</c> 才是错的（用户看到的数字格式与本机其它程序不一致）。
/// 这一层存在的意义就是把"用用户区域"变成默认，避免每处各写一遍。
/// </para>
/// <para>
/// <b>为什么和界面语言分开</b>：界面语言（<see cref="ILocalizer"/>）决定"这句话用中文还是英文"，
/// 数字格式跟随系统区域（<see cref="CultureInfo.CurrentCulture"/>）。英文界面 + 中文区域的机器
/// 应该显示 <c>1,234.5</c> 还是 <c>1 234,5</c>，由区域决定，不因切界面语言而跳变。
/// </para>
/// </remarks>
public static class NumberFormat
{
    /// <summary>按当前区域格式化为固定小数位（<c>F{decimals}</c>）。</summary>
    /// <param name="value">数值。</param>
    /// <param name="decimals">小数位数；负数按 0 处理。</param>
    /// <returns>本地化后的数字串（不含单位）。</returns>
    public static string F(double value, int decimals = 1)
    {
        var digits = decimals < 0 ? 0 : decimals;
        return value.ToString(
            "F" + digits.ToString(CultureInfo.InvariantCulture),
            CultureInfo.CurrentCulture);
    }
}
