using System.Collections.Immutable;

namespace AOOSTAR.Application.Display;

/// <summary>
/// 桌面坐标下的一个点（<b>物理像素</b>，与 <see cref="DisplayRect"/> 同一坐标系）。
/// </summary>
/// <remarks>
/// 单独一个类型而不是 <c>(int X, int Y)</c> 元组：落点是冷却表的主键的一部分
/// （<c>(hwnd, 落点)</c> 幂等），元组做字典键时一旦某处写成 <c>(Y, X)</c> 顺序颠倒，
/// 编译期完全看不出来，只会在运行期变成"冷却永远不命中"。
/// </remarks>
public readonly record struct DisplayPoint(int X, int Y);

/// <summary>
/// 一个候选窗口的只读投影（SDS §5.6 纯函数层的<b>唯一</b>输入）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么把 Win32 查询结果拆成这么多个 bool 再传进来</b>：判定规则要能在 395 上全分支单测，
/// 而 <c>IsWindowVisible</c>/<c>IsIconic</c>/<c>GetWindow(GW_OWNER)</c> 这些调用在没窗口的测试进程里
/// 只能返回 0。把"事实采集"（执行层）与"判定"（本层）切开之后，
/// 每条排除规则都能用一行构造出来的窗口断言，不必真去开一个记事本。
/// </para>
/// <para>
/// <b><see cref="Handle"/> 只作主键</b>：它既是冷却表的主键，也是"同一窗口"的身份；
/// 句柄数值<b>不进日志</b>（#76.1，句柄会被回收、跨会话无意义），证据里只出现类名与落点。
/// </para>
/// </remarks>
/// <param name="Handle">窗口句柄（仅作幂等主键）。</param>
/// <param name="ClassName">窗口类名（白名单判据；<c>GetClassName</c> 的结果）。</param>
/// <param name="Title">窗口标题（仅进诊断输出，不参与判定）。</param>
/// <param name="Rect">窗口在桌面坐标下的矩形（物理像素，含标题栏与边框）。</param>
/// <param name="IsVisible">是否可见（<c>IsWindowVisible</c>）。</param>
/// <param name="IsMinimized">是否最小化（<c>IsIconic</c>）。最小化的窗口<b>没有</b>有效矩形，搬它没有意义。</param>
/// <param name="IsMaximized">是否最大化（<c>IsZoomed</c>）。<b>最大化窗口搬走会退回普通尺寸</b>
/// （<c>SetWindowPos</c> 对 zoomed 窗口先做还原语义），用户丢失自己的窗口状态。</param>
/// <param name="IsTopLevel">是否顶层窗口（<c>GetAncestor(hwnd, GA_ROOT) == hwnd</c>）。</param>
/// <param name="IsOwned">是否带 Owner（<c>GetWindow(hwnd, GW_OWNER) != 0</c>）。</param>
/// <param name="IsToolWindow">是否 <c>WS_EX_TOOLWINDOW</c>（不搬，理由见 <see cref="ScreenGuardPolicy.ShouldConsider"/>）。</param>
/// <param name="IsSameProcess">是否本进程窗口（AOOSTARController 自己的窗口永远不搬）。</param>
public readonly record struct GuardWindow(
    nint Handle,
    string ClassName,
    string? Title,
    DisplayRect Rect,
    bool IsVisible,
    bool IsMinimized,
    bool IsMaximized,
    bool IsTopLevel,
    bool IsOwned,
    bool IsToolWindow,
    bool IsSameProcess);

/// <summary>
/// 一次搬运的留痕（<see cref="ScreenGuardPolicy.IsInCoolDown"/> 的输入，SDS §5.6「冷却与终态」）。
/// </summary>
/// <param name="Handle">被搬的窗口句柄。</param>
/// <param name="Landing">当时的落点。冷却按 <c>(hwnd, 落点)</c> 而不是只按 <c>hwnd</c>：
/// 用户把窗口拖到<b>另一个</b>角落时应当立刻处理，不能因为"这个句柄刚搬过"就放任它压在内置屏上。</param>
/// <param name="AtTicks">搬运时刻（100 ns 计数，见 <see cref="ScreenGuardPolicy.CoolDownTicks"/>）。</param>
public readonly record struct GuardCooldown(nint Handle, DisplayPoint Landing, long AtTicks);

/// <summary>
/// L3 净空守护的判定规则（SDS §5.6 / §5.10，<b>纯函数</b>，395 可全分支单测）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么单拎一层出来</b>：执行层（<c>src/AOOSTAR.UI/Services/ScreenGuard.cs</c>，<b>尚未实现</b>）
/// 须装 <c>SetWinEventHook</c>、须 <c>Post</c> 到下一拍、须真的 <c>SetWindowPos</c>——那些在 395 上一条都跑不了；
/// 而"这个窗口该不该搬""搬到哪里"恰恰是最容易错、也最容易静默错的部分（搬错一次就是黑窗或卡死别人的程序）。
/// 因此本类<b>只算不做</b>：不读全局状态、不碰 Win32、不发消息。
/// </para>
/// <para>
/// <b>探针与执行层同源</b>（SDS §5.10）：<c>tools/AOOSTAR.DisplayGuardProbe</c> 直接调用本类，
/// 不允许复制一份白名单——两份实现漂移时，探针说"干净"而应用仍在搬，是最坏的一种"证据"。
/// </para>
/// <para>
/// <b>本类不判断"搬完是否仍相交"</b>：那是搬完之后拿<b>新矩形</b>再调一次
/// <see cref="Intersects"/> 的事；给出 <c>guard-giveup</c> → 最小化的降级动作须由执行层（未实现）执行
/// （纯函数里发不了 <c>PostMessage</c>）。
/// </para>
/// </remarks>
public static class ScreenGuardPolicy
{
    /// <summary>落点到外接屏边缘的内边距（物理像素）。</summary>
    /// <remarks>
    /// 8 px 不是为了好看：贴边 0 时窗口边框与屏边缘重合，<c>DwmGetWindowAttribute</c> 的阴影
    /// 会被裁掉一像素，用户看到的是"窗口没有边框"。8 也远小于常见的拖动误触范围。
    /// </remarks>
    public const int LandingInset = 8;

    /// <summary>同一角落连续搬运时的阶梯偏移（物理像素）。</summary>
    public const int StackOffset = 24;

    /// <summary>阶梯层数上限；第 <c>8</c> 层回绕到第 <c>0</c> 层（SDS §5.6「层叠」）。</summary>
    /// <remarks>
    /// 8 层 = 168 px 的阶梯行程：贴左侧落点（<see cref="ExtendedLayout.BuiltInRight"/>）是斜向
    /// 168 px × 168 px；贴右侧落点（<c>BuiltInLeft</c>）时 X 已经顶到外接屏右边界，
    /// <see cref="ClampIntoViewport"/> 会把 X 钳回去，实际只有 Y 走满 168 px。
    /// 再往上堆只会把窗口推出屏幕，反而要靠钳位把它们全压回同一点——那时阶梯就失效了。
    /// </remarks>
    public const int StackLayers = 8;

    /// <summary>冷却时长（5 s），单位与 <see cref="GuardCooldown.AtTicks"/> 相同的 100 ns 计数。</summary>
    /// <remarks>
    /// <para>
    /// 5 s 是 SDS §5.6 钉死的值：短于一次"用户把窗口拖回来 + 松手 + 再看一眼"的往返，
    /// 长了则用户拖回后要干等，观感是"这程序把我窗口锁死了"。
    /// </para>
    /// <para>
    /// <b>时间单位必须由调用方统一</b>：<see cref="IsInCoolDown"/> 只做减法，不知道 <c>nowTicks</c> 从哪来。
    /// 执行层（未实现）须统一用 <see cref="DateTime.UtcNow"/> 的 <c>Ticks</c>，或用 <c>Stopwatch</c> 的
    /// <c>ElapsedTicks / Stopwatch.Frequency × TimeSpan.TicksPerSecond</c> 换算到同一单位；
    /// <b>不要</b>混用 <c>Environment.TickCount64</c>（毫秒），也<b>不要</b>把
    /// <see cref="TimeProvider.GetTimestamp"/> 的返回值直接当 Ticks 用——它的单位是
    /// <c>TimeProvider.TimestampFrequency</c>（不是 10^7/s），与本常量差 1–3 个数量级，
    /// 冷却会静默变成几毫秒或几天。
    /// </para>
    /// </remarks>
    public const long CoolDownTicks = 5 * TimeSpan.TicksPerSecond;

    /// <summary>
    /// 永不搬运的窗口类名（11 项，应用与探针同源，SDS §5.6）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>逐项理由（每一项都是实机踩出来的，删任何一条都会复现一个具体故障）</b>：
    /// </para>
    /// <list type="bullet">
    /// <item><description><c>Shell_TrayWnd</c> / <c>Shell_SecondaryTrayWnd</c>：任务栏本体。搬它会撕裂工作区计算。</description></item>
    /// <item><description><c>Progman</c> / <c>WorkerW</c>：桌面图标层与壁纸层。搬它等于把整个桌面挪走。</description></item>
    /// <item><description><c>MultitaskingViewFrame</c>：任务视图（Win+Tab）的宿主，搬它会让视图错位并卡在"半开"。</description></item>
    /// <item><description><c>XamlExplorerHostIslandWindow</c>：Win11 的 XAML 岛宿主（开始菜单/搜索/小组件都寄生在这里）。</description></item>
    /// <item><description><b><c>ApplicationFrameWindow</c> 与 <c>Windows.UI.Core.CoreWindow</c> 必须成对</b>：
    /// UWP 应用是"frame（外框，负责阴影与标题栏）+ core window（内容，负责渲染）"两层。
    /// 只白名单 frame 而让 core window 被搬，两层错位——用户看到的是<b>一块黑窗</b>：
    /// 内容层移走了，外框留在原地。</description></item>
    /// <item><description><c>ForegroundStaging</c>：前台化过程中的暂存窗口。<b>不可搬</b>——
    /// 它参与"把目标窗口压到任务栏之上"的前台化流程，挪动它会破坏前台化，表现为任务栏盖不住全屏窗口。</description></item>
    /// <item><description><c>NotifyIconOverflowWindow</c>：托盘溢出面板，位置由 Shell 算，搬完下次弹出还是原位。</description></item>
    /// <item><description><c>tooltips_class32</c>：提示气泡。它随鼠标出现，搬走等于"提示永远不跟着鼠标"。</description></item>
    /// </list>
    /// <para>
    /// <b>比对本就大小写不敏感</b>：<c>FindWindow</c> 的类名匹配是大小写不敏感的，
    /// 这里跟随同一语义，避免"探针认得出、执行层认不出"这种半吊子一致。
    /// </para>
    /// </remarks>
    private static readonly ImmutableHashSet<string> WhitelistedClassNames =
        ImmutableHashSet.CreateRange<string>(
            StringComparer.OrdinalIgnoreCase,
            new[]
            {
                "Shell_TrayWnd",
                "Shell_SecondaryTrayWnd",
                "Progman",
                "WorkerW",
                "MultitaskingViewFrame",
                "XamlExplorerHostIslandWindow",
                "ApplicationFrameWindow",
                "Windows.UI.Core.CoreWindow",
                "ForegroundStaging",
                "NotifyIconOverflowWindow",
                "tooltips_class32",
            });

    /// <summary>白名单类名清单（只读视图，供探针输出证据与静态扫描比对）。</summary>
    /// <remarks>
    /// 背后是 <see cref="ImmutableHashSet{T}"/> 而不是 <see cref="HashSet{T}"/>：后者即使以
    /// <see cref="IReadOnlyCollection{T}"/> 返回，调用方一句 <c>(HashSet&lt;string&gt;)</c> 强制转换
    /// 就能改本体，运行中的守护会静默改变行为——那样注释里的"只读"是假的。不可变集合没有这条后门。
    /// </remarks>
    public static IReadOnlyCollection<string> WhitelistedClasses => WhitelistedClassNames;

    /// <summary>该类名是否在白名单里（永不该被搬）。</summary>
    /// <param name="className">窗口类名；空/未知一律按<b>不在白名单</b>处理（宁可多拦一次，不漏拦）。</param>
    /// <remarks>
    /// <b>空类名为什么不算白名单</b>：<c>GetClassName</c> 失败时返回 0 字符，此时窗口的类名是"未知"
    /// 而不是"某个被豁免的类"。把它当白名单会让一次读失败变成"这个窗口永远不搬"，
    /// 而读失败的原因通常是窗口正在销毁——那种窗口本来也不会被 <see cref="ShouldConsider"/> 选中。
    /// </remarks>
    public static bool IsWhitelisted(string className) =>
        !string.IsNullOrEmpty(className) && WhitelistedClassNames.Contains(className);

    /// <summary>
    /// 这个窗口是否<b>需要</b>被搬离内置屏（SDS §5.6 的分层判据）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 判据顺序即排除顺序：<b>拖动中 → 顶层 → 可见 → 非最小化 → 非最大化 → 非本进程 → 非白名单
    /// → 非工具窗 → 非 Owner → 非零面积 → 内置屏已识别 → 与内置屏相交</b>。
    /// 顺序不影响结果，但影响"为什么没搬"这条证据的读法，因此钉死（改实现时必须同步改这一行）。
    /// </para>
    /// <para>
    /// <b>拖动中一律不拦</b>：用户正拖着窗口经过内置屏是<b>常态</b>（内置屏就在鼠标路径上）。
    /// 在 <c>EVENT_SYSTEM_MOVESIZESTART</c> 之后动手，等于从用户手里抢窗口，
    /// 而且 <c>SetWindowPos</c> 会和用户的下一次 <c>SetWindowPos</c> 抢同一个窗口，画面撕裂。
    /// </para>
    /// <para>
    /// <b>带 Owner 的跨进程窗口一律跳过</b>：SDS 要求"其他进程的模态对话框不搬（搬走等于卡死该程序）"。
    /// 纯函数里没有 <c>IsWindowEnabled(owner)</c> 可读，无法把"模态"与"非模态"分开；
    /// 而判错的代价是<b>卡死别人的程序</b>，因此这里取保守侧：带 Owner 的跨进程窗口都不搬。
    /// 非模态浮窗的"跟随 Owner"<b>尚未验证</b>：移动 Owner 后 owned 弹窗是否跟随由系统决定，
    /// <b>未在 370 取证</b>；若不跟随，执行层（未实现）必须回到 SDS §5.6 的模态/非模态分档处理，
    /// 不能依赖系统行为兜底。
    /// </para>
    /// <para>
    /// <b>最大化窗口不搬</b>（SDS §5.6「搬运」明文要求"最大化窗口跳过并记证据"）：
    /// 对 zoomed 窗口下 <c>SetWindowPos(SWP_NOSIZE)</c> 会先退回普通尺寸再挪，用户原本铺满屏幕的
    /// 窗口变成角落里的小窗——丢失的是用户自己的窗口状态。排除之后，<c>Win+Shift+Left</c>
    /// 把最大化窗口丢到小屏时，探针与执行层同一口径跳过，不再出现"探针说该搬、执行层自己再查
    /// <c>IsZoomed</c>"的两份实现漂移。
    /// </para>
    /// <para>
    /// <b><c>WS_EX_TOOLWINDOW</c> 一律不搬</b>（SDS 未逐条写明，实机取证补的一条）：
    /// 探针在 395 上枚举到 <c>ThumbnailDeviceHelperWnd</c>（1×1，DWM 缩略图助手）与
    /// <c>EdgeUiInputTopWndClass</c>（2545×4，屏幕边缘的输入条）都满足"顶层 ∧ 可见 ∧ 未带 Owner"，
    /// 被判成待搬——它们<b>不是</b>用户认知里的窗口，搬走只会破坏系统手势与缩略图。
    /// 另外 SDS §5.6 的「做不到」清单里已经写了 <b>IME 与系统 OSD</b>，而这两类恰恰也是 tool window，
    /// 因此这条排除与既有口径一致，不是新开一个口子。真正的应用主窗不会带这个样式；
    /// 带它的浮窗多数带 Owner（已被上一条排除）。
    /// </para>
    /// <para>
    /// <b>零面积窗口不算</b>：<c>0×0</c> 的顶层可见窗口（部分应用用来占位/延时）在几何上"点落在屏内"，
    /// 用相交判定会命中——<see cref="DisplayRect.IntersectsWith"/> 只比较四条边，
    /// <b>零宽/零高的线段照样满足</b>（<c>a.Left &lt; b.Right &amp;&amp; b.Left &lt; a.Right</c> 对退化的
    /// <c>a.Left == a.Right</c> 依然成立）。搬它没有视觉意义，却会让探针的判据 5（小屏无白名单外窗口）
    /// 出现假阳性，因此显式排除（SDS 未声明这一条，见提交信息里的偏差清单第 11 条）。
    /// </para>
    /// </remarks>
    /// <param name="window">候选窗口的投影。</param>
    /// <param name="builtIn">内置屏整屏矩形（物理像素）。未识别到内置屏时传 <c>default</c>：
    /// 本方法因此<b>整体不搬</b>——这是刻意的失败方向。不能只靠"全零矩形不相交"来兜底：
    /// 零面积矩形在数学上是一个点，任何<b>跨过原点</b>的窗口都与它相交（探针首跑就撞上了这条）。</param>
    /// <param name="isUserDragging">
    /// 用户是否正在拖动/改尺寸（<c>EVENT_SYSTEM_MOVESIZESTART</c> 之后、<c>MOVESIZEEND</c> 之前）。
    /// 由调用方从自己的状态机传入，<b>不在</b>本函数里读全局标志（纯函数不许有隐式输入）。
    /// </param>
    public static bool ShouldConsider(GuardWindow window, DisplayRect builtIn, bool isUserDragging)
    {
        if (isUserDragging)
        {
            return false;
        }

        if (!window.IsTopLevel || !window.IsVisible || window.IsMinimized || window.IsMaximized)
        {
            // 最小化没有有效矩形；最大化搬走会退回普通尺寸（见 remarks 的"最大化窗口不搬"）。
            return false;
        }

        if (window.IsSameProcess || IsWhitelisted(window.ClassName))
        {
            return false;
        }

        if (window.IsToolWindow)
        {
            // 见 remarks：DWM 助手窗 / 屏幕边缘输入条 / IME 都是 tool window，搬它们只破坏系统行为。
            return false;
        }

        if (window.IsOwned)
        {
            // 见 remarks：跨进程模态/带 Owner 窗口不搬（判错会卡死对方）。
            return false;
        }

        if (window.Rect.Width <= 0 || window.Rect.Height <= 0)
        {
            return false;
        }

        if (builtIn.Width <= 0 || builtIn.Height <= 0)
        {
            // 没识别到内置屏 = 没有"要净空谁"这件事，整体不搬。
            // 只靠相交判定兜不住：零面积矩形是一个点，跨过原点的窗口全都会命中（370 首跑实测）。
            return false;
        }

        return Intersects(window.Rect, builtIn);
    }

    /// <summary>两个矩形是否有<b>正面积</b>的重叠（贴边不算相交）。</summary>
    /// <remarks>
    /// 贴边（<c>a.Right == b.Left</c>）必须判不相交：两块屏是紧挨着的，
    /// 若把贴边算相交，"刚好停在边界上"的窗口会被无限搬运，且搬完仍判相交 → 直接进
    /// <c>guard-giveup</c> 降级为最小化，用户看到的是"窗口一碰边就被收走"。
    /// </remarks>
    public static bool Intersects(DisplayRect a, DisplayRect b) => a.IntersectsWith(b);

    /// <summary>
    /// 算一个窗口在外接屏上的落点（SDS §5.6「落点」，BL-3）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>一律由外接屏算，禁止"内置右边界 + 16"</b>：旧写法拿内置屏的右边界推落点，
    /// 在内置屏位于外接屏<b>右侧</b>时算出的坐标落在<b>任何屏之外</b>（内置屏右边界就是桌面右边界），
    /// 窗口被搬过去后立刻不可见，用户以为窗口被吞了。
    /// </para>
    /// <para>
    /// <b>贴外接屏的哪一角</b>：贴<b>远离内置屏的那一侧</b>（<see cref="ExtendedLayout.BuiltInRight"/>
    /// 时内置在右、外接在左 → 贴外接左上角）。理由是那块 5 寸屏比外接屏小得多，落点贴着它只会让
    /// 窗口一半压在用户视线之外，也更容易被下一次拖动带回内置屏。
    /// </para>
    /// <para>
    /// <b>层叠</b>：同一角落每多一层偏移 <see cref="StackOffset"/>，第 <see cref="StackLayers"/> 层回绕。
    /// 阶梯在 X/Y 上同时加偏移（斜向），但<b>两支落点的实际效果不同</b>：
    /// 贴外接屏<b>左上</b>（<see cref="ExtendedLayout.BuiltInRight"/>）是真正的斜向阶梯；
    /// 贴外接屏<b>右上</b>（<c>BuiltInLeft</c>）时 <c>BaseX</c> 已经是 <c>Right - w - 8</c>，
    /// 加上阶梯后超出 <see cref="LandingInset"/> 那点余量，X 被 <see cref="ClampIntoViewport"/>
    /// 钳回 <c>Right - w</c>——<b>X 最多只挪 8 px，之后只有 Y 在走</b>。
    /// 两种情况下相邻两层矩形都不重合，层叠仍可辨；但不要指望右贴边也呈斜向。
    /// </para>
    /// <para>
    /// <b>必须再过 <see cref="ClampIntoViewport"/></b>：窗口比外接屏更宽/更高时，贴右侧的公式会算出
    /// <b>负坐标</b>（<c>Right - w - 8 &lt; Left</c>）。钳位后落点退化为外接屏左上角，
    /// 至少标题栏可见、用户可以自己拖。
    /// </para>
    /// </remarks>
    /// <param name="external">外接屏整屏矩形（物理像素）。</param>
    /// <param name="width">窗口宽（物理像素）。</param>
    /// <param name="height">窗口高（物理像素）。</param>
    /// <param name="layout">扩展态的相对位置（决定贴哪一侧）。</param>
    /// <param name="stackIndex">同角落的层号（0 起；<c>&gt;= 8</c> 回绕）。</param>
    public static DisplayPoint ComputeLanding(
        DisplayRect external,
        int width,
        int height,
        ExtendedLayout layout,
        int stackIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        var layer = NormalizeLayer(stackIndex);
        var diagonal = layer * StackOffset;

        // 内置屏在右（外接在左）→ 贴外接左上角；内置屏在左（外接在右）→ 贴外接右上角。
        var baseX = layout == ExtendedLayout.BuiltInRight
            ? external.Left + LandingInset
            : external.Right - width - LandingInset;
        var baseY = external.Top + LandingInset;

        var intended = new DisplayRect(
            baseX + diagonal,
            baseY + diagonal,
            baseX + diagonal + width,
            baseY + diagonal + height);

        var clamped = ClampIntoViewport(intended, external);
        return new DisplayPoint(clamped.Left, clamped.Top);
    }

    /// <summary>
    /// 把窗口矩形整体钳进 <paramref name="viewport"/>（尺寸不变，只挪位置）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 半开区间语义沿用 <see cref="DisplayRect"/>：<c>Right</c> 是排他边界，
    /// 所以"贴右下"是 <c>Right - Width</c> 而不是 <c>Right - Width + 1</c>。
    /// </para>
    /// <para>
    /// <b>窗口比视口还大时钳到左上</b>：上界 <c>Right - Width</c> 会小于 <c>Left</c>，
    /// 此时取 <c>Left</c>（<c>Math.Max</c> 保证 <c>Math.Clamp</c> 不抛）。
    /// 反过来钳到上界会把标题栏推出屏外，用户连拖都拖不动——这正是"不许算出负坐标"的落点。
    /// </para>
    /// </remarks>
    /// <param name="rect">待钳的矩形。</param>
    /// <param name="viewport">视口（外接屏整屏矩形）。</param>
    public static DisplayRect ClampIntoViewport(DisplayRect rect, DisplayRect viewport)
    {
        var maxX = Math.Max(viewport.Left, viewport.Right - rect.Width);
        var maxY = Math.Max(viewport.Top, viewport.Bottom - rect.Height);

        var x = Math.Clamp(rect.Left, viewport.Left, maxX);
        var y = Math.Clamp(rect.Top, viewport.Top, maxY);

        return new DisplayRect(x, y, x + rect.Width, y + rect.Height);
    }

    /// <summary>
    /// 这个 <c>(hwnd, 落点)</c> 是否仍在冷却期内（5 s）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么按 <c>(hwnd, 落点)</c> 而不是只按 <c>hwnd</c></b>：冷却防的是"搬完 → 目标程序自己又摆回去 →
    /// 再搬"这种来回拉锯；同一窗口换个角落是<b>新事实</b>，必须立刻处理。
    /// </para>
    /// <para>
    /// <b>时钟回拨（<paramref name="nowTicks"/> 小于记录值）按"仍在冷却"处理</b>：
    /// 差值为负时必然小于 5 s，于是保守地不搬——比"时钟抖一下就狂搬"安全。
    /// </para>
    /// <para>
    /// 历史表由调用方维护（按时长裁剪、上限保护）；本函数只读，不修改传入集合。
    /// </para>
    /// </remarks>
    /// <param name="hwnd">窗口句柄。</param>
    /// <param name="landing">本次算出的落点。</param>
    /// <param name="nowTicks">当前时刻（100 ns 计数，与 <see cref="GuardCooldown.AtTicks"/> 同源）。</param>
    /// <param name="history">搬运留痕（可为空集合）。</param>
    public static bool IsInCoolDown(nint hwnd, DisplayPoint landing, long nowTicks, IReadOnlyList<GuardCooldown> history)
    {
        ArgumentNullException.ThrowIfNull(history);

        for (var i = 0; i < history.Count; i++)
        {
            var item = history[i];
            if (item.Handle != hwnd || item.Landing != landing)
            {
                continue;
            }

            if (nowTicks - item.AtTicks < CoolDownTicks)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 把层号归一到 <c>[0, StackLayers)</c>。
    /// </summary>
    /// <remarks>
    /// 负数层号不该出现（层号由执行层的计数器给出），但归一化比抛异常更合适：
    /// 抛在这里等于"算个落点把 UI 线程打崩"，而归一化只是让第 <c>-1</c> 层落到第 <c>7</c> 层。
    /// </remarks>
    private static int NormalizeLayer(int stackIndex)
    {
        var remainder = stackIndex % StackLayers;
        return remainder < 0 ? remainder + StackLayers : remainder;
    }
}
