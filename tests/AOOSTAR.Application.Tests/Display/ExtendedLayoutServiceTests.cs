using AOOSTAR.Application.Display;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Tests.Display;

/// <summary>
/// B1.5-d 新增的两个服务入口（§3.1）与触控自动重绑的部分成功形态（§3.2）：
/// <see cref="DisplaySessionService.ApplyExtendedLayoutAsync"/>、
/// <see cref="DisplaySessionService.SetPrimaryAsync"/>、
/// <see cref="DisplaySessionService.EnsureExtendedAsync"/> 的 offset 重载。
/// </summary>
/// <remarks>
/// 判据延续本文件族的传统：<b>顺序与次数</b>（快照在摆位前、重绑在校验前、落库在校验后）
/// 与<b>落到哪个坐标</b>（规划是纯函数的职责，这里钉的是"服务把规划结果原样交给端口"）。
/// </remarks>
public sealed class ExtendedLayoutServiceTests
{
    [Theory]
    [InlineData(-1920, 10, true)]
    [InlineData(0, -1080, true)]
    [InlineData(-250, 1080, true)]
    [InlineData(1920, 1080, false)]
    [InlineData(0, 0, false)]
    [InlineData(2200, 0, false)]
    [InlineData(int.MaxValue, 0, false)]
    public void DesktopRequiresSharedEdge(int x, int y, bool expected)
    {
        var state = ArrangedState();
        Assert.Equal(expected, GFlipLayout.Read(state)!.Accepts(state, new(x, y)));
        Assert.Null(GFlipLayout.Read(state with { Topology = TopologyKind.Cloned }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DragDoesNotPersistBeforeKeep(bool keep)
    {
        using var harness = new DisplayHarness();
        var platform = harness.Platform;
        platform.State = ArrangedState();
        var id = GFlipLayout.Read(platform.State)!.Revision;
        platform.StateAfterPositions = DisplayTestData.State([
            DisplayTestData.Internal(bounds: new DisplayRect(-1920, 0, 0, 1080)),
            DisplayTestData.External(bounds: DisplayTestData.FullHd, isPrimary: true)], true);
        Assert.False((await harness.Service.PreviewLayoutAsync(new(-1920, 0), id + 1)).Ok);
        Assert.Empty(platform.PositionModes);
        var result = await harness.Service.PreviewLayoutAsync(new(-1920, 0), id);
        Assert.True(result.Ok, result.Message);
        Assert.Equal([PositionApplyMode.Exact], platform.PositionModes);
        if (keep) Assert.True((await harness.Service.KeepLayoutAsync()).Ok);
        else await harness.Service.RestoreLastConfigAsync();
        Assert.Equal(keep, platform.PositionModes.Contains(PositionApplyMode.Persist));
        Assert.False((await harness.Service.KeepLayoutAsync()).Ok);
    }

    // ---------- ApplyExtendedLayoutAsync ----------

    [Fact]
    public async Task 应用相对位置时锚落原点内置按offset摆()
    {
        // 位置编辑窗口的「应用」：offset 是内置屏相对主屏的偏移（§3.5 第 6 条）。
        // 锚（主屏 = 外接）落 (0,0)，内置屏落 offset。
        using var harness = new DisplayHarness();
        harness.Platform.State = ArrangedState();
        harness.Platform.StateAfterPositions = DisplayTestData.State(
            new[]
            {
                DisplayTestData.Internal(bounds: new DisplayRect(1920, 120, 3840, 1200)),
                DisplayTestData.External(bounds: DisplayTestData.FullHd, isPrimary: true),
            },
            hasPhysicalExternal: true);

        var result = await harness.Service.ApplyExtendedLayoutAsync(new LayoutOffset(1920, 120));

        Assert.True(result.Ok);
        // 摆位（Exact）之后还有落库（Persist）：后者在"应用相对位置时落库在校验之后"里单测顺序。
        Assert.Equal(new[] { PositionApplyMode.Exact, PositionApplyMode.Persist }, harness.Platform.PositionModes);
        AssertPosition(harness.Platform.PositionCalls[0], @"\\.\DISPLAY2", 0, 0);
        AssertPosition(harness.Platform.PositionCalls[0], @"\\.\DISPLAY1", 1920, 120);

        // 快照必须先写成（§4.7 第 7 条），且这一次调用走 apply-layout 动作键。
        Assert.True(harness.IndexOf("CaptureBackup") < harness.IndexOf("ApplyPositions(Exact)"), "快照必须在摆位之前");
        Assert.Contains("\"action\":\"apply-layout\"", harness.LogLines[^1]);
    }

    [Fact]
    public async Task 应用相对位置时落库在校验之后()
    {
        // 摆位（Exact）→ 重绑 → 读回校验 → 落库（Persist）→ 提交：顺序错一格，
        // "位置还没校验就写机器级显示库"的旧坑就会回来（§5.2）。
        using var harness = new DisplayHarness();
        harness.Platform.State = ArrangedState();
        harness.Platform.StateAfterPositions = ArrangedState();

        var result = await harness.Service.ApplyExtendedLayoutAsync(new LayoutOffset(1920, 0));

        Assert.True(result.Ok);
        var exact = harness.IndexOf("ApplyPositions(Exact)");
        var persist = harness.IndexOf("ApplyPositions(Persist)");
        var commit = harness.IndexOf("CommitPending");
        Assert.True(persist > exact, "落库必须在摆位之后");
        Assert.True(commit > persist, "提交必须在落库之后");
    }

    [Fact]
    public async Task 应用重叠的相对位置时在规划层拒绝且零硬件调用()
    {
        // Windows 会拒绝重叠位置且错误码不指向根因（计划 §6 风险第 1 条）：
        // 非法组合必须在下发前拦下。此时拓扑未动过 → 事前拒绝不回滚（与 Toggle 的 S3 同一口径）。
        using var harness = new DisplayHarness();
        harness.Platform.State = ArrangedState();

        var result = await harness.Service.ApplyExtendedLayoutAsync(new LayoutOffset(960, 0));

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.InvalidConfig, result.Code);
        Assert.Empty(harness.Platform.PositionModes);
        Assert.Equal(0, harness.Platform.RestoreFromBackupCalls);
        Assert.Contains(result.Evidence, line => line.Contains("overlap", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 有残留pending时应用相对位置直接拒绝()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = ArrangedState();
        harness.Platform.Pending = DisplayTestData.Pending();

        var result = await harness.Service.ApplyExtendedLayoutAsync(new LayoutOffset(1920, 0));

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.PendingUnresolved, result.Code);
        Assert.Equal(0, harness.Platform.CaptureBackupCalls);
        Assert.Empty(harness.Platform.PositionModes);
    }

    // ---------- SetPrimaryAsync ----------

    [Fact]
    public async Task 设内置为主屏时内置落原点外接整体平移()
    {
        // 换锚（§3.5）：目标屏 → (0,0)，其余屏按当前相对位形平移——
        // 外接原本在内置屏左侧 1920px（内置在 (1920,0)、外接在 (0,0)），
        // 换锚到内置后保持这个相对关系：外接挪到 (-1920,0)。
        using var harness = new DisplayHarness();
        var builtIn = DisplayTestData.Internal(bounds: DisplayTestData.RightScreen);
        var external = DisplayTestData.External(bounds: DisplayTestData.FullHd, isPrimary: true);
        harness.Platform.State = DisplayTestData.State(
            new[] { builtIn, external },
            hasPhysicalExternal: true);

        // 摆完后的读回：内置（目标屏）持主屏标志并落原点，外接在 (-1920,0)。
        harness.Platform.StateAfterPositions = DisplayTestData.State(
            new[]
            {
                DisplayTestData.Internal(bounds: DisplayTestData.FullHd, isPrimary: true),
                DisplayTestData.External(bounds: new DisplayRect(-1920, 0, 0, 1080)),
            },
            hasPhysicalExternal: true);

        var result = await harness.Service.SetPrimaryAsync(builtIn);

        Assert.True(result.Ok);
        Assert.Equal(PositionApplyMode.Persist, harness.Platform.PositionModes[^1]);
        AssertPosition(harness.Platform.PositionCalls[0], @"\\.\DISPLAY1", 0, 0);
        AssertPosition(harness.Platform.PositionCalls[0], @"\\.\DISPLAY2", -1920, 0);
        Assert.Contains("\"action\":\"set-primary\"", harness.LogLines[^1]);
    }

    [Fact]
    public async Task 设为主屏的目标不在活动拓扑时明确失败且零硬件调用()
    {
        // 审核 P3-6②：传进来的视图可能来自几秒前的枚举，目标屏已关时"设主屏"做不到。
        // 事前直接失败（快照都不写）：仅外接态里内置屏本来就不活动，若走到摆位才失败，
        // 用户已经历了快照 + 摆位两次屏幕动作——白闪一次再回滚正是这条前置要消灭的形态。
        using var harness = new DisplayHarness();
        harness.Platform.State = ArrangedState();
        var stale = DisplayTestData.External(gdi: @"\\.\DISPLAY9", active: false);

        var result = await harness.Service.SetPrimaryAsync(stale);

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.NoActiveDisplay, result.Code);
        Assert.Empty(harness.Platform.PositionModes);
        Assert.Equal(0, harness.Platform.CaptureBackupCalls);
        Assert.Equal(0, harness.Platform.RestoreFromBackupCalls);
    }

    [Fact]
    public async Task 没有物理外接时设主屏直接拒绝()
    {
        // 单屏机器没有"设主屏"可言（唯一屏必然已是主屏），走 pending/watchdog 那套
        // 是纯粹的浪费——事前拒绝零调用。
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(
            new[] { DisplayTestData.Internal() },
            topology: TopologyKind.InternalOnly);

        var result = await harness.Service.SetPrimaryAsync(DisplayTestData.Internal());

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.NoExternalDisplay, result.Code);
        Assert.Equal(0, harness.Platform.CaptureBackupCalls);
    }

    // ---------- 触控自动重绑（§3.2） ----------

    [Fact]
    public async Task 开屏后重绑失败时不判整体失败()
    {
        // 部分成功形态（§3.2 P2-5）：拓扑目标已达成，回滚只会让屏幕再黑一次。
        // Ok=true + TouchRebindFailed 让状态条给黄色警告，证据行可取证。
        using var harness = new DisplayHarness();
        var builtIn = DisplayTestData.Internal();
        var external = DisplayTestData.External();
        harness.Platform.State = DisplayTestData.State(
            new[] { DisplayTestData.Internal(active: false), external },
            hasPhysicalExternal: true,
            topology: TopologyKind.ExternalOnly);
        harness.Platform.StateAfterInternal = DisplayTestData.State(
            new[] { DisplayTestData.Internal(), DisplayTestData.External(active: false) },
            hasPhysicalExternal: true,
            topology: TopologyKind.InternalOnly);
        harness.Platform.Bindings = new[] { DisplayTestData.Unmapped(DisplayTestData.PhysicalTouch(monitorGdiName: external.GdiDeviceName)) };
        harness.Platform.BindResult = DisplayOperationResult.Failure(DisplayCode.TouchMappingApiMissing, "win32u 导出缺失");

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.True(result.Ok);
        Assert.Equal(DisplayCode.TouchRebindFailed, result.Code);
        Assert.Equal(1, harness.Platform.BindTouchToCalls);
        Assert.Contains(result.Evidence, line => line.Contains("touch-rebind=failed:TouchMappingApiMissing", StringComparison.Ordinal));

        // 日志的 code 字段带的是部分成功码，状态条据此选黄色。
        Assert.Contains("\"code\":\"TouchRebindFailed\"", harness.LogLines[^1]);
    }

    [Fact]
    public async Task 开屏后触控已绑定时重绑为零调用不写映射()
    {
        // quiet 内层现读现判：映射完好（读回全部指向内置屏）时不再写一次裸 syscall——
        // 重复写的副作用不明（#77.5），no-op 只留证据行。
        using var harness = new DisplayHarness();
        var builtIn = DisplayTestData.Internal();
        harness.Platform.State = DisplayTestData.State(
            new[] { DisplayTestData.Internal(active: false), DisplayTestData.External() },
            hasPhysicalExternal: true,
            topology: TopologyKind.ExternalOnly);
        harness.Platform.StateAfterInternal = DisplayTestData.State(
            new[] { DisplayTestData.Internal(), DisplayTestData.External(active: false) },
            hasPhysicalExternal: true,
            topology: TopologyKind.InternalOnly);
        harness.Platform.Bindings = new[]
        {
            DisplayTestData.Bound(DisplayTestData.PhysicalTouch(), builtIn.GdiDeviceName),
        };

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.True(result.Ok);
        Assert.Equal(0, harness.Platform.BindTouchToCalls);
        Assert.Contains(result.Evidence, line => line.Contains("touch-rebind=no-op", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 扩展链路里重绑在读回校验之前执行()
    {
        // §3.2 插入点：Windows 在阶段之间重置映射，若重绑放到校验之后，
        // 第 5 条会先判失败并回滚——顺序判据必须钉死。
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplaySessionServiceTestsFixtures.ExtendedState();
        harness.Platform.StateAfterStageA = DisplaySessionServiceTestsFixtures.ExtendedState();
        harness.Platform.StateAfterPositions = DisplaySessionServiceTestsFixtures.ArrangedState();
        harness.Platform.Bindings = new[]
        {
            // 映射被 Windows 重置（设备自报未映射）：quiet 重绑必须真的写一次并读回。
            DisplayTestData.Unmapped(DisplayTestData.PhysicalTouch(monitorGdiName: null)),
        };
        harness.Platform.BindingsAfterBind = new[]
        {
            DisplayTestData.Bound(
                DisplayTestData.PhysicalTouch(monitorGdiName: @"\\.\DISPLAY1"),
                @"\\.\DISPLAY1"),
        };

        var result = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInRight);

        Assert.True(result.Ok);
        var rebind = harness.Platform.Calls.FindIndex(call => call.StartsWith("BindTouchTo", StringComparison.Ordinal));
        var persist = harness.IndexOf("ApplyPositions(Persist)");
        Assert.True(rebind >= 0, "重绑必须发生过");
        Assert.True(rebind < persist, "重绑必须在落库（含读回校验）之前");
        Assert.Contains(result.Evidence, line => line.Contains("touch-rebind=ok", StringComparison.Ordinal));
    }

    // ---------- RestoreLastConfigKeepLock 的 offset 重放 ----------

    [Fact]
    public async Task 重锁重放最近一次应用的相对位置()
    {
        // §3.5 第 6 条：编辑窗口应用的布局就是用户的相对位置意图；
        // 恢复锁定模式重放的是那个具体 offset，而不是回落到左/右预设。
        using var harness = new DisplayHarness();
        harness.Platform.State = ArrangedState();
        harness.Platform.StateAfterPositions = DisplayTestData.State(
            new[]
            {
                DisplayTestData.Internal(bounds: new DisplayRect(2560, 0, 4480, 1080)),
                DisplayTestData.External(bounds: DisplayTestData.FullHd, isPrimary: true),
            },
            hasPhysicalExternal: true);

        var applied = await harness.Service.ApplyExtendedLayoutAsync(new LayoutOffset(2560, 0));
        Assert.True(applied.Ok);

        // 模拟"重启后"：回到已摆好的布局，走恢复 + 重锁。
        harness.Platform.Backup = DisplayTestData.Backup();
        harness.Platform.State = ArrangedState();

        var restored = await harness.Service.RestoreLastConfigKeepLockAsync();

        Assert.True(restored.Ok);
        Assert.NotEmpty(harness.Platform.PositionCalls);
        Assert.Contains(
            harness.Platform.PositionCalls[^1],
            position => position.GdiDeviceName == @"\\.\DISPLAY1" && position.X == 2560);
    }

    // ---------- 审核 P2-2 / P3-5：内置屏持主屏标志时的 offset 与重放 ----------

    [Fact]
    public async Task 内置屏持主屏标志时非零offset被丢弃不摆主屏()
    {
        // 审核 P2-2：内置屏即主屏时，"内置相对主屏"的 offset 语义退化成"主屏相对自身"——
        // 非零值若照摆，规划器会把主屏挪离 (0,0)，Windows 要么 87 回滚（白闪一次），
        // 要么静默归一化（摆了等于没摆）。丢弃 override = 视为已就位：
        // 锚已在原点、其余屏保持相对位形 → 阶段 B 跳过、零回滚，持久化的陈旧 offset 无害。
        using var harness = new DisplayHarness();
        var primaryBuiltIn = DisplayTestData.Internal(bounds: DisplayTestData.FullHd, isPrimary: true);
        harness.Platform.State = DisplayTestData.State(
            new[] { primaryBuiltIn, DisplayTestData.External(bounds: DisplayTestData.RightScreen) },
            hasPhysicalExternal: true);
        harness.Platform.StateAfterStageA = harness.Platform.State;

        var result = await harness.Service.EnsureExtendedAsync(new LayoutOffset(1920, 0));

        Assert.True(result.Ok);
        Assert.Equal(new[] { PositionApplyMode.Persist }, harness.Platform.PositionModes);
        Assert.Equal(0, harness.Platform.RestoreFromBackupCalls);
        Assert.Contains(result.Evidence, line => line.Contains("offset=dropped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 内置屏持主屏时选左的重锁重放仍按左侧换算()
    {
        // 审核 P3-5：锚 = 内置屏时 offset 语义退化、无法记具体值，但方向意图必须保留——
        // 重放时按当时的锚走预设换算。若回落硬编码 BuiltInRight，重放会把外接摆到内置
        // 左侧（负偏移），用户选过的"内置在左"被无声翻转。
        using var harness = new DisplayHarness();

        // 第一次：内置（持主屏标志）在原点、外接在右——选"内置在左"。
        harness.Platform.State = DisplayTestData.State(
            new[]
            {
                DisplayTestData.Internal(bounds: DisplayTestData.FullHd, isPrimary: true),
                DisplayTestData.External(bounds: DisplayTestData.RightScreen),
            },
            hasPhysicalExternal: true);

        var first = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInLeft);
        Assert.True(first.Ok);

        // 模拟"重启后"：外接在内置屏左侧（另一个环境状态），走恢复 + 重锁。
        harness.Platform.Backup = DisplayTestData.Backup();
        harness.Platform.State = DisplayTestData.State(
            new[]
            {
                DisplayTestData.Internal(bounds: DisplayTestData.FullHd, isPrimary: true),
                DisplayTestData.External(bounds: new DisplayRect(-1920, 0, 0, 1080)),
            },
            hasPhysicalExternal: true);
        harness.Platform.StateAfterStageA = harness.Platform.State;
        harness.Platform.StateAfterPositions = DisplayTestData.State(
            new[]
            {
                DisplayTestData.Internal(bounds: DisplayTestData.FullHd, isPrimary: true),
                DisplayTestData.External(bounds: new DisplayRect(1920, 0, 3840, 1080)),
            },
            hasPhysicalExternal: true);

        var restored = await harness.Service.RestoreLastConfigKeepLockAsync();

        Assert.True(restored.Ok);

        // 重放把外接摆回内置屏右侧（= 内置在左成立），而不是翻到左侧。
        Assert.Contains(
            harness.Platform.PositionCalls[^1],
            position => position.GdiDeviceName == @"\\.\DISPLAY2" && position.X == 1920);
    }

    // ---------- 审核 P3-4：显式「仅内置」入口的重绑部分成功形态 ----------

    [Fact]
    public async Task 显式仅内置入口重绑失败时也是部分成功()
    {
        // 审核 P3-4：三选一的「仅内置」与双态开关共用 SetTopologyCore 的开屏链，
        // 部分成功形态（Ok=true + TouchRebindFailed + 零回滚）必须在显式入口上也成立——
        // 拓扑目标已达成，触控没绑上不该让用户经历一次回滚黑屏。
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(
            new[] { DisplayTestData.Internal(active: false), DisplayTestData.External() },
            hasPhysicalExternal: true,
            topology: TopologyKind.ExternalOnly);
        harness.Platform.StateAfterInternal = DisplayTestData.State(
            new[] { DisplayTestData.Internal(), DisplayTestData.External(active: false) },
            hasPhysicalExternal: true,
            topology: TopologyKind.InternalOnly);
        harness.Platform.Bindings = new[]
        {
            DisplayTestData.Unmapped(DisplayTestData.PhysicalTouch(monitorGdiName: @"\\.\DISPLAY2")),
        };
        harness.Platform.BindResult = DisplayOperationResult.Failure(DisplayCode.TouchMappingApiMissing, "win32u 导出缺失");

        var result = await harness.Service.ShowOnlyInternalAsync();

        Assert.True(result.Ok);
        Assert.Equal(DisplayCode.TouchRebindFailed, result.Code);
        Assert.Equal(1, harness.Platform.BindTouchToCalls);
        Assert.Equal(0, harness.Platform.RestoreFromBackupCalls);
        Assert.Contains(result.Evidence, line => line.Contains("touch-rebind=failed:TouchMappingApiMissing", StringComparison.Ordinal));

        // 日志同一行里能对上动作键与部分成功码：这是状态条黄色警告的唯一数据来源。
        var logLine = harness.LogLines[^1];
        Assert.Contains("\"code\":\"TouchRebindFailed\"", logLine);
        Assert.Contains("\"action\":\"show-only-internal\"", logLine);
    }

    // ---------- 夹具 ----------

    /// <summary>已摆好的扩展态：外接（持主屏标志）在 (0,0)，内置在右。</summary>
    private static DisplayState ArrangedState() =>
        DisplayTestData.State(
            new[]
            {
                DisplayTestData.Internal(bounds: DisplayTestData.RightScreen),
                DisplayTestData.External(bounds: DisplayTestData.FullHd, isPrimary: true),
            },
            hasPhysicalExternal: true);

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

/// <summary>跨测试文件共用的扩展态夹具（避免每份测试文件复制一份形状不同的"同名"夹具）。</summary>
internal static class DisplaySessionServiceTestsFixtures
{
    public static DisplayState ExtendedState() =>
        DisplayTestData.State(
            new[]
            {
                DisplayTestData.Internal(bounds: DisplayTestData.FullHd),
                DisplayTestData.External(bounds: DisplayTestData.RightScreen),
            },
            hasPhysicalExternal: true);

    public static DisplayState ArrangedState() =>
        DisplayTestData.State(
            new[]
            {
                DisplayTestData.Internal(bounds: DisplayTestData.RightScreen),
                DisplayTestData.External(bounds: DisplayTestData.FullHd, isPrimary: true),
            },
            hasPhysicalExternal: true);
}
