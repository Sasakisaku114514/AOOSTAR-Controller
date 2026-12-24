using AOOSTAR.Domain;

namespace AOOSTAR.UI.ViewModels;

/// <summary>
/// 主窗口与悬浮框各自的可见性（<see cref="FloatingVisibilityPolicy"/> 的输出）。
/// </summary>
/// <param name="ShowMainWindow">主窗口是否应当可见。</param>
/// <param name="ShowFloatingWidget">悬浮框是否应当可见。</param>
internal readonly record struct FloatingChrome(bool ShowMainWindow, bool ShowFloatingWidget);

/// <summary>
/// "仅外接 + 悬浮框开关" → 哪一个界面应当可见（M13-C 决策表，纯函数）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么抽成纯函数</b>：这条表的每一行都是一次"用户还有没有入口"的判断，
/// 而入口丢掉的形态（主窗口隐藏、悬浮框又没开）在真机上表现为"程序还在跑但屏幕上什么都没有"，
/// 除了重装没有别的自救手段。决策必须能被逐行钉住，不能只在窗口事件流里口口相传。
/// </para>
/// <para>
/// <b>第三列与第四列永远是互补的</b>：不能出现两个都隐藏。仅外接且开关关闭时主窗口<b>必须</b>
/// 留在屏幕上——这就是恢复路径：用户关掉悬浮框之后，主窗口是他唯一的入口（托盘在 Win11
/// 会被折进溢出区，不能当唯一入口）。
/// </para>
/// </remarks>
internal static class FloatingVisibilityPolicy
{
    /// <summary>按生效拓扑与悬浮框开关决定两个窗口的可见性。</summary>
    /// <param name="topology">当前<b>生效</b>拓扑（不是用户尚未应用的选中值）。</param>
    /// <param name="widgetEnabled">设置页"显示悬浮框"开关。</param>
    /// <param name="windowed">是否处于窗口化模式；排障窗口必须始终显示主界面。</param>
    /// <returns>决策结果（两列不会同时为 false）。</returns>
    public static FloatingChrome Decide(TopologyKind topology, bool widgetEnabled, bool windowed = false) =>
        !windowed && topology == TopologyKind.ExternalOnly && widgetEnabled
            ? new FloatingChrome(ShowMainWindow: false, ShowFloatingWidget: true)
            : new FloatingChrome(ShowMainWindow: true, ShowFloatingWidget: false);
}
