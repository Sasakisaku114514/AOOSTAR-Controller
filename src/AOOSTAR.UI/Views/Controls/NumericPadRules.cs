using System;
using System.Globalization;
using System.Text;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// <see cref="NumericPad"/> 的字符过滤与范围钳制规则（UI 2.0 SDS §1.4「校验」「字符限制」两条）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么抽成静态类而不是留在 code-behind</b>：这七条契约里有一半是<b>纯数值</b>规则
/// （只收数字与小数点、小数点最多一个、整数位 ≤4、小数位 ≤ Decimals、确定时再钳制一次）。
/// 留在 code-behind 就只能靠"点按钮 + 读 TextBox"来验，A 类用例（395 无真机）判不出
/// "输入 '.5' 算不算合法"这种边界；抽出来后每条规则都是一次函数调用。
/// </para>
/// <para>
/// <b>为什么小数点固定是 <c>'.'</c> 而不是 <c>CurrentCulture</c> 的 NumberDecimalSeparator</b>：
/// 键帽上画的就是 <c>.</c>（自绘键盘的物理事实），宿主回读也按 <c>InvariantCulture</c> 解析。
/// 若这里跟随系统区域（法语是 <c>,</c>），键帽与实际输入就会分叉。B0-3 的 i18n 只翻文案，
/// 不翻键盘的物理符号——真要换区域，得同时换键帽与解析器，那是另一个批次。
/// </para>
/// </remarks>
public static class NumericPadRules
{
    /// <summary>整数位上限（SDS §1.4：整数位 ≤4，够 0–9999 的功率/转速区间）。</summary>
    public const int MaxIntegerDigits = 4;

    /// <summary>小数位上限的硬上限：再多的位数在 5 寸屏上已经看不清，且远超任何量纲精度。</summary>
    private const int MaxDecimalsCap = 6;

    /// <summary>按 <paramref name="decimals"/> 过滤非法字符，返回"能显示"的最长前缀。</summary>
    /// <remarks>
    /// 过滤而不是拒绝整次输入：手指连击时一次触摸可能带进两个字符（触控抖动），
    /// 整次丢弃会让用户觉得"按了没反应"；截断后至少前一个字符落进去了。
    /// 被丢掉的只有：非数字非小数点、第二个小数点、第 5 个整数位、超出 <paramref name="decimals"/> 的小数位。
    /// </remarks>
    public static string Filter(string? raw, int decimals)
    {
        var allowedDecimals = Math.Clamp(decimals, 0, MaxDecimalsCap);
        var builder = new StringBuilder(raw?.Length ?? 0);
        var seenDot = false;
        var integerDigits = 0;
        var fractionDigits = 0;

        foreach (var ch in raw ?? string.Empty)
        {
            if (ch is >= '0' and <= '9')
            {
                if (seenDot)
                {
                    if (fractionDigits >= allowedDecimals)
                    {
                        continue;
                    }

                    fractionDigits++;
                }
                else
                {
                    if (integerDigits >= MaxIntegerDigits)
                    {
                        continue;
                    }

                    integerDigits++;
                }

                builder.Append(ch);
            }
            else if (ch == '.' && !seenDot && allowedDecimals > 0)
            {
                // 前导小数点（".5"）放行：解析器接受，且手指先点 "." 再点数字是常见顺序。
                seenDot = true;
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    /// <summary>尝试按界面口径解析（InvariantCulture，允许前导/尾随小数点与前导负号）。</summary>
    /// <remarks>
    /// 负号<b>不</b>由键盘产生（键帽里没有 "−"），但 <see cref="Clamp"/> 要能吃宿主已有的负值：
    /// 功率下限可能是 0 以下的偏移量，重新打开键盘时若解析失败会被当成"空串"直接落到下界，
    /// 那就是把 -3 改成了 -10。
    /// </remarks>
    public static bool TryRead(string? text, out double value) =>
        double.TryParse(
            text,
            NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture,
            out value);

    /// <summary>"确定"是否可以按：至少有一位数字。</summary>
    /// <remarks>
    /// 空串与单独一个 "." 都不可确定（没有可提交的数值）；<c>"12."</c> 可以（解析为 12）。
    /// 越界<b>不</b>在此列：越界要留给 <see cref="Clamp"/> 在确定时收口，否则"输入 999 后确定键变灰"
    /// 会让用户以为键盘坏了（SDS §1.4：确定时再钳制一次）。
    /// </remarks>
    public static bool IsAcceptable(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (var ch in text)
        {
            if (ch is >= '0' and <= '9')
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>是否落在 [<paramref name="min"/>, <paramref name="max"/>] 内（用于红框提示，不拦确定）。</summary>
    public static bool IsInRange(string? text, double min, double max)
    {
        if (!TryRead(text, out var value))
        {
            return false;
        }

        var (low, high) = Bounds(min, max);
        return value >= low && value <= high;
    }

    /// <summary>
    /// 确定时再钳制一次：非法/空串落到下界，越界落到最近的边界，并按 <paramref name="decimals"/> 定长格式化。
    /// </summary>
    /// <remarks>
    /// 空串取 <paramref name="min"/> 而不是"保持空"：宿主拿到的必须是一个能下发的数，
    /// 返回空串会把"没输入"变成"下发 NaN/0"的分支判断，散落到每个调用点。
    /// </remarks>
    public static string Clamp(string? text, double min, double max, int decimals)
    {
        var (low, high) = Bounds(min, max);
        var allowedDecimals = Math.Clamp(decimals, 0, MaxDecimalsCap);

        if (!TryRead(text, out var value))
        {
            return Format(low, allowedDecimals);
        }

        return Format(Math.Clamp(value, low, high), allowedDecimals);
    }

    /// <summary>按固定小数位格式化（与 <see cref="Filter"/> 的上限同源，避免"输入 2 位、显示 3 位"）。</summary>
    public static string Format(double value, int decimals) =>
        value.ToString("F" + Math.Clamp(decimals, 0, MaxDecimalsCap).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    /// <summary>把数值与单位拼成宿主显示串（如 <c>"60" + " W"</c>）。</summary>
    /// <remarks>空值不拼单位：只显示一个 "W" 会被读成"单位本身是个值"。</remarks>
    public static string Compose(string? text, string? suffix) =>
        string.IsNullOrEmpty(text) ? string.Empty : text + (suffix ?? string.Empty);

    /// <summary>从宿主已有的文本里剥掉单位（重新打开键盘时不把 "60 W" 当成输入）。</summary>
    public static string StripSuffix(string? text, string? suffix)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(suffix) || !trimmed.EndsWith(suffix, StringComparison.Ordinal))
        {
            return trimmed;
        }

        return trimmed[..^suffix!.Length].TrimEnd();
    }

    private static (double Low, double High) Bounds(double min, double max) =>
        min <= max ? (min, max) : (max, min);
}
