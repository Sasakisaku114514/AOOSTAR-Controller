using System.Windows.Controls;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// 哔哔啵啵抽屉的内容（M15，SDS §3）：输入框 + [说！] / [下载 WAV] + 来源标注。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么没有 code-behind 逻辑</b>：本控件是纯绑定视图——草稿、命令、结果全在
/// <see cref="ViewModels.SettingsViewModel"/>（BibiBoboText 与四个命令），
/// 没有任何"视觉态"（风扇抽屉的确认态那种）需要留在局部。
/// </para>
/// <para>
/// <b>为什么打开时不恢复上次的输入</b>：α 简化（SDS §3），打开抽屉一律预填默认文案——
/// 裁决已登记，不改偏好结构去多存一份草稿。
/// </para>
/// </remarks>
public partial class BibiBoboBox : UserControl
{
    /// <summary>构造。</summary>
    public BibiBoboBox()
    {
        InitializeComponent();
    }
}
