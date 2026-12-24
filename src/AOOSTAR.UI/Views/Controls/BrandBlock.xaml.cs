using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using AOOSTAR.UI.Assets;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// 品牌块（LOGO + 产品名）。深/浅主题、整幅/徽标两种形态由属性决定。
/// </summary>
/// <remarks>
/// <para>
/// <b>降级是必需路径，不是兜底</b>：图片取不到时必须仍能看清「AOOSTAR Controller」，
/// 因为 5 寸屏上「什么都没有」比「只有文字」更难排查。所以 <see cref="ApplyAsset"/> 失败时
/// 只清空图片、保留文字，不抛异常、不留空白占位。
/// </para>
/// <para>
/// <b>为什么在这里宽高不写死</b>：尺寸由 <c>LogoHeight</c> + <c>Stretch="Uniform"</c> 决定，
/// 徽标（窄）与整幅（宽）都能自动适配，不需要两套布局。
/// </para>
/// </remarks>
public partial class BrandBlock : UserControl
{
    /// <summary>LOGO 显示高度（DIP）。默认 88：见 XAML 注释里的可读性依据（SDS §5.2「Logo ≥80」）。</summary>
    public static readonly DependencyProperty LogoHeightProperty = DependencyProperty.Register(
        nameof(LogoHeight),
        typeof(double),
        typeof(BrandBlock),
        new PropertyMetadata(88d));

    /// <summary>是否深色主题（决定取 <c>*-dark</c> 还是 <c>*-light</c> 资源）。</summary>
    public static readonly DependencyProperty IsDarkThemeProperty = DependencyProperty.Register(
        nameof(IsDarkTheme),
        typeof(bool),
        typeof(BrandBlock),
        new PropertyMetadata(true, OnAssetPropertyChanged));

    /// <summary>紧凑模式：只显示徽标（窄宽度降级，计划 §11.1）。</summary>
    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.Register(
        nameof(IsCompact),
        typeof(bool),
        typeof(BrandBlock),
        new PropertyMetadata(false, OnAssetPropertyChanged));

    /// <summary>产品名（默认 <c>AOOSTAR Controller</c>；降级与正常形态都用它）。</summary>
    public static readonly DependencyProperty ProductNameProperty = DependencyProperty.Register(
        nameof(ProductName),
        typeof(string),
        typeof(BrandBlock),
        new PropertyMetadata("AOOSTAR Controller", OnProductNameChanged));

    /// <summary>前景色（随主题；同时作用于文字，保证降级形态可读）。</summary>
    /// <remarks>
    /// 默认值是 <c>null</c> 而不是 <c>Brushes.White</c>：null 表示"不覆盖"，文字走 <c>TextElement.Foreground</c>
    /// 的继承链（调用点本来就都传了令牌）。硬编码白在深色主题里是隐形的浅色来源，也会让
    /// "色值只在 Colors.xaml" 的静态门禁永远抓不到它。
    /// </remarks>
    public static readonly DependencyProperty ForegroundBrushProperty = DependencyProperty.Register(
        nameof(ForegroundBrush),
        typeof(Brush),
        typeof(BrandBlock),
        new PropertyMetadata(null, OnForegroundChanged));

    public BrandBlock()
    {
        InitializeComponent();
        Loaded += (_, _) => ApplyAsset();
    }

    /// <summary>LOGO 显示高度（DIP）。</summary>
    public double LogoHeight
    {
        get => (double)GetValue(LogoHeightProperty);
        set => SetValue(LogoHeightProperty, value);
    }

    /// <summary>是否深色主题。</summary>
    public bool IsDarkTheme
    {
        get => (bool)GetValue(IsDarkThemeProperty);
        set => SetValue(IsDarkThemeProperty, value);
    }

    /// <summary>紧凑模式（只显示徽标）。</summary>
    public bool IsCompact
    {
        get => (bool)GetValue(IsCompactProperty);
        set => SetValue(IsCompactProperty, value);
    }

    /// <summary>产品名。</summary>
    public string ProductName
    {
        get => (string)GetValue(ProductNameProperty);
        set => SetValue(ProductNameProperty, value);
    }

    /// <summary>文字与可能的图标前景色。</summary>
    public Brush ForegroundBrush
    {
        get => (Brush)GetValue(ForegroundBrushProperty);
        set => SetValue(ForegroundBrushProperty, value);
    }

    private static void OnAssetPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((BrandBlock)d).ApplyAsset();

    private static void OnProductNameChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // x:Name 用 ProductLabel，避免与 DP 的 CLR 属性名（ProductName）撞车。
        var block = (BrandBlock)d;
        var text = e.NewValue as string ?? string.Empty;
        // 产品名为空 → 收起文字（整幅字标已含品牌，避免重复占宽）。
        block.ProductLabel.Text = text;
        block.ProductLabel.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        block.UpdateSpacing();
    }

    private void UpdateSpacing()
    {
        Mark.Margin = Mark.Visibility == Visibility.Visible && ProductLabel.Visibility == Visibility.Visible
            ? new Thickness(0, 0, 16, 0) : default;
    }

    private static void OnForegroundChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var block = (BrandBlock)d;
        if (e.NewValue is Brush brush)
        {
            block.ProductLabel.Foreground = brush;
        }
    }

    private void ApplyAsset()
    {
        var fileName = BrandAssets.FileNameFor(IsDarkTheme, IsCompact);
        var image = BrandAssets.Current.Load(fileName);

        // 图片取不到 → 只留文字（产品名始终可见），不占位、不报错。
        Mark.Source = image;
        Mark.Visibility = image is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateSpacing();
    }
}
