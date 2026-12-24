using System.Windows.Controls;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.Views.Pages;

/// <summary>
/// 数据页占位（总览 / CPU / GPU / 存储）：只显示"本页将提供什么"，不显示任何读数。
/// </summary>
/// <remarks>
/// <para>
/// 一个类服务四个页签：三个数据页将来各自接系统服务，接入前它们的界面内容完全相同，
/// 唯一的差别是标题与"将提供什么"这一句。为四个页各写一份 XAML 只会让同一份排版出现四份。
/// </para>
/// <para>
/// <b>文案纪律</b>：这里不出现任何内部措辞（里程碑代号、批次号、"本轮"之类）。
/// 用户看到的只有两句话——"以后这里有什么"和"为什么现在是空的"。
/// </para>
/// </remarks>
public partial class PlaceholderPage : UserControl
{
    /// <summary>
    /// 四个数据页共用的未接入说明。
    /// </summary>
    /// <remarks>
    /// 只写"缺什么、去哪里能用现有功能"，不写"哪一批会做"：交付节奏对用户没有意义，
    /// 而"现在能做什么"有意义。
    /// </remarks>
    public static string NotConnectedNote => LocalizedText.Format("S.Placeholder.ServiceRequired");

    /// <summary>构造。</summary>
    /// <param name="title">页签标题。</param>
    /// <param name="summary">本页将提供的内容（一句话，具体到读数项）。</param>
    public PlaceholderPage(string title, string summary)
    {
        InitializeComponent();
        TitleLabel.Text = title;
        SummaryLabel.Text = summary;
        NoteLabel.Text = NotConnectedNote;
    }

    /// <summary>页名（用例据此断言文案不含内部措辞）。</summary>
    internal string TitleText => TitleLabel.Text;

    /// <summary>本页将提供什么（用例据此断言文案不含内部措辞）。</summary>
    internal string SummaryText => SummaryLabel.Text;

    /// <summary>未接入说明（用例据此断言四页同句）。</summary>
    internal string NoteText => NoteLabel.Text;
}
