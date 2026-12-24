using System.Windows;
using System.Windows.Controls;

namespace AOOSTAR.UI.Themes;

/// <summary>
/// 给"纯字符串内容"的 <see cref="ContentPresenter"/> 补上省略号（UI 2.0 审核 I-09②）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不能只写 <c>TextTrimming="CharacterEllipsis"</c></b>：<see cref="ContentPresenter"/>
/// 自己<b>没有</b> TextTrimming 这个属性；字符串内容会被它内部生成一个 <see cref="TextBlock"/>，
/// 而那个 TextBlock 的隐式样式<b>解析不到模板级资源</b>（实测：在 <c>ControlTemplate.Resources</c>
/// 里放一条 <c>Style TargetType="TextBlock"</c>，生成出来的 TextBlock 上 <c>Style</c> 仍是 null，
/// <c>TextTrimming</c> 仍是 None）。<c>TextTrimming</c> 也不是可继承属性（实测
/// <c>FrameworkPropertyMetadata.Inherits = false</c>），所以设在模板根上也传不下去。
/// </para>
/// <para>
/// <b>为什么不用 <c>TextBlock</c> 直接替换</b>：ComboBox 的选中项既可能是字符串，也可能是
/// <c>DisplayMemberPath</c> 生成的模板内容（风扇页的配置名就是这种）。换成 TextBlock 会让
/// 第二种场景显示类型名，而 <c>ControlTemplateTests</c> 专门盯着这条。
/// </para>
/// <para>
/// <b>为什么不去改全局 <c>TextBlock</c> 样式</b>：那会给全站每一个 TextBlock 打开截断，
/// 需要换行的说明文字会突然变成一行省略号——为一个下拉框改全站排版是本末倒置。
/// </para>
/// </remarks>
public class TrimmingContentPresenter : ContentPresenter
{
    /// <inheritdoc />
    protected override void OnVisualChildrenChanged(DependencyObject? visualAdded, DependencyObject? visualRemoved)
    {
        base.OnVisualChildrenChanged(visualAdded, visualRemoved);

        // ContentPresenter 只在内容真的是字符串时才生成 TextBlock；模板化内容走
        // ContentTemplate，不会命中这里（它们的截断由模板自己决定）。
        if (visualAdded is TextBlock text)
        {
            text.TextTrimming = TextTrimming.CharacterEllipsis;
        }
    }
}
