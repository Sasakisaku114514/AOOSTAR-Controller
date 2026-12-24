using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using AOOSTAR.UI.ViewModels;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// 风扇曲线编辑器（UI 2.0 SDS §1.3 / U-38）：点按选中、拖动改占空比、± 微调。
/// </summary>
/// <remarks>
/// <para>
/// <b>本控件不认识视图模型</b>：<c>Points</c> 是只读快照，宿主通过 <see cref="SetPoints"/> 灌入，
/// 控件改值时只发 <see cref="PointMoved"/> / <see cref="PointsChanged"/> / <see cref="PointActivated"/>，
/// <b>不</b>碰 <c>FanControlViewModel</c>。B2 接页面时双向同步写在 <c>FanPage</c> 的 code-behind：
/// 占空比的合法域（单调、斜率、硬件窗口）只有视图模型知道，控件若自己写回去就会出现第二套规则。
/// </para>
/// <para>
/// <b>为什么用 <see cref="Polyline"/> 重建而不是 <c>OnRender</c></b>：曲线页是"用户操作时重画"，
/// 不是 30 fps 刷新（那是 TrendChart 的约束）。一次拖动最多几十次重建，可视树里十几个元素
/// 的开销可以忽略；换 OnRender 要自己实现命中与选中视觉，反而更容易错。
/// </para>
/// <para>
/// <b>颜色全部走令牌</b>：每个形状 <c>SetResourceReference</c> 到 Brush.*，不写色值字面量
/// （T3 门禁用 grep 守着 XAML，但代码里写 Color.FromRgb 同样是在绕过令牌，这里也不做）。
/// </para>
/// </remarks>
public partial class DutyCurveEditor : UserControl
{
    /// <summary>按下后位移超过这个 DIP 才开始改值（防止"想选中"变成"顺手改了一格"）。</summary>
    internal const double DragStartThresholdDips = 8.0;

    /// <summary>
    /// "再抓"半径：已经选中一个点后，下一次按下离它多远仍算抓住它（DIP）。
    /// </summary>
    /// <remarks>
    /// <b>为什么不回落到 <see cref="DutyCurveMath.TouchHitRadius"/></b>（2026-11-13 用户反馈
    /// "选中之后会自动脱选，然后就拖不动"）：点一下选中之后，用户再把手指放到圆点上准备拖，
    /// 落点偏出 26 DIP 是常态（圆点视觉只有 20 DIP 左右）。旧逻辑在"没命中"时把
    /// <c>SelectedPointIndex</c> 写 −1——选中的点被自己按没了，也没有可拖对象，
    /// 手感就是"一按就脱选、怎么拖都不动"。这里给已选中的点一个更大的吸附半径，
    /// 同时**没命中时不再清选中**（清选中只发生在用户点到另一个点或离开编辑器时）。
    /// </remarks>
    internal const double SelectedRegrabRadius = 56;

    /// <summary>点数值标签的宽（DIP）：固定宽 + 文本居中，标签才能按"点坐标 ± 半宽"落位。</summary>
    /// <remarks>
    /// 不按文字实测宽度排版：标签在每次拖动都会重画（Rebuild），逐帧 <c>FormattedText</c> 测量
    /// 等于给"拖一个点"额外加一次字体排版。占空比最多三位数字（100），96 DIP 在 28 号下绰绰有余。
    /// </remarks>
    internal const double LabelWidth = 96;

    /// <summary>点数值标签的命中高度（DIP）：28 号字一行约 34，留到 40 给手指。</summary>
    internal const double LabelHeight = 40;

    /// <summary>未选中点的数值字号（比 Caption 的 24 大一档：5 寸屏侧看要读得出来）。</summary>
    internal const double LabelFontSize = 28;

    /// <summary>选中点的数值字号（与 Text.Label 的 32 同号：选中的那个点必须一眼找得到）。</summary>
    internal const double SelectedLabelFontSize = 32;

    /// <summary>
    /// 点数值标签的字体（N28：每个标签共用同一个 <see cref="FontFamily"/> 实例）。
    /// </summary>
    /// <remarks>
    /// <b>为什么不写在 <c>TextBlock</c> 初始化器里</b>：标签在每次拖动都会整批重画，
    /// 每帧给 5–10 个标签各 <c>new FontFamily(...)</c> 是白造的垃圾（字体族对象内部带字典，
    /// 不便宜）。<see cref="FontFamily"/> 不可变，静态共享没有并发问题。
    /// </remarks>
    internal static readonly FontFamily LabelFont = new("Microsoft YaHei UI");

    /// <summary>选中点索引（-1 = 无选中）；双向，B2 直接绑到 VM。</summary>
    public static readonly DependencyProperty SelectedPointIndexProperty = DependencyProperty.Register(
        nameof(SelectedPointIndex),
        typeof(int),
        typeof(DutyCurveEditor),
        new FrameworkPropertyMetadata(
            -1,
            FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnSelectedPointIndexChanged));

    private readonly List<DutyPoint> _points = [];
    private readonly ReadOnlyCollection<DutyPoint> _snapshot;

    /// <summary>
    /// 每个点数值标签的命中矩形，<b>下标与 <see cref="_points"/> 严格对齐</b>
    /// （域外点没有标签，占位 <see cref="Rect.Empty"/>）。点按命中按下标取点。
    /// </summary>
    private readonly List<Rect> _labelRects = [];

    /// <summary>标签矩形中心（下标同上，"离中心最近"判定用）。</summary>
    private readonly List<Point> _labelCenters = [];

    private int _dragIndex = -1;

    /// <summary>本次按下命中的点（-1 = 没命中）；抬起时据此判断"这是一次点按还是一次拖动"。</summary>
    private int _pressIndex = -1;

    /// <summary>按下<b>之前</b>的选中索引：只有"点已选中的那个点"才算精确输入手势。</summary>
    private int _selectionAtPress = -1;

    /// <summary>按下点（<see cref="DragStartThresholdDips"/> 的参考原点）。</summary>
    private Point _pressOrigin;

    /// <summary>按下那一刻被拖点的占空比（相对拖动的基准，见 <see cref="DragTo"/>）。</summary>
    private double _pressDuty;

    /// <summary>按下那一刻被拖点的温度（横向相对拖动的基准，见 <see cref="DragTo"/>）。</summary>
    private double _pressTemp;

    /// <summary>位移是否已越过 <see cref="DragStartThresholdDips"/>（越过前只选中、不改值）。</summary>
    private bool _dragArmed;

    private bool _dragChanged;

    /// <summary>构造：装 XAML、建只读快照、先画一遍网格（空曲线也要看得见坐标系）。</summary>
    public DutyCurveEditor()
    {
        InitializeComponent();
        _snapshot = _points.AsReadOnly();
        Rebuild();
    }

    /// <summary>点被拖动/微调后触发（索引 + 新占空比），宿主据此更新自己的点集。</summary>
    public event EventHandler<DutyPointMovedEventArgs>? PointMoved;

    /// <summary>点集发生变化（<see cref="SetPoints"/> 或一次拖动/微调结束）后触发。</summary>
    public event EventHandler? PointsChanged;

    /// <summary>
    /// 点按<b>已经选中</b>的那个点（或它的数值标签）时触发，参数是被点中的索引（§2.3 精确输入入口）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么只在"点已选中的点"时触发</b>：第一次点一个点是在"选它"，第二次点才是"我要输精确值"。
    /// 若第一次点就上报，宿主会立刻弹出数字键盘——而键盘是模态的（遮罩吃掉全窗点击），
    /// 用户连"按住拖动"都做不了。两次点按的分界既保住了拖动，也让"输入"永远是有意的。
    /// </para>
    /// <para>
    /// <b>为什么在抬起时判而不是按下时</b>：按下时还不知道这一下会不会变成拖动；
    /// 用"位移没越过阈值 + 命中索引等于按下时的选中项"两个条件在抬起时一次性裁决。
    /// </para>
    /// </remarks>
    public event EventHandler<int>? PointActivated;

    /// <summary>当前点集的只读快照（拖动过程中会实时反映新值，但外部改不了）。</summary>
    public IReadOnlyList<DutyPoint> Points => _snapshot;

    /// <summary>选中点索引（-1 = 无选中）。</summary>
    public int SelectedPointIndex
    {
        get => (int)GetValue(SelectedPointIndexProperty);
        set => SetValue(SelectedPointIndexProperty, value);
    }

    /// <summary>宿主灌入点集（重建快照；越界选中自动清空）。</summary>
    public void SetPoints(IEnumerable<DutyPoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);

        _points.Clear();
        _points.AddRange(points);

        if (SelectedPointIndex >= _points.Count)
        {
            SetCurrentValue(SelectedPointIndexProperty, _points.Count > 0 ? _points.Count - 1 : -1);
        }

        Rebuild();
        PointsChanged?.Invoke(this, EventArgs.Empty);
    }

    private static void OnSelectedPointIndexChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var editor = (DutyCurveEditor)d;
        editor.Rebuild();
        editor.UpdateButtons();
    }

    private void Rebuild()
    {
        if (CurveCanvas is null)
        {
            return;   // 构造期间 XAML 还没建完
        }

        CurveCanvas.Children.Clear();
        _labelRects.Clear();
        _labelCenters.Clear();
        DrawGrid();
        DrawCurve();
        DrawPoints();
        DrawLabels();
        UpdateButtons();
    }

    private void DrawGrid()
    {
        var plotLeft = DutyCurveMath.PlotPadding;
        var plotTop = DutyCurveMath.PlotPadding;
        var plotRight = DutyCurveMath.CanvasWidth - DutyCurveMath.PlotPadding;
        var plotBottom = DutyCurveMath.CanvasHeight - DutyCurveMath.PlotPadding;

        // 温度每 10 ℃ 一条竖线，占空比每 25 % 一条横线：再密在 5 寸屏上会糊成灰底。
        for (var temp = FanCurveGeometry.MinTempC; temp <= FanCurveGeometry.MaxTempC; temp += 10)
        {
            var x = DutyCurveMath.X(temp);
            AddLine(x, plotTop, x, plotBottom, "Brush.Border", 1, 0.45);
            AddTick(temp.ToString("0", CultureInfo.InvariantCulture), x - 30, DutyCurveMath.CanvasHeight - DutyCurveMath.PlotPadding + 6, 60);
        }

        for (var duty = 0; duty <= 100; duty += 25)
        {
            var y = DutyCurveMath.Y(duty);
            AddLine(plotLeft, y, plotRight, y, "Brush.Border", 1, 0.45);
            AddTick(duty.ToString("0", CultureInfo.InvariantCulture), 0, y - 14, DutyCurveMath.PlotPadding);
        }
    }

    /// <summary>
    /// 画一枚刻度数字（纵轴右对齐贴线、横轴居中）。
    /// </summary>
    /// <remarks>
    /// <b>为什么刻度必须有数字</b>：旧页有、B0-2 的控件漏了——只有网格线时用户无法判断
    /// "这一点是 60 % 还是 75 %"，调曲线只能靠数格子（U-41 原症状）。
    /// 字阶走 <c>Text.Caption</c> 令牌而不是写字号：曲线页的字号已经统一过一轮。
    /// </remarks>
    private void AddTick(string text, double left, double top, double width)
    {
        var tick = new TextBlock
        {
            Text = text,
            Width = width,
            TextAlignment = width > 40 ? TextAlignment.Center : TextAlignment.Right,
            TextWrapping = TextWrapping.NoWrap,
            IsHitTestVisible = false,
        };
        tick.SetResourceReference(FrameworkElement.StyleProperty, "Text.Caption");

        Canvas.SetLeft(tick, left);
        Canvas.SetTop(tick, top);
        CurveCanvas.Children.Add(tick);
    }

    private void DrawCurve()
    {
        if (_points.Count == 0)
        {
            return;
        }

        var polyline = new Polyline
        {
            StrokeThickness = 3,
            StrokeLineJoin = PenLineJoin.Round,
        };
        polyline.SetResourceReference(Shape.StrokeProperty, "Brush.Accent");

        foreach (var point in _points)
        {
            polyline.Points.Add(DutyCurveMath.Project(point));
        }

        CurveCanvas.Children.Add(polyline);
    }

    private void DrawPoints()
    {
        for (var i = 0; i < _points.Count; i++)
        {
            var selected = i == SelectedPointIndex;
            var size = selected ? 44 : 34;
            var center = DutyCurveMath.Project(_points[i]);

            var dot = new Ellipse
            {
                Width = size,
                Height = size,
                StrokeThickness = selected ? 4 : 3,
            };
            dot.SetResourceReference(Shape.FillProperty, selected ? "Brush.Accent" : "Brush.Panel");
            dot.SetResourceReference(Shape.StrokeProperty, selected ? "Brush.TextPrimary" : "Brush.Accent");

            Canvas.SetLeft(dot, center.X - (size / 2));
            Canvas.SetTop(dot, center.Y - (size / 2));
            CurveCanvas.Children.Add(dot);
        }
    }

    /// <summary>点旁的占空比数值（§2.2：标注 28 号、选中 32 号），并把命中矩形记下来供点按判定。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么标签画在 Canvas 里而不是另一层 ItemsControl</b>：标签位置必须与圆点用<b>同一份</b>
    /// <see cref="DutyCurveMath.Project"/> 换算。分两层时两层各有一次绑定求值，拖动过程中会出现
    /// 标签比圆点慢一帧（真机上表现为标签"抖"）。同一层里前后脚算，结构上不可能错开。
    /// </para>
    /// <para>
    /// <b>为什么标签要交替上下错开 20 DIP</b>：曲线上相邻两点可能只差 1 ℃（约 24 DIP 横距），
    /// 而标签宽 96——同高时相邻三四个标签会完全压在一起，用户点哪个都是"蒙"。
    /// 偶数号上移 20 DIP 后，相邻标签在纵向上让开一段，配合下面"离中心最近"的命中判定，
    /// 密集区里也能稳定选到手指真正指着的那个点。
    /// </para>
    /// <para>
    /// <b>为什么颜色跟随选中态</b>：选中点同时放大圆点与提亮数值——两处一起变，用户才知道
    /// "这一格的数字就是刚才点的那个点"。只放大圆点时，标签密集处仍然分不清哪一个在编辑。
    /// </para>
    /// </remarks>
    private void DrawLabels()
    {
        for (var i = 0; i < _points.Count; i++)
        {
            var selected = i == SelectedPointIndex;

            // 域外点（<30 ℃ / >100 ℃）不画标签：X 会被夹到左右边界，和边界上的点重叠成
            // 两个叠在一起的 "30 %"（真机截图里一眼就能看到），而它在可见域外本就拖不到。
            //
            // 但**必须占位**：早先这里直接 continue，_labelRects 就比 _points 短，
            // 之后所有下标整体前移——点第 N 个点会选中第 N-k 个（用户 2026-11-11 报的
            // "点 B 选中 A" 就是这个）。现在两个列表与 _points 等长，按下标即取点。
            if (_points[i].TemperatureC < FanCurveGeometry.MinTempC
                || _points[i].TemperatureC > FanCurveGeometry.MaxTempC)
            {
                _labelRects.Add(Rect.Empty);
                _labelCenters.Add(default);
                continue;
            }

            var center = DutyCurveMath.Project(_points[i]);

            // 默认画在圆点上方 46 DIP（不压点），偶数号再上移 20 DIP 与奇数号错开（见 remarks）。
            // 贴近画布顶端时改画在下方，避免被裁掉半个字。
            // 左边界取 PlotPadding：纵轴刻度数字就画在左侧 40 DIP 的沟槽里，标签从 0 起
            // 会把"25"整个盖住（真机截图上 30 ℃ 那个点的 "30 %" 正好压着它）。
            var left = Math.Clamp(
                center.X - (LabelWidth / 2),
                DutyCurveMath.PlotPadding + 4,
                DutyCurveMath.CanvasWidth - LabelWidth);
            var stagger = (i % 2) == 0 ? 20 : 0;
            var top = center.Y - 46 - stagger;
            if (top < 0)
            {
                top = center.Y + 20;
            }

            var label = new TextBlock
            {
                Text = _points[i].DutyPercent.ToString("0", CultureInfo.InvariantCulture) + " %",
                Width = LabelWidth,
                TextAlignment = TextAlignment.Center,
                FontFamily = LabelFont,
                FontSize = selected ? SelectedLabelFontSize : LabelFontSize,
                IsHitTestVisible = false,
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, selected ? "Brush.TextPrimary" : "Brush.TextSecondary");

            Canvas.SetLeft(label, left);
            Canvas.SetTop(label, top);
            CurveCanvas.Children.Add(label);

            var rect = new Rect(left, top, LabelWidth, LabelHeight);
            _labelRects.Add(rect);
            _labelCenters.Add(new Point(rect.Left + (rect.Width / 2), rect.Top + (rect.Height / 2)));
        }
    }

    /// <summary>命中某个点的数值标签时返回其索引（-1 = 没点中标签）。</summary>
    /// <remarks>
    /// <para>
    /// 标签本身 <c>IsHitTestVisible=False</c>（否则它会挡住画布的整块命中与拖动），
    /// 命中判定只能按几何矩形自己算——这也是 <see cref="_labelRects"/> 存在的唯一理由。
    /// </para>
    /// <para>
    /// <b>多个矩形同时命中时取"离中心最近"的那个</b>：标签错开 20 DIP 后仍有重叠，
    /// 取第一个命中的（声明顺序 = 索引顺序）会让手指偏右一点却选中左边那个点——
    /// 而密集区里相邻点的数值本来就不同，选错等于改错点。点圆点的命中判定
    /// （<see cref="DutyCurveMath.HitTest"/>）用的是同一套"最近优先"语义。
    /// </para>
    /// </remarks>
    private int HitTestLabel(Point position)
    {
        var best = -1;
        var bestDistance = double.MaxValue;

        for (var i = 0; i < _labelRects.Count; i++)
        {
            if (_labelRects[i].IsEmpty || !_labelRects[i].Contains(position))
            {
                continue;
            }

            var center = _labelCenters[i];
            var dx = center.X - position.X;
            var dy = center.Y - position.Y;
            var distance = (dx * dx) + (dy * dy);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = i;
            }
        }

        return best;
    }

    private void AddLine(double x1, double y1, double x2, double y2, string brushKey, double thickness, double opacity)
    {
        var line = new Line
        {
            X1 = x1,
            Y1 = y1,
            X2 = x2,
            Y2 = y2,
            StrokeThickness = thickness,
            Opacity = opacity,
        };
        line.SetResourceReference(Shape.StrokeProperty, brushKey);
        CurveCanvas.Children.Add(line);
    }

    private void UpdateButtons()
    {
        if (DecreaseButton is null)
        {
            return;
        }

        var hasSelection = SelectedPointIndex >= 0 && SelectedPointIndex < _points.Count;
        DecreaseButton.IsEnabled = hasSelection;
        IncreaseButton.IsEnabled = hasSelection;
    }

    /// <summary>
    /// 交互三步的测试入口（<c>internal</c>）。
    /// </summary>
    /// <remarks>
    /// 触摸/鼠标事件在无头窗口里造不出来（<c>PreviewTouchDown</c> 需要真实 TouchDevice），
    /// 而"按下 → 拖 → 收尾"这套状态机是纯逻辑。用这三个钩子让 A 类测试能覆盖拖动阈值，
    /// 比"只测纯函数、状态机靠 370 手点"可靠得多。
    /// </remarks>
    internal void BeginInteractionForTest(Point position) => BeginInteraction(position, DutyCurveMath.HitRadius);

    /// <summary>按给定命中半径开始一次交互（触摸用 <see cref="DutyCurveMath.TouchHitRadius"/>）。</summary>
    internal void BeginInteractionForTest(Point position, double hitRadius) => BeginInteraction(position, hitRadius);

    internal void DragToForTest(Point position) => DragTo(position);

    internal void EndInteractionForTest() => EndInteraction();

    private void BeginInteraction(Point position, double hitRadius)
    {
        // 命中判定在纯函数里（DutyCurveMath.HitTest），控件只转发结果与半径。
        // 手指用 26 DIP、鼠标用 8 DIP（见 TouchHitRadius 的 remarks）。
        // 点没命中时再看是不是点在了某个数值标签上（标签是精确输入的入口，命中区比圆点大得多）。
        var index = DutyCurveMath.HitTest(_points, position, hitRadius);
        if (index < 0)
        {
            index = HitTestLabel(position);
        }

        // 没命中任何点：先看看是不是想继续拖"已经选中的那个"——她刚点选过它，手指放下时
        // 偏一点很常见。只有真的离得远（> SelectedRegrabRadius）才算"按在空白处"。
        if (index < 0 && SelectedPointIndex >= 0 && SelectedPointIndex < _points.Count)
        {
            var selected = DutyCurveMath.Project(_points[SelectedPointIndex]);
            var dx = position.X - selected.X;
            var dy = position.Y - selected.Y;
            if (Math.Sqrt((dx * dx) + (dy * dy)) <= SelectedRegrabRadius)
            {
                index = SelectedPointIndex;
            }
        }

        // 记下"按下之前选中的是谁"（见 PointActivated 的 remarks）：抬起时用它区分
        // "点一下切选中"与"再点一下进精确输入"。
        _selectionAtPress = SelectedPointIndex;
        _pressIndex = index;

        // **按在空白处不清选中**（2026-11-13）：清选中只由"选中另一个点"或"离开编辑器"触发。
        // 旧写法把 −1 直接写进 DP，点一下再按偏就脱选，用户以为选中自己掉了。
        if (index >= 0)
        {
            SetCurrentValue(SelectedPointIndexProperty, index);
        }

        _dragIndex = index;
        _dragChanged = false;
        _pressOrigin = position;
        _pressDuty = index >= 0 && index < _points.Count ? _points[index].DutyPercent : 0d;
        _pressTemp = index >= 0 && index < _points.Count ? _points[index].TemperatureC : 0d;
        _dragArmed = false;
    }

    private void DragTo(Point position)
    {
        if (_dragIndex < 0 || _dragIndex >= _points.Count)
        {
            return;
        }

        // 拖动阈值：手指按下后的头 8 DIP 只当"选中"，不改值。
        // 没有这一条时，"想点一下选中这个点"的手抖会让占空比跟着跳一格；
        // 而 SDS §2.4 的"不设选择半径"说的是命中判定（HitTest 的 8 DIP），
        // 与"真正开始拖"是两件事，别把两个 8 DIP 混成一条。
        if (!_dragArmed)
        {
            var dx = position.X - _pressOrigin.X;
            var dy = position.Y - _pressOrigin.Y;
            if (Math.Sqrt((dx * dx) + (dy * dy)) < DragStartThresholdDips)
            {
                return;
            }

            _dragArmed = true;
        }

        // **相对拖动**：值 = 按下时的占空比 + 手指竖直位移换算的占空比。
        // 不用"手指 Y 的绝对映射"有两个原因：
        // ① 手指按在圆点边缘（离中心 6–7 DIP 很常见）时，第一帧会把点猛拽到手指中心，
        //    用户看到的正是"一按就漂走"；
        // ② 绝对映射把画布坐标系与实际渲染的每一个中间变换都押在上面，一旦有缩放/内边距差 1 DIP，
        //    整段拖动都会带着同一个偏移——相对拖动只依赖"位移"，结构上不可能有常量偏移。
        // 横向温度与竖向同构：温度 = 按下时的温度 + 水平位移换算（B2 规格 V-B2-1"横向同理"）。
        var duty = DutyCurveMath.SnapDuty(_pressDuty + DutyCurveMath.DutyDelta(_pressOrigin.Y - position.Y));

        // 横向钳制的取材与竖向对称：邻居只看紧挨着的两个，首/尾点在敞开的一侧只剩全局边界
        // （MinTempC/MaxTempC 在 ClampTemp 里兜底）。窗口塌陷（两邻挤在 2×MinTempGapC 内，
        // 加点造得出的 1 ℃ 密集段）时保持原温——任何落点都会挤爆一侧，不动是唯一合法解。
        var current = _points[_dragIndex];
        var dxAxis = position.X - _pressOrigin.X;

        // **轴锁定**（2026-11-12 真机触控回归的核心）：手指竖拖时横向抖动 5–15 px 是常态
        // （≈0.2–0.7 ℃），不锁定的话温度会 45↔46 抖变——每一抖都要重算斜率窗口，
        // 窗口一窄整点就被视图模型打回，用户手感是"拖一下就弹回 / 完全拖不动"。
        // 只有横向位移超过纵向位移（真实的横向意图）才改温度；纯竖拖温度恒等于按下值。
        var temp = Math.Abs(dxAxis) > Math.Abs(_pressOrigin.Y - position.Y)
            ? DutyCurveMath.ClampTemp(
                DutyCurveMath.SnapTemp(_pressTemp + DutyCurveMath.TempDelta(dxAxis)),
                _dragIndex > 0 ? _points[_dragIndex - 1].TemperatureC : null,
                _dragIndex < _points.Count - 1 ? _points[_dragIndex + 1].TemperatureC : null)
              ?? current.TemperatureC
            : current.TemperatureC;

        if (Math.Abs(current.DutyPercent - duty) < 0.0001
            && Math.Abs(current.TemperatureC - temp) < 0.0001)
        {
            return;
        }

        _points[_dragIndex] = current with { DutyPercent = duty, TemperatureC = temp };
        _dragChanged = true;
        Rebuild();
        PointMoved?.Invoke(this, new DutyPointMovedEventArgs(_dragIndex, duty, temp));
    }

    private void EndInteraction()
    {
        // 点按 = 命中了一个点、全程没越过拖动阈值、没改过值，且命中的正是按下前已选中的那个。
        // 三个条件缺一不可：少了阈值判定会把"拖一下"当成点按；少了"按前已选中"，
        // 第一次点选就会弹键盘（键盘是模态的，用户连拖动都做不了）。
        var activated = _pressIndex;
        var isActivation = activated >= 0
            && !_dragArmed
            && !_dragChanged
            && activated == _selectionAtPress;

        _dragIndex = -1;
        _dragArmed = false;
        _pressIndex = -1;

        if (_dragChanged)
        {
            _dragChanged = false;
            PointsChanged?.Invoke(this, EventArgs.Empty);
        }

        if (isActivation)
        {
            PointActivated?.Invoke(this, activated);
        }
    }

    private void NudgeSelected(int direction)
    {
        var index = SelectedPointIndex;
        if (index < 0 || index >= _points.Count)
        {
            return;
        }

        var current = _points[index];
        var duty = DutyCurveMath.SnapDuty(current.DutyPercent + (direction * DutyCurveMath.DutyStep));
        if (Math.Abs(current.DutyPercent - duty) < 0.0001)
        {
            return;
        }

        _points[index] = current with { DutyPercent = duty };
        Rebuild();
        PointMoved?.Invoke(this, new DutyPointMovedEventArgs(index, duty, current.TemperatureC));
        PointsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnPointerDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        BeginInteraction(e.GetPosition(CurveCanvas), DutyCurveMath.HitRadius);
        if (_dragIndex >= 0)
        {
            CurveCanvas.CaptureMouse();
        }
    }

    private void OnPointerMove(object sender, MouseEventArgs e)
    {
        if (_dragIndex < 0)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndInteraction();
            return;
        }

        DragTo(e.GetPosition(CurveCanvas));
    }

    private void OnPointerUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        CurveCanvas.ReleaseMouseCapture();
        EndInteraction();
    }

    private void OnTouchDown(object sender, TouchEventArgs e)
    {
        e.Handled = true;
        BeginInteraction(e.GetTouchPoint(CurveCanvas).Position, DutyCurveMath.TouchHitRadius);

        // 无条件捕获：手指略偏（没命中任何点）时也要拿到这一串 TouchMove，
        // 否则外层滚动容器或别的元素会把后续事件接走，表现为"按下去没反应"。
        CurveCanvas.CaptureTouch(e.TouchDevice);
    }

    private void OnTouchMove(object sender, TouchEventArgs e)
    {
        if (_dragIndex < 0)
        {
            return;
        }

        e.Handled = true;
        DragTo(e.GetTouchPoint(CurveCanvas).Position);
    }

    private void OnTouchUp(object sender, TouchEventArgs e)
    {
        e.Handled = true;
        CurveCanvas.ReleaseTouchCapture(e.TouchDevice);
        EndInteraction();
    }

    /// <summary>鼠标与触摸共用：捕获丢失（手势被系统接管、窗口失焦）时必须收尾，否则点会粘在手指上。</summary>
    private void OnLostCapture(object sender, MouseEventArgs e) => EndInteraction();

    private void OnLostTouchCapture(object sender, TouchEventArgs e) => EndInteraction();

    private void OnDecreaseClick(object sender, RoutedEventArgs e) => NudgeSelected(-1);

    private void OnIncreaseClick(object sender, RoutedEventArgs e) => NudgeSelected(1);
}

/// <summary>点被改动的事件参数。</summary>
public sealed class DutyPointMovedEventArgs : EventArgs
{
    /// <summary>构造。</summary>
    /// <param name="index">被改动的点索引。</param>
    /// <param name="dutyPercent">新的占空比（%，已吸附到 1 % 栅格）。</param>
    /// <param name="temperatureC">新的温度（℃，已吸附并钳制；± 微调不改温度时为原值）。</param>
    public DutyPointMovedEventArgs(int index, double dutyPercent, double temperatureC)
    {
        Index = index;
        DutyPercent = dutyPercent;
        TemperatureC = temperatureC;
    }

    /// <summary>被改动的点索引。</summary>
    public int Index { get; }

    /// <summary>新的占空比（%，已吸附到 1 % 栅格）。</summary>
    public double DutyPercent { get; }

    /// <summary>新的温度（℃）。横向拖动每帧都带；纯竖向拖动/± 微调时与原值相同。</summary>
    public double TemperatureC { get; }
}
