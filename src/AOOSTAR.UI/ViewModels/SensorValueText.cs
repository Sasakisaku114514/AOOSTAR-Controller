using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.ViewModels;

/// <summary>
/// 读数 → 展示文本（<b>无值一律 <c>--</c>，绝不写 0</b>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么统一在这里格式化</b>：四个监控页 + 风扇区共用同一套单位换算（MHz → GHz、
/// MB → GB）。各页自己写 <c>value ?? 0</c> 是最容易发生的"顺手"改动，
/// 而它的后果是把"读不到"画成"0 °C / 0 W / 0 RPM"——三个看起来完全正常的假读数。
/// </para>
/// <para>
/// <b>为什么 <c>NaN</c>/<c>Infinity</c> 也算无值</b>：协议层不允许 NaN，但适配器从硬件
/// 读出 <c>double.NaN</c> 是可能的。让 <c>string.Format</c> 去渲染 "NaN °C" 会把内部表示
/// 直接暴露给用户。
/// </para>
/// </remarks>
public static class SensorValueText
{
    /// <summary>无值占位（页面与用例共用同一常量，避免文案漂移）。</summary>
    public const string Missing = "--";

    /// <summary>该机型没有这个传感器时的说明。</summary>
    public static string Unsupported => LocalizedText.Format("S.Common.Unsupported");

    /// <summary>格式化一个带单位的数值。</summary>
    /// <param name="value">数值；<c>null</c> 或非有限值 → <see cref="Missing"/>。</param>
    /// <param name="unit">
    /// 单位，取自 <see cref="Units"/>（<c>°C</c> / <c>W</c> / <c>%</c> / <c>RPM</c> / <c>GHz</c> /
    /// <c>GB</c> / <c>MB/s</c>），或空串表示"只出数字"。<b>不要写字面量</b>：单位是跨屏一致性的东西，
    /// 写死一处就有一处会出现 <c>℃</c>（U+2103）这类码位不一致。
    /// </param>
    /// <param name="decimals">小数位（0–2）。</param>
    public static string Number(double? value, string unit, int decimals)
    {
        if (value is not { } number || !double.IsFinite(number))
        {
            return Missing;
        }

        // 走 NumberFormat（= CultureInfo.CurrentCulture）：此前这里写死 Invariant，导致 fr/de 机器上
        // 全站读数都是 "58.3 °C"，而同一屏里的其它数字（时间、容量）由系统区域决定——同一界面两套小数分隔符。
        var text = NumberFormat.F(number, decimals);
        return unit.Length == 0 ? text : text + " " + unit;
    }

    /// <summary>MHz → GHz（1 位小数，主卡抬头数字口径）。</summary>
    /// <param name="megahertz">有效频率（MHz）。</param>
    public static string Gigahertz(double? megahertz) => Gigahertz(megahertz, 1);

    /// <summary>MHz → GHz，小数位由调用方定。</summary>
    /// <param name="megahertz">有效频率（MHz）。</param>
    /// <param name="decimals">小数位（B4-1 全 GHz 裁决后逐核表用 2 位：0.19 GHz 的空闲核
    /// 在 1 位下会折成 0.2，负载抖动也就看不见了——2 位是"表格里还能看出抖动"的下限）。</param>
    public static string Gigahertz(double? megahertz, int decimals) =>
        megahertz is { } mhz && double.IsFinite(mhz)
            ? Number(mhz / 1000d, Units.GigaHertz, decimals)
            : Missing;

    /// <summary>MB → GB（1 位小数）。</summary>
    /// <param name="megabytes">容量（MB）。</param>
    public static string Gigabytes(double? megabytes) => Gigabytes(megabytes, 1);

    /// <summary>MB → GB，小数位由调用方定。</summary>
    /// <param name="megabytes">容量（MB）。</param>
    /// <param name="decimals">小数位（B4-2：显存按值域收敛——≥10 GB 用 0 位，
    /// 12 GB 的卡写成「12 GB」而不是「12.0 GB」；核显的 0.6 GB 仍要 1 位才分得清）。</param>
    public static string Gigabytes(double? megabytes, int decimals) =>
        megabytes is { } mb && double.IsFinite(mb)
            ? Number(mb / 1024d, Units.Gigabyte, decimals)
            : Missing;

    /// <summary>把多个容量（MB）求和后转 GB；<b>一个都没有时返回 <c>--</c></b>。</summary>
    /// <param name="values">各分量的 MB 值（可能含 <c>null</c>）。</param>
    public static string SumGigabytes(IEnumerable<double?> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        double sum = 0;
        var any = false;
        foreach (var value in values)
        {
            if (value is { } number && double.IsFinite(number))
            {
                sum += number;
                any = true;
            }
        }

        return any ? Gigabytes(sum) : Missing;
    }
}
