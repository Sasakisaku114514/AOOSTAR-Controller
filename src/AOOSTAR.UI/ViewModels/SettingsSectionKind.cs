namespace AOOSTAR.UI.ViewModels;

/// <summary>
/// 设置页左侧一级菜单的四个分区（2026-11-30 用户裁决：左列竖排固定、右侧换内容）。
/// </summary>
/// <remarks>
/// 二级仍是分区内的卡片标题、三级是卡内设置行——本枚举只表示"右列现在显示哪一组卡片"。
/// 不用可见性重建控件：四个分区常驻逻辑树，切换只翻 Visibility，
/// 这样 <c>FindName</c> 与 UI 自动化锚点（uicap/探针靠它们）在切分区前后都拿得到。
/// </remarks>
public enum SettingsSectionKind
{
    /// <summary>显示与触控（显示卡 + 触控卡）。</summary>
    Display,

    /// <summary>软件与行为（软件卡 + 语言卡）。</summary>
    Software,

    /// <summary>语言（2026-11-30 独立成一级：切语言是高频动作，不该藏在软件卡下面）。</summary>
    Language,

    /// <summary>硬件与诊断（显示切换 / 相对位置 / 风扇 / 机型 / 诊断）。</summary>
    Hardware,

    /// <summary>关于（品牌 + 版本）。</summary>
    About,
}
