using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// 抽屉（UI 2.0 SDS §1.3 / §2.4）：560 宽 + 遮罩、<see cref="IsOpen"/>、<see cref="Title"/>、
/// <see cref="CloseCommand"/>；从右侧滑入 160 ms。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么关着的时候是 <c>Collapsed</c> 而不是透明度 0</b>：0 透明的遮罩依然参与命中
/// （<c>Background</c> 非空就吃点击），一个"看不见但挡着"的层会让整页突然点不动，
/// 而没有任何视觉线索。Collapsed 的元素既不被绘制、也不进命中测试，这是唯一可靠的做法。
/// </para>
/// <para>
/// <b>为什么滑入动画写在模板触发器里</b>：动画只动 <c>TranslateTransform</c>（渲染变换），
/// 不触发布局——抽屉里是一列 121 高的配置行，用 <c>Width</c> 或 <c>Margin</c> 做滑入会让
/// 每次开场都重新 <c>Measure</c> 一列行，2 秒的打开动画里能掉十几帧。
/// </para>
/// <para>
/// <b>为什么关闭按钮与遮罩都在 code-behind 里接</b>：模板在 <c>Themes/Controls.xaml</c>（资源字典没有
/// code-behind），<c>Command</c> 只能表达"点按钮做什么"，表达不了"点遮罩也算关闭"。两者都走
/// <see cref="IsOpen"/> 这一个入口，宿主的 <see cref="CloseCommand"/> 只负责"关掉之后要做的事"
/// （比如丢弃草稿），不负责开关状态，避免出现"命令改了状态但动画没走"的半截状态。
/// Esc 键同理（构造函数里挂 PreviewKeyDown），三个入口的后果必须完全一致。
/// </para>
/// </remarks>
public class Drawer : ContentControl
{
    /// <summary>是否打开（默认关闭）。</summary>
    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(
        nameof(IsOpen),
        typeof(bool),
        typeof(Drawer),
        new PropertyMetadata(false, OnIsOpenChanged));

    /// <summary>标题（<c>Text.Subtitle</c>）。</summary>
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title),
        typeof(string),
        typeof(Drawer),
        new PropertyMetadata(string.Empty));

    /// <summary>关闭命令（在 <see cref="IsOpen"/> 变 false <b>之后</b>执行）。</summary>
    public static readonly DependencyProperty CloseCommandProperty = DependencyProperty.Register(
        nameof(CloseCommand),
        typeof(ICommand),
        typeof(Drawer),
        new PropertyMetadata(null));

    /// <summary>
    /// 打开时被选中的焦点落点（用例的断言点，N14）。
    /// </summary>
    /// <remarks>
    /// <b>为什么暴露"挑了谁"而不是"焦点真的在哪"</b>：离屏用例没有 <c>PresentationSource</c>，
    /// <see cref="Keyboard.Focus(IInputElement)"/> 在那种树上恒返回 null。而缺陷本身是"抽屉打开了却
    /// 没把焦点收进来"，判定点正是"挑中的元素是不是抽屉内部的第一个可聚焦子元素"。
    /// </remarks>
    internal Control? FocusTarget { get; private set; }

    private FrameworkElement? _scrim;

    private Button? _closeButton;

    // 打开前持有焦点的元素：关闭时还给它，否则焦点会留在已 Collapsed 的抽屉里，
    // 键盘（含 Esc / Tab）在那一刻没有任何落点。
    private IInputElement? _focusBeforeOpen;

    /// <summary>构造。</summary>
    public Drawer()
    {
        Focusable = false;

        // Esc = 关闭（§3：遮罩/关闭按钮/Esc 三个入口同一后果）。
        // 用 PreviewKeyDown 而不是 KeyDown：抽屉内容里若有控件把 KeyDown 标成 Handled
        // （列表/输入框都会），KeyDown 就永远到不了这里，而 Esc 在浮层上是"无条件的退出"。
        PreviewKeyDown += OnPreviewKeyDown;
    }

    /// <summary>是否打开。</summary>
    public bool IsOpen
    {
        get => (bool)GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    /// <summary>标题。</summary>
    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    /// <summary>关闭命令。</summary>
    public ICommand? CloseCommand
    {
        get => (ICommand?)GetValue(CloseCommandProperty);
        set => SetValue(CloseCommandProperty, value);
    }

    /// <inheritdoc />
    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();

        if (_scrim is not null)
        {
            _scrim.MouseLeftButtonDown -= OnScrimMouseDown;
        }

        if (_closeButton is not null)
        {
            _closeButton.Click -= OnCloseClick;
        }

        _scrim = GetTemplateChild("PART_Scrim") as FrameworkElement;
        _closeButton = GetTemplateChild("PART_CloseButton") as Button;

        if (_scrim is not null)
        {
            _scrim.MouseLeftButtonDown += OnScrimMouseDown;
        }

        if (_closeButton is not null)
        {
            _closeButton.Click += OnCloseClick;
        }
    }

    private void OnScrimMouseDown(object sender, MouseButtonEventArgs e)
    {
        Close();
        e.Handled = true;
    }

    /// <summary>Esc：只在打开时响应（关着的抽屉不该吃掉页面的 Esc）。</summary>
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!IsOpen || e.Key != Key.Escape)
        {
            return;
        }

        Close();
        e.Handled = true;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void Close()
    {
        IsOpen = false;

        if (CloseCommand is { } command && command.CanExecute(null))
        {
            command.Execute(null);
        }
    }

    private static void OnIsOpenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((Drawer)d).SyncFocusWithOpenState((bool)e.NewValue);

    /// <summary>
    /// 打开 → 把焦点收进抽屉；关闭 → 还给打开它的那个控件（N14）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么必须收焦点</b>：Esc 由本控件的 <see cref="OnPreviewKeyDown"/> 处理，而按键只会沿
    /// <b>焦点元素</b>所在的树往上传。焦点留在背后的按钮上时，抽屉根本收不到 Esc——用户唯一的
    /// 退出手段只剩点遮罩；同时背后的按钮仍可被 Space/Enter 再次触发，等于"打开了还能再点开一次"。
    /// </para>
    /// <para>
    /// <b>为什么用 <see cref="DispatcherPriority.Input"/></b>：切换 <c>IsOpen</c> 会改模板触发器的
    /// <c>Visibility</c>，元素此刻还没完成布局；立刻 <c>Focus()</c> 会落在尚未 <c>Measure</c> 的
    /// 元素上而不是被拒绝，随后布局一跑焦点又丢了。Input 优先级排在布局之后、输入处理之前。
    /// </para>
    /// <para>
    /// <b>为什么关闭时不清这个值</b>：归还焦点排在 <see cref="DispatcherPriority.Input"/>，
    /// 关闭后马上再打开时它可能还没跑，那一次打开看到的 <see cref="Keyboard.FocusedElement"/>
    /// 仍是抽屉内部控件（见 <see cref="RememberFocusSource"/>）。清掉就再也找不回真正的外部来处，
    /// 第二次关闭只能把焦点留在已 Collapsed 的抽屉里。留着的代价只是"来处可能已经不在了"，
    /// 而那一步由下面的可见性判断兜住。
    /// </para>
    /// </remarks>
    private void SyncFocusWithOpenState(bool open)
    {
        if (open)
        {
            RememberFocusSource(Keyboard.FocusedElement);
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(FocusFirstInside));
            return;
        }

        var previous = _focusBeforeOpen;
        if (previous is not null)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (previous is UIElement element && !IsEffectivelyVisible(element))
                {
                    // 触发控件已经不在屏幕上（切页/收起）：硬把焦点塞回去只会得到"焦点在空气里"。
                    return;
                }

                Keyboard.Focus(previous);
            }));
        }
    }

    /// <summary>打开前持有焦点的元素（用例的断言点）。</summary>
    internal IInputElement? FocusReturnTarget => _focusBeforeOpen;

    /// <summary>
    /// 记下"关闭时把焦点还给谁"；焦点已经在抽屉内部时保留原值。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么内部焦点不算来处</b>：关闭 → 再打开若抢在"归还焦点"的那一拍之前（同一拍两次点击、
    /// 键盘连按），此刻的 <see cref="Keyboard.FocusedElement"/> 还是抽屉内部的控件。把它记成来处，
    /// 下一次关闭就会把焦点还给一个马上 <c>Collapsed</c> 的元素——<c>IsEffectivelyVisible</c> 判掉后
    /// 直接放弃，键盘从此没有落点，用户以为"关掉之后键盘坏了"。保留上一次真正的外部来处才还得出焦点。
    /// </para>
    /// <para>
    /// <c>internal</c> 而不是 <c>private</c>：离屏用例树没有 <c>PresentationSource</c>，
    /// <c>Keyboard.Focus</c> 定不上焦点，用例只能把"此刻焦点在哪"直接喂进来——与
    /// <see cref="FocusTarget"/> 同一理由，测的是这条判断本身。
    /// </para>
    /// </remarks>
    /// <param name="focused">此刻的键盘焦点（可为 null）。</param>
    internal void RememberFocusSource(IInputElement? focused)
    {
        // 没有焦点就没有"来处"这条新信息，别拿空值覆盖上一次的答案：归还时还得靠它。
        if (focused is null)
        {
            return;
        }

        if (focused is Visual visual && IsAncestorOf(visual))
        {
            return;
        }

        _focusBeforeOpen = focused;
    }

    private void FocusFirstInside()
    {
        if (!IsOpen)
        {
            return;
        }

        var target = FindFirstFocusable(this);
        FocusTarget = target;
        target?.Focus();
    }

    /// <summary>深度优先找第一个可聚焦且真正可见的后代（模板内部件也算）。</summary>
    /// <remarks>
    /// 判据要包含"可见"与"可用"：抽屉里的按钮可能是只读/折叠态，聚焦一个禁用的控件什么也不会发生，
    /// 焦点仍然留在背后——正是这条修复要消除的形态。
    /// </remarks>
    private static Control? FindFirstFocusable(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is Control { Focusable: true, IsEnabled: true } control && IsEffectivelyVisible(control))
            {
                return control;
            }

            if (FindFirstFocusable(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    /// <summary>沿可视父链判"真的看得见"。</summary>
    /// <remarks>
    /// 不用 <see cref="UIElement.IsVisible"/>：它的定义要求挂在有 PresentationSource 的树上，
    /// 离屏用例里恒为 false，用它会让这条逻辑在用例中永远挑不到任何元素（也就永远测不出回归）。
    /// </remarks>
    private static bool IsEffectivelyVisible(DependencyObject element)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is UIElement { Visibility: not Visibility.Visible })
            {
                return false;
            }
        }

        return true;
    }
}
