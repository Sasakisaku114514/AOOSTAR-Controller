using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// 信息卡（UI 2.0 SDS §1.3）：<see cref="Header"/> + 可选 <see cref="Badge"/> + <see cref="Body"/>，
/// 24 内边距、<c>Radius.L</c>、<c>Brush.Panel</c>、1 px <c>Brush.Border</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么正文键叫 <see cref="Body"/> 而不是直接用 <see cref="ContentControl.Content"/></b>：
/// 卡片有三块内容（标题 / 徽标 / 正文），只有正文是"卡片主体"。让正文走 <c>Content</c> 会让
/// <see cref="ContentControl.ContentTemplate"/>、<see cref="ContentControl.ContentStringFormat"/>
/// 这两条本来只该作用于正文的通道，在标题也走 Content 的写法下变得含糊。
/// <c>[ContentProperty]</c> 把 XAML 的直接子内容指向 <see cref="Body"/>，
/// 所以 <c>&lt;InfoCard Header="温度"&gt;58 ℃&lt;/InfoCard&gt;</c> 依旧符合直觉。
/// </para>
/// <para>
/// <b>模板为什么在 <c>Themes/Controls.xaml</c> 的隐式样式里</b>：本控件没有自己的 XAML
/// （<c>ContentControl</c> 的模板必须能被宿主换掉，而 <c>UserControl</c> 的 <c>Content</c>
/// 已经被它自己的 XAML 占用）。放在 App 级隐式样式里，"页面脱离窗口单独构造"时也能套上模板
/// ——这正是 <c>Themes/</c> 这批字典存在的理由。
/// </para>
/// </remarks>
[ContentProperty(nameof(Body))]
public class InfoCard : ContentControl
{
    /// <summary>卡片标题（<c>Text.Subtitle</c>）；空串时整行收起。</summary>
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(
        nameof(Header),
        typeof(string),
        typeof(InfoCard),
        new PropertyMetadata(string.Empty));

    /// <summary>右上角徽标（如"双卡"/"只读"）；null 时不占位。</summary>
    public static readonly DependencyProperty BadgeProperty = DependencyProperty.Register(
        nameof(Badge),
        typeof(string),
        typeof(InfoCard),
        new PropertyMetadata(null));

    /// <summary>正文内容（默认内容属性）。</summary>
    public static readonly DependencyProperty BodyProperty = DependencyProperty.Register(
        nameof(Body),
        typeof(object),
        typeof(InfoCard),
        new PropertyMetadata(null));

    /// <summary>标题。</summary>
    public string Header
    {
        get => (string)GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }

    /// <summary>徽标；null 时不显示。</summary>
    public string? Badge
    {
        get => (string?)GetValue(BadgeProperty);
        set => SetValue(BadgeProperty, value);
    }

    /// <summary>正文。</summary>
    public object? Body
    {
        get => GetValue(BodyProperty);
        set => SetValue(BodyProperty, value);
    }
}
