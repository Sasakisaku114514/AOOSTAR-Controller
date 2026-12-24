using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AOOSTAR.Application.Display;
using AOOSTAR.UI.Services;
using AOOSTAR.UI.Services.Diagnostics;
using AOOSTAR.UI.Services.Localization;
using AOOSTAR.UI.ViewModels;

namespace AOOSTAR.UI.Views;

/// <summary>
/// 屏幕位置编辑窗口（B1.5-d）：画布拖动内置屏、边缘吸附、应用/保存/重置。
/// </summary>
/// <remarks>
/// <para>
/// <b>坐标语义</b>：拖动产出 <see cref="LayoutOffset"/>（被拖屏原点相对<b>主屏锚</b>原点的
/// 物理像素偏移）。锚屏（Windows 主屏）恒在画布原点且不可拖；内置屏可拖。
/// </para>
/// <para>
/// <b>吸附与落点全程物理像素（审核 P1-1）</b>：拖动 delta（画布 px → ÷比例 得 DIP → ×锚系数
/// 得物理 px）、SnapAxis 的候选（锚物理宽 / 被拖屏物理宽）与最终落点共用同一口径——
/// 混合 DPI 下任何一次系数混用都会让"贴锚左/上外侧"变成重叠或非意图 gap。
/// 画布<b>显示</b>另有自己的换算：位置沿锚系数（桌面坐标差只有一种换算）、
/// 尺寸按各屏系数（一只 125% 的屏画出来就是 125% 的视觉宽），这只影响观感不影响落点。
/// </para>
/// <para>
/// <b>拖动捕获在画布层（审核 P2-1）</b>：移动/抬起事件挂画布、捕获也落在画布上——
/// 矩形会在重画时被替换（Children.Clear），元素级捕获随旧元素离开可视化树即释放，
/// 快速拖动顿断、_dragTarget 卡死后「应用」会提交放弃的中间值。拖动进行中
/// <see cref="Redraw"/> 也不重建子元素，只挪被拖矩形的位置。
/// </para>
/// <para>
/// <b>应用链路</b>：「应用」经 <see cref="SettingsViewModel.ApplyLayoutFromEditorAsync"/>
/// 走 <c>apply-layout</c> 的 pending + watchdog 链；成功后由视图模型发 <c>TopologyChanged</c>
/// （单一发布点），壳层弹倒计时——期间 <see cref="IsTopologyCommitPending"/>=true，「应用」禁用，
/// 结算（保持/回滚）后由壳层 <c>Refresh</c> → <see cref="SettingsViewModel.StateRefreshed"/>
/// 回到这里重读状态重画。
/// </para>
/// </remarks>
public partial class DisplayLayoutWindow : Window
{
    /// <summary>画布四周留白（DIP）：矩形贴边会盖住画布边框，视觉上像裁切。</summary>
    private const double CanvasPaddingDip = 12;

    private readonly SettingsViewModel _viewModel;
    private readonly DisplaySessionService _service;
    private readonly IUiPreferencesStore _preferences;

    /// <summary>GDI 名 → 有效 DPI（每次重读状态时清空：同一 GDI 名可能换了物理屏）。</summary>
    private readonly Dictionary<string, uint> _dpiCache = new(StringComparer.OrdinalIgnoreCase);

    private DisplayState? _state;
    private DisplayTarget? _anchor;

    /// <summary>被拖屏当前偏移（<b>物理像素</b>，相对锚原点；右/下为正）。非拖动态由物理 Bounds 回算。</summary>
    private double _offsetXPx;
    private double _offsetYPx;

    /// <summary>画布换算参数：DIP → 画布像素的比例与并集原点（拖动期间冻结，避免越拖越缩放）。</summary>
    private double _scale = 1.0;
    private double _originXDip;
    private double _originYDip;

    private DisplayTarget? _dragTarget;
    private Point _dragStartPoint;
    private double _dragStartOffsetXPx;
    private double _dragStartOffsetYPx;

    /// <summary>被拖矩形的可视化元素（拖动期间只挪它，不重建子元素，见类型 remarks）。</summary>
    private Border? _dragRect;

    private bool _applying;

    /// <summary>
    /// 当前偏移是"用户意图"而非"系统现状"（拖动结束 / 重置之后、尚未应用或保存）。
    /// </summary>
    /// <remarks>
    /// <b>为什么需要一个标志位</b>：设置页每 5 拍复核一次显示状态（2 Hz 下 2.5 s、0.5 Hz 下 10 s），
    /// 每次都会走到 <see cref="RebuildFromService"/>。那里若按物理位置回算偏移，用户刚拖完/刚点完重置
    /// 的落点会在几秒内被打回原样——比"重置无效"更难复现，因为要等一个复核节拍。
    /// 标志位把"谁有权威"写明白：有未提交的意图时，状态刷新只更新拓扑，不碰偏移。
    /// </remarks>
    private bool _offsetDirty;

    /// <summary>构造。</summary>
    /// <param name="viewModel">设置页视图模型（提供 StateRefreshed / IsTopologyCommitPending / 应用入口）。</param>
    /// <param name="service">显示编排服务（只读状态；写入口经视图模型，保持单一发布点）。</param>
    /// <param name="preferences">界面偏好存储（「保存」写 <c>displayLayoutOffset</c>）。</param>
    public DisplayLayoutWindow(SettingsViewModel viewModel, DisplaySessionService service, IUiPreferencesStore preferences)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));

        InitializeComponent();
        Loaded += (_, _) => RebuildFromService();
        SizeChanged += (_, _) =>
        {
            // 拖动期间不重算比例（冻结 <see cref="_scale"/>），避免"越拖画布越缩"的回环。
            if (_dragTarget is null)
            {
                // 与周期复核同一条判据：窗口被拉大/缩小时也不许把未提交的偏移抹回物理值。
                Redraw(syncFromState: !_offsetDirty);
            }
        };

        // 移动/抬起挂画布而不是矩形（审核 P2-1）：捕获在画布层，事件随捕获路由到画布；
        // 挂在被替换的矩形上会在第一次重画后失联。抬起挂画布还有一层意义——
        // 抬笔位置不在矩形上时元素级事件根本不会来，画布级事件（捕获路由）一定来。
        LayoutCanvas.MouseMove += OnDragMouseMove;
        LayoutCanvas.MouseLeftButtonUp += OnDragMouseEnd;
        LayoutCanvas.StylusMove += OnDragStylusMove;
        LayoutCanvas.StylusUp += OnDragStylusEnd;

        // 捕获丢失（Alt+Tab、触控被系统接管、窗口失活）：拖动态必须回落到物理真值，
        // 否则 _dragTarget 卡死、画布停在放弃的中间位置（SDS §5 N15）。
        LayoutCanvas.LostMouseCapture += OnCanvasCaptureLost;
        LayoutCanvas.LostStylusCapture += OnCanvasCaptureLost;

        // 订阅/退订都在构造期挂好：Window 没有 OnOpened 虚方法，事件语义靠 Closed 上的对称退订保证。
        _viewModel.StateRefreshed += OnStateChanged;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Closed += (_, _) =>
        {
            _viewModel.StateRefreshed -= OnStateChanged;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        };
    }

    private void OnStateChanged(object? sender, EventArgs e) => RebuildFromService();

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.IsTopologyCommitPending))
        {
            UpdateButtons();
        }
    }

    // ------------------------------------------------------------ 状态与绘制

    /// <summary>重读服务状态并重画（拓扑变化、倒计时结算、窗口尺寸变化都走这一条）。</summary>
    private void RebuildFromService()
    {
        _state = _service.GetState();
        _dpiCache.Clear();
        _anchor = SettingsViewModel.PrimaryAnchor(_state)
            ?? _state.ActiveTargets.FirstOrDefault();

        // 拖动进行中不动可视化树：Redraw 的 Children.Clear 会把被捕获的矩形踢出可视化树、
        // 释放画布捕获——拖动顿断、_dragTarget 卡死、画布冻结在放弃态（审核 P2-1）。
        // 只更新数据；拖动结束的 EndDrag 会按新状态整树重排。
        if (_dragTarget is null)
        {
            // 有未提交的偏移意图时不要用物理位置覆盖：周期复核会把它打回原样（见 _offsetDirty）。
            Redraw(syncFromState: !_offsetDirty);
        }

        UpdateButtons();
    }

    /// <summary>重建画布上的显示器矩形（拖动进行中走轻量路径，见 <see cref="UpdateDraggedRectPosition"/>）。</summary>
    /// <param name="syncFromState">
    /// 是否用物理位置覆盖当前偏移。拖动结束与「重置」必须传 false——它们的偏移本身就是
    /// "还没写进系统的意图"，用物理位置覆盖等于把用户刚做的动作抹掉（N3 的病灶）。
    /// </param>
    internal void Redraw(bool syncFromState = true)
    {
        if (_dragTarget is not null)
        {
            UpdateDraggedRectPosition();
            return;
        }

        // 偏移同步先于任何布局计算：画布还没量出尺寸（未 Show / 首帧）时也要如实反映状态，
        // 否则"重置后读到的偏移"依赖窗口是否已经布局，行为不可预测。
        if (syncFromState)
        {
            RestoreOffsetsFromState();
        }

        LayoutCanvas.Children.Clear();
        _dragRect = null;

        if (_state is null || _anchor is not { } anchor || LayoutCanvas.ActualWidth < 1 || LayoutCanvas.ActualHeight < 1)
        {
            return;
        }

        var anchorScale = DisplayLayoutGeometry.DpiScale(DpiOf(anchor));
        var builtIn = ResolveBuiltIn(_state);

        var frames = new List<(DisplayTarget Target, Rect Frame)>();
        var union = Rect.Empty;

        // union 与 _scale 一律按物理 bounds 计算（N3 的第二个口径）：拖动/重置期间被拖屏的
        // 预览位置会越出物理并集，若把预览位置也并进 union，画布会在每次移动时缩放——
        // 用户看到的是"拖得越远画面越小"，且落点与视觉不再对应。
        foreach (var target in _state.AllTargets)
        {
            if (target.Bounds.Width <= 0 || target.Bounds.Height <= 0)
            {
                // 未解析出矩形（理论不可达）：画不出"一块屏"，跳过而不是画一个 0×0 的点。
                continue;
            }

            var scale = DisplayLayoutGeometry.DpiScale(DpiOf(target));
            var x = (target.Bounds.Left - anchor.Bounds.Left) / anchorScale;
            var y = (target.Bounds.Top - anchor.Bounds.Top) / anchorScale;
            var frame = new Rect(x, y, target.Bounds.Width / scale, target.Bounds.Height / scale);
            frames.Add((target, frame));
            union.Union(frame);
        }

        if (frames.Count == 0)
        {
            return;
        }

        var availableWidth = Math.Max(80, LayoutCanvas.ActualWidth - 2 * CanvasPaddingDip);
        var availableHeight = Math.Max(80, LayoutCanvas.ActualHeight - 2 * CanvasPaddingDip);
        _scale = Math.Min(availableWidth / union.Width, availableHeight / union.Height);
        _originXDip = union.Left;
        _originYDip = union.Top;

        foreach (var (target, frame) in frames)
        {
            // 只有内置屏代入当前偏移：其余屏的物理位置就是它们的真值，
            // 而内置屏在"拖动中 / 已重置未应用"时真值与预览值必然不同（那正是本窗口的编辑对象）。
            var shown = target == builtIn
                ? frame with
                {
                    X = _offsetXPx / anchorScale,
                    Y = _offsetYPx / anchorScale,
                }
                : frame;

            LayoutCanvas.Children.Add(BuildMonitorRect(target, shown, builtIn));
        }

        UpdateOffsetLine();
    }

    /// <summary>把偏移回算为"当前物理位置"（相对主屏锚的物理像素）。</summary>
    internal void RestoreOffsetsFromState()
    {
        if (_state is null || _anchor is not { } anchor || ResolveBuiltIn(_state) is not { } current)
        {
            return;
        }

        _offsetXPx = current.Bounds.Left - anchor.Bounds.Left;
        _offsetYPx = current.Bounds.Top - anchor.Bounds.Top;
    }

    /// <summary>当前偏移（<b>物理像素</b>）。测试观测点：拖动/重置的落点只能从这里读。</summary>
    internal (double X, double Y) CurrentOffsetForTest() => (_offsetXPx, _offsetYPx);

    /// <summary>构造单个显示器矩形（标签：友好名 + 主屏徽标 + 分辨率）。</summary>
    private Border BuildMonitorRect(DisplayTarget target, Rect frame, DisplayTarget? builtIn)
    {
        var label = target.FriendlyName;
        if (target.IsPrimary)
        {
            label += " · " + L("S.Settings.Display.Monitor.PrimaryBadge");
        }

        if (target.CurrentMode is { } mode)
        {
            label += "\n" + mode.ToString();
        }

        var rect = new Border
        {
            Width = Math.Max(1, frame.Width * _scale),
            Height = Math.Max(1, frame.Height * _scale),
            Background = target == builtIn
                ? (Brush)FindResource("Brush.Raised")
                : (Brush)FindResource("Brush.Panel"),
            BorderBrush = (Brush)FindResource("Brush.TextPrimary"),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = label,
                Style = (Style)FindResource("Text.Caption"),
                Margin = new Thickness(8, 4, 8, 4),
                TextWrapping = TextWrapping.Wrap,
            },
        };

        Canvas.SetLeft(rect, (frame.X - _originXDip) * _scale);
        Canvas.SetTop(rect, (frame.Y - _originYDip) * _scale);

        if (CanDrag(target))
        {
            AttachDragHandlers(rect, target);
        }

        return rect;
    }

    /// <summary>被拖屏（内置屏；它自己是锚时不可拖）。</summary>
    private static DisplayTarget? ResolveBuiltIn(DisplayState state) =>
        state.BuiltIn ?? state.AllTargets.FirstOrDefault(target => target.IsInternal);

    /// <summary>只有内置屏可拖，且锚屏（主屏）不可拖——锚是 (0,0) 基准，动它等于改语义。</summary>
    private bool CanDrag(DisplayTarget target) =>
        ResolveBuiltIn(_state!) == target && target != _anchor;

    // ------------------------------------------------------------ 拖动

    private void AttachDragHandlers(Border rect, DisplayTarget target)
    {
        rect.Cursor = Cursors.Hand;
        rect.Tag = target;
        // 只有"按下"留在矩形上（命中目标必须是被拖的那块）；移动/抬起与捕获都在画布层，
        // 见类型 remarks 与构造函数里的挂接。
        rect.MouseLeftButtonDown += OnDragMouseStart;
        rect.StylusDown += OnDragStylusStart;
        _dragRect = rect;
    }

    private void OnDragMouseStart(object sender, MouseButtonEventArgs e) =>
        BeginDrag(sender, e.GetPosition(LayoutCanvas), captureMouse: true);

    private void OnDragMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragTarget is not null)
        {
            MoveDrag(e.GetPosition(LayoutCanvas));
        }
    }

    private void OnDragMouseEnd(object sender, MouseButtonEventArgs e) => EndDrag();

    private void OnDragStylusStart(object sender, StylusDownEventArgs e)
    {
        // 触屏提升（touch promotion）优先走 Stylus 通道并置 Handled，抑制同一点按再触发一遍
        // Mouse 事件——两条通道都响应会把同一次拖动算两次位移。
        e.Handled = true;
        BeginDrag(sender, e.GetPosition(LayoutCanvas), captureMouse: false);
    }

    private void OnDragStylusMove(object sender, StylusEventArgs e)
    {
        if (_dragTarget is not null)
        {
            MoveDrag(e.GetPosition(LayoutCanvas));
        }
    }

    private void OnDragStylusEnd(object sender, StylusEventArgs e) => EndDrag();

    private void BeginDrag(object sender, Point position, bool captureMouse)
    {
        if (_applying || _viewModel.IsTopologyCommitPending || sender is not Border rect || rect.Tag is not DisplayTarget target)
        {
            return;
        }

        _dragTarget = target;
        _dragStartPoint = position;
        _dragStartOffsetXPx = _offsetXPx;
        _dragStartOffsetYPx = _offsetYPx;
        SavedHint.Visibility = Visibility.Collapsed;

        // 捕获升级到画布层（审核 P2-1）：矩形在重画时会被替换，元素级捕获随旧元素离开
        // 可视化树即释放；画布整个拖动期间是同一实例，捕获不掉，抬笔不在矩形上也能收到抬起。
        if (captureMouse)
        {
            LayoutCanvas.CaptureMouse();
        }
        else
        {
            LayoutCanvas.CaptureStylus();
        }
    }

    private void MoveDrag(Point position)
    {
        if (_dragTarget is not { } target || _anchor is not { } anchor)
        {
            return;
        }

        var anchorScale = DisplayLayoutGeometry.DpiScale(DpiOf(anchor));

        // 画布 px → DIP（÷比例）→ 物理像素（×锚系数）：吸附与落点全程物理口径（审核 P1-1）。
        // 位置沿桌面坐标走只有一种换算系数；被拖屏自己的 DPI 只影响画布上画多大。
        var deltaX = (position.X - _dragStartPoint.X) / _scale * anchorScale;
        var deltaY = (position.Y - _dragStartPoint.Y) / _scale * anchorScale;

        // 吸附候选与阈值都在物理像素口径（阈值 8 DIP × 锚系数，保持 DIP 手感）：
        // X/Y 独立判定——"右侧贴靠 + 顶边对齐"正是两轴各自吸附的结果。
        _offsetXPx = DisplayLayoutGeometry.SnapAxis(
            _dragStartOffsetXPx + deltaX,
            target.Bounds.Width,
            0,
            anchor.Bounds.Width,
            DisplayLayoutGeometry.SnapThresholdDip * anchorScale);
        _offsetYPx = DisplayLayoutGeometry.SnapAxis(
            _dragStartOffsetYPx + deltaY,
            target.Bounds.Height,
            0,
            anchor.Bounds.Height,
            DisplayLayoutGeometry.SnapThresholdDip * anchorScale);

        // 拖动中不重建子元素（Children.Clear 会释放画布捕获），只挪被拖矩形。
        UpdateDraggedRectPosition();
        UpdateOffsetLine();
    }

    /// <summary>拖动中的轻量重画：只更新被拖矩形的画布位置（换算参数已冻结，见类型 remarks）。</summary>
    private void UpdateDraggedRectPosition()
    {
        if (_dragRect is null || _anchor is not { } anchor)
        {
            return;
        }

        var anchorScale = DisplayLayoutGeometry.DpiScale(DpiOf(anchor));
        Canvas.SetLeft(_dragRect, (_offsetXPx / anchorScale - _originXDip) * _scale);
        Canvas.SetTop(_dragRect, (_offsetYPx / anchorScale - _originYDip) * _scale);
    }

    private void EndDrag()
    {
        if (_dragTarget is null)
        {
            return;
        }

        // 先清目标再放捕获：Release 会同步触发 LostMouseCapture，那里的守卫按"是否在拖动"分流。
        _dragTarget = null;
        LayoutCanvas.ReleaseMouseCapture();
        LayoutCanvas.ReleaseStylusCapture();

        // 保留拖动结果（N3）：抬起后若按物理位置回算，用户看到的是"拖了但没动"。
        // 真正的物理位置由「应用」接管——在那之前，周期复核也不许覆盖（_offsetDirty）。
        // 只有真的挪动过才置位：按下不动的松手不该让这个窗口此后永久停止跟随即时状态。
        if (_offsetXPx != _dragStartOffsetXPx || _offsetYPx != _dragStartOffsetYPx)
        {
            _offsetDirty = true;
        }

        Redraw(syncFromState: false);
    }

    /// <summary>捕获丢失（非正常抬起）：拖动作废，画布回到物理真值。</summary>
    /// <remarks>
    /// <b>首行必须判空</b>：正常抬起也会走 <see cref="EndDrag"/> → <c>ReleaseMouseCapture</c>，
    /// 那里已经清掉 <see cref="_dragTarget"/>；不判空就会把刚提交的拖动结果抹回物理位置。
    /// </remarks>
    private void OnCanvasCaptureLost(object sender, EventArgs e)
    {
        if (_dragTarget is null)
        {
            return;
        }

        _dragTarget = null;

        // 拖动作废：偏移回到物理真值，也就没有"未提交的意图"了。
        _offsetDirty = false;
        RestoreOffsetsFromState();
        Redraw();
        UpdateButtons();
    }

    // ------------------------------------------------------------ 按钮

    private async void OnApplyClick(object sender, RoutedEventArgs e)
    {
        if (_applying || _viewModel.IsTopologyCommitPending || _anchor is null)
        {
            return;
        }

        _applying = true;
        UpdateButtons();
        try
        {
            // 成功后视图模型发 TopologyChanged → 壳层倒计时（IsTopologyCommitPending=true），
            // 按钮保持禁用直到结算；失败已上报状态条，这里按回滚后的现状重画。
            var result = await _viewModel.ApplyLayoutFromEditorAsync(CurrentPhysicalOffset());

            // 只有成功才清位：失败时系统里的位置没变，用户的落点仍应留在画布上（可重试），
            // 一失败就回算等于把"这次没成"表现成"你刚才拖的没了"。
            if (result.Ok)
            {
                _offsetDirty = false;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 服务按契约不抛（SDS #81.2）；这条兜底针对 UI 自身缺陷，收敛到日志而不是崩窗口。
            UiLog.Error("display.layout", "apply layout failed", ex);
        }
        finally
        {
            _applying = false;
            RebuildFromService();
        }
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (_anchor is null)
        {
            return;
        }

        var offset = CurrentPhysicalOffset();
        _preferences.SaveDisplayLayoutOffset(new UiDisplayLayoutOffset(offset.X, offset.Y));

        // **不清位**：保存只写盘，系统里的位置没变。清位会让下一拍复核把画面跳回物理值，
        // 而"已保存"还亮着；用户接着点「应用」时提交的反而是那个物理值。
        // 所以"保存"与"应用"是两回事：只有后者真的改了系统位置，才轮到状态刷新接管偏移。
        SavedHint.Visibility = Visibility.Visible;
        UiLog.Write("display.layout", "layout offset saved");
    }

    private void OnResetClick(object sender, RoutedEventArgs e)
    {
        if (_anchor is null || _state is null)
        {
            return;
        }

        // 重置 = 回当前预设方向（视图模型里最后一次单选）并立即应用。
        // 偏移全程物理像素口径（审核 P1-1）：右 = 主屏物理宽，左 = −内置屏物理宽——
        // 不经任何 DPI 系数，混合 DPI 下"贴靠"才是真贴靠。
        if (ResolveBuiltIn(_state) is not { } builtIn)
        {
            return;
        }

        _offsetXPx = _viewModel.RelativeLayout == ExtendedLayout.BuiltInRight
            ? _anchor.Bounds.Width
            : -builtIn.Bounds.Width;
        _offsetYPx = 0;
        SavedHint.Visibility = Visibility.Collapsed;

        // 必须用 false：默认路径会用物理位置覆盖刚设好的预设偏移，"重置"于是永远无效（N3）。
        _offsetDirty = true;
        Redraw(syncFromState: false);
        OnApplyClick(sender, e);
    }

    private void UpdateButtons()
    {
        // 倒计时（pending 未结算）期间「应用」「重置」禁用：二次 apply-layout 会把
        // 未确认的拓扑又改一遍，回滚链的语义就断了。「保存」只写偏好文件，不禁。
        ApplyButton.IsEnabled = !_applying && !_viewModel.IsTopologyCommitPending && _anchor is not null;
        ResetButton.IsEnabled = ApplyButton.IsEnabled;
        SaveButton.IsEnabled = !_applying && _anchor is not null;
    }

    /// <summary>当前偏移：拖动/回算全程物理像素口径，直接取整即可（审核 P1-1）。</summary>
    private LayoutOffset CurrentPhysicalOffset() =>
        new((int)Math.Round(_offsetXPx), (int)Math.Round(_offsetYPx));

    /// <summary>偏移行：实时显示当前偏移数值（相对主屏锚的物理像素）。</summary>
    private void UpdateOffsetLine()
    {
        var offset = CurrentPhysicalOffset();
        var text = string.Create(
            CultureInfo.InvariantCulture,
            $"{(offset.X >= 0 ? "+" : string.Empty)}{offset.X}, {(offset.Y >= 0 ? "+" : string.Empty)}{offset.Y}");
        OffsetLine.Text = L("S.Settings.Display.LayoutEditor.Offset", ("offset", text));
    }

    // ------------------------------------------------------------ DPI 查询

    private uint DpiOf(DisplayTarget target)
    {
        if (_dpiCache.TryGetValue(target.GdiDeviceName, out var dpi))
        {
            return dpi;
        }

        dpi = QueryDpi(target);
        _dpiCache[target.GdiDeviceName] = dpi;
        return dpi;
    }

    /// <summary>按屏幕中心的物理坐标取最近显示器的有效 DPI；取不到按 96（1 DIP = 1 px）处理。</summary>
    private static uint QueryDpi(DisplayTarget target)
    {
        try
        {
            var point = new NativePoint
            {
                X = (target.Bounds.Left + target.Bounds.Right) / 2,
                Y = (target.Bounds.Top + target.Bounds.Bottom) / 2,
            };
            var monitor = MonitorFromPoint(point, MonitorDefaultToNearest);
            if (monitor == IntPtr.Zero)
            {
                return 96;
            }

            return GetDpiForMonitor(monitor, EffectiveDpi, out var dpiX, out _) == 0 ? dpiX : 96u;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            // 没有 shcore（老系统）：统一按 96 处理——画布比例略偏，但编辑功能不受阻。
            return 96;
        }
    }

    private const uint MonitorDefaultToNearest = 2;
    private const uint EffectiveDpi = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, uint type, out uint dpiX, out uint dpiY);

    /// <summary>与视图模型同一口径的取文案（窗口只在有 WPF 宿主时存在）。</summary>
    private static string L(string key, params (string Name, object? Value)[] arguments) =>
        LocalizedText.Format(key, arguments);
}
