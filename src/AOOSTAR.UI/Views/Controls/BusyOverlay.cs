using System.Windows;
using System.Windows.Controls;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// 阻塞式执行态（UI 2.0 SDS §1.3）：<see cref="IsBusy"/> + <see cref="Message"/>，
/// 盖住宿主区域并阻断命中。仅用于 L3′ 危险操作（显示模式切换这类"不能中途再点别的"）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么必须阻断命中而不是"只画一层半透明"</b>：遮罩看起来像挡板，用户就会认为点不进去；
/// 若下层按钮仍可点，最坏的情况是"正在切显示模式的途中又点了撤销"——两条都会写硬件状态。
/// 遮罩的根元素带 <c>Brush.Scrim</c> 背景，落在它上面的命中会被它吃掉（WPF 的命中测试
/// 只认非空 Background 的元素），这就是"阻断"的实现，不需要再挂 <c>PreviewMouseDown</c>。
/// </para>
/// <para>
/// <b>为什么只用于 L3′</b>：普通的"正在保存"用按钮自己的七态（Busy）就够；整页遮罩会连
/// 状态条与导航一起盖住，用户连"现在几点了/还连着服务吗"都看不到。SDS 把这个组件的用途
/// 限死在"操作期间不允许任何其他交互"的三处危险动作上。
/// </para>
/// </remarks>
public class BusyOverlay : ContentControl
{
    /// <summary>是否正在执行（默认 false = 完全不参与布局与命中）。</summary>
    public static readonly DependencyProperty IsBusyProperty = DependencyProperty.Register(
        nameof(IsBusy),
        typeof(bool),
        typeof(BusyOverlay),
        new PropertyMetadata(false));

    /// <summary>正在做什么（如"正在切换显示模式…"）；空串时只显示进度条。</summary>
    public static readonly DependencyProperty MessageProperty = DependencyProperty.Register(
        nameof(Message),
        typeof(string),
        typeof(BusyOverlay),
        new PropertyMetadata(string.Empty));

    /// <summary>构造。</summary>
    public BusyOverlay() => Focusable = false;

    /// <summary>是否正在执行。</summary>
    public bool IsBusy
    {
        get => (bool)GetValue(IsBusyProperty);
        set => SetValue(IsBusyProperty, value);
    }

    /// <summary>执行中的说明文案。</summary>
    public string Message
    {
        get => (string)GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }
}
