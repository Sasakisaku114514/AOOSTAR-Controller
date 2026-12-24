using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// 关闭窗口前的确认层：「退出」/「取消」+「以后不再提示」（B6）。
/// </summary>
/// <remarks>
/// <para>
/// <b>本控件只发事件、不写偏好</b>：与 <see cref="FanConsentOverlay"/> 同一条理由——偏好是
/// 整份文件的读写，写它的地方必须和读它的地方在同一个编排里（<c>MainWindow</c>）。
/// </para>
/// <para>
/// <b>为什么 × 是"退出"而不是"最小化到托盘"</b>：托盘与关闭按钮长期给人"× 只是收起来"的
/// 印象，而实际点击会退出界面、交还风扇租约，监控服务却在后台继续跑。首次把这个事实说出来，
/// 比把 × 改成隐藏更诚实：隐藏会让"程序还在跑"变成一个更难发现的状态。
/// </para>
/// <para>
/// <b>Esc 与点遮罩都等于「取消」</b>：退出是有后果的动作，任何"手滑"都应当停在撤销这一侧；
/// 遮罩挡住下层页面，误触它本来也不该被解释成"确认退出"。
/// </para>
/// </remarks>
public partial class ExitConfirmOverlay : UserControl
{
    private bool _answered;

    /// <summary>构造。</summary>
    public ExitConfirmOverlay() => InitializeComponent();

    /// <summary>用户确认退出。</summary>
    public event EventHandler? Confirmed;

    /// <summary>用户取消（按钮 / Esc / 点遮罩）。</summary>
    public event EventHandler? Cancelled;

    /// <summary>用户是否勾了「以后不再提示」（读当前勾选状态，不缓存）。</summary>
    public bool DontAskAgain => DontAskAgainCheck.IsChecked == true;

    /// <summary>
    /// 清掉「以后不再提示」的勾选。
    /// </summary>
    /// <remarks>
    /// 上一次会话里勾过之后，本层的每次呈现都必须是"未勾选"的初始态：留着勾会让用户
    /// 在没注意的情况下把自己永久设成"以后不问"——那正是这个提示存在的意义被抵消的方式。
    /// </remarks>
    public void Reset() => DontAskAgainCheck.IsChecked = false;

    /// <summary>显示确认层（先清勾选，再把焦点放到「退出」）。</summary>
    public void Present()
    {
        Reset();

        // 一次呈现只认一次答复：重置标记，否则第二次呈现后的点击会被上一次的守卫吞掉。
        _answered = false;
        Visibility = Visibility.Visible;
        UpdateLayout();

        // 焦点跟着卡片走：下层页面被遮罩挡住，焦点留在那里会让键盘用户按回车命中看不见的按钮。
        ExitButton.Focus();
    }

    /// <summary>收起确认层（不改变任何偏好）。</summary>
    public void Dismiss() => Visibility = Visibility.Collapsed;

    private void OnExitClick(object sender, RoutedEventArgs e)
    {
        if (_answered)
        {
            return;
        }

        _answered = true;
        Dismiss();
        Confirmed?.Invoke(this, EventArgs.Empty);
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => Cancel();

    private void OnMaskMouseDown(object sender, MouseButtonEventArgs e)
    {
        // 只认"点在遮罩本身"：卡片内部的按下会冒泡到这里，若不加这层判定，
        // 用户按住勾选框/文字准备点按钮时会被判成取消。
        if (ReferenceEquals(e.OriginalSource, Mask))
        {
            Cancel();
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Esc 已经由本层决定要不要消费：不置 Handled 的话它会继续下潜到被遮罩挡住的页面。
        e.Handled = HandleKey(e.Key);
    }

    /// <summary>
    /// 键盘输入 → 是否已处理（目前只有 Esc = 取消）。
    /// </summary>
    /// <param name="key">按下的键。</param>
    /// <returns><c>true</c> = 本层消费了这次按键。</returns>
    /// <remarks>
    /// <c>internal</c> 而不是 <c>private</c>：<see cref="KeyEventArgs"/> 的构造要求一个真实的
    /// <c>PresentationSource</c>，无头环境造不出来——用例只能从"键"这一端进来。
    /// 这里就是产品路径本身（<see cref="OnPreviewKeyDown"/> 只是转发），不是测试旁路。
    /// </remarks>
    internal bool HandleKey(Key key)
    {
        if (key != Key.Escape)
        {
            return false;
        }

        Cancel();
        return true;
    }

    private void Cancel()
    {
        // 与「退出」同一道守卫：触摸屏一次按下可能派发两次 Click，重复取消会多关一层/多记一条。
        if (_answered)
        {
            return;
        }

        _answered = true;
        Dismiss();
        Cancelled?.Invoke(this, EventArgs.Empty);
    }
}
