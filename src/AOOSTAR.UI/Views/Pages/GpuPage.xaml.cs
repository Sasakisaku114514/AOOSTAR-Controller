using System.Windows.Controls;

namespace AOOSTAR.UI.Views.Pages;

/// <summary>GPU 页（逐卡：型号 / 占用 / 显存 / 有读数时的温度与功率）。</summary>
/// <remarks>
/// 判据全部在视图模型：没有读数 = 该行不渲染（本机的两张卡确实没有温度/功率传感器）；
/// 核显标签来自服务端的硬件事实（白名单命中），不是页面猜的。
/// </remarks>
public partial class GpuPage : UserControl
{
    /// <summary>构造。</summary>
    public GpuPage() => InitializeComponent();
}
