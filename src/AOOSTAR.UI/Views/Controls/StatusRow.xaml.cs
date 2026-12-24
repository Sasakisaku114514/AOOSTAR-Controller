using System.Windows;
using System.Windows.Controls;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>状态行的严重度（UI 2.0 SDS §1.3：<c>Severity</c> = Normal / Warn / Danger）。</summary>
public enum StatusSeverity
{
    /// <summary>正常：<c>Brush.TextSecondary</c>。</summary>
    Normal,

    /// <summary>告警：<c>Brush.Warn</c>。</summary>
    Warn,

    /// <summary>严重（已经出事了）：<c>Brush.Danger</c>。</summary>
    Danger,
}

/// <summary>
/// 状态行（UI 2.0 SDS §1.3）：<see cref="Severity"/> / <see cref="Label"/> / <see cref="Value"/> /
/// <see cref="Detail"/>，按严重度换色。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么排序不在控件里做</b>：控件看不见"其他行"。排序必须发生在<b>一个集合</b>上，
/// 那个集合在页面/VM 手里。控件只提供 <see cref="SortKey"/> 这把标尺，
/// 页面写 <c>Rows.OrderBy(row =&gt; StatusRow.SortKey(row.Severity))</c> 即可——
/// 这样"异常优先"是页面的一条显式规则，而不是控件里一段没人找得到的隐藏逻辑。
/// </para>
/// <para>
/// <b>为什么 <see cref="SortKey"/> 是静态 int 而不是 <c>IComparable</c></b>：状态行的排序键与
/// "两个 StatusRow 谁先谁后"是两件事（同档内还要按业务顺序）。返回一个小的整数让页面自己
/// 组合 <c>ThenBy</c>；实现 <c>IComparable</c> 会把"同档内的次序"也钉死在控件里。
/// </para>
/// </remarks>
public partial class StatusRow : UserControl
{
    /// <summary>严重度（默认 <see cref="StatusSeverity.Normal"/>）。</summary>
    public static readonly DependencyProperty SeverityProperty = DependencyProperty.Register(
        nameof(Severity),
        typeof(StatusSeverity),
        typeof(StatusRow),
        new PropertyMetadata(StatusSeverity.Normal, OnSeverityChanged));

    /// <summary>标签（如"CPU 风扇"）。</summary>
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label),
        typeof(string),
        typeof(StatusRow),
        new PropertyMetadata(string.Empty));

    /// <summary>读数（如"1240 RPM"）。</summary>
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(string),
        typeof(StatusRow),
        new PropertyMetadata(string.Empty));

    /// <summary>说明（可选，如"低于目标 12%"）。</summary>
    public static readonly DependencyProperty DetailProperty = DependencyProperty.Register(
        nameof(Detail),
        typeof(string),
        typeof(StatusRow),
        new PropertyMetadata(null, OnDetailChanged));

    /// <summary>构造。</summary>
    public StatusRow()
    {
        InitializeComponent();
        ApplySeverity();
        RefreshDetail();
    }

    /// <summary>严重度。</summary>
    public StatusSeverity Severity
    {
        get => (StatusSeverity)GetValue(SeverityProperty);
        set => SetValue(SeverityProperty, value);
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

    /// <summary>说明。</summary>
    public string? Detail
    {
        get => (string?)GetValue(DetailProperty);
        set => SetValue(DetailProperty, value);
    }

    /// <summary>异常优先的排序键：Danger=0、Warn=1、Normal=2（越小越靠前）。</summary>
    /// <param name="severity">严重度。</param>
    /// <returns>排序键。</returns>
    public static int SortKey(StatusSeverity severity) => severity switch
    {
        StatusSeverity.Danger => 0,
        StatusSeverity.Warn => 1,
        StatusSeverity.Normal => 2,
        _ => 3,
    };

    private static void OnSeverityChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((StatusRow)d).ApplySeverity();

    private static void OnDetailChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((StatusRow)d).RefreshDetail();

    private void ApplySeverity()
    {
        if (SeverityBar is null || LabelText is null)
        {
            return;
        }

        var key = Severity switch
        {
            StatusSeverity.Warn => "Brush.Warn",
            StatusSeverity.Danger => "Brush.Danger",
            _ => "Brush.TextSecondary",
        };

        SeverityBar.SetResourceReference(Border.BackgroundProperty, key);
        LabelText.SetResourceReference(TextBlock.ForegroundProperty, key);
    }

    private void RefreshDetail()
    {
        if (DetailText is null)
        {
            return;
        }

        DetailText.Visibility = string.IsNullOrEmpty(Detail) ? Visibility.Collapsed : Visibility.Visible;
    }
}
