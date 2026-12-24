using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>bool → 可见性的<b>反向</b>转换（true → Collapsed）。</summary>
/// <remarks>
/// 卡片的 D18 隐藏态（<c>IsHidden</c>）语义是"为 true 时收起"，与
/// <see cref="BooleanToVisibilityConverter"/> 相反；各页单独构造时窗口资源不可见，
/// 转换器必须是能被 StaticResource 引用的实例——集中放在本命名空间供各页引用。
/// </remarks>
public sealed class InverseBooleanToVisibilityConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Visibility.Collapsed;
}
