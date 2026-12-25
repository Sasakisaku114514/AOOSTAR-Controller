namespace AOOSTAR.UI.Services.Localization;

/// <summary>单位的唯一写法（UI 2.0 §4.1，B0-3）。</summary>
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
