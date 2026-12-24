using System.Windows.Controls;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// 反馈条（UI 2.0 §4）：<c>DataContext</c> 为 <see cref="Services.PageFooterService"/>，
/// 只负责"把一句话按语义着色显示出来"。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么没有自己的依赖属性</b>：这个控件的输入只有一份（页脚服务），而且它的生命周期
/// 与窗口同长。为它再造一层 DP + 转发绑定，只会多出一处"DP 忘了同步"的失败面；
/// 直接吃服务的 <c>DataContext</c> 是最短的链路。
/// </para>
/// <para>
/// <b>为什么可见性不在这里判</b>：页脚行是固定 76 的布局占位（SDS §2.1），"显示/隐藏"必须由
/// 宿主在插槽外侧切（<c>Hidden</c> 仍占位）。控件自己 <c>Collapsed</c> 会让宿主看起来可见却空着，
/// 两个真相来源必然有一个说谎。
/// </para>
/// </remarks>
public partial class FeedbackBar : UserControl
{
    /// <summary>构造。</summary>
    public FeedbackBar()
    {
        InitializeComponent();
    }
}
