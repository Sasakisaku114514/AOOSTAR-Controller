using System.Windows;
using System.Windows.Controls;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// 页标题（UI 2.0 SDS §1.3 / §2.2）：<see cref="Title"/> + 可选 <see cref="Subtitle"/> + 右侧
/// <see cref="Trailing"/> 插槽，七页共用同一套页边距与 60 号标题。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是一个 UserControl 而不是给每页写三个 TextBlock</b>：SDS §2.2 要求"七页都必须有页标题"，
/// 而七份手写标记必然出现"某页标题是 56 号、某页上边距是 12"这类漂移——它们不会报错，
/// 只会在 5 寸屏的逐页截图里表现为"这一页好像高了一点"。
/// </para>
/// <para>
/// <b>为什么插槽是 <see cref="object"/> 而不是 <c>UIElement</c></b>：插槽里放什么由页面决定
/// （按钮、状态徽标、甚至一个绑定了集合的 <c>ItemsControl</c>）；用 <c>object</c> 让
/// <c>ContentPresenter</c> 自己套数据模板，页面不需要为了"塞进去"先包一层容器。
/// </para>
/// </remarks>
public partial class PageHeader : UserControl
{
    /// <summary>标题（必填，60 号，<c>Text.PageTitle</c>）。</summary>
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title),
        typeof(string),
        typeof(PageHeader),
        new PropertyMetadata(string.Empty));

    /// <summary>副标题（可选，<c>Text.Caption</c>；空串 / null 时不占高度）。</summary>
    public static readonly DependencyProperty SubtitleProperty = DependencyProperty.Register(
        nameof(Subtitle),
        typeof(string),
        typeof(PageHeader),
        new PropertyMetadata(null, OnOptionalTextChanged));

    /// <summary>右侧插槽内容（可选；空时不占宽度）。</summary>
    public static readonly DependencyProperty TrailingProperty = DependencyProperty.Register(
        nameof(Trailing),
        typeof(object),
        typeof(PageHeader),
        new PropertyMetadata(null, OnOptionalTextChanged));

    /// <summary>构造。</summary>
    public PageHeader()
    {
        InitializeComponent();
        RefreshOptionalSlots();
    }

    /// <summary>标题。</summary>
    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    /// <summary>副标题；空则收起。</summary>
    public string? Subtitle
    {
        get => (string?)GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    /// <summary>右侧插槽内容；空则收起。</summary>
    public object? Trailing
    {
        get => GetValue(TrailingProperty);
        set => SetValue(TrailingProperty, value);
    }

    private static void OnOptionalTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((PageHeader)d).RefreshOptionalSlots();

    private void RefreshOptionalSlots()
    {
        // InitializeComponent 之前（XAML 里设初值）字段还是 null：那一次变化由构造末尾的
        // RefreshOptionalSlots() 兜住，不会漏。
        if (SubtitleText is null || TrailingHost is null)
        {
            return;
        }

        SubtitleText.Visibility = string.IsNullOrEmpty(Subtitle) ? Visibility.Collapsed : Visibility.Visible;
        TrailingHost.Visibility = Trailing is null ? Visibility.Collapsed : Visibility.Visible;
    }
}
