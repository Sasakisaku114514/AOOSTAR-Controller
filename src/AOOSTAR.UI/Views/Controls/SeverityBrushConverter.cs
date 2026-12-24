using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// 严重度 → 画刷令牌（<c>Brush.TextPrimary</c> / <c>Brush.Warn</c> / <c>Brush.Danger</c>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要它</b>:总览页有两处"按严重度换色"的文本不归 <see cref="MetricLine"/> /
/// <see cref="StatusRow"/> 管——大字号温度（<c>Text.Hero</c>）与页标题旁的控制权徽标。
/// 这两处都要"默认中性、超阈值才醒目"，而 <c>Style.Triggers</c> 在页面级要写
/// <c>BasedOn</c>（只能吃 StaticResource），页面又允许脱离窗口单独构造；转换器在绑定求值时
/// 查一次资源，没有解析期风险。
/// </para>
/// <para>
/// <b>为什么用 <c>TryFindResource</c> 而不是写死颜色</b>：令牌名是唯一来源（T3 门禁：
/// 色值只许出现在 <c>Themes/Colors.xaml</c>）。找不到时返回 <see cref="DependencyProperty.UnsetValue"/>，
/// 前景回落到继承值——比抛异常合适（缺令牌是装配问题，不该让整页崩掉）。
/// </para>
/// <para>
/// <b><c>ConverterParameter="Secondary"</c></b>：正常态改取 <c>Brush.TextSecondary</c>。
/// 页标题徽标是"事实陈述"（谁在控制），正常时它不该和读数抢注意力，而底部的读数是数值，
/// 正常态用主色。<b>参数只认 <c>Secondary</c></b>，其余一律主色。
/// </para>
/// </remarks>
public sealed class SeverityBrushConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var severity = value is StatusSeverity known ? known : StatusSeverity.Normal;

        var key = severity switch
        {
            StatusSeverity.Warn => "Brush.Warn",
            StatusSeverity.Danger => "Brush.Danger",
            _ when string.Equals(parameter as string, "Secondary", StringComparison.Ordinal)
                => "Brush.TextSecondary",
            _ => "Brush.TextPrimary",
        };

        if (System.Windows.Application.Current?.TryFindResource(key) is not SolidColorBrush source)
            return DependencyProperty.UnsetValue;

        // 严重度没变时绑定不会重新执行。每个 UI 线程仅保留四个可更新的画刷，
        // 让已存在的读数也能随主题切换，无需重建页面或刷新传感器。
        var colors = _colors ??= new(StringComparer.Ordinal);
        if (!colors.TryGetValue(key, out var brush) || brush.IsFrozen)
            colors[key] = brush = source.CloneCurrentValue();
        return brush;
    }

    [ThreadStatic]
    private static Dictionary<string, SolidColorBrush>? _colors;

    internal static void UpdateColors()
    {
        if (_colors is null) return;
        foreach (var (key, brush) in _colors)
        {
            if (!brush.IsFrozen && System.Windows.Application.Current?.TryFindResource(key) is SolidColorBrush source)
                brush.Color = source.Color;
        }
    }

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException("严重度只做单向展示。"); // i18n:ignore 开发者异常消息，不上屏
}
