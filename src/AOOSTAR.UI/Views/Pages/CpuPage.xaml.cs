using System.Windows.Controls;

namespace AOOSTAR.UI.Views.Pages;

/// <summary>CPU 页（占用率 / 温度 / 封装功率 / 当前核心频率）。</summary>
/// <remarks>
/// 文本全部来自 <c>CpuViewModel</c>；页面不取数、不换算单位。
/// 2026-12-01 用户裁决：逐核频率折叠区整块删除——原先那套"sticky 表头"逻辑（监听
/// PageScroll 平移列名行）随区块一起下线，页面回到纯声明式，没有 code-behind 逻辑。
/// </remarks>
public partial class CpuPage : UserControl
{
    /// <summary>构造。</summary>
    public CpuPage() => InitializeComponent();
}
