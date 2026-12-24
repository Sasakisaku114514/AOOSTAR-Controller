using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AOOSTAR.UI.ViewModels;
using AOOSTAR.UI.Views.Controls;

namespace AOOSTAR.UI.Views.Pages;

/// <summary>
/// 风扇页（UI 2.0 §4.5A 主页 / §4.5B 编辑器）：两级视图 + 曲线点双向同步 + 精确输入。
/// </summary>
/// <remarks>
/// <para>
/// <b>code-behind 只保留"必须在视图层"的三件事</b>：把 <see cref="DutyCurveEditor"/> 的点移动
/// 翻译成 <see cref="FanControlViewModel.MovePoint"/>、把点集变化推回控件、以及数值键盘的开合。
/// 级切换、脏守卫、合法域裁决、配置库全部在视图模型里——视图只照着画。
/// </para>
/// <para>
/// <b>为什么同步要双向且"以视图模型为准"</b>：控件不知道单调/斜率/硬件窗口三条约束，
/// 它只会把手指位置换成占空比。写回失败时若只让控件画着自己那一版，屏幕上是"拖得动"、
/// 发出去的是另一条曲线（两者差一个百分比都可能被服务端判 <c>curve:slope</c>）。
/// 所以任何一次 <see cref="FanControlViewModel.MovePoint"/> 返回 <c>false</c>，都用视图模型的点集重画。
/// </para>
/// </remarks>
public partial class FanPage : UserControl
{
    private FanControlViewModel? _viewModel;

    /// <summary>
    /// <see cref="PushPoints"/> 重灌期间为 true：<c>SetPoints</c> 会回发 <c>PointsChanged</c>，
    /// 不吞掉这次回波，<see cref="OnEditorPointsChanged"/> 会再次重灌并无限递归。
    /// </summary>
    private bool _syncingPoints;

    /// <summary>构造。</summary>
    public FanPage()
    {
        InitializeComponent();

        DataContextChanged += OnDataContextChanged;

        // 页面是**缓存单例**（MainWindow 只换 PageView.Content，不重建页面），所以 Unloaded 之后
        // 一定还会有下一次 Loaded。少了这一行，第二次进风扇页时 _viewModel 仍是 null：
        // 拖动、键盘、推送全部静默 return，界面上"能看不能改"且没有任何报错。
        // 也不能指望 DataContextChanged：那次变化只发生在装配页面时（CreatePages 里赋值一次），
        // 之后换页只动 PageView.Content，绑定上下文一个字都不变。
        Loaded += (_, _) => Attach(DataContext as FanControlViewModel);
        Unloaded += OnUnloaded;

        // 四个事件都挂在控件上而不是用绑定：点的拖动与点按是手势（只有控件拿得到），
        // PointsChanged 是"一次手势结束"的收尾信号（端点横拖的弹回靠它），
        // 而数值键盘的 Confirmed 是"字符串进、数值出"的一次转换，绑定表达不了。
        Editor.PointMoved += OnPointMoved;
        Editor.PointsChanged += OnEditorPointsChanged;
        Editor.PointActivated += OnPointActivated;
        DutyPad.Confirmed += OnDutyConfirmed;

        // 触摸的归属在**窗口层**判定（MainWindow.OnWindowPreviewTouchDown，B2 真机结论）：
        // 页内 PreviewTouchDown 再改 PanningMode 已经来不及——ScrollViewer 的平移更早拿走了
        // TouchDevice，表现为"拖不动、页面在滚"（2026-11-11 用户实测）。这里的三个页内处理器
        // 曾作为"双保险"，但它们与窗口层做的完全是同一件事，且是被证伪的那条时机，
        // 已随 B3a-2 审核 P1-1 删除；离页还原由 OnUnloaded 兜底。
    }

    // ------------------------------------------------------------------ 上下文

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is FanControlViewModel viewModel)
        {
            Attach(viewModel);
            return;
        }

        // 上下文被摘掉（占位页/重建）：订阅必须跟着断，否则旧视图模型会继续往已不在屏幕上的
        // 控件里推点集。
        DetachViewModel();
    }

    /// <summary>
    /// 接上视图模型（<b>幂等</b>：同一实例重复调用直接返回）。
    /// </summary>
    /// <param name="viewModel">新的上下文；<c>null</c> 不做事（摘除走 <see cref="DetachViewModel"/>）。</param>
    /// <remarks>
    /// <para>
    /// <b>为什么"同一实例直接 return"而不是先摘再挂</b>：<c>DataContextChanged</c> 与
    /// <c>Loaded</c> 会先后到达（同一次进页两条都走），不判重就会把订阅摘掉又挂上——
    /// 订阅本身无碍，但 <c>PushPoints</c> 会在每次进页的头几个布局轮次里重复执行，
    /// 而 <c>SetPoints</c> 是整份重建，正在拖动的点会被打回上一帧。
    /// </para>
    /// <para>
    /// <b>为什么挂上之后必须立刻推一次点集</b>：编辑器控件是快照式的，它保留的是上一次
    /// 进页时的点集；两次进页之间用户可能在别处（预设/配置）改过曲线。
    /// </para>
    /// </remarks>
    private void Attach(FanControlViewModel? viewModel)
    {
        if (viewModel is null || ReferenceEquals(viewModel, _viewModel))
        {
            return;
        }

        DetachViewModel();

        _viewModel = viewModel;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.CurvePoints.CollectionChanged += OnCurvePointsChanged;
        PushPoints(viewModel);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachViewModel();

        // 换页时收掉浮层：键盘/确认条挂在"这一刻的页面"上，页面没了它们还在，
        // 回来时就是一条指着旧选中项的确认条。
        DutyPad.IsOpen = false;
        ReturnConfirm.Reset();
        SetPagePanning(PanningMode.VerticalOnly);
    }

    // ------------------------------------------------------------------ 手势

    /// <summary>改外层滚动容器的手势策略；找不到（单独构造的用例）就什么都不做。</summary>
    /// <remarks>
    /// <b>只服务于离页兜底</b>（<see cref="OnUnloaded"/>）：手势开始/结束的归属判定在窗口层，
    /// 页内不再挂 PreviewTouchDown/Up（B3a-2 审核 P1-1：那条路径已被真机证伪）。
    /// 必须是 <see cref="ScrollViewer"/> 自己持有的那份 <c>PanningMode</c>：写在页面元素上是
    /// 附加属性，既不报错也不生效。
    /// </remarks>
    private void SetPagePanning(PanningMode mode)
    {
        DependencyObject? node = this;
        while (node is not null)
        {
            if (node is ScrollViewer scroll)
            {
                scroll.PanningMode = mode;
                return;
            }

            node = VisualTreeHelper.GetParent(node);
        }
    }

    private void DetachViewModel()
    {
        if (_viewModel is not { } viewModel)
        {
            return;
        }

        viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        viewModel.CurvePoints.CollectionChanged -= OnCurvePointsChanged;
        _viewModel = null;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel is not { } viewModel)
        {
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(FanControlViewModel.IsEditorOpen):
                if (viewModel.IsEditorOpen)
                {
                    // 进入二级：把当前点集灌进画布（主页期间控件是隐藏的，省掉每秒重画）。
                    PushPoints(viewModel);
                }
                else
                {
                    // 退出二级：键盘必须跟着关（它指着一条已经不在编辑的曲线）。
                    DutyPad.IsOpen = false;
                }

                break;

            case nameof(FanControlViewModel.CurvePoints):
                // 集合实例本身不变，但"点集被整体换掉"这一拍也可能走这条通知（预置/载入配置）。
                PushPoints(viewModel);
                break;
        }
    }

    /// <summary>点集增删（加点/删点/载入配置/预设模板）：控件是快照式的，必须整份重灌。</summary>
    private void OnCurvePointsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_viewModel is { IsEditorOpen: true } viewModel)
        {
            PushPoints(viewModel);
        }
    }

    /// <summary>把视图模型的点集推进控件（唯一入口，避免三处各写一次投影）。</summary>
    /// <remarks>
    /// <c>SetPoints</c> 自身会发 <c>PointsChanged</c>；重灌引发的这次回波必须吞掉
    /// （<see cref="_syncingPoints"/>），否则 OnEditorPointsChanged → PushPoints →
    /// SetPoints → PointsChanged 会自我递归。
    /// </remarks>
    private void PushPoints(FanControlViewModel viewModel)
    {
        _syncingPoints = true;
        try
        {
            Editor.SetPoints(viewModel.CurvePoints.Select(point => new DutyPoint(point.TempC, point.DutyPercent)));
        }
        finally
        {
            _syncingPoints = false;
        }
    }

    // ------------------------------------------------------------------ 曲线点

    /// <summary>拖动/微调后写回视图模型；被约束拒绝或**被夹紧**时按视图模型重画，避免两边漂移。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么"返回 true"也要比对</b>：<see cref="FanControlViewModel.MovePoint"/> 的 true 只表示
    /// "点集确实变了"，改后的占空比可能被硬件窗口/单调/斜率夹到另一个值。只认返回值的话，
    /// 控件会继续把手指位置画在屏幕上，而发出去的是被夹紧后的另一条曲线——
    /// 用户看到"拖到 80%"，实际下发 55%，两者在画布上永久分叉。
    /// </para>
    /// <para>
    /// <b>为什么必须按值比较而不是每次无条件重画</b>：拖动过程中一次移动会连发几十个
    /// PointMoved；无条件 <c>PushPoints</c> 会把控件正在拖的那个点每帧打回上一拍的位置，
    /// 表现为点"粘手"、画面抖。只有真的没落到手指位置（拒绝或被夹紧）时才整份重灌。
    /// </para>
    /// <para>
    /// <b>为什么"拒绝但占空比无变化"要短路</b>：这只在端点纯横拖时发生——端点温度由
    /// <see cref="FanControlViewModel.MovePoint"/> 按 SDS §7.4 钉死（首 30/末 100，产品规则），
    /// 温度、占空比都没变的"无变化"早退返回 false。此时若每帧 PushPoints 整份重灌，
    /// 这次手势每帧要做两遍全量重建（编辑器写一遍 + 弹回一遍）。编辑器层面的临时横向偏移
    /// 由拖动收尾的 <see cref="OnEditorPointsChanged"/> 一次性弹回——端点横拖的最终效果=弹回。
    /// </para>
    /// </remarks>
    private void OnPointMoved(object? sender, DutyPointMovedEventArgs e)
    {
        if (_viewModel is not { } viewModel ||
            e.Index < 0 ||
            e.Index >= viewModel.CurvePoints.Count)
        {
            return;
        }

        // 控制权已不在本应用时，拖动一律不收：静默拒绝 + 整份重灌会让用户看到"点粘手"，
        // 而真实原因是"你现在没有编辑权"（丢权瞬间，下一拍会被踢回主页并给出提示）。
        if (!viewModel.CanEditPoints)
        {
            return;
        }

        // 横向拖动补齐后（V-B2-1"横向同理"），温度不再恒取视图模型里的旧值：
        // 控件已经把水平位移换算、吸附并钳制过了（ClampTemp 含全局边界与邻居 ≥2 ℃），
        // 这里原样交给 MovePoint 做合法域裁决。
        if (!viewModel.MovePoint(e.Index, e.TemperatureC, e.DutyPercent)
            && Math.Abs(viewModel.CurvePoints[e.Index].DutyPercent - e.DutyPercent) <= 0.01)
        {
            // 端点纯横拖（或事件值本就与现值一致的抖动）：不做每帧整份重灌，
            // 收尾弹回见 OnEditorPointsChanged。占空比差着的拒绝（斜率窗口为空）不在其列。
            return;
        }

        var point = viewModel.CurvePoints[e.Index];
        if (Math.Abs(point.DutyPercent - e.DutyPercent) <= 0.01
            && Math.Abs(point.TempC - e.TemperatureC) <= 0.01)
        {
            return;   // VM 原样接受：控件画的就是 VM 收下的值，无需修正
        }

        // 被夹紧或拒绝：按视图模型重画，避免两边漂移。
        PushPoints(viewModel);
    }

    /// <summary>
    /// 拖动收尾（EndInteraction）：把显示与视图模型逐点核对，有漂移就弹回一次。
    /// </summary>
    /// <remarks>
    /// 常规拖动/± 微调的收尾两边本就一致（逐帧写回已对齐），核对不中即零开销返回；
    /// 端点纯横拖因为按帧短路（见 <see cref="OnPointMoved"/>），收尾时端点温度还停在
    /// 编辑器层面的临时偏移上——这里把它钉回 30/100（SDS §7.4 产品规则的最终裁决）。
    /// </remarks>
    private void OnEditorPointsChanged(object? sender, EventArgs e)
    {
        if (_syncingPoints || _viewModel is not { } viewModel)
        {
            return;
        }

        var displayed = Editor.Points;
        var curve = viewModel.CurvePoints;
        if (displayed.Count != curve.Count)
        {
            PushPoints(viewModel);
            return;
        }

        for (var i = 0; i < displayed.Count; i++)
        {
            if (Math.Abs(displayed[i].TemperatureC - curve[i].TempC) > 0.01
                || Math.Abs(displayed[i].DutyPercent - curve[i].DutyPercent) > 0.01)
            {
                PushPoints(viewModel);
                return;
            }
        }
    }

    /// <summary>点按已选中的点或其数值标签：打开数字键盘做精确输入（§2.3）。</summary>
    private void OnPointActivated(object? sender, int index)
    {
        if (_viewModel is not { } viewModel ||
            index < 0 ||
            index >= viewModel.CurvePoints.Count)
        {
            return;
        }

        var duty = viewModel.CurvePoints[index].DutyPercent.ToString("0", CultureInfo.InvariantCulture);
        DutyProbe.Text = duty;

        // 先 Open 再写 Text：Open 会从 Target 读初始值，顺序反了会被它覆盖回旧串。
        DutyPad.Open(DutyProbe);
        DutyPad.Text = duty;
    }

    /// <summary>键盘确认：把占空比交给视图模型（钳制与合法域裁决都在那里）。</summary>
    private void OnDutyConfirmed(object? sender, string text)
    {
        if (_viewModel is not { } viewModel)
        {
            return;
        }

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var duty))
        {
            return;
        }

        // 无论返回值都要按视图模型重灌（2026-11-13 审核 P1-1）：返回 true 只代表"点集变了"，
        // 不代表"用户输入被原样接受"——被硬件窗口/斜率/单调夹紧时，VM 里是 30 而键盘上敲的是 25；
        // 只在 false 时重灌会让屏幕停在 25、下发 30，正是本文件 remarks 要防的"两处真相"。
        viewModel.SetSelectedPointDuty(duty);
        PushPoints(viewModel);
    }

    /// <summary>「交还固件」：只武装就地确认条，不直接执行（L2 两段式）。</summary>
    private void OnReturnFirmwareClick(object sender, RoutedEventArgs e) => ReturnConfirm.Arm();
}
