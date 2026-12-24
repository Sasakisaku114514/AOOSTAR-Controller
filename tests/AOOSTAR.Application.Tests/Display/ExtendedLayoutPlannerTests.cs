using AOOSTAR.Application.Display;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Tests.Display;

/// <summary>
/// 泛化摆位规划（B1.5-d §3.1 P3-1）的纯函数用例：左/右预设换算、自定义 offset、换锚（设为主屏）、
/// 克隆态/重叠/零矩形拒绝。全部用构造数据，395（单屏开发机）可跑——与 TopologyPlanner 既有做法一致。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么必须是纯函数测试</b>：规划函数的输入只有矩形，输出只有坐标；
/// 一旦它调了真实 Win32 枚举，395 上就永远只能测"单屏退化形态"，克隆态与
/// 负坐标/gap 这类真机不可构造的分支全部失守。
/// </para>
/// <para>
/// 数值沿用 370 实测矩形（内置 1920×1080、外接 1920×1080），
/// 让"这条断言在真机上还成不成立"能一眼看出来。
/// </para>
/// </remarks>
public sealed class ExtendedLayoutPlannerTests
{
    private static readonly DisplayRect BuiltInRect = new(0, 0, 1920, 1080);
    private static readonly DisplayRect ExternalRect = new(1920, 0, 3840, 1080);

    // ---------- 左/右预设换算 ----------

    [Fact]
    public void 内置在右且锚是外接时内置偏移为正的外接宽()
    {
        var ok = ExtendedLayoutPlanner.TryConvertPreset(
            ExtendedLayout.BuiltInRight,
            builtInIsAnchor: false,
            BuiltInRect,
            ExternalRect,
            out var offset,
            out var error);

        Assert.True(ok);
        Assert.Equal(new LayoutOffset(1920, 0), offset);
        Assert.Empty(error);
    }

    [Fact]
    public void 内置在左且锚是外接时内置偏移为负的内置宽()
    {
        var ok = ExtendedLayoutPlanner.TryConvertPreset(
            ExtendedLayout.BuiltInLeft,
            builtInIsAnchor: false,
            BuiltInRect,
            ExternalRect,
            out var offset,
            out _);

        Assert.True(ok);
        Assert.Equal(new LayoutOffset(-1920, 0), offset);
    }

    [Fact]
    public void 锚是内置时预设方向相对内置取反()
    {
        // "内置在右"描述的是内置与外接的相对关系：锚换成内置后，
        // 外接必须在内置的左侧（负偏移），而不是把内置搬到右侧。
        var right = ExtendedLayoutPlanner.TryConvertPreset(
            ExtendedLayout.BuiltInRight,
            builtInIsAnchor: true,
            BuiltInRect,
            ExternalRect,
            out var offsetRight,
            out _);

        var left = ExtendedLayoutPlanner.TryConvertPreset(
            ExtendedLayout.BuiltInLeft,
            builtInIsAnchor: true,
            BuiltInRect,
            ExternalRect,
            out var offsetLeft,
            out _);

        Assert.True(right);
        Assert.True(left);
        Assert.Equal(new LayoutOffset(-1920, 0), offsetRight);
        Assert.Equal(new LayoutOffset(1920, 0), offsetLeft);
    }

    [Fact]
    public void 宽度读不到时预设换算拒绝并指出是哪块屏()
    {
        // 用 0 宽算出来的偏移会让两块屏重叠（旧 TryBuildPlannedPositions 的同一条拒绝路径）。
        var zeroWidth = new DisplayRect(0, 0, 0, 1080);

        var unresolvedExternal = ExtendedLayoutPlanner.TryConvertPreset(
            ExtendedLayout.BuiltInRight,
            builtInIsAnchor: false,
            BuiltInRect,
            zeroWidth,
            out _,
            out var errorExternal);

        var unresolvedBuiltIn = ExtendedLayoutPlanner.TryConvertPreset(
            ExtendedLayout.BuiltInLeft,
            builtInIsAnchor: false,
            zeroWidth,
            ExternalRect,
            out _,
            out var errorBuiltIn);

        Assert.False(unresolvedExternal);
        Assert.Contains("external", errorExternal, StringComparison.Ordinal);
        Assert.False(unresolvedBuiltIn);
        Assert.Contains("builtIn", errorBuiltIn, StringComparison.Ordinal);
    }

    // ---------- 规划：预设/offset/换锚 ----------

    [Fact]
    public void 换锚时目标屏落原点其余屏按相对位形平移()
    {
        // 「设为主屏」的泛化形态：把外接设为主屏 → 外接从 (1920,0) 挪到 (0,0)，
        // 内置保持相对位形（当前在内置屏左侧 1920px）→ 内置挪到 (-1920,0)。
        var screens = new[]
        {
            new LayoutScreen(@"\\.\DISPLAY1", BuiltInRect),
            new LayoutScreen(@"\\.\DISPLAY2", ExternalRect),
        };

        var diagnostics = new List<string>();
        var ok = ExtendedLayoutPlanner.TryPlan(screens, @"\\.\DISPLAY2", null, diagnostics, out var positions);

        Assert.True(ok);
        AssertPosition(positions, @"\\.\DISPLAY2", 0, 0);
        AssertPosition(positions, @"\\.\DISPLAY1", -1920, 0);
        Assert.Contains(diagnostics, line => line.Contains("planned anchor=", StringComparison.Ordinal));
    }

    [Fact]
    public void 自定义offset只覆盖指定屏其余保持相对位形()
    {
        // 位置编辑窗口的形态：内置屏拖到 (2560,120)（外接右下方留 gap），
        // 锚（外接，已是主屏）落到 (0,0)，其余屏不丢。
        var screens = new[]
        {
            new LayoutScreen(@"\\.\DISPLAY1", BuiltInRect),
            new LayoutScreen(@"\\.\DISPLAY2", ExternalRect),
        };

        var diagnostics = new List<string>();
        var ok = ExtendedLayoutPlanner.TryPlan(
            screens,
            @"\\.\DISPLAY2",
            new[] { (GdiDeviceName: @"\\.\DISPLAY1", Offset: new LayoutOffset(2560, 120)) },
            diagnostics,
            out var positions);

        Assert.True(ok);
        AssertPosition(positions, @"\\.\DISPLAY2", 0, 0);
        AssertPosition(positions, @"\\.\DISPLAY1", 2560, 120);
    }

    [Fact]
    public void 多屏时未指定的屏随锚整体平移()
    {
        // 锚（第三块屏）从 (3840,0) 挪到 (0,0)：前两块屏必须跟着平移 -3840，
        // 而不是留在原地——那样锚一走，它们就悬在"不属于任何屏"的坐标系里。
        var screens = new[]
        {
            new LayoutScreen(@"\\.\DISPLAY1", new DisplayRect(-1920, 0, 0, 1080)),
            new LayoutScreen(@"\\.\DISPLAY2", new DisplayRect(0, 0, 1920, 1080)),
            new LayoutScreen(@"\\.\DISPLAY3", new DisplayRect(3840, 0, 5760, 1080)),
        };

        var diagnostics = new List<string>();
        var ok = ExtendedLayoutPlanner.TryPlan(screens, @"\\.\DISPLAY3", null, diagnostics, out var positions);

        Assert.True(ok);
        AssertPosition(positions, @"\\.\DISPLAY3", 0, 0);
        AssertPosition(positions, @"\\.\DISPLAY1", -5760, 0);
        AssertPosition(positions, @"\\.\DISPLAY2", -3840, 0);
    }

    // ---------- 拒绝分支 ----------

    [Fact]
    public void 两块屏矩形完全相当时按克隆态拒绝()
    {
        // 复制态两块屏共用同一条 source，无法分别摆位（与 Win32DisplayPlatform
        // TryBuildPositionRequest 的既有判定同口径）：规划必须直接拒绝，
        // 不能产出一份"能提交但语义是垃圾"的配置。
        var screens = new[]
        {
            new LayoutScreen(@"\\.\DISPLAY1", BuiltInRect),
            new LayoutScreen(@"\\.\DISPLAY2", BuiltInRect),
        };

        var diagnostics = new List<string>();
        var ok = ExtendedLayoutPlanner.TryPlan(screens, @"\\.\DISPLAY1", null, diagnostics, out var positions);

        Assert.False(ok);
        Assert.Empty(positions);
        Assert.Contains(diagnostics, line => line.Contains("clone=shared-source", StringComparison.Ordinal));
    }

    [Fact]
    public void 规划结果两两重叠时拒绝()
    {
        // Windows 会拒绝重叠位置且错误码不指向根因（计划 §6 风险第 1 条），
        // 与 Windows 相同的边界校验必须在下发前完成。
        var screens = new[]
        {
            new LayoutScreen(@"\\.\DISPLAY1", BuiltInRect),
            new LayoutScreen(@"\\.\DISPLAY2", ExternalRect),
        };

        var diagnostics = new List<string>();
        var ok = ExtendedLayoutPlanner.TryPlan(
            screens,
            @"\\.\DISPLAY2",
            new[] { (GdiDeviceName: @"\\.\DISPLAY1", Offset: new LayoutOffset(960, 0)) },
            diagnostics,
            out var positions);

        Assert.False(ok);
        Assert.Empty(positions);
        Assert.Contains(diagnostics, line => line.Contains("overlap", StringComparison.Ordinal));
    }

    [Fact]
    public void 矩形读不到时拒绝()
    {
        var screens = new[]
        {
            new LayoutScreen(@"\\.\DISPLAY1", default),
            new LayoutScreen(@"\\.\DISPLAY2", ExternalRect),
        };

        var diagnostics = new List<string>();
        var ok = ExtendedLayoutPlanner.TryPlan(screens, @"\\.\DISPLAY2", null, diagnostics, out var positions);

        Assert.False(ok);
        Assert.Empty(positions);
        Assert.Contains(diagnostics, line => line.Contains("rect=unresolved", StringComparison.Ordinal));
    }

    [Fact]
    public void 锚不在参与规划的屏里时拒绝()
    {
        var screens = new[] { new LayoutScreen(@"\\.\DISPLAY1", BuiltInRect) };

        var diagnostics = new List<string>();
        var ok = ExtendedLayoutPlanner.TryPlan(screens, @"\\.\DISPLAY9", null, diagnostics, out var positions);

        Assert.False(ok);
        Assert.Empty(positions);
        Assert.Contains(diagnostics, line => line.Contains("anchor=missing", StringComparison.Ordinal));
    }

    [Fact]
    public void 有意的gap与负坐标都能通过()
    {
        // 内置摆在左侧留 480px gap：负坐标 + 非贴合都是合法布局（用户就是要这个 gap），
        // 规划不得把"非默认布局"当非法拦下。
        var screens = new[]
        {
            new LayoutScreen(@"\\.\DISPLAY1", BuiltInRect),
            new LayoutScreen(@"\\.\DISPLAY2", ExternalRect),
        };

        var diagnostics = new List<string>();
        var ok = ExtendedLayoutPlanner.TryPlan(
            screens,
            @"\\.\DISPLAY2",
            new[] { (GdiDeviceName: @"\\.\DISPLAY1", Offset: new LayoutOffset(-2400, 0)) },
            diagnostics,
            out var positions);

        Assert.True(ok);
        AssertPosition(positions, @"\\.\DISPLAY1", -2400, 0);
        AssertPosition(positions, @"\\.\DISPLAY2", 0, 0);
    }

    private static void AssertPosition(
        IReadOnlyList<DisplayPositionTarget> positions,
        string gdiDeviceName,
        int x,
        int y)
    {
        foreach (var position in positions)
        {
            if (string.Equals(position.GdiDeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal((x, y), (position.X, position.Y));
                return;
            }
        }

        Assert.Fail("没有给出 " + gdiDeviceName + " 的位置。");
    }
}
