using System;
using System.Windows.Controls;

namespace AOOSTAR.UI.Themes;

/// <summary>
/// 触控命中区常量（UI 2.0 §1.1 的 G5/D7：命中区下限 121 DIP ≈ 6.9 mm）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么类名不叫 <c>Touch</c></b>（SDS §1.1 原稿）：UI 层的 code-behind 几乎每个文件都有
/// <c>using System.Windows.Input;</c>，<c>System.Windows.Input.Touch</c> 与自定义 <c>Touch</c>
/// 会撞成 CS0104（引用不明确），每个用到它的文件都得写全名或起别名——这类摩擦会让人
/// 绕开常量、改回字面量，常量也就白建了。
/// </para>
/// <para>
/// <b>为什么是常量而不是资源字典里的 <c>sys:Double</c></b>：XAML 侧用
/// <c>{x:Static themes:TouchMetrics.Primary}</c> 取，编译器能校验拼写；
/// 写成 <c>{DynamicResource Touch.Primary}</c> 时拼错只会在运行时静默回落成 0，
/// 控件高度变成"没有下限"——这正是这批改造要消灭的那类失败。
/// </para>
/// <para>
/// <b>为什么 <see cref="Icon"/> 只有 72 而不直接给 121</b>：图标按钮的视觉本体就是 72（SDS §1.2），
/// 121 的命中区靠四周 <c>Padding</c> 补出来。把本体撑到 121 会让工具栏里的图标间距失控，
/// 所以这条常量表达的是"本体"，命中要由 <c>Icon + 2*Padding ≥ 121</c> 保证
/// （<c>TouchMetricsTests</c> 单独断言这条不等式）。
/// </para>
/// </remarks>
public static class TouchMetrics
{
    /// <summary>主操作按钮高度：140（8.1 mm）。</summary>
    public const double Primary = 140;

    /// <summary>次操作按钮高度：124。</summary>
    public const double Secondary = 124;

    /// <summary>输入框本体高度：88；命中 121 由上下各扩 16.5 的容器补。</summary>
    public const double Input = 88;

    /// <summary>图标按钮本体：72；命中 121×121 由四周 Padding 补。</summary>
    public const double Icon = 72;

    /// <summary>列表项高度：121（与最小命中同值，列表项本身就是命中区）。</summary>
    public const double ListItem = 121;

    /// <summary>最小命中边长：121 DIP（6.9 mm）。</summary>
    public const double HitSize = 121;

    /// <summary>相邻命中区之间的最小间距：12。</summary>
    public const double MinGap = 12;
}
