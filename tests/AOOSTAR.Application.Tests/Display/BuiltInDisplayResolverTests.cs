using AOOSTAR.Application.Display;

namespace AOOSTAR.Application.Tests.Display;

/// <summary>
/// 小屏识别四级与目标屏 0 级 + 五级（SDS §5.7 #73.1–#73.2 / AT-1）。
/// </summary>
/// <para>
/// 这组用例的价值不在"能选出屏"，而在<b>每一条降级都不许越级</b>：
/// 越一级就会出现"远程会话里全屏""内置屏关掉后再也开不回来"这类现场事故，
/// 而它们在单屏开发机上完全不可见。
/// </para>
public sealed class BuiltInDisplayResolverTests
{
    [Fact]
    public void 内置标识优先于友好名里的GEM12()
    {
        // 一块真 INTERNAL + 一块友好名也叫 GEM12 的外接屏：第 1 级必须赢过第 3 级，
        // 否则"外接屏恰好是同一型号"就会让全屏摆到外接屏上。
        var internalDisplay = DisplayTestData.Internal();
        var external = DisplayTestData.External(friendlyName: "GEM12 Clone");

        var resolved = BuiltInDisplayResolver.Resolve(DisplayTestData.State(new[] { external, internalDisplay }));

        Assert.Same(internalDisplay, resolved);
    }

    [Fact]
    public void 内置屏不活动时仍优先于GEM12友好名()
    {
        // 「仅外接」之后内置屏不活动。若第 2 级也要求活动，识别会掉到第 3 级去选那块 GEM12 外接屏，
        // 于是"开启自带显示器"会去开一块根本不存在的小屏 —— 按钮变成单向的。
        var internalDisplay = DisplayTestData.Internal(active: false);
        var external = DisplayTestData.External(friendlyName: "GEM12 Clone");

        var resolved = BuiltInDisplayResolver.Resolve(DisplayTestData.State(new[] { external, internalDisplay }));

        Assert.Same(internalDisplay, resolved);
    }

    [Fact]
    public void 无内置标识且只有一块活动屏时取唯一屏()
    {
        var only = DisplayTestData.External();

        var resolved = BuiltInDisplayResolver.Resolve(DisplayTestData.State(new[] { only }));

        Assert.Same(only, resolved);
    }

    [Fact]
    public void 多屏且无内置标识时不猜小屏()
    {
        // 两台一模一样的外接屏：没有任何依据能说哪块是"小屏"。规格选择 null（不猜），
        // 而不是"取面积最小的"——猜错会让用户对着 27 寸屏看到 5 寸的布局。
        var left = DisplayTestData.External(gdi: @"\\.\DISPLAY1", bounds: DisplayTestData.FullHd);
        var right = DisplayTestData.External(gdi: @"\\.\DISPLAY2");

        var resolved = BuiltInDisplayResolver.Resolve(DisplayTestData.State(new[] { left, right }));

        Assert.Null(resolved);
    }

    [Fact]
    public void 远程会话直接不全屏()
    {
        // 第 0 级：远程会话<b>有</b>活动显示器（RDP 自己就是一块），所以必须在任何一级之前短路。
        // 若漏掉这一级，多屏 RDP 会命中第 3 级，用户在远程桌面里得到一个占满画面的全屏窗口。
        var state = DisplayTestData.State(new[] { DisplayTestData.Internal() });

        Assert.Null(ResolveTarget(state, isRemoteSession: true));
    }

    [Fact]
    public void 小屏活动时目标是小屏()
    {
        var builtIn = DisplayTestData.Internal();
        var external = DisplayTestData.External();

        var resolved = ResolveTarget(
            DisplayTestData.State(new[] { builtIn, external }, hasPhysicalExternal: true),
            isRemoteSession: false);

        Assert.Same(builtIn, resolved);
    }

    [Fact]
    public void 小屏被关掉且只剩一块活动屏时目标是那一块()
    {
        var builtIn = DisplayTestData.Internal(active: false);
        var external = DisplayTestData.External();
        var state = DisplayTestData.State(new[] { builtIn, external }, hasPhysicalExternal: true, topology: AOOSTAR.Domain.TopologyKind.ExternalOnly);

        var resolved = ResolveTarget(state, isRemoteSession: false);

        Assert.Same(external, resolved);
    }

    [Fact]
    public void 多活动屏时小屏在活动集内取小屏()
    {
        var builtIn = DisplayTestData.Internal();
        var external = DisplayTestData.External();

        var resolved = ResolveTarget(
            DisplayTestData.State(new[] { builtIn, external }, hasPhysicalExternal: true),
            isRemoteSession: false);

        Assert.Equal(builtIn.GdiDeviceName, resolved?.GdiDeviceName);
    }

    [Fact]
    public void 多活动屏且小屏不在活动集内时取非主屏那块()
    {
        // 小屏被关掉、两块外接同时活动（SDS §5.5 ③）：落点由 UnresolvedPlacement 统一决定——
        // 取"非主屏那块"。取主屏是旧实现，它和 ②⑤ 用的是三套不同的落点算法，
        // 其中一支会落到已关闭的内置矩形上（"成功但不可见"）。
        var builtIn = DisplayTestData.Internal(active: false);
        var right = DisplayTestData.External(gdi: @"\\.\DISPLAY2", bounds: DisplayTestData.RightScreen);
        var primary = DisplayTestData.External(gdi: @"\\.\DISPLAY3", bounds: DisplayTestData.FullHd, friendlyName: "Primary");

        var resolved = ResolveTarget(
            DisplayTestData.State(new[] { builtIn, right, primary }, hasPhysicalExternal: true),
            isRemoteSession: false);

        // 主屏是 (0,0) 那块（DISPLAY3）：非主屏就是右边那块。
        Assert.Same(right, resolved);
    }

    [Fact]
    public void 小屏被关掉且只剩外接时落点是那块活动屏而不是已关闭的内置矩形()
    {
        // ② 的落点必须落在**活动**屏上：摆到已关闭的内置矩形 = 成功但不可见，
        // 2 s 自检每拍迁回同一个死坐标。
        var builtIn = DisplayTestData.Internal(active: false);
        var external = DisplayTestData.External();

        var resolved = ResolveTarget(
            DisplayTestData.State(new[] { builtIn, external }, hasPhysicalExternal: true),
            isRemoteSession: false,
            cachedBuiltIn: builtIn.Bounds);

        Assert.Same(external, resolved);
    }

    [Fact]
    public void 缓存的内置矩形被活动屏覆盖时优先用缓存()
    {
        // 内置屏已关掉、缓存指着一块活动屏内部的矩形（例如用户改过分辨率）→ 落点是缓存那块。
        var builtIn = DisplayTestData.Internal(active: false);
        var external = DisplayTestData.External(bounds: DisplayTestData.FullHd);
        var cached = new DisplayRect(0, 0, 1280, 720);

        var resolved = ResolveTarget(
            DisplayTestData.State(new[] { builtIn, external }, hasPhysicalExternal: true),
            isRemoteSession: false,
            cachedBuiltIn: cached);

        Assert.NotNull(resolved);
        Assert.Equal(external.GdiDeviceName, resolved!.GdiDeviceName);
    }

    [Fact]
    public void 三分支的落点都是活动屏()
    {
        // ②③⑤ 三个分支的公共判据：结果必须是**活动**屏之一（不是那块被关掉的内置屏）。
        var offBuiltIn = DisplayTestData.Internal(active: false);
        var onlyExternal = DisplayTestData.External();
        var right = DisplayTestData.External(gdi: @"\\.\DISPLAY2", bounds: DisplayTestData.RightScreen);

        var single = ResolveTarget(
            DisplayTestData.State(new[] { offBuiltIn, onlyExternal }, hasPhysicalExternal: true),
            isRemoteSession: false);

        var multiple = ResolveTarget(
            DisplayTestData.State(new[] { offBuiltIn, right, onlyExternal }, hasPhysicalExternal: true),
            isRemoteSession: false);

        var degraded = ResolveTarget(
            DisplayTestData.State(new[] { right, onlyExternal }, hasPhysicalExternal: true),
            isRemoteSession: false);

        Assert.Same(onlyExternal, single);
        Assert.True(multiple!.IsActive);
        Assert.True(degraded!.IsActive);
    }

    [Fact]
    public void 无活动屏时不全屏()
    {
        var all = new[]
        {
            DisplayTestData.Internal(active: false),
            DisplayTestData.External(active: false),
        };

        var resolved = ResolveTarget(DisplayTestData.State(all), isRemoteSession: false);

        Assert.Null(resolved);
    }

    [Fact]
    public void 没有小屏时唯一活动屏兜底()
    {
        var only = DisplayTestData.External();

        var resolved = ResolveTarget(DisplayTestData.State(new[] { only }), isRemoteSession: false);

        Assert.Same(only, resolved);
    }

    [Fact]
    public void 没有小屏且多屏时兜底取非主屏那块()
    {
        // ⑤ 兜底：识别不出小屏但有两块屏，也必须有确定结果（否则 UI 永远窗口化且没有原因）。
        // 落点由 UnresolvedPlacement 统一决定（SDS §5.5）：非主屏那块，而不是旧实现的"主屏"。
        var right = DisplayTestData.External(gdi: @"\\.\DISPLAY2", bounds: DisplayTestData.RightScreen);
        var primary = DisplayTestData.External(gdi: @"\\.\DISPLAY3", bounds: DisplayTestData.FullHd, friendlyName: "Primary");

        var resolved = ResolveTarget(
            DisplayTestData.State(new[] { right, primary }, hasPhysicalExternal: true),
            isRemoteSession: false);

        Assert.Same(right, resolved);
    }

    [Fact]
    public void 兜底必须带降级信号且落点是活动屏()
    {
        // #73.2 ⑤：只返回一块屏而不带 degraded，等于把"我们没认出小屏、随便挑了一块"变成不可观测。
        // 状态条要靠这个信号提示用户"当前是降级布局"。
        var right = DisplayTestData.External(gdi: @"\\.\DISPLAY2", bounds: DisplayTestData.RightScreen);
        var primary = DisplayTestData.External(gdi: @"\\.\DISPLAY3", bounds: DisplayTestData.FullHd, friendlyName: "Primary");

        var result = BuiltInDisplayResolver.ResolveTarget(
            DisplayTestData.State(new[] { right, primary }, hasPhysicalExternal: true),
            isRemoteSession: false);

        Assert.NotNull(result.Target);
        Assert.True(result.Target!.IsActive);
        Assert.True(result.Degraded);
    }

    [Fact]
    public void 命中规则时不标降级()
    {
        // ①–③ 是规格写明的确定行为，不是降级。若把 ③ 也标成降级，
        // 状态条会长期亮着，真正需要用户注意的 ⑤ 反而被淹掉。
        var builtIn = DisplayTestData.Internal();
        var external = DisplayTestData.External();

        var result = BuiltInDisplayResolver.ResolveTarget(
            DisplayTestData.State(new[] { builtIn, external }, hasPhysicalExternal: true),
            isRemoteSession: false);

        Assert.Same(builtIn, result.Target);
        Assert.False(result.Degraded);
    }

    [Fact]
    public void 远程会话不全屏也不标降级()
    {
        // 远程会话是"这套全屏形态不成立"，不是"降级布局"——把它标成降级会让状态条
        // 在 RDP 里显示一个用户无法处理的告警。
        var state = DisplayTestData.State(new[] { DisplayTestData.Internal() });

        var result = BuiltInDisplayResolver.ResolveTarget(state, isRemoteSession: true);

        Assert.Null(result.Target);
        Assert.False(result.Degraded);
    }

    /// <summary>
    /// 只取 <see cref="ResolveTargetResult.Target"/> 的便捷包装：本文件大部分用例只关心"选了哪块屏"，
    /// 降级信号由上面三条专门用例覆盖。
    /// </summary>
    private static DisplayTarget? ResolveTarget(
        DisplayState state,
        bool isRemoteSession,
        DisplayRect? cachedBuiltIn = null) =>
        BuiltInDisplayResolver.ResolveTarget(state, isRemoteSession, cachedBuiltIn).Target;
}
