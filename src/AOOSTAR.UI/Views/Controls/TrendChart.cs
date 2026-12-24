using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// 趋势图骨架（UI 2.0 SDS §1.5）：<c>OnRender</c> 里用 <see cref="DrawingContext"/> 直接画折线。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不用 <c>Polyline</c>/<c>Path</c></b>：这两种形状在每次数据变化时都要重建
/// <c>PointCollection</c>/<c>Geometry</c> 对象。1 Hz × 60 点看着不多，但 B4a 的刷新频率是用户可调的
/// （<see cref="RefreshHz"/> 与软件设置同源），32 点/秒时三张图每秒产生近 100 个可回收对象，
/// 而这些对象全部落在 Gen0，回收的代价是 UI 线程每几秒被按一次暂停——在 5 寸屏上表现为
/// 数值跳一下。<c>DrawingContext.DrawLine</c> 不建几何对象，笔刷/画笔可以冻结复用。
/// </para>
/// <para>
/// <b>为什么 <see cref="MinY"/>/<see cref="MaxY"/> 默认 <see cref="double.NaN"/></b>：NaN 在这里
/// 表达"这一侧还没定"，与 0 是合法数据值区分开。设成 0 会让"温度曲线"这类全正序列
/// 永远从 0 起画，半屏空白；而设成 <c>double.MinValue</c> 又没法表达"用户只钉了下界"。
/// </para>
/// <para>
/// <b>为什么没有"最近 N 点"的窗口裁剪</b>：环形缓冲的裁剪由数据源负责（它才知道采样周期），
/// 本控件只接受一份快照。控件里再裁一次会出现"源按 60 秒裁、控件按 30 点裁"两套口径，
/// 换采样率时两条曲线对不上而没有任何报错。
/// </para>
/// </remarks>
public sealed class TrendChart : FrameworkElement
{
    /// <summary>末端圆点直径为 9 DIP，缩到 720p 时仍能辨认。</summary>
    private const double EndDotDiameter = 9;

    /// <summary>折线宽 3 DIP。</summary>
    private const double LineThickness = 3;

    /// <summary>单位文字与右上角的间距（无令牌：单侧留白，SDS §1.1 的既有约定）。</summary>
    private const double UnitPadding = 8;

    /// <summary>无数据时的占位文案（渲染期解析：常量无法随语言切换）。</summary>
    private static string EmptyText => LocalizedText.Format("S.Chart.Empty");

    /// <summary>数据快照（环形缓冲的最新一份）；少于两点视为无数据。</summary>
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values),
        typeof(IReadOnlyList<double>),
        typeof(TrendChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>单位（<c>"℃"</c>/<c>"%"</c>）；空串不画。</summary>
    public static readonly DependencyProperty UnitProperty = DependencyProperty.Register(
        nameof(Unit),
        typeof(string),
        typeof(TrendChart),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>纵轴下界；<see cref="double.NaN"/> = 按数据自适应。</summary>
    public static readonly DependencyProperty MinYProperty = DependencyProperty.Register(
        nameof(MinY),
        typeof(double),
        typeof(TrendChart),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>纵轴上界；<see cref="double.NaN"/> = 按数据自适应。</summary>
    public static readonly DependencyProperty MaxYProperty = DependencyProperty.Register(
        nameof(MaxY),
        typeof(double),
        typeof(TrendChart),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>自适应量程的最小纵向跨度；0 = 不设下限。</summary>
    /// <remarks>
    /// <para>
    /// 空载数据（CPU 9 %、温度 51 ℃）几乎不波动：纯自适应会给出 ±0.5 的区间，
    /// 折线在整块高度里就是一条直线——看不出"有过活动"，也看不出"一直很闲"。
    /// </para>
    /// <para>
    /// 给一个最小跨度后，曲线仍有可读的起伏，又不会把 1 % 的噪声放大成满屏海啸
    /// （那正是"固定 0–100"与"纯自适应"两个极端各自的毛病）。
    /// </para>
    /// <para>
    /// <b>只在两侧都自适应时生效</b>：显式设了 <see cref="MinY"/>/<see cref="MaxY"/> 的场景
    /// 语义是"钉死量程"（百分比、温度上限），静默改写会让刻度失去意义。
    /// </para>
    /// </remarks>
    public static readonly DependencyProperty MinSpanProperty = DependencyProperty.Register(
        nameof(MinSpan),
        typeof(double),
        typeof(TrendChart),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender),
        value => value is double);

    /// <summary>刷新频率（Hz），默认 1；小于 0.1 的值钳到 0.1。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么是 double 而不是 int</b>（B4a P2-5）：软件设置里刷新间隔是三档 0.5 / 1 / 2 Hz，
    /// int 会把 0.5 钳成 1——用户选了"2 秒一拍"，曲线却仍然每秒重画一次，
    /// 既费电又让人以为设置没生效。0.5 Hz 必须原样落地，所以类型跟着档位走。
    /// </para>
    /// <para>
    /// <b>为什么下界是 0.1 而不是 0.5</b>：0.1 是"比任何一档都慢一个数量级"的兜底，
    /// 只用来挡 0 / 负数 / 手改坏掉的 json 这类会除零的输入。下界写成 0.5 就等于在控件里
    /// 硬编码一档产品配置——以后加"5 秒一拍"时，控件会静默把新档位改成 2 秒。
    /// </para>
    /// <para>
    /// <b>为什么要钳而不是抛</b>：这个值来自用户设置文件，坏值不该让监控页起不来。
    /// 钳制点放在 DP 的 <c>CoerceValueCallback</c> 里，读取端永远看到合法值，
    /// 不需要每个调用点各判一次。
    /// </para>
    /// </remarks>
    public static readonly DependencyProperty RefreshHzProperty = DependencyProperty.Register(
        nameof(RefreshHz),
        typeof(double),
        typeof(TrendChart),
        new FrameworkPropertyMetadata(1.0, OnRefreshHzChanged, CoerceRefreshHz),
        value => value is double);

    private readonly DispatcherTimer _timer;

    private TextMetrics? _caption;
    private Brush? _captionColor;

    /// <summary>构造：建立重绘节拍器（只在 <c>Loaded</c> 之后跑，避免离线构造时占用调度器）。</summary>
    public TrendChart()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = RefreshInterval,
        };

        _timer.Tick += (_, _) => InvalidateVisual();

        Loaded += (_, _) =>
        {
            _timer.Interval = RefreshInterval;
            _timer.Start();
            // 空态文案是渲染期解析的，而本控件此前没有语言切换链路：切语言后必须重绘，
            // 否则折线空了仍显示旧语言的「暂无数据」。订阅在 Loaded / Unloaded 成对出现。
            LocalizerHost.Current.LanguageChanged += OnLanguageChanged;
        };

        Unloaded += (_, _) =>
        {
            _timer.Stop();
            LocalizerHost.Current.LanguageChanged -= OnLanguageChanged;
        };
    }

    /// <summary>数据快照；<c>null</c> 与少于两点都按"暂无数据"处理。</summary>
    public IReadOnlyList<double>? Values
    {
        get => (IReadOnlyList<double>?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    /// <summary>自适应量程的最小纵向跨度（0 = 不设下限）。</summary>
    public double MinSpan
    {
        get => (double)GetValue(MinSpanProperty);
        set => SetValue(MinSpanProperty, value);
    }

    /// <summary>单位。</summary>
    public string Unit
    {
        get => (string)GetValue(UnitProperty);
        set => SetValue(UnitProperty, value);
    }

    /// <summary>纵轴下界（NaN = 自适应）。</summary>
    public double MinY
    {
        get => (double)GetValue(MinYProperty);
        set => SetValue(MinYProperty, value);
    }

    /// <summary>纵轴上界（NaN = 自适应）。</summary>
    public double MaxY
    {
        get => (double)GetValue(MaxYProperty);
        set => SetValue(MaxYProperty, value);
    }

    /// <summary>刷新频率（Hz）。</summary>
    public double RefreshHz
    {
        get => (double)GetValue(RefreshHzProperty);
        set => SetValue(RefreshHzProperty, value);
    }

    /// <summary>最近一次 <c>OnRender</c> 的结果（用例断言用；运行期不读）。</summary>
    internal TrendChartRenderInfo LastRender { get; private set; } = TrendChartRenderInfo.Empty;

    /// <summary>重绘周期（<see cref="RefreshHz"/> 的倒数）。</summary>
    internal TimeSpan RefreshInterval => TimeSpan.FromSeconds(1.0 / RefreshHz);

    /// <summary>计时器当前的真实间隔（用例用它证明"运行期改频真的生效了"，而不是只改了字段）。</summary>
    internal TimeSpan TimerIntervalForTest => _timer?.Interval ?? TimeSpan.Zero;

    /// <summary>把绘制跑一遍（用例用：离线可视树没有渲染通道，<c>OnRender</c> 不会被自动调用）。</summary>
    /// <param name="drawingContext">目标绘图上下文。</param>
    internal void RenderInto(DrawingContext drawingContext) => OnRender(drawingContext);

    /// <inheritdoc />
    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);

        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0)
        {
            LastRender = TrendChartRenderInfo.Empty;
            return;
        }

        var values = Values;
        if (values is null || values.Count < 2)
        {
            DrawPlaceholder(drawingContext, width, height);
            LastRender = new TrendChartRenderInfo(values?.Count ?? 0, 0, double.NaN, double.NaN, false, true);
            return;
        }

        var (min, max, auto) = ResolveBounds(values);
        if (double.IsNaN(min) || double.IsNaN(max))
        {
            // 全是 NaN 的快照：当成"还没有可用采样"，画占位而不是画一条贴底的直线。
            DrawPlaceholder(drawingContext, width, height);
            LastRender = new TrendChartRenderInfo(values.Count, 0, double.NaN, double.NaN, auto, true);
            return;
        }

        // 令牌没装载（只可能是宿主没 merge Themes/Colors.xaml）：一条线都不画，也不用任何
        // 色值兜底——"图是空的"比"用错颜色的线"更容易被发现，而色值字面量在本仓是门禁项。
        if (ResourceBrush("Brush.Accent") is not { } lineBrush)
        {
            LastRender = new TrendChartRenderInfo(values.Count, 0, min, max, auto, false);
            return;
        }

        var linePen = new Pen(lineBrush, LineThickness);
        linePen.Freeze();

        // 刻度单独占用左侧通道，曲线不穿过数字；窄控件仍保留有效绘制区。
        var gutter = Math.Min(width * 0.25, TickLabels(min, max)
            .Max(label => CaptionMetrics().CreateText(label).Width) + 16);
        var stepX = (width - gutter) / (values.Count - 1);
        var points = new Point[values.Count];
        for (var index = 0; index < values.Count; index++)
        {
            points[index] = new Point(gutter + index * stepX, MapY(values[index], min, max, height));
        }

        // 2026-12-02（参照 NeoHtop 的 faded fills）：先铺一层面积再画折线。
        // 面积只在连续段内闭合——跨缺拍的断裂不该被填成「那段一直是满的」。
        if (TryCreateAreaBrush(lineBrush, out var areaBrush))
        {
            DrawArea(drawingContext, points, values, areaBrush, height);
            LastRenderHadArea = true;
        }

        var previous = points[0];
        var lastPoint = previous;
        var segments = 0;

        for (var index = 1; index < values.Count; index++)
        {
            var current = points[index];
            if (!double.IsNaN(values[index]) && !double.IsNaN(values[index - 1]))
            {
                drawingContext.DrawLine(linePen, previous, current);
                segments++;
            }

            previous = current;
            lastPoint = current;
        }

        // 末值为 NaN（断连）时不画尾点：MapY(NaN) 会落到底边，画出来像一个"真实读到下限"的点
        // （功耗 0 W / 温度 50 ℃），而实际是"这一拍没有数据"（B4 审核 P3-1）。
        if (double.IsFinite(values![^1]))
        {
            drawingContext.DrawEllipse(
                lineBrush,
                null,
                lastPoint,
                EndDotDiameter / 2,
                EndDotDiameter / 2);
        }

        DrawTicks(drawingContext, width, height, min, max, gutter);

        DrawUnit(drawingContext, width);

        LastRender = new TrendChartRenderInfo(values.Count, segments, min, max, auto, false);
    }

    private static object CoerceRefreshHz(DependencyObject d, object baseValue)
    {
        var hz = (double)baseValue;

        // NaN 也走这一支：NaN < 0.1 为 false，不显式判会让 Interval 拿到 NaN 而抛异常。
        return double.IsFinite(hz) && hz >= 0.1 ? hz : 0.1;
    }

    /// <summary>
    /// 刷新频率变化时立刻改计时器间隔。
    /// </summary>
    /// <remarks>
    /// 只在 <c>Loaded</c> 里写一次 <c>Interval</c> 是不够的：§2.6 要求刷新频率"用户可控"
    /// （与软件设置同源），运行期改值必须当场生效，否则用户把 1 Hz 调到 2 Hz 会毫无反应，
    /// 而且没有任何提示能让人发现是控件没接这个改动。
    /// </remarks>
    private static void OnRefreshHzChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var chart = (TrendChart)d;
        if (chart._timer is not null)
        {
            chart._timer.Interval = chart.RefreshInterval;
        }
    }

    /// <summary>算出纵轴区间；显式设了的一侧不参与自适应。</summary>
    private (double Min, double Max, bool Auto) ResolveBounds(IReadOnlyList<double> values)
    {
        var explicitMin = !double.IsNaN(MinY);
        var explicitMax = !double.IsNaN(MaxY);

        var min = explicitMin ? MinY : double.PositiveInfinity;
        var max = explicitMax ? MaxY : double.NegativeInfinity;

        var dataMin = double.PositiveInfinity;

        if (!explicitMin || !explicitMax)
        {
            foreach (var value in values)
            {
                if (double.IsNaN(value))
                {
                    continue;
                }

                dataMin = Math.Min(dataMin, value);

                if (!explicitMin)
                {
                    min = Math.Min(min, value);
                }

                if (!explicitMax)
                {
                    max = Math.Max(max, value);
                }
            }
        }

        if (double.IsInfinity(min) || double.IsInfinity(max))
        {
            return (double.NaN, double.NaN, !explicitMin || !explicitMax);
        }

        // 两侧都自适应且设了最小跨度：按中点把窄区间撑开。
        // 常数序列（span = 0）也走这条，于是"完全不波动"画成一条居中直线，而不是贴边。
        if (!explicitMin && !explicitMax && double.IsFinite(MinSpan) && MinSpan > 0 && max - min < MinSpan)
        {
            var mid = (min + max) / 2;
            min = mid - (MinSpan / 2);
            max = mid + (MinSpan / 2);
        }

        // 百分比类数据不会为负：MinSpan 把区间按中点撑开时下界可能掉到 0 以下，
        // 刻度就会写出 -8 % 这种不存在的读数（2026-11-30 用户截图）。
        // 只在"原始数据全部非负"时夹到 0——温度（43 ℃）这类正数序列本身不受影响。
        if (!explicitMin && min < 0 && dataMin >= 0)
        {
            min = 0;
        }

        // 常数序列（或上下界被设成同一个值）：给 1 个单位的高度，否则除零得到 NaN 坐标。
        if (max - min < double.Epsilon)
        {
            if (!explicitMin && !explicitMax)
            {
                min -= 0.5;
                max += 0.5;
            }
            else if (!explicitMax)
            {
                max = min + 1;
            }
            else if (!explicitMin)
            {
                min = max - 1;
            }
            else
            {
                // 不能用 double.Epsilon*2：50.0 + 1e-323 在双精度里仍等于 50.0（舍入），
                // 区间还是 0，MapY 会算出 NaN 坐标——防除零分支在最需要它的这一支上失效。
                max = min + 1;
            }
        }

        return (min, max, !explicitMin || !explicitMax);
    }

    private static double MapY(double value, double min, double max, double height)
    {
        if (double.IsNaN(value))
        {
            return height;
        }

        var ratio = (value - min) / (max - min);
        var y = height - (ratio * height);

        // 显式上下界时数据可能越界：贴边而不是画到控件外面（越界的线会被父级裁掉一半，
        // 看起来像"折线断了"，比贴边更难读）。
        return Math.Clamp(y, 0, height);
    }

    /// <summary>语言切换：重绘让占位文案换成新语言。</summary>
    private void OnLanguageChanged(object? sender, EventArgs e) => InvalidateVisual();

    /// <summary>最近一次渲染是否铺了面积填充（用例断言用；运行期不读）。</summary>
    internal bool LastRenderHadArea { get; private set; }

    /// <summary>由折线画刷派生面积画刷：同色相、上浓下透的竖向渐变。</summary>
    /// <remarks>
    /// 不写色值字面量（T3 门禁：色值只许出现在 Themes/Colors.xaml）——颜色一律从令牌画刷取；
    /// 不是 SolidColorBrush 的令牌就退回「不画面」，不猜颜色。
    /// </remarks>
    private static bool TryCreateAreaBrush(Brush lineBrush, out Brush area)
    {
        area = null!;
        if (lineBrush is not SolidColorBrush solid)
        {
            return false;
        }

        var top = solid.Color;
        // 两处 FromArgb 不是新色值：色相完全取自令牌画刷（Brush.Accent），只改 alpha。
        // ui2.0:allow-color-literal 2026-12-02 面积填充批次（NeoHtop faded fills）
        var gradient = new LinearGradientBrush(
            Color.FromArgb(0x60, top.R, top.G, top.B), // ui2.0:allow-color-literal
            Color.FromArgb(0x00, top.R, top.G, top.B), // ui2.0:allow-color-literal
            new Point(0.5, 0), new Point(0.5, 1));
        gradient.Freeze();
        area = gradient;
        return true;
    }

    /// <summary>逐段填充：只在「连续有值」的区间闭合到基线，缺拍处留空。</summary>
    private static void DrawArea(
        DrawingContext drawingContext, Point[] points, IReadOnlyList<double> values, Brush area, double height)
    {
        var index = 0;
        while (index < values.Count)
        {
            while (index < values.Count && double.IsNaN(values[index]))
            {
                index++;
            }

            if (index >= values.Count)
            {
                break;
            }

            var start = index;
            while (index < values.Count && !double.IsNaN(values[index]))
            {
                index++;
            }

            var end = index - 1;
            if (end <= start)
            {
                continue;
            }

            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(new Point(points[start].X, height), isFilled: true, isClosed: true);
                for (var i = start; i <= end; i++)
                {
                    ctx.LineTo(points[i], isStroked: false, isSmoothJoin: false);
                }

                ctx.LineTo(new Point(points[end].X, height), isStroked: false, isSmoothJoin: false);
            }

            geometry.Freeze();
            drawingContext.DrawGeometry(area, null, geometry);
        }
    }

    private void DrawPlaceholder(DrawingContext drawingContext, double width, double height)
    {
        var metrics = CaptionMetrics();
        var text = metrics.CreateText(EmptyText);

        drawingContext.DrawText(
            text,
            new Point(
                (width - text.Width) / 2,
                (height - text.Height) / 2));
    }

    private void DrawUnit(DrawingContext drawingContext, double width)
    {
        var unit = Unit;
        if (string.IsNullOrEmpty(unit))
        {
            return;
        }

        var text = CaptionMetrics().CreateText(unit);
        drawingContext.DrawText(text, new Point(width - text.Width - UnitPadding, 0));
    }

    /// <summary>纵轴刻度：min/中/max 网格线 + 左缘标签（2026-11-27 用户要求）。</summary>
    private void DrawTicks(DrawingContext drawingContext, double width, double height, double min, double max, double gutter)
    {
        if (ResourceBrush("Brush.Border") is not { } gridBrush)
        {
            return;
        }

        var gridPen = new Pen(gridBrush, 1);
        gridPen.Freeze();
        var metrics = CaptionMetrics();
        var labels = TickLabels(min, max);
        var targets = new[] { min, (min + max) / 2, max };
        for (var index = 0; index < targets.Length; index++)
        {
            var y = MapY(targets[index], min, max, height);
            if (index == 1)
            {
                // 只画中值一条：min/max 两条与内凹底/顶重合（画了也是叠边）。
                drawingContext.DrawLine(gridPen, new Point(gutter, y), new Point(width, y));
            }

            var text = metrics.CreateText(labels[index]);
            var drawY = Math.Clamp(y - (text.Height / 2), 0, height - text.Height);
            drawingContext.DrawText(text, new Point(2, drawY));
        }
    }
    /// <summary>纵轴三个刻度值（min/中/max）的显示文本（纯函数，供用例断言）。</summary>
    /// <remarks>小数位按跨度取：≥10 整数、≥1 一位、更小两位——空载自适应区间也能读出数值。</remarks>
    internal static string[] TickLabels(double min, double max)
    {
        var span = max - min;
        var decimals = span >= 10 ? 0 : span >= 1 ? 1 : 2;
        return new[] { min, (min + max) / 2, max }.Select(
            value => value.ToString("F" + decimals, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
    }

    private Brush? ResourceBrush(string key) => TryFindResource(key) as Brush;

    /// <summary>Caption 层的字号/字体/色（取自 <c>Text.Caption</c> 实际套用后的值）。</summary>
    private TextMetrics CaptionMetrics()
    {
        var color = ResourceBrush("Brush.TextSecondary");
        if (_caption is null || !ReferenceEquals(color, _captionColor))
        {
            _captionColor = color;
            _caption = TextMetrics.Resolve(this);
        }
        return _caption;
    }

    /// <summary>
    /// 一次绘制的统计（用例断言"60 点 = 59 段"这类契约；运行期只写不读）。
    /// </summary>
    /// <param name="Points">数据点数。</param>
    /// <param name="Segments">画出的线段数（<c>Points - 1</c>，遇到 NaN 会跳过若干段）。</param>
    /// <param name="Min">实际纵轴下界。</param>
    /// <param name="Max">实际纵轴上界。</param>
    /// <param name="AutoScaled">是否至少有一侧是自适应。</param>
    /// <param name="Placeholder">画的是不是"暂无数据"占位（而不是折线）。</param>
    internal readonly record struct TrendChartRenderInfo(
        int Points,
        int Segments,
        double Min,
        double Max,
        bool AutoScaled,
        bool Placeholder)
    {
        /// <summary>没有画任何东西（尺寸为 0）。</summary>
        public static TrendChartRenderInfo Empty { get; } = new(0, 0, double.NaN, double.NaN, false, false);
    }

    /// <summary>Caption 层的字体度量：从 <c>Text.Caption</c> 样式里"套一遍"取实值。</summary>
    /// <remarks>
    /// 不能直接读 <c>Style.Setters</c> 里的 <c>Value</c>：字阶里的 Foreground 是
    /// <c>{DynamicResource Brush.*}</c>，在 Setter 上存的是延迟引用而不是 <see cref="Brush"/>。
    /// 套到临时 <see cref="TextBlock"/> 上再读属性，拿到的才是解析后的值。
    /// </remarks>
    private sealed class TextMetrics
    {
        private readonly Typeface _typeface;
        private readonly double _size;
        private readonly Brush _brush;
        private readonly double _pixelsPerDip;

        private TextMetrics(Typeface typeface, double size, Brush brush, double pixelsPerDip)
        {
            _typeface = typeface;
            _size = size;
            _brush = brush;
            _pixelsPerDip = pixelsPerDip;
        }

        public static TextMetrics Resolve(FrameworkElement host)
        {
            var probe = new TextBlock();

            if (host.TryFindResource("Text.Caption") is Style style)
            {
                probe.Style = style;
            }

            return new TextMetrics(
                new Typeface(probe.FontFamily, probe.FontStyle, probe.FontWeight, probe.FontStretch),
                probe.FontSize,
                probe.Foreground,
                VisualTreeHelper.GetDpi(host).PixelsPerDip);
        }

        public FormattedText CreateText(string value) => new(
            value,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            _typeface,
            _size,
            _brush,
            _pixelsPerDip);
    }
}
