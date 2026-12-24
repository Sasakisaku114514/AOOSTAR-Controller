using System;
using System.Windows;
using System.Windows.Controls;

namespace AOOSTAR.UI.Themes;

/// <summary>触控按钮的七种状态（SDS §1.2 <c>TouchButton</c> 行）。</summary>
public enum TouchState
{
    /// <summary>默认：可点、无强调。</summary>
    Normal,

    /// <summary>按下（宿主在 PreviewMouseDown / Click 期间置位）。</summary>
    Pressed,

    /// <summary>选中（多选场景：当前生效的那一项）。</summary>
    Selected,

    /// <summary>禁用；与控件自身 <c>IsEnabled=False</c> 合并呈现（同一个 0.40 透明度）。</summary>
    Disabled,

    /// <summary>执行中：内嵌 8 px 不确定进度条。</summary>
    Busy,

    /// <summary>成功：主色描边。</summary>
    Success,

    /// <summary>失败：危险色描边。</summary>
    Failure,
}

/// <summary>
/// <c>TouchButton</c> 七态的驱动器：附加属性 <c>TouchState</c>（SDS §1.2）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么状态走附加属性而不是新增一个 <c>TouchButton</c> 控件类</b>：模板要能被任何
/// <see cref="Button"/> 套用（现有页面的按钮都是 <c>&lt;Button&gt;</c>，
/// 换成自定义控件等于把 37 处标记全改一遍）。附加属性 + 一个 <c>x:Key="TouchButton"</c>
/// 的样式，用法是 <c>Style="{DynamicResource TouchButton}"</c> +
/// <c>themes:TouchButton.TouchState="Busy"</c>，页面标记零结构改动。
/// </para>
/// <para>
/// <b>为什么没有 <c>VisualStateManager</c> 调用</b>（SDS §1.2 写的是"VisualState 驱动"）：
/// WPF 的 <c>VisualStateManager</c> 必须由代码调 <c>GoToState</c> 才会切换（不像 UWP 有自适应触发器），
/// 而 <c>ObjectAnimationUsingKeyFrames</c> 设进去的值在离开状态后<b>仍然滞留</b>——
/// 每次加状态都得在 <c>Normal</c> 里把全部属性再写一遍回滚，且状态在 <c>Loaded</c> 之前设会丢。
/// 本类因此只做"存值"，由 <c>Controls.xaml</c> 的 <c>ControlTemplate.Triggers</c> 读这个附加属性
/// 直接出七态：同一份声明式描述、零 code-behind、且没有动画残留，
/// 与"不写 code-behind"的约束一致（本文件只是 DP 注册，不是任何控件的事件处理器）。
/// </para>
/// <para>
/// <b>为什么接受任意 <see cref="DependencyObject"/></b>：XAML 里附加属性总是先于
/// 类型检查被赋值，把校验放在 <see cref="OnTouchStateChanged"/> 里对本类毫无收益；
/// 而放宽到 <see cref="DependencyObject"/> 让 <c>Setter Value="{x:Static ...}"</c> 这类
/// 非 FrameworkElement 宿主也能设（例如将来放进 <c>DataTemplate</c> 的根）。
/// </para>
/// </remarks>
public static class TouchButton
{
    /// <summary>七态附加属性（默认 <see cref="TouchState.Normal"/>）。</summary>
    public static readonly DependencyProperty TouchStateProperty = DependencyProperty.RegisterAttached(
        "TouchState",
        typeof(TouchState),
        typeof(TouchButton),
        new FrameworkPropertyMetadata(TouchState.Normal));

    /// <summary>设置七态。</summary>
    /// <param name="element">目标元素。</param>
    /// <param name="value">新状态。</param>
    public static void SetTouchState(DependencyObject element, TouchState value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(TouchStateProperty, value);
    }

    /// <summary>读取七态。</summary>
    /// <param name="element">目标元素。</param>
    /// <returns>当前状态。</returns>
    public static TouchState GetTouchState(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (TouchState)element.GetValue(TouchStateProperty);
    }
}
