using AOOSTAR.Application.Display;

namespace AOOSTAR.Application.Tests.Display;

/// <summary>
/// 全屏摆放几何（SDS §5.7 #73.2–#73.4、#75.4 / AT-10）。
/// </summary>
/// <para>
/// 这些断言全部来自 370 实测的一对数字：整屏 <c>(0,0,1920,1080)</c>、工作区 <c>(0,0,1920,1032)</c>。
/// 只要实现悄悄改用工作区，内容高度就会从 432 变成 412.8 —— 布局必须容忍，
/// 但"以为自己在整屏上其实露了 48 px 任务栏"是不能容忍的。
/// </para>
public sealed class FullscreenPlacementTests
{
    [Fact]
    public void 物理矩形是整屏而不是工作区()
    {
        var target = DisplayTestData.Internal();

        var bounds = FullscreenPlacement.PhysicalBounds(target);

        Assert.Equal(DisplayTestData.FullHd, bounds);
        Assert.Equal(1080, bounds.Height);
        Assert.NotEqual(DisplayTestData.WorkArea.Height, bounds.Height);
    }

    [Fact]
    public void 原生矩形给出左_上_宽_高()
    {
        var target = DisplayTestData.External(bounds: DisplayTestData.RightScreen);

        var (left, top, width, height) = FullscreenPlacement.NativeRect(target);

        Assert.Equal(1920, left);
        Assert.Equal(0, top);
        Assert.Equal(1920, width);
        Assert.Equal(1080, height);
    }

    [Fact]
    public void 窗口落在任一活动屏上即为在屏内()
    {
        var active = new[] { DisplayTestData.Internal(), DisplayTestData.External() };

        Assert.True(FullscreenPlacement.IsOnAnyDisplay(DisplayTestData.FullHd, active));

        // 跨屏窗口（一半在左屏右缘外）也算在屏内：相交即"看得见"，
        // 用包含判定会把大窗口误判成脱屏并每 2 s 迁一次（抖动）。
        Assert.True(FullscreenPlacement.IsOnAnyDisplay(new DisplayRect(1900, 0, 2220, 1080), active));
    }

    [Fact]
    public void 窗口脱屏或没有活动屏时判不在屏内()
    {
        var active = new[] { DisplayTestData.Internal() };

        Assert.False(FullscreenPlacement.IsOnAnyDisplay(new DisplayRect(-6000, -6000, -5680, -5760), active));
        Assert.False(FullscreenPlacement.IsOnAnyDisplay(DisplayTestData.FullHd, Array.Empty<DisplayTarget>()));
    }

    [Fact]
    public void 越界坐标被钳进视口()
    {
        var (x, y) = FullscreenPlacement.ClampIntoViewport(2000, 1200, 800, 600, DisplayTestData.FullHd);

        Assert.Equal(1120, x);
        Assert.Equal(480, y);
    }

    [Fact]
    public void 负坐标被钳到视口左上角()
    {
        var (x, y) = FullscreenPlacement.ClampIntoViewport(-100, -50, 800, 600, DisplayTestData.FullHd);

        Assert.Equal(0, x);
        Assert.Equal(0, y);
    }

    [Fact]
    public void 比视口更大的窗口钳到左上角而不是右下角()
    {
        // 窗口比屏还大时上界小于下界。钳到左上角至少让标题栏可见；
        // 钳到右下角会让左上角跑出屏外，用户连拖都拖不回来。
        var (x, y) = FullscreenPlacement.ClampIntoViewport(300, 300, 3000, 2000, DisplayTestData.FullHd);

        Assert.Equal(0, x);
        Assert.Equal(0, y);
    }

    [Fact]
    public void 覆盖层必须完整落在活动屏内才算可见()
    {
        // 倒计时覆盖层被切掉一半时用户点不到"保持"，功能会退化成"必然自动回滚"（#80.6）。
        // 因此这里要的是包含判定，不是相交。
        Assert.True(DisplayTestData.FullHd.Contains(new DisplayRect(0, 1000, 1920, 1080)));
        Assert.False(DisplayTestData.FullHd.Contains(new DisplayRect(-10, 1000, 1920, 1080)));
        Assert.True(DisplayTestData.FullHd.IntersectsWith(new DisplayRect(-10, 1000, 1920, 1080)));
    }

    // ---------- 窗口化排障态（SDS §5.5 / U-66） ----------

    [Fact]
    public void 窗口化尺寸是1280x720而不是1024x640()
    {
        // 1280 是按"页签格仍然可读"取的：内容坐标系恒为 1920 设计 DIP，窗口化后缩到 0.667，
        // 等分导航每格 258 设计 DIP ≈172 物理 px，「图标 32 + 间距 8 + 页名 133」（205 DIP）装得下；
        // 1024 会缩到 0.533（每格 ≈137 px、页签高 ≈65 px），一格塞图标+页名开始不可读。
        // （页签 MinWidth 已删，旧注释里"7×220=1540 设计单位、1024 必然溢出"的算术不再成立。）
        Assert.Equal(1280, FullscreenPlacement.WindowedWidth);
        Assert.Equal(720, FullscreenPlacement.WindowedHeight);
    }

    [Fact]
    public void 窗口化居中到给定视口而不是主屏()
    {
        // 视口是内置屏（右侧那块）：窗口左上角必须落在这块屏内，居中而不是贴边。
        var (x, y) = FullscreenPlacement.WindowedOrigin(
            DisplayTestData.RightScreen,
            FullscreenPlacement.WindowedWidth,
            FullscreenPlacement.WindowedHeight);

        Assert.Equal(1920 + ((1920 - 1280) / 2), x);
        Assert.Equal((1080 - 720) / 2, y);
        Assert.True(DisplayTestData.RightScreen.Contains(new DisplayRect(
            (int)x,
            (int)y,
            (int)x + FullscreenPlacement.WindowedWidth,
            (int)y + FullscreenPlacement.WindowedHeight)));
    }

    [Fact]
    public void 视口比窗口小时窗口化左上角仍可见()
    {
        // 内置屏分辨率低于 1280×720 时（例如 1024×600）居中会算出负偏移，必须钳回左上角。
        var small = new DisplayRect(1920, 0, 2944, 600);

        var (x, y) = FullscreenPlacement.WindowedOrigin(small, FullscreenPlacement.WindowedWidth, FullscreenPlacement.WindowedHeight);

        Assert.Equal(1920, x);
        Assert.Equal(0, y);
    }
}
