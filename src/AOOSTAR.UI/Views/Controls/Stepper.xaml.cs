using System;
using System.Windows;
using System.Windows.Controls;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// 步进器（UI 2.0 SDS §1.3）：两侧 ± 各 121×121，值按 <see cref="Step"/> 步进并钳在 [Min, Max]。
/// </summary>
/// <remarks>
/// <para>
/// <b><see cref="Value"/> 是双向依赖属性，但属性变化回调<b>不</b>回写</b>：
/// 若在 <c>OnValueChanged</c> 里做"规范化"（钳制、取整）再 <c>SetCurrentValue</c>，
/// 每次绑定推送都会触发一轮"源 → 目标 → 源"的回弹；宿主把 60.0 传进来、控件回写 60，
/// 两个 double 位相等但引用路径不同，绑定会再触发一次 <c>ValueChanged</c>——
/// 表现是数值输入框里的光标每次刷新都跳到末尾。所以钳制只发生在<b>用户按下 ±</b>的路径上
/// （<see cref="StepperRules.Step"/>），外部设值原样保留。
/// </para>
/// <para>
/// <b>不实现长按连发</b>：触屏按住是常态，连发会让"想加 1"变成"加了 7"（<see cref="StepperRules"/> 注释）。
/// </para>
/// </remarks>
public partial class Stepper : UserControl
{
    /// <summary>当前值（双向绑定）。</summary>
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(double),
        typeof(Stepper),
        new FrameworkPropertyMetadata(
            0d,
            FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnVisualsChanged));

    /// <summary>每次按 ± 的步长（可为小数；小数位决定显示精度）。</summary>
    public static readonly DependencyProperty StepProperty = DependencyProperty.Register(
        nameof(Step),
        typeof(double),
        typeof(Stepper),
        new PropertyMetadata(1d, OnVisualsChanged));

    /// <summary>下界。</summary>
    public static readonly DependencyProperty MinProperty = DependencyProperty.Register(
        nameof(Min),
        typeof(double),
        typeof(Stepper),
        new PropertyMetadata(0d, OnVisualsChanged));

    /// <summary>上界。</summary>
    public static readonly DependencyProperty MaxProperty = DependencyProperty.Register(
        nameof(Max),
        typeof(double),
        typeof(Stepper),
        new PropertyMetadata(100d, OnVisualsChanged));

    /// <summary>单位（如 <c>"%"</c>、<c>"W"</c>）；空串时不占位。</summary>
    public static readonly DependencyProperty UnitProperty = DependencyProperty.Register(
        nameof(Unit),
        typeof(string),
        typeof(Stepper),
        new PropertyMetadata(string.Empty, OnVisualsChanged));

    /// <summary>构造。</summary>
    public Stepper()
    {
        InitializeComponent();
        RefreshVisuals();
    }

    /// <summary>当前值。</summary>
    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    /// <summary>步长。</summary>
    public double Step
    {
        get => (double)GetValue(StepProperty);
        set => SetValue(StepProperty, value);
    }

    /// <summary>下界。</summary>
    public double Min
    {
        get => (double)GetValue(MinProperty);
        set => SetValue(MinProperty, value);
    }

    /// <summary>上界。</summary>
    public double Max
    {
        get => (double)GetValue(MaxProperty);
        set => SetValue(MaxProperty, value);
    }

    /// <summary>单位。</summary>
    public string Unit
    {
        get => (string)GetValue(UnitProperty);
        set => SetValue(UnitProperty, value);
    }

    private static void OnVisualsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((Stepper)d).RefreshVisuals();

    private void RefreshVisuals()
    {
        if (ValueText is null)
        {
            return;   // InitializeComponent 之前（XAML 里设初值）
        }

        ValueText.Text = StepperRules.Format(Value, Step);
        UnitText.Text = Unit ?? string.Empty;
        UnitText.Visibility = string.IsNullOrEmpty(Unit) ? Visibility.Collapsed : Visibility.Visible;

        // 到界时置灰：按钮仍可点（点击不产生变化），但灰掉能让"按了没反应"变成"已经到顶"。
        MinusButton.IsEnabled = Value > StepperRules.Step(Value, Step, Min, Max, -1);
        PlusButton.IsEnabled = Value < StepperRules.Step(Value, Step, Min, Max, 1);
    }

    private void Nudge(int direction)
    {
        var next = StepperRules.Step(Value, Step, Min, Max, direction);
        if (next.Equals(Value))
        {
            return;
        }

        // SetCurrentValue 而不是 SetValue：保留宿主的绑定表达式，否则第一次点 + 就把绑定摘掉。
        SetCurrentValue(ValueProperty, next);
    }

    private void OnMinusClick(object sender, RoutedEventArgs e) => Nudge(-1);

    private void OnPlusClick(object sender, RoutedEventArgs e) => Nudge(1);
}
