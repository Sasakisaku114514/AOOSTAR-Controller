namespace AOOSTAR.UI.Services.Localization;

/// <summary>
/// 单位的唯一写法（UI 2.0 §4.1，B0-3）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么要有常量而不是就地写字符串</b>：单位散落在 20+ 处，混用了 <c>℃</c>（U+2103）与
/// <c>°C</c>（U+00B0 + <c>C</c>）两种码位——它们在等宽/非等宽字体下宽度不同，同一屏里数字对不齐；
/// 而 <c>℃</c> 在部分字体里还会被当成一个"汉字宽度"的字符，把一整行数值挤歪。
/// 收成一个常量之后，"用哪个码位"只有一处可改，门禁里"不许再出现 U+2103"也才有意义。
/// </para>
/// <para>
/// <b>为什么不走 <see cref="ILocalizer"/></b>：单位是符号而不是句子，中英文里 <c>°C</c>/<c>W</c>/<c>%</c>
/// 完全一样；真正会随语言变的是"格式"，那是 <see cref="NumberFormat"/> 的职责。
/// 数字与单位之间要不要空格（<c>58 °C</c> vs <c>58°C</c>）留给调用点决定，常量只保证符号本身一致。
/// </para>
/// </remarks>
public static class Units
{
    /// <summary>摄氏度（<c>°C</c>：U+00B0 + <c>C</c>，<b>不是</b> U+2103 的 <c>℃</c>）。</summary>
    public const string Celsius = "°C";

    /// <summary>瓦（<c>W</c>）。</summary>
    public const string Watt = "W";

    /// <summary>吞吐（<c>MB/s</c>）。</summary>
    /// <remarks>
    /// 存储卡的读写速率：与容量（GB）是不同量纲，单独立一个常量，避免"GB/s 与 MB/s 混用"这类手误。
    /// </remarks>
    public const string MegabytesPerSecond = "MB/s";

    /// <summary>转速（<c>RPM</c>）。</summary>
    public const string Rpm = "RPM";

    /// <summary>频率（<c>GHz</c>）。</summary>
    public const string GigaHertz = "GHz";

    /// <summary>频率（<c>MHz</c>）：显存频率按显卡惯例用 MHz（如 1000 / 2800）。</summary>
    public const string MegaHertz = "MHz";

    /// <summary>百分比（<c>%</c>）。</summary>
    public const string Percent = "%";

    /// <summary>容量（<c>GB</c>）。</summary>
    public const string Gigabyte = "GB";

    /// <summary>风量（<c>m³/h</c>）。</summary>
    public const string CubicMeterPerHour = "m³/h";
}
