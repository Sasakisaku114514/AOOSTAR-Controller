using System.Windows;
using System.Windows.Controls;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// 启动时的风扇接管同意层：「接管风扇」/「仅监控」二选一（B1）。
/// </summary>
/// <remarks>
/// <para>
/// <b>本控件只发事件、不写偏好</b>：偏好是整个应用的启动决策（下次启动读它决定跑哪条分支），
/// 写它的地方必须和读它的地方在同一个编排里（<c>MainWindow</c>）。控件自己落盘会让"选完之后
/// 到底做了什么"分成两处，接管是否真的执行全看调用方有没有忘记补一刀。
/// </para>
/// <para>
/// <b>为什么没有倒计时/自动选择</b>：超时替用户选一个等于替用户同意写硬件。与 15 s 回滚层
/// 的区别正在于此——回滚层的超时是"恢复原状"，这里是"开始控制别人的风扇"，不能默认发生。
/// </para>
/// </remarks>
public partial class FanConsentOverlay : UserControl
{
    private bool _decided;

    /// <summary>构造。</summary>
    public FanConsentOverlay() => InitializeComponent();

    /// <summary>用户做出了选择：<c>true</c> = 接管，<c>false</c> = 仅监控。</summary>
    public event EventHandler<bool>? Decided;

    /// <summary>显示同意层并把焦点放到「接管风扇」（触屏可用，键盘也不至于停在窗口别处）。</summary>
    public void Present()
    {
        // 每次呈现都是一个新问题：重置一次性标记，否则第二次呈现后的点击会被静默吞掉。
        _decided = false;
        Visibility = Visibility.Visible;
        UpdateLayout();

        // 焦点跟着卡片走：下层页面此刻被遮罩挡住，焦点留在那里会让键盘用户按回车
        // 命中一个自己看不见的按钮。
        TakeoverButton.Focus();
    }

    /// <summary>收起同意层（不改变任何偏好）。</summary>
    public void Dismiss() => Visibility = Visibility.Collapsed;

    private void OnTakeoverClick(object sender, RoutedEventArgs e) => Decide(takeover: true);

    private void OnMonitorOnlyClick(object sender, RoutedEventArgs e) => Decide(takeover: false);

    private void Decide(bool takeover)
    {
        // 一次呈现只认第一次点击：触摸屏上一次按下可能派发两次 Click（手指抖动/双击），
        // 只靠 Visibility=Collapsed 挡不住同一批消息里的第二次——那会执行两遍接管、写两遍偏好。
        if (_decided)
        {
            return;
        }

        _decided = true;
        Dismiss();
        Decided?.Invoke(this, takeover);
    }
}
