using AOOSTAR.Application.Display;

namespace AOOSTAR.Application.Tests.Display;

/// <summary>
/// L3 净空守护的判定规则（SDS §5.6 / §5.10 · U-67）。
/// </summary>
/// <remarks>
/// <para>
/// <b>这组用例守的是"搬错一次就出事"</b>：搬走别的程序的模态对话框 = 卡死它；
/// 搬 <c>ApplicationFrameWindow</c> 而漏掉 <c>CoreWindow</c> = UWP 黑窗；
/// 落点由内置屏推 = 窗口被搬到任何屏之外。三条都无法在 395 上复现，
/// 只能靠这里把每个排除分支与每个坐标逐条钉死。
/// </para>
/// <para>
/// <b>矩形用 370 的实测布局</b>：外接 <c>(0,0,1920,1080)</c>、内置 <c>(1920,0,3840,1080)</c>
/// （内置在右）。外接在左的那一档用 <c>(-1920,0,0,1080)</c>，
/// 它是"内置在左、外接在右"时外接屏的真实坐标（负的原点，正是钳位最容易出错的地方）。
/// </para>
/// </remarks>
public sealed class ScreenGuardPolicyTests
{
    private const nint HandleA = 0x11;
    private const nint HandleB = 0x22;

    /// <summary>外接屏（内置在右时，外接在桌面左侧）。</summary>
    private static readonly DisplayRect ExternalOnLeft = new(-1920, 0, 0, 1080);

    /// <summary>外接屏（内置在左时，外接占桌面原点）。</summary>
    private static readonly DisplayRect ExternalOnRight = new(0, 0, 1920, 1080);

    /// <summary>内置小屏（370 的形态：在外接右侧）。</summary>
    private static readonly DisplayRect BuiltInPanel = new(1920, 0, 3840, 1080);

    // ── 白名单 ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Shell_TrayWnd")]
    [InlineData("Shell_SecondaryTrayWnd")]
    [InlineData("Progman")]
    [InlineData("WorkerW")]
    [InlineData("MultitaskingViewFrame")]
    [InlineData("XamlExplorerHostIslandWindow")]
    [InlineData("ApplicationFrameWindow")]
    [InlineData("Windows.UI.Core.CoreWindow")]
    [InlineData("ForegroundStaging")]
    [InlineData("NotifyIconOverflowWindow")]
    [InlineData("tooltips_class32")]
    public void 白名单十一个类名全部命中(string className)
    {
        Assert.True(ScreenGuardPolicy.IsWhitelisted(className));
    }

    [Fact]
    public void 白名单恰好十一项且普通类名不在其中()
    {
        Assert.Equal(11, ScreenGuardPolicy.WhitelistedClasses.Count);

        Assert.False(ScreenGuardPolicy.IsWhitelisted("Notepad"));
        Assert.False(ScreenGuardPolicy.IsWhitelisted("Chrome_WidgetWin_1"));

        // 空类名是"读不到"，不是"被豁免"：当成白名单会让一次读失败变成永久不搬。
        Assert.False(ScreenGuardPolicy.IsWhitelisted(string.Empty));
    }

    [Fact]
    public void 白名单清单不可被调用方改写()
    {
        // 只返回 IReadOnlyCollection、背后却是 HashSet 本体时，调用方一句 (HashSet<string>)
        // 强制转换就能往里加类名，运行中的守护静默改变行为——注释里的"只读"是假的。
        Assert.False(ScreenGuardPolicy.WhitelistedClasses is HashSet<string>);
        Assert.Equal(11, ScreenGuardPolicy.WhitelistedClasses.Count);
    }

    [Fact]
    public void 白名单比对本就大小写不敏感()
    {
        // FindWindow 的类名匹配是大小写不敏感的，探针与执行层必须保持同一语义。
        Assert.True(ScreenGuardPolicy.IsWhitelisted("shell_traywnd"));
        Assert.True(ScreenGuardPolicy.IsWhitelisted("WINDOWS.UI.CORE.COREWINDOW"));
    }

    // ── ShouldConsider：只留"该搬的那一个" ──────────────────────────────────

    [Fact]
    public void 顶层可见非最小化非本进程的普通窗口参与判定()
    {
        var window = Window(new DisplayRect(2000, 100, 2600, 700));

        Assert.True(ScreenGuardPolicy.ShouldConsider(window, BuiltInPanel, isUserDragging: false));
    }

    [Fact]
    public void 非顶层窗口不参与判定()
    {
        var window = Window(new DisplayRect(2000, 100, 2600, 700)) with { IsTopLevel = false };

        Assert.False(ScreenGuardPolicy.ShouldConsider(window, BuiltInPanel, isUserDragging: false));
    }

    [Fact]
    public void 不可见窗口不参与判定()
    {
        var window = Window(new DisplayRect(2000, 100, 2600, 700)) with { IsVisible = false };

        Assert.False(ScreenGuardPolicy.ShouldConsider(window, BuiltInPanel, isUserDragging: false));
    }

    [Fact]
    public void 最小化窗口不参与判定()
    {
        // 最小化时矩形是 -32000 之类的哨兵值，搬它只会把恢复位置改坏。
        var window = Window(new DisplayRect(-32000, -32000, -31600, -31600)) with { IsMinimized = true };

        Assert.False(ScreenGuardPolicy.ShouldConsider(window, BuiltInPanel, isUserDragging: false));
    }

    [Fact]
    public void 最大化窗口不参与判定()
    {
        // SDS §5.6「搬运」：最大化窗口跳过并记证据。SetWindowPos(SWP_NOSIZE) 对 zoomed 窗口
        // 会先退回普通尺寸再挪，用户原本铺满的窗口变成角落里的小窗 = 丢失用户自己的窗口状态。
        // 不排除的话，Win+Shift+Left 把最大化窗口丢到小屏时探针 wouldMove 会是 true，
        // 执行层只能自己再查 IsZoomed——两份实现漂移。
        var normal = Window(new DisplayRect(2000, 100, 2600, 700));
        Assert.True(ScreenGuardPolicy.ShouldConsider(normal, BuiltInPanel, isUserDragging: false));

        var maximized = normal with { IsMaximized = true };
        Assert.False(ScreenGuardPolicy.ShouldConsider(maximized, BuiltInPanel, isUserDragging: false));
    }

    [Fact]
    public void 本进程窗口不参与判定()
    {
        var window = Window(new DisplayRect(2000, 100, 2600, 700)) with { IsSameProcess = true };

        Assert.False(ScreenGuardPolicy.ShouldConsider(window, BuiltInPanel, isUserDragging: false));
    }

    [Fact]
    public void 白名单窗口不参与判定()
    {
        var window = Window(new DisplayRect(2000, 0, 3840, 48), className: "Shell_TrayWnd");

        Assert.False(ScreenGuardPolicy.ShouldConsider(window, BuiltInPanel, isUserDragging: false));
    }

    [Fact]
    public void 用户拖动中的窗口不参与判定()
    {
        var window = Window(new DisplayRect(2000, 100, 2600, 700));

        // 拖动经过内置屏是常态；此时搬走等于从用户手里抢窗口。
        Assert.False(ScreenGuardPolicy.ShouldConsider(window, BuiltInPanel, isUserDragging: true));
    }

    [Fact]
    public void 带Owner的跨进程窗口不参与判定()
    {
        // 纯函数里分不出模态与非模态，而搬走模态对话框会卡死对方程序 → 取保守侧：一律不搬。
        var window = Window(new DisplayRect(2000, 100, 2600, 700)) with { IsOwned = true };

        Assert.False(ScreenGuardPolicy.ShouldConsider(window, BuiltInPanel, isUserDragging: false));
    }

    [Fact]
    public void 工具窗口不参与判定()
    {
        // 实机取证（395）：ThumbnailDeviceHelperWnd(1×1)、EdgeUiInputTopWndClass(2545×4) 都是
        // 顶层可见、未带 Owner 的 WS_EX_TOOLWINDOW；搬它们只会破坏缩略图与屏幕边缘手势。
        // IME 与系统 OSD 也是 tool window，SDS §5.6 本就把它们列在「做不到」里。
        var window = Window(new DisplayRect(2000, 100, 2600, 700)) with { IsToolWindow = true };

        Assert.False(ScreenGuardPolicy.ShouldConsider(window, BuiltInPanel, isUserDragging: false));
    }

    [Fact]
    public void 不与内置屏相交的窗口不参与判定()
    {
        var window = Window(new DisplayRect(100, 100, 700, 700));

        Assert.False(ScreenGuardPolicy.ShouldConsider(window, BuiltInPanel, isUserDragging: false));
    }

    [Fact]
    public void 只贴内置屏边界的窗口不算相交()
    {
        // Right == 内置屏 Left：窗口停在外接屏的最后一列像素上，没有压到内置屏。
        // 判成相交会让它被无限搬运，搬完仍判相交 → 直接降级为最小化。
        var window = Window(new DisplayRect(1200, 100, 1920, 700));

        Assert.False(ScreenGuardPolicy.ShouldConsider(window, BuiltInPanel, isUserDragging: false));
    }

    [Fact]
    public void 零面积窗口不参与判定()
    {
        // 0×0 的顶层可见窗口在几何上"点落在屏内"，搬它没有视觉意义，
        // 却会让探针的判据 5 出现假阳性。
        var window = Window(new DisplayRect(2000, 100, 2000, 700));

        Assert.False(ScreenGuardPolicy.ShouldConsider(window, BuiltInPanel, isUserDragging: false));
    }

    [Fact]
    public void 未识别到内置屏时整体不搬()
    {
        // 用一把<b>跨过原点</b>的大窗口：零面积矩形在数学上是一个点，它落在这个窗口内部，
        // 只按相交判定会把它判成"压着内置屏"（370 首跑实测，见 Program.cs 的 notes）。
        var window = Window(new DisplayRect(-8, -8, 2568, 1040));

        Assert.False(ScreenGuardPolicy.ShouldConsider(window, default, isUserDragging: false));

        // 顺带钉住识别成功时的对照组：同一把窗口压在真实内置屏上就该搬。
        var panel = new DisplayRect(-8, 0, 1288, 800);
        Assert.True(ScreenGuardPolicy.ShouldConsider(window, panel, isUserDragging: false));
    }

    [Fact]
    public void 相交判定对调参数后结果不变()
    {
        var window = new DisplayRect(1900, 0, 2000, 100);

        Assert.True(ScreenGuardPolicy.Intersects(window, BuiltInPanel));
        Assert.True(ScreenGuardPolicy.Intersects(BuiltInPanel, window));
    }

    // ── 落点：一律由外接屏算 ─────────────────────────────────────────────────

    [Fact]
    public void 内置屏在左时落点贴外接屏右上角()
    {
        // 外接 (0,0,1920,1080)、窗口 800×600：1920-800-8 = 1112，8。
        var landing = ScreenGuardPolicy.ComputeLanding(
            ExternalOnRight, width: 800, height: 600, ExtendedLayout.BuiltInLeft, stackIndex: 0);

        Assert.Equal(new DisplayPoint(1112, 8), landing);
    }

    [Fact]
    public void 内置屏在右时落点贴外接屏左上角()
    {
        // 外接 (-1920,0,0,1080)、窗口 800×600：-1920+8 = -1912，8。
        // 负的原点正是"禁止用内置右边界推算"的那一档。
        var landing = ScreenGuardPolicy.ComputeLanding(
            ExternalOnLeft, width: 800, height: 600, ExtendedLayout.BuiltInRight, stackIndex: 0);

        Assert.Equal(new DisplayPoint(-1912, 8), landing);
    }

    [Fact]
    public void 落点永远落在外接屏内()
    {
        var landing = ScreenGuardPolicy.ComputeLanding(
            ExternalOnRight, width: 800, height: 600, ExtendedLayout.BuiltInLeft, stackIndex: 0);

        var rect = new DisplayRect(landing.X, landing.Y, landing.X + 800, landing.Y + 600);
        Assert.True(ExternalOnRight.Contains(rect));
    }

    // ── 钳位：窗口比外接屏还大 ───────────────────────────────────────────────

    [Fact]
    public void 窗口比外接屏更宽时钳到左边界不给负坐标()
    {
        // 1920-2400-8 = -488 → 钳到 0（贴左上，标题栏可见）。
        var landing = ScreenGuardPolicy.ComputeLanding(
            ExternalOnRight, width: 2400, height: 600, ExtendedLayout.BuiltInLeft, stackIndex: 0);

        Assert.Equal(new DisplayPoint(0, 8), landing);
    }

    [Fact]
    public void 窗口比外接屏更高时钳到上边界()
    {
        // 1080-1200-8 的纵向上界小于 Top → 取 Top(0)。
        var landing = ScreenGuardPolicy.ComputeLanding(
            ExternalOnRight, width: 800, height: 1200, ExtendedLayout.BuiltInLeft, stackIndex: 0);

        Assert.Equal(new DisplayPoint(1112, 0), landing);
    }

    [Fact]
    public void 钳位保持窗口尺寸只挪位置()
    {
        var clamped = ScreenGuardPolicy.ClampIntoViewport(
            new DisplayRect(-3000, -200, -600, 400), ExternalOnRight);

        Assert.Equal(0, clamped.Left);
        Assert.Equal(0, clamped.Top);
        Assert.Equal(2400, clamped.Width);
        Assert.Equal(600, clamped.Height);
    }

    // ── 层叠：同角落 +24 阶梯，8 层回绕 ─────────────────────────────────────

    [Fact]
    public void 同角落第零层无偏移()
    {
        var landing = ScreenGuardPolicy.ComputeLanding(
            ExternalOnLeft, width: 800, height: 600, ExtendedLayout.BuiltInRight, stackIndex: 0);

        Assert.Equal(new DisplayPoint(-1912, 8), landing);
    }

    [Fact]
    public void 同角落第一层偏移二十四()
    {
        var landing = ScreenGuardPolicy.ComputeLanding(
            ExternalOnLeft, width: 800, height: 600, ExtendedLayout.BuiltInRight, stackIndex: 1);

        Assert.Equal(new DisplayPoint(-1888, 32), landing);
    }

    [Fact]
    public void 同角落第二层偏移四十八()
    {
        var landing = ScreenGuardPolicy.ComputeLanding(
            ExternalOnLeft, width: 800, height: 600, ExtendedLayout.BuiltInRight, stackIndex: 2);

        Assert.Equal(new DisplayPoint(-1864, 56), landing);
    }

    [Fact]
    public void 层叠第八层回绕到第零层()
    {
        var first = ScreenGuardPolicy.ComputeLanding(
            ExternalOnLeft, width: 800, height: 600, ExtendedLayout.BuiltInRight, stackIndex: 0);
        var wrapped = ScreenGuardPolicy.ComputeLanding(
            ExternalOnLeft, width: 800, height: 600, ExtendedLayout.BuiltInRight, stackIndex: 8);

        Assert.Equal(first, wrapped);
    }

    [Fact]
    public void 层叠每一层的矩形都不重合()
    {
        var previous = default(DisplayRect);

        for (var layer = 0; layer < ScreenGuardPolicy.StackLayers; layer++)
        {
            var landing = ScreenGuardPolicy.ComputeLanding(
                ExternalOnLeft, width: 800, height: 600, ExtendedLayout.BuiltInRight, stackIndex: layer);
            var rect = new DisplayRect(landing.X, landing.Y, landing.X + 800, landing.Y + 600);

            Assert.NotEqual(previous, rect);
            previous = rect;
        }
    }

    // ── 冷却：按 (hwnd, 落点) 幂等，5 s ─────────────────────────────────────

    /// <summary>一次搬运的留痕时刻：1000 s 处的绝对刻度。</summary>
    /// <remarks>
    /// 写成字面量而不是 <c>1_000 * TimeSpan.TicksPerSecond</c>：冷却用例的边界必须<b>不依赖</b>
    /// <see cref="ScreenGuardPolicy.CoolDownTicks"/>，否则常量被改错时用例跟着一起错（自指）。
    /// </remarks>
    private const long RecordedTicks = 10_000_000_000;

    [Fact]
    public void 冷却时长常量就是五秒()
    {
        // 本轮审核实测：把 CoolDownTicks 从 5 s 改成 50 s，44 条用例全绿——
        // 因为所有边界都用 CoolDownTicks 自指构造。这里用字面量把常量本身钉死。
        Assert.Equal(5 * TimeSpan.TicksPerSecond, ScreenGuardPolicy.CoolDownTicks);
        Assert.Equal(50_000_000, ScreenGuardPolicy.CoolDownTicks);
    }

    [Theory]
    [InlineData(4, true)] // 起始 + 4 s：仍在冷却
    [InlineData(6, false)] // 起始 + 6 s：已过冷却（常量若被改成 50 s，这条转红）
    public void 冷却边界用字面量时刻钉住(int elapsedSeconds, bool expected)
    {
        var landing = new DisplayPoint(1112, 8);
        var history = new[] { new GuardCooldown(HandleA, landing, AtTicks: RecordedTicks) };

        var now = RecordedTicks + (elapsedSeconds * TimeSpan.TicksPerSecond);
        Assert.Equal(expected, ScreenGuardPolicy.IsInCoolDown(HandleA, landing, now, history));
    }

    [Fact]
    public void 同句柄同落点恰好五秒时归已过冷却()
    {
        var landing = new DisplayPoint(1112, 8);
        var history = new[] { new GuardCooldown(HandleA, landing, AtTicks: RecordedTicks) };

        // 恰好 5 s（字面量 50_000_000）：区间是 [0, 5 s)，边界归"已过"——用户拖回来应当立刻被处理。
        Assert.False(ScreenGuardPolicy.IsInCoolDown(HandleA, landing, RecordedTicks + 50_000_000, history));

        // 9 s 也必须是"已过"：常量被误改大时这条先转红。
        Assert.False(ScreenGuardPolicy.IsInCoolDown(HandleA, landing, RecordedTicks + 90_000_000, history));
    }

    [Fact]
    public void 不同句柄互不影响冷却()
    {
        var landing = new DisplayPoint(1112, 8);
        var history = new[] { new GuardCooldown(HandleA, landing, AtTicks: 0) };

        Assert.False(ScreenGuardPolicy.IsInCoolDown(HandleB, landing, TimeSpan.TicksPerSecond, history));
    }

    [Fact]
    public void 同句柄不同落点互不影响冷却()
    {
        // 用户把窗口拖到另一个角落是新事实，必须立刻处理，不能被上一个落点的冷却挡住。
        var history = new[] { new GuardCooldown(HandleA, new DisplayPoint(1112, 8), AtTicks: 0) };

        Assert.False(ScreenGuardPolicy.IsInCoolDown(
            HandleA, new DisplayPoint(8, 8), TimeSpan.TicksPerSecond, history));
    }

    [Fact]
    public void 空历史表一律不命中冷却()
    {
        Assert.False(ScreenGuardPolicy.IsInCoolDown(
            HandleA, new DisplayPoint(0, 0), 0, Array.Empty<GuardCooldown>()));
    }

    [Fact]
    public void 时钟回拨时保守判为仍在冷却()
    {
        var landing = new DisplayPoint(1112, 8);
        var history = new[] { new GuardCooldown(HandleA, landing, AtTicks: 10 * TimeSpan.TicksPerSecond) };

        // now < 记录值：差值恒为负，必然小于 5 s → 不搬（比"时钟抖一下就狂搬"安全）。
        Assert.True(ScreenGuardPolicy.IsInCoolDown(HandleA, landing, 0, history));
    }

    /// <summary>构造一个"该搬的"普通窗口（其余用例用 <c>with</c> 逐项翻转）。</summary>
    private static GuardWindow Window(DisplayRect rect, string className = "Notepad") =>
        new(HandleA, className, "记事本", rect,
            IsVisible: true,
            IsMinimized: false,
            IsMaximized: false,
            IsTopLevel: true,
            IsOwned: false,
            IsToolWindow: false,
            IsSameProcess: false);
}
