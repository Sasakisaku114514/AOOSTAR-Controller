using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// 自绘数字键盘（UI 2.0 SDS §1.4）：4×121 网格、520×640 面板、宿主传入范围/小数位/单位。
/// </summary>
/// <remarks>
/// <para>
/// <b>承担什么、不承担什么</b>：本控件只做"绑定 + 视觉"。字符过滤与范围钳制在
/// <see cref="NumericPadRules"/>，自避让与滚动量在 <see cref="NumericPadGeometry"/>——
/// 那两块要能被 395 的无窗口用例逐条判死，而这里只负责把它们的结果落到 <see cref="Canvas"/> 与
/// <see cref="Border.BorderBrush"/> 上。
/// </para>
/// <para>
/// <b>承载方式是与探针同一棵页面子树，不是 Popup</b>（Popup 的理由与实测数据见 XAML 顶部注释）：
/// FullscreenShell 会周期性对宿主窗口重压 <c>HWND_TOPMOST</c>，而 Popup 的子 HWND 是非 Topmost
/// 的 owned window，重压后整块键盘会落到窗口之下。放回页面子树后键盘是页面内容的一部分，
/// 层级由 <c>Panel.ZIndex</c> 与声明顺序决定，不受 Topmost 重压影响；
/// 同时它和探针共用同一套坐标（<see cref="Place"/> 里的 <c>TransformToVisual</c> 要求这一点）。
/// </para>
/// <para>
/// <b>模态性</b>：打开时铺满窗口的透明层吃掉点击（点面板外 = 取消），焦点交给面板自身
/// （<see cref="UIElement.Focusable"/>），Tab 在面板内循环（Esc/Enter 见 <see cref="OnPreviewKeyDown"/>）。
/// 关闭时焦点回 <see cref="Target"/>；对 <c>PageScroll</c> 的 offset <b>只在打开那一次</b>动
/// （把输入框滚进视口），关闭不动 —— 否则"打开又取消"会把页面滚走半屏。
/// </para>
/// <para>
/// <b>为什么不启用系统触摸键盘</b>：键盘打开期间焦点在面板上，<c>Target</c> 同时被
/// <see cref="InputMethod.SetIsInputMethodEnabled"/> 关掉输入法；关闭时恢复原值。
/// 输入框在键盘打开期间不会被触摸命中，因此 TabTip 不会被系统拉起。
/// </para>
/// </remarks>
public partial class NumericPad : UserControl
{
    /// <summary>面板宽（SDS §1.4）：4×121 + 3×4 间隙 + 左右各 12 内边距。</summary>
    public const double PanelWidth = 520;

    /// <summary>面板高（SDS §1.4）：显示区 108 + 12 + 4×121 + 3×4 间隙 + 上下各 12 内边距。</summary>
    public const double PanelHeight = 640;

    /// <summary>键间缝（DIP）：4 是"121 网格塞进 496 可用宽"的唯一解（496 − 4×121 = 12 = 3×4）。</summary>
    public const double KeyGap = 4;

    /// <summary>「确定」跨两列后的宽度：121 + 4 + 121 = 246。XAML 不能做算式，只能从这里取。</summary>
    public const double ConfirmKeyWidth = (Themes.TouchMetrics.HitSize * 2) + KeyGap;

    /// <summary>正在编辑的原始数字串（不含单位）。</summary>
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text),
        typeof(string),
        typeof(NumericPad),
        new FrameworkPropertyMetadata(
            string.Empty,
            FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnInputChanged));

    /// <summary>允许的最小值。</summary>
    public static readonly DependencyProperty MinProperty = DependencyProperty.Register(
        nameof(Min),
        typeof(double),
        typeof(NumericPad),
        new PropertyMetadata(0d, OnInputChanged));

    /// <summary>允许的最大值。</summary>
    public static readonly DependencyProperty MaxProperty = DependencyProperty.Register(
        nameof(Max),
        typeof(double),
        typeof(NumericPad),
        new PropertyMetadata(100d, OnInputChanged));

    /// <summary>小数位上限（0 = 只收整数）。</summary>
    public static readonly DependencyProperty DecimalsProperty = DependencyProperty.Register(
        nameof(Decimals),
        typeof(int),
        typeof(NumericPad),
        new PropertyMetadata(0, OnInputChanged));

    /// <summary>单位后缀（如 <c>" W"</c>）：只影响显示与提交给宿主的文本，不参与校验。</summary>
    public static readonly DependencyProperty SuffixProperty = DependencyProperty.Register(
        nameof(Suffix),
        typeof(string),
        typeof(NumericPad),
        new PropertyMetadata(string.Empty, OnInputChanged));

    /// <summary>是否处于非法态（红框）。只读：由 Text/Min/Max/Decimals 推导，宿主不能直接写。</summary>
    public static readonly DependencyPropertyKey IsInvalidPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsInvalid),
        typeof(bool),
        typeof(NumericPad),
        new PropertyMetadata(false));

    /// <summary>是否处于非法态（红框）。</summary>
    public static readonly DependencyProperty IsInvalidProperty = IsInvalidPropertyKey.DependencyProperty;

    /// <summary>是否打开（打开即铺满窗口并显示面板）。</summary>
    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(
        nameof(IsOpen),
        typeof(bool),
        typeof(NumericPad),
        new PropertyMetadata(false, OnIsOpenChanged));

    /// <summary>滚动动画的载体：<c>ScrollViewer.ScrollToVerticalOffset</c> 不是依赖属性，没法直接动画。</summary>
    private static readonly DependencyProperty ScrollOffsetProperty = DependencyProperty.Register(
        "ScrollOffset",
        typeof(double),
        typeof(NumericPad),
        new PropertyMetadata(0d, OnScrollOffsetChanged));

    private ScrollViewer? _targetScroll;
    private bool _restoreInputMethod = true;

    /// <summary>打开前 <c>Target</c> 是否只读（关闭时原样恢复）。</summary>
    private bool _restoreReadOnly;

    /// <summary>滚动动画的基点（<see cref="ScrollOffsetProperty"/> 在动画期间的非动画值）。</summary>
    private double _scrollBase;

    /// <summary>构造：装 XAML、关掉本控件的输入法（自绘键盘取代系统键盘）。</summary>
    public NumericPad()
    {
        InitializeComponent();
        InputMethod.SetIsInputMethodEnabled(this, false);
        SizeChanged += OnSizeChanged;
    }

    /// <summary>确定时触发，参数是<b>钳制并格式化后</b>的文本（不含单位）。</summary>
    public event EventHandler<string>? Confirmed;

    /// <summary>取消时触发（面板外点击、取消键、Esc 都走这里）。</summary>
    public event EventHandler? Cancelled;

    /// <summary>打开键盘的输入框（关闭后焦点回到它）。</summary>
    public TextBox? Target { get; private set; }

    /// <summary>最近一次自避让命中的分支（诊断与用例断言用；未打开时为 <c>null</c>）。</summary>
    public PadPlacement? LastPlacement { get; private set; }

    /// <summary>正在编辑的原始数字串（不含单位）。</summary>
    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>允许的最小值。</summary>
    public double Min
    {
        get => (double)GetValue(MinProperty);
        set => SetValue(MinProperty, value);
    }

    /// <summary>允许的最大值。</summary>
    public double Max
    {
        get => (double)GetValue(MaxProperty);
        set => SetValue(MaxProperty, value);
    }

    /// <summary>小数位上限。</summary>
    public int Decimals
    {
        get => (int)GetValue(DecimalsProperty);
        set => SetValue(DecimalsProperty, value);
    }

    /// <summary>单位后缀。</summary>
    public string Suffix
    {
        get => (string)GetValue(SuffixProperty);
        set => SetValue(SuffixProperty, value);
    }

    /// <summary>是否处于非法态（红框 + 确定禁用按 SDS 语义分别判定，见 <see cref="RefreshValidation"/>）。</summary>
    public bool IsInvalid => (bool)GetValue(IsInvalidProperty);

    /// <summary>是否打开。</summary>
    public bool IsOpen
    {
        get => (bool)GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    /// <summary>打开键盘并把它贴到 <paramref name="target"/> 旁。</summary>
    /// <param name="target">触发键盘的输入框；关闭后焦点回到它。</param>
    /// <param name="pageScroll">页面的滚动宿主；给了才做"滚到输入框"这一步。</param>
    public void Open(TextBox target, ScrollViewer? pageScroll = null)
    {
        ArgumentNullException.ThrowIfNull(target);

        // 已经打开时先把上一轮收干净（N30）：`IsOpen = true` 对已为 true 的依赖属性是空操作，
        // 于是下面那两行"记下原状态再改成只读"读到的是**上一轮改过的**只读值。
        // 关闭时把只读恢复成 true → 输入框永久锁死，用户看到的是"键盘关了却打不了字"。
        //
        // 必须走 DP 复位（`IsOpen = false`，与 `Close()` 同一条路径）而不是直接
        // `ApplyOpenState(false)`：后者只改 Visibility/IsHitTestVisible，DP 仍是 true，
        // 下面那行 `IsOpen = true` 便不触发 `OnIsOpenChanged` → 面板停在 Collapsed
        // （`Place()` 因 ActualWidth<=0 早退、面板不接收点击）也再没人把它救回来，
        // 二次打开后键盘对用户永久消失。依赖属性只在**值变化**时回调，这就是必须先把值改回去的原因。
        if (IsOpen)
        {
            IsOpen = false;
        }

        Target = target;
        _targetScroll = pageScroll;

        // 输入框里可能已经带单位（上次提交写进去的），重开时先剥掉，否则会被当成 5 个非法字符。
        Text = NumericPadRules.StripSuffix(target.Text, Suffix);

        // **本控件不支持负数**（键位只有数字与小数点，没有负号键）：宿主若传进一个负值，
        // 用户按任意数字键都会把负号吞掉、把符号静默翻正（-3 → 35）。宁可在打开时钳到
        // Min 并留诊断，也不要让用户拿着一个"看起来能编辑"的负数去按键盘。
        // 真需要负数时再加负号键，别在这里悄悄改语义。
        if (NumericPadRules.TryRead(Text, out var seed) && seed < 0)
        {
            var clampedSeed = Math.Max(0, Min);
            System.Diagnostics.Debug.WriteLine(
                "NumericPad: 输入值 " + seed.ToString("0.###", CultureInfo.InvariantCulture) // i18n:ignore 仅 Debug 诊断，不进界面
                + " 为负，本控件不支持负数，已钳到 " + clampedSeed.ToString("0.###", CultureInfo.InvariantCulture)); // i18n:ignore 同上
            Text = clampedSeed.ToString(CultureInfo.InvariantCulture);
        }

        // 两件事要分开看：
        // ① InputMethod.IsInputMethodEnabled=false 只关 IME（中文输入法），**不阻止** TSF 拉起
        //    触摸键盘（TabTip）——上一版注释说"因此 TabTip 不会被系统拉起"是没有依据的断言。
        // ② 真正的开关是"文本框是否可编辑"：TabTip 只在可编辑文本控件获得焦点时弹出。
        //    因此打开期间把 Target 置为只读（焦点也交给 pad），关闭时恢复。
        //    这条不碰系统 IME/TSF 设置、不改注册表，符合 SDS §0"不碰 IME"的边界。
        _restoreInputMethod = InputMethod.GetIsInputMethodEnabled(target);
        _restoreReadOnly = target.IsReadOnly;
        InputMethod.SetIsInputMethodEnabled(target, false);
        target.IsReadOnly = true;

        IsOpen = true;
        UpdateLayout();          // 先拿到真实尺寸，否则 Arrange 只能拿到 0 尺寸走兜底分支

        if (pageScroll is not null)
        {
            ScrollToTarget(target, pageScroll);
        }

        Place();
        FocusPanel();
    }

    /// <summary>提交：结果已钳制过（SDS §1.4「确定时再钳制一次」）。</summary>
    public void Commit()
    {
        if (!NumericPadRules.IsAcceptable(Text))
        {
            return;
        }

        var clamped = NumericPadRules.Clamp(Text, Min, Max, Decimals);
        Text = clamped;
        if (Target is { } target)
        {
            target.Text = NumericPadRules.Compose(clamped, Suffix);
        }

        Confirmed?.Invoke(this, clamped);
        Close();
    }

    /// <summary>取消：不改输入框、不滚动。</summary>
    public void Cancel()
    {
        Cancelled?.Invoke(this, EventArgs.Empty);
        Close();
    }

    /// <inheritdoc />
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (!IsOpen)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Enter:
                Commit();
                e.Handled = true;
                break;

            case Key.Escape:
                Cancel();
                e.Handled = true;
                break;

            case Key.Back:
                Backspace();
                e.Handled = true;
                break;

            case Key.Decimal:
            case Key.OemPeriod:
                Append(".");
                e.Handled = true;
                break;

            default:
                // 数字主键盘与小键盘都接受：NumPad0–NumPad9 的枚举值不连续，按区间判。
                var key = e.Key is >= Key.D0 and <= Key.D9
                    ? (char)('0' + (e.Key - Key.D0))
                    : e.Key is >= Key.NumPad0 and <= Key.NumPad9
                        ? (char)('0' + (e.Key - Key.NumPad0))
                        : '\0';
                if (key != '\0')
                {
                    Append(key.ToString());
                    e.Handled = true;
                }

                break;
        }
    }

    private static void OnIsOpenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((NumericPad)d).ApplyOpenState((bool)e.NewValue);

    private static void OnInputChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((NumericPad)d).RefreshValidation();

    private static void OnScrollOffsetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var pad = (NumericPad)d;
        pad._targetScroll?.ScrollToVerticalOffset((double)e.NewValue);

        // 滚动过程中输入框在屏幕上移动，面板必须跟着走；否则 160 ms 里会看到面板先贴旧位置再"跳"过去。
        if (pad.IsOpen)
        {
            pad.Place();
        }
    }

    private void ApplyOpenState(bool open)
    {
        // 先切可见性：Collapsed 的元素不参与布局，ActualWidth 会是 0，Arrange 只能走兜底分支。
        Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        IsHitTestVisible = open;

        if (open)
        {
            LastPlacement = null;
            RefreshValidation();
            return;
        }

        LastPlacement = null;

        // 关闭复位：焦点回输入框、恢复输入法开关；**不**回滚 PageScroll 的 offset。
        if (Target is { } target)
        {
            // 先恢复可编辑再给焦点：反过来的话 TabTip 会在只读状态被拉起又立刻收起，闪一下。
            target.IsReadOnly = _restoreReadOnly;
            InputMethod.SetIsInputMethodEnabled(target, _restoreInputMethod);
            Keyboard.Focus(target);
        }
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsOpen)
        {
            Place();
        }
    }

    private void Place()
    {
        if (!IsOpen)
        {
            return;
        }

        if (Target is not { } target)
        {
            // IsOpen 是可设的公开 DP，宿主在 XAML 里直接置 true 时 Target 还是 null：
            // 此时面板会停在 Canvas(0,0)、不夺焦点、关闭也不恢复输入法。静默错位最难查，
            // 这里留一条 Debug 诊断（Release 下是 no-op）。
            System.Diagnostics.Debug.WriteLine("NumericPad: IsOpen=true 但 Target 未设，面板不落位"); // i18n:ignore 仅 Debug 诊断，不进界面
            return;
        }

        if (ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        Rect anchor;
        try
        {
            // 用 TransformToVisual 而不是 TransformToAncestor：后者要求**本控件是输入框的祖先**，
            // 而键盘与探针永远是兄弟（键盘是浮层、探针是被编辑的那一格）。B2 之前的实现用的
            // 正是 TransformToAncestor，于是每次都抛 InvalidOperationException、被下面的 catch
            // 吞掉，面板永远停在 (0,0)。
            // TransformToVisual 只要求两者在**同一棵可视树**里，返回的仍然是"输入框 → 本控件"的变换，
            // 自避让的坐标系约定不变。
            anchor = target.TransformToVisual(this).TransformBounds(new Rect(target.RenderSize));
        }
        catch (InvalidOperationException)
        {
            // 输入框与本控件不在同一棵可视树（宿主把键盘放到了别的子树）：本次不落位，
            // 不抛异常——宿主接错位置的表现是"键盘出现在左上角"，比启动即崩好排查。
            // 这条诊断必须留着（审核 #17）：接错时界面上只剩一个位置不对的键盘，除此之外没有任何信号。
            System.Diagnostics.Debug.WriteLine("NumericPad: 输入框与键盘不在同一棵可视树（应放同一页面子树）"); // i18n:ignore 仅 Debug 诊断，不进界面
            return;
        }

        var geometry = NumericPadGeometry.Arrange(
            anchor,
            PanelWidth,
            PanelHeight,
            new Rect(0, 0, ActualWidth, ActualHeight));

        Canvas.SetLeft(Panel, geometry.Left);
        Canvas.SetTop(Panel, geometry.Top);
        LastPlacement = geometry.Placement;
    }

    private void ScrollToTarget(TextBox target, ScrollViewer scroll)
    {
        double topInContent;
        try
        {
            topInContent = target.TransformToAncestor(scroll).Transform(new Point(0, 0)).Y + scroll.VerticalOffset;
        }
        catch (InvalidOperationException)
        {
            return;
        }

        var to = NumericPadGeometry.ScrollOffsetFor(
            scroll.VerticalOffset,
            topInContent,
            target.ActualHeight,
            scroll.ViewportHeight,
            scroll.ScrollableHeight);

        if (Math.Abs(to - scroll.VerticalOffset) < 0.5)
        {
            return;   // 已完整可见：一次都不动，满足"关闭不改 offset"
        }

        // ScrollToVerticalOffset 不是 DP，无法直接动画：把滚动量挂在私有 DP 上，用它的
        // 属性变化回调去驱动滚动。
        //
        // 顺序很重要：**先记 from，再动 DP**。上一版是先 SetValue(to)（回调里已经滚到终点，
        // scroll.VerticalOffset 当场变成 to）再 new DoubleAnimation(scroll.VerticalOffset, to)
        // —— from 与 to 相等，动画是 to→to 的死循环壳，实际表现是瞬跳。
        var from = scroll.VerticalOffset;

        // 抛物线基点设成起点，动画从起点走到终点；Completed 里清动画并把基值落到终点，
        // 否则 FillBehavior.Stop 会让 DP 弹回起点、回调把页面再滚回去一次。
        _scrollBase = from;
        SetValue(ScrollOffsetProperty, from);
        var animation = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(160))
        {
            FillBehavior = FillBehavior.HoldEnd,
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        animation.Completed += (_, _) =>
        {
            BeginAnimation(ScrollOffsetProperty, null);
            SetValue(ScrollOffsetProperty, to);
        };
        BeginAnimation(ScrollOffsetProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private void FocusPanel() =>
        // 布局完成前 Focus() 会被丢弃（Parent 还没接上），排到输入优先级之后再做一次。
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (IsOpen)
            {
                Panel.Focus();
                Keyboard.Focus(Panel);
            }
        }));

    private void RefreshValidation()
    {
        if (ValueText is null)
        {
            return;   // InitializeComponent 之前被 DP 回调进来（XAML 里设初值）
        }

        ValueText.Text = Text ?? string.Empty;
        UnitText.Text = Suffix?.Trim() ?? string.Empty;

        var text = Text ?? string.Empty;

        // 红框的条件比"确定可用"更严：空串还没开始输入，标红会像报错；
        // 越界则标红但仍允许确定（确定时钳制，SDS §1.4）。
        var invalid = text.Length > 0
            && (!NumericPadRules.IsAcceptable(text) || !NumericPadRules.IsInRange(text, Min, Max));
        SetValue(IsInvalidPropertyKey, invalid);

        DisplayFrame.SetResourceReference(Border.BorderBrushProperty, invalid ? "Brush.Danger" : "Brush.Border");
        KeyConfirm.IsEnabled = NumericPadRules.IsAcceptable(text);
    }

    private void Append(string key) => Text = NumericPadRules.Filter((Text ?? string.Empty) + key, Decimals);

    private void Backspace() => Text = (Text ?? string.Empty) is { Length: > 0 } text ? text[..^1] : string.Empty;

    private void Close() => IsOpen = false;

    private void OnDigitClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string key })
        {
            Append(key);
        }
    }

    private void OnBackspaceClick(object sender, RoutedEventArgs e) => Backspace();

    private void OnClearClick(object sender, RoutedEventArgs e) => Text = string.Empty;

    private void OnCancelClick(object sender, RoutedEventArgs e) => Cancel();

    private void OnConfirmClick(object sender, RoutedEventArgs e) => Commit();

    private void OnBackdropMouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        Cancel();
    }

    private void OnBackdropTouchDown(object sender, TouchEventArgs e)
    {
        e.Handled = true;
        Cancel();
    }
}
