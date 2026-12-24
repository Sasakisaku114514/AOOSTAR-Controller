using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// 指标行（总览页 B2）：<see cref="Label"/> + <see cref="Value"/> +
/// <see cref="OptionalUnit"/> + 可选 <see cref="Detail"/>，可点下钻。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么行是控件而不是每卡手写 Grid</b>：总览四张卡里这类行有八处以上，
/// 手写必然漂（条宽、值的字号、单位要不要下移各有各的写法）。把行收成一处之后，
/// "占用率只以进度条 + 百分比出现、温度只以大字号出现"这条规矩才有地方落。
/// </para>
/// <para>
/// <b>为什么 <see cref="Severity"/> 在代码里换色</b>：与 <see cref="StatusRow"/> 同一套做法
/// ——<c>SetResourceReference</c> 直接指向 <c>Brush.*</c> 令牌。放在 XAML 里需要
/// <c>BasedOn</c>（只能吃 StaticResource），而页面允许脱离窗口单独构造；
/// 代码路径没有这个解析期风险，也保证令牌名只出现在一处。
/// 默认中性色（<c>Brush.TextPrimary</c>），只有超阈值才变黄/红。
/// </para>
/// <para>
/// <b>为什么没有进度条</b>（2026-11-11 用户裁决）：占用率只以数字出现。10 DIP 高的条在
/// 5 寸屏上读不出比例，还要和"没有读数"（<c>--</c>）抢注意力；删掉后标签与读数直接配对，
/// 一屏能多放一行。
/// </para>
/// </remarks>
public partial class MetricLine : UserControl
{
    /// <summary>标签（左，<c>Text.Label</c>）。</summary>
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label),
        typeof(string),
        typeof(MetricLine),
        new PropertyMetadata(string.Empty));

    /// <summary>读数文本（<c>Text.Numeric</c>；无读数时由视图模型给 <c>--</c>）。</summary>
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(string),
        typeof(MetricLine),
        new PropertyMetadata(string.Empty));

    /// <summary>单位（可选，<c>Text.Label</c> 小一号；空则不占位）。</summary>
    public static readonly DependencyProperty OptionalUnitProperty = DependencyProperty.Register(
        nameof(OptionalUnit),
        typeof(string),
        typeof(MetricLine),
        new PropertyMetadata(null, OnOptionalTextChanged));

    /// <summary>附注（可选，排在值之后；空则不占位）。</summary>
    public static readonly DependencyProperty DetailProperty = DependencyProperty.Register(
        nameof(Detail),
        typeof(string),
        typeof(MetricLine),
        new PropertyMetadata(null, OnOptionalTextChanged));

    /// <summary>严重度（默认 <see cref="StatusSeverity.Normal"/>：中性色，不喊）。</summary>
    public static readonly DependencyProperty SeverityProperty = DependencyProperty.Register(
        nameof(Severity),
        typeof(StatusSeverity),
        typeof(MetricLine),
        new PropertyMetadata(StatusSeverity.Normal, OnSeverityChanged));

    /// <summary>行级下钻命令；<c>null</c> = 这一行不可点。</summary>
    public static readonly DependencyProperty CommandProperty = DependencyProperty.Register(
        nameof(Command),
        typeof(ICommand),
        typeof(MetricLine),
        new PropertyMetadata(null, OnCommandChanged));

    /// <summary>构造。</summary>
    public MetricLine()
    {
        InitializeComponent();
        RefreshParts();
        ApplySeverity();
        RefreshHitTest();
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

    /// <summary>单位；空则不显示。</summary>
    public string? OptionalUnit
    {
        get => (string?)GetValue(OptionalUnitProperty);
        set => SetValue(OptionalUnitProperty, value);
    }

    /// <summary>附注；空则不显示。</summary>
    public string? Detail
    {
        get => (string?)GetValue(DetailProperty);
        set => SetValue(DetailProperty, value);
    }

    /// <summary>严重度。</summary>
    public StatusSeverity Severity
    {
        get => (StatusSeverity)GetValue(SeverityProperty);
        set => SetValue(SeverityProperty, value);
    }

    /// <summary>行级下钻命令。</summary>
    public ICommand? Command
    {
        get => (ICommand?)GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    private static void OnOptionalTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((MetricLine)d).RefreshParts();

    private static void OnSeverityChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((MetricLine)d).ApplySeverity();

    private static void OnCommandChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((MetricLine)d).RefreshHitTest();

    private void RefreshParts()
    {
        // InitializeComponent 之前设初值的那一次由构造末尾兜住。
        if (UnitText is null || DetailText is null)
        {
            return;
        }

        // 空单位/空附注**不收起**，只把文本清空：收起会让 56 的单位列塌成 0，
        // 同一张卡里"有单位"和"没单位"的两行读数又对不齐（2026-11-11 对齐修复）。
        UnitText.Text = OptionalUnit ?? string.Empty;
        DetailText.Text = Detail ?? string.Empty;
    }

    private void ApplySeverity()
    {
        if (ValueText is null)
        {
            return;
        }

        var brushKey = Severity switch
        {
            StatusSeverity.Warn => "Brush.Warn",
            StatusSeverity.Danger => "Brush.Danger",
            _ => "Brush.TextPrimary",
        };

        ValueText.SetResourceReference(TextBlock.ForegroundProperty, brushKey);

    }

    private void RefreshHitTest()
    {
        if (Surface is null)
        {
            return;
        }

        // 没有命令的行不该有按压反馈：连命中一起关掉，鼠标用户不会以为这里能点。
        Surface.IsHitTestVisible = Command is not null;
    }
}
