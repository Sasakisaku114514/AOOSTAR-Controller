using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// 指标卡（UI 2.0 SDS §1.3 / §2.3）：<see cref="Label"/> / <see cref="Value"/> / <see cref="Unit"/> /
/// <see cref="Delta"/> + 可选的 <see cref="Command"/>（点击下钻）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么"可点"同时要做三件事</b>（Cursor=Hand、Focusable、键盘 Enter/Space）：只做 Cursor 就
/// 只有鼠标能进；只做 Focusable 而没人处理键，键盘用户按了回车什么也不会发生——比不可聚焦更糟
/// （他以为点到了）。三件事由 <see cref="Command"/> 是否为空统一驱动，
/// <c>MetricTileTests</c> 两条用例分别钉住"有命令可点"与"无命令不可点"。
/// </para>
/// <para>
/// <b>为什么 <see cref="Delta"/> 是字符串而不是数值</b>：涨跌的排版由页面决定（"▲ 3.2 %"、
/// "−1 核"、"较上次 +4"）。控件只按首字符决定颜色，格式留给数据源，避免控件里出现
/// "温度保留 1 位、百分比保留 0 位"这类只有页面才知道的规则。
/// </para>
/// </remarks>
public partial class MetricTile : UserControl
{
    /// <summary>标签（<c>Text.Label</c>）。</summary>
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label),
        typeof(string),
        typeof(MetricTile),
        new PropertyMetadata(string.Empty));

    /// <summary>读数（<c>Text.Value</c>，已格式化好的字符串）。</summary>
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(string),
        typeof(MetricTile),
        new PropertyMetadata(string.Empty));

    /// <summary>单位；空串时不占位。</summary>
    public static readonly DependencyProperty UnitProperty = DependencyProperty.Register(
        nameof(Unit),
        typeof(string),
        typeof(MetricTile),
        new PropertyMetadata(string.Empty, OnOptionalChanged));

    /// <summary>涨跌文案（可选）：以 <c>-</c>/<c>−</c> 开头判为下降。</summary>
    public static readonly DependencyProperty DeltaProperty = DependencyProperty.Register(
        nameof(Delta),
        typeof(string),
        typeof(MetricTile),
        new PropertyMetadata(null, OnOptionalChanged));

    /// <summary>
    /// 卡内边距（默认 24 = <c>Space.L</c>）。
    /// </summary>
    /// <remarks>
    /// <b>为什么不复用 <see cref="Control.Padding"/></b>：<see cref="UserControl"/> 自身是
    /// <see cref="ContentControl"/>，默认模板会把 <c>Padding</c> 套在内容外面一层——页面再设一次
    /// 就得到"双层内边距"（B1 实测：设 12 后卡高仍是 160 而不是 136，等于什么都没省）。
    /// 语义上这里要的是"卡内留白"，与控件自身边框的内边距本来就是两件事，分开命名也更诚实。
    /// </remarks>
    public static readonly DependencyProperty ContentPaddingProperty = DependencyProperty.Register(
        nameof(ContentPadding),
        typeof(Thickness),
        typeof(MetricTile),
        new PropertyMetadata(new Thickness(24)));

    /// <summary>下钻命令；为空表示这张卡只读。</summary>
    public static readonly DependencyProperty CommandProperty = DependencyProperty.Register(
        nameof(Command),
        typeof(ICommand),
        typeof(MetricTile),
        new PropertyMetadata(null, OnCommandChanged));

    /// <summary>构造。</summary>
    public MetricTile()
    {
        InitializeComponent();
        RefreshInteractivity();
        RefreshOptionalTexts();
    }

    /// <summary>标签。</summary>
    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    /// <summary>读数。</summary>
    public string Value
    {
        get => (string)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    /// <summary>单位。</summary>
    public string Unit
    {
        get => (string)GetValue(UnitProperty);
        set => SetValue(UnitProperty, value);
    }

    /// <summary>涨跌文案。</summary>
    public string? Delta
    {
        get => (string?)GetValue(DeltaProperty);
        set => SetValue(DeltaProperty, value);
    }

    /// <summary>卡内边距（Thickness；默认 24）。</summary>
    public Thickness ContentPadding
    {
        get => (Thickness)GetValue(ContentPaddingProperty);
        set => SetValue(ContentPaddingProperty, value);
    }

    /// <summary>下钻命令。</summary>
    public ICommand? Command
    {
        get => (ICommand?)GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    /// <summary>涨跌文案该用的画刷键（正/零 = 主色，负 = 危险色）。</summary>
    /// <param name="delta">涨跌文案。</param>
    /// <returns><c>Brush.Accent</c> 或 <c>Brush.Danger</c>。</returns>
    internal static string DeltaBrushKey(string? delta) =>
        delta is { Length: > 0 } && (delta[0] == '-' || delta[0] == '\u2212')
            ? "Brush.Danger"
            : "Brush.Accent";

    private static void OnOptionalChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((MetricTile)d).RefreshOptionalTexts();

    private static void OnCommandChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((MetricTile)d).RefreshInteractivity();

    private void RefreshInteractivity()
    {
        if (Surface is null)
        {
            return;
        }

        var interactive = Command is not null;

        // Cursor 是继承属性：设在 UserControl 上，内层 Button 自动跟随（Button 样式不再写 Cursor，
        // 否则它会把这里的值盖掉——那正是"无命令却显示手形"的成因）。
        Cursor = interactive ? Cursors.Hand : Cursors.Arrow;
        Focusable = interactive;
        Surface.IsHitTestVisible = interactive;
    }

    private void RefreshOptionalTexts()
    {
        if (UnitText is null || DeltaText is null)
        {
            return;
        }

        UnitText.Visibility = string.IsNullOrEmpty(Unit) ? Visibility.Collapsed : Visibility.Visible;

        var hasDelta = !string.IsNullOrEmpty(Delta);
        DeltaText.Visibility = hasDelta ? Visibility.Visible : Visibility.Collapsed;

        if (hasDelta)
        {
            // SetResourceReference 而不是把画刷取出来赋给 Foreground：颜色仍由令牌字典决定，
            // 这里只决定"用哪一个键"，换色时不需要改控件。
            DeltaText.SetResourceReference(TextBlock.ForegroundProperty, DeltaBrushKey(Delta));
        }
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space))
        {
            return;
        }

        if (Command is { } command && command.CanExecute(null))
        {
            command.Execute(null);
        }

        e.Handled = true;
    }
}
