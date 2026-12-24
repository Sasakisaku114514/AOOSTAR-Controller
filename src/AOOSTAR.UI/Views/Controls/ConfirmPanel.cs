using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// 二级确认条（UI 2.0 SDS §1.3）：L2 操作<b>就地变形</b>——
/// <see cref="DangerText"/> 说明后果，第一次点确认只是"武装"，<see cref="Countdown"/> 数完
/// 自动复位；<see cref="ConfirmCommand"/> 只在武装之后再点一次才会执行。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么高度固定、倒计时占固定宽</b>：这条面板常常就地替换掉一排按钮（删除/覆盖/退出）。
/// 若倒计时出现时把面板撑宽、或把下面的内容顶下去，用户的手指会落到一个刚移位的按钮上——
/// 那是"误删"的经典成因。所以高度钉在 <c>TouchMetrics.Primary</c>，
/// 倒计时用 <c>Hidden</c>（占位不显示）而不是 <c>Collapsed</c>。
/// </para>
/// <para>
/// <b>为什么 3 秒后自己复位</b>：武装态是一个"即将执行破坏性动作"的状态，它不该无限期挂着。
/// 用户点了一下删除又去想别的事，回头看见的还是那句危险确认——两次误点就会真的删掉。
/// 复位是安全默认，不是体验优化。
/// </para>
/// <para>
/// <b>为什么 <see cref="ResetDelay"/> 可注入</b>：真实时长 3 s 让用例变成"跑 3 秒等一条断言"，
/// 那类用例最后一定会被 skip 掉。把时长做成 DP，用例传 90 ms 就能走完"武装 → 递减 → 归零复位"
/// 的完整路径，测的是同一段代码，只是快 33 倍。
/// </para>
/// </remarks>
public class ConfirmPanel : ContentControl
{
    /// <summary>倒计时显示的秒数（3 秒 = SDS 的"3 s 无操作复位"）。</summary>
    private const int CountdownSeconds = 3;

    /// <summary>武装态（只读：由 <see cref="Arm"/> / 计时器写）。</summary>
    private static readonly DependencyPropertyKey IsConfirmingKey = DependencyProperty.RegisterReadOnly(
        nameof(IsConfirming),
        typeof(bool),
        typeof(ConfirmPanel),
        new PropertyMetadata(false));

    /// <summary>剩余秒数（只读：由内部计时器写；复位后为 0）。</summary>
    private static readonly DependencyPropertyKey CountdownKey = DependencyProperty.RegisterReadOnly(
        nameof(Countdown),
        typeof(int),
        typeof(ConfirmPanel),
        new PropertyMetadata(0));

    /// <summary>武装态。</summary>
    public static readonly DependencyProperty IsConfirmingProperty = IsConfirmingKey.DependencyProperty;

    /// <summary>剩余秒数。</summary>
    public static readonly DependencyProperty CountdownProperty = CountdownKey.DependencyProperty;

    /// <summary>后果说明（如"将删除「安静档」"）。</summary>
    public static readonly DependencyProperty DangerTextProperty = DependencyProperty.Register(
        nameof(DangerText),
        typeof(string),
        typeof(ConfirmPanel),
        new PropertyMetadata(string.Empty));

    /// <summary>确认按钮文案（默认"确定"）。</summary>
    public static readonly DependencyProperty ConfirmTextProperty = DependencyProperty.Register(
        nameof(ConfirmText),
        typeof(string),
        typeof(ConfirmPanel),
        new PropertyMetadata("确定"));

    /// <summary>取消按钮文案（默认"取消"）。</summary>
    public static readonly DependencyProperty CancelTextProperty = DependencyProperty.Register(
        nameof(CancelText),
        typeof(string),
        typeof(ConfirmPanel),
        new PropertyMetadata("取消"));

    /// <summary>确认命令（武装后第二次点击才执行）。</summary>
    public static readonly DependencyProperty ConfirmCommandProperty = DependencyProperty.Register(
        nameof(ConfirmCommand),
        typeof(System.Windows.Input.ICommand),
        typeof(ConfirmPanel),
        new PropertyMetadata(null));

    /// <summary>取消命令（点取消 / 复位前执行）。</summary>
    public static readonly DependencyProperty CancelCommandProperty = DependencyProperty.Register(
        nameof(CancelCommand),
        typeof(System.Windows.Input.ICommand),
        typeof(ConfirmPanel),
        new PropertyMetadata(null));

    /// <summary>无操作多久后复位（默认 3 s；用例传更短的值）。</summary>
    public static readonly DependencyProperty ResetDelayProperty = DependencyProperty.Register(
        nameof(ResetDelay),
        typeof(TimeSpan),
        typeof(ConfirmPanel),
        new PropertyMetadata(TimeSpan.FromSeconds(3), null, CoerceResetDelay));

    private readonly DispatcherTimer _timer;

    private Button? _confirmButton;

    private Button? _cancelButton;

    /// <summary>构造：计时器只建不启动（未武装时不占调度器）。</summary>
    public ConfirmPanel()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Background);
        _timer.Tick += OnTick;

        // 卸载必须 Reset，不能只停表：只停表会让 IsConfirming 永久停在 true、倒计时冻结。
        // 宿主换页/被抽屉遮住一次再回来，用户看到的仍是"已武装"，**下一次单击就直接执行
        // 破坏性命令**——这条控件的立身之本是"防两次误点"，静默停在武装态等于把它废掉。
        Unloaded += (_, _) => Reset();
    }

    /// <summary>是否处于武装态。</summary>
    public bool IsConfirming => (bool)GetValue(IsConfirmingProperty);

    /// <summary>剩余秒数（复位后 0）。</summary>
    public int Countdown => (int)GetValue(CountdownProperty);

    /// <summary>后果说明。</summary>
    public string DangerText
    {
        get => (string)GetValue(DangerTextProperty);
        set => SetValue(DangerTextProperty, value);
    }

    /// <summary>确认按钮文案。</summary>
    public string ConfirmText
    {
        get => (string)GetValue(ConfirmTextProperty);
        set => SetValue(ConfirmTextProperty, value);
    }

    /// <summary>取消按钮文案。</summary>
    public string CancelText
    {
        get => (string)GetValue(CancelTextProperty);
        set => SetValue(CancelTextProperty, value);
    }

    /// <summary>确认命令。</summary>
    public System.Windows.Input.ICommand? ConfirmCommand
    {
        get => (System.Windows.Input.ICommand?)GetValue(ConfirmCommandProperty);
        set => SetValue(ConfirmCommandProperty, value);
    }

    /// <summary>取消命令。</summary>
    public System.Windows.Input.ICommand? CancelCommand
    {
        get => (System.Windows.Input.ICommand?)GetValue(CancelCommandProperty);
        set => SetValue(CancelCommandProperty, value);
    }

    /// <summary>复位时长。</summary>
    public TimeSpan ResetDelay
    {
        get => (TimeSpan)GetValue(ResetDelayProperty);
        set => SetValue(ResetDelayProperty, value);
    }

    /// <summary>进入武装态并开始倒计时（重复调用会重新计时）。</summary>
    public void Arm()
    {
        SetValue(IsConfirmingKey, true);
        SetValue(CountdownKey, CountdownSeconds);

        _timer.Stop();
        _timer.Interval = TimeSpan.FromTicks(Math.Max(1, ResetDelay.Ticks / CountdownSeconds));
        _timer.Start();

        // 武装之后把键盘焦点交给「确认」：用户下一步只可能是"确认"或"取消"，
        // 焦点留在原来那个被确认条盖住的按钮上，回车会落到一个已经看不见的控件上。
        // 推到 Input 优先级：Arm 常常发生在可见性刚翻成 Visible 的同一拍里，
        // 那一刻模板部件还没参与布局，直接 Focus() 会被丢掉。
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!IsConfirming || _confirmButton is not { IsEnabled: true } button)
            {
                return;
            }

            button.Focus();
            System.Windows.Input.Keyboard.Focus(button);
        }));
    }

    /// <summary>退出武装态（停表、清零）。</summary>
    public void Reset()
    {
        _timer.Stop();
        SetValue(IsConfirmingKey, false);
        SetValue(CountdownKey, 0);
    }

    /// <inheritdoc />
    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();

        if (_confirmButton is not null)
        {
            _confirmButton.Click -= OnConfirmClick;
        }

        if (_cancelButton is not null)
        {
            _cancelButton.Click -= OnCancelClick;
        }

        _confirmButton = GetTemplateChild("PART_ConfirmButton") as Button;
        _cancelButton = GetTemplateChild("PART_CancelButton") as Button;

        if (_confirmButton is not null)
        {
            _confirmButton.Click += OnConfirmClick;
        }

        if (_cancelButton is not null)
        {
            _cancelButton.Click += OnCancelClick;
        }
    }

    private static object CoerceResetDelay(DependencyObject d, object baseValue)
    {
        var delay = (TimeSpan)baseValue;
        return delay <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : delay;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!IsConfirming)
        {
            _timer.Stop();
            return;
        }

        var remaining = Countdown - 1;
        if (remaining <= 0)
        {
            Reset();
            return;
        }

        SetValue(CountdownKey, remaining);
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (!IsConfirming)
        {
            Arm();
            return;
        }

        Reset();

        if (ConfirmCommand is { } command && command.CanExecute(null))
        {
            command.Execute(null);
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        Reset();

        if (CancelCommand is { } command && command.CanExecute(null))
        {
            command.Execute(null);
        }
    }
}
