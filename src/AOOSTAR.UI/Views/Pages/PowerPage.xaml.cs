using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AOOSTAR.UI.Views.Pages;

/// <summary>
/// 功耗页（SDS v1.2 §8.8/§8.9；B3a 重排）。数据上下文是 <see cref="ViewModels.PowerViewModel"/>，由壳层注入。
/// </summary>
/// <remarks>
/// <para>
/// 写入入口（三档 / 自定义）全部经由视图模型转发给
/// <see cref="Services.Ipc.IPowerControlSource"/>，页面自己不持有任何 <c>power.apply</c> 通路。
/// 一旦这里出现 <c>power.apply</c> 的直调，写入就绕开了 VM 的连点防护与确认流程——那是最糟的旁路。
/// </para>
/// <para>
/// <b>这里不再挂滑块的触摸处理器</b>（B3a-2 审核 P1-1）：页内 PreviewTouchDown 改
/// <c>PanningMode</c> 是本仓真机证伪过的做法——ScrollViewer 的平移更早拿走了 TouchDevice，
/// 滑块会表现为"拖不动、页面在滚"。手势归谁由壳层 <c>MainWindow.OnWindowPreviewTouchDown</c>
/// 判定（它认曲线画布与滑块），本页只保留"离页时把平移还原"这一件兜底。
/// </para>
/// </remarks>
public partial class PowerPage : UserControl
{
    /// <summary>壳层切页时使用的滚动策略（离页兜底要还原成它）。</summary>
    private const PanningMode DefaultPagePanning = PanningMode.VerticalOnly;

    /// <summary>构造。</summary>
    public PowerPage()
    {
        InitializeComponent();

        // 离页兜底：手势在按下与抬手之间完成时壳层一定会恢复，但如果用户手指还按在滑块上
        // 就被切走（或窗口被覆盖），这一页已经不在树上，恢复靠这一条。
        Unloaded += OnUnloaded;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => SetPagePanning(DefaultPagePanning);

    /// <summary>改外层滚动容器的手势策略；找不到（单独构造的用例）就什么都不做。</summary>
    /// <remarks>
    /// 必须是 <see cref="ScrollViewer"/> 自己持有的那份 <c>PanningMode</c>：写在页面或滑块上
    /// 是附加属性，既不报错也不生效（FanPage 的同一处注释记过这条坑）。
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
}
