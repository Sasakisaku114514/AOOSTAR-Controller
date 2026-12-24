using AOOSTAR.Application.Display;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Tests.Display;

/// <summary>
/// 两段式扩展（SDS §5.2）与六条读回校验（§5.3）。全部用假 platform，395 上可跑。
/// </summary>
/// <remarks>
/// <para>
/// 这一批的判据几乎都不是"返回值对不对"，而是<b>顺序与次数</b>：
/// 快照必须在写硬件之前、落库只能发生在六条校验之后、失败必须回滚、
/// 已知必须 ALLOW_CHANGES 的机器不能每次都先闪一次屏。只断言 <c>Ok</c> 的用例对这些全部免疫。
/// </para>
/// <para>
/// 六条校验逐条一个用例：SDS 要求"六条全过才落库"，那么"哪一条在拦"就必须是可区分的——
/// 六条共用 <see cref="DisplayCode.ReadbackMismatch"/> 时，370 现场只能看到"读回不符"，
/// 而真正要修的东西（原点、重叠、拓扑形态、触控、目标屏解析）完全不同。
/// </para>
/// </remarks>
public sealed class EnsureExtendedTests
{
    // ---------- 前置：pending 与快照 ----------

    [Fact]
    public async Task 已有pending时直接返回PendingUnresolved且零硬件调用()
    {
        // 不并发改拓扑（§5.2 步骤 1）：pending 还没结算就再切一次，看门狗到点回滚的是第二次的快照。
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.Pending = DisplayTestData.Pending();

        var result = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInRight);

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.PendingUnresolved, result.Code);
        Assert.Equal(0, harness.Platform.CaptureBackupCalls);
        Assert.Equal(0, harness.Platform.SetExtendedTopologyCalls);
        Assert.Empty(harness.Platform.PositionModes);
    }

    [Fact]
    public async Task 快照写不成时中止且不点亮扩展()
    {
        // S4a 是整条链的安全前提：没有快照就没有回滚依据（§4.7 第 7 条）。
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.CaptureResult = DisplayOperationResult.Failure(DisplayCode.PlatformUnavailable, "磁盘满");

        var result = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInRight);

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.PlatformUnavailable, result.Code);
        Assert.Equal(0, harness.Platform.SetExtendedTopologyCalls);
        Assert.Equal(0, harness.Platform.RestoreFromBackupCalls);
    }

    // ---------- 阶段 A ----------

    [Fact]
    public async Task 阶段A失败时回滚并记rollback为true()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.SetExtendedTopologyResult = DisplayOperationResult.Failure(
            DisplayCode.InvalidConfig,
            "系统拒绝",
            "rc=87");

        var result = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInRight);

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.InvalidConfig, result.Code);
        Assert.Equal(1, harness.Platform.RestoreFromBackupCalls);
        Assert.Empty(harness.Platform.PositionModes);
        Assert.Contains("\"rollback\":true", harness.LogLines[^1]);
    }

    // ---------- 阶段 B 的升级路径 ----------

    [Fact]
    public async Task Exact失败时升级到AllowChanges并沿用同一组坐标()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.StateAfterStageA = ExtendedState();
        harness.Platform.StateAfterPositions = ArrangedState();
        harness.Platform.ExactResult = DisplayOperationResult.Failure(
            DisplayCode.InvalidConfig,
            "精确摆位被拒绝",
            "allow-changes=false",
            "rc=87");

        var result = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInRight);

        Assert.True(result.Ok);
        Assert.Equal(
            new[] { PositionApplyMode.Exact, PositionApplyMode.AllowChanges, PositionApplyMode.Persist },
            harness.Platform.PositionModes);

        // 两次摆位必须是同一组坐标：升级只换 flag，不重算位置（重算会用到已经被微调过的读回）。
        Assert.Equal(harness.Platform.PositionCalls[0], harness.Platform.PositionCalls[1]);
        AssertPosition(harness.Platform.PositionCalls[0], @"\\.\DISPLAY2", 0, 0);
        AssertPosition(harness.Platform.PositionCalls[0], @"\\.\DISPLAY1", 1920, 0);
    }

    [Fact]
    public async Task Exact与AllowChanges都失败时回滚且不落库()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.StateAfterStageA = ExtendedState();
        harness.Platform.ExactResult = DisplayOperationResult.Failure(DisplayCode.InvalidConfig, "拒绝", "rc=87");
        harness.Platform.AllowChangesResult = DisplayOperationResult.Failure(DisplayCode.InvalidConfig, "仍拒绝", "rc=87");

        var result = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInRight);

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.InvalidConfig, result.Code);
        Assert.Equal(new[] { PositionApplyMode.Exact, PositionApplyMode.AllowChanges }, harness.Platform.PositionModes);
        Assert.Equal(1, harness.Platform.RestoreFromBackupCalls);

        // 回滚后**必须结算 pending**：否则同一进程里再点扩展会被"尚未结算"挡住，
        // 用户只能重启应用——而硬件其实已经回到快照状态了。
        Assert.Equal(1, harness.Platform.CommitPendingCalls);
    }

    [Fact]
    public async Task 落库失败时回滚并按ReadbackMismatch上报()
    {
        // 拓扑与位置都对，但没写进显示库：重启后回到旧配置，而用户以为已锁定（§5.2 步骤 7）。
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.StateAfterStageA = ExtendedState();
        harness.Platform.StateAfterPositions = ArrangedState();
        harness.Platform.PersistResult = DisplayOperationResult.Failure(DisplayCode.InvalidConfig, "落库被拒", "rc=87");

        var result = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInRight);

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.ReadbackMismatch, result.Code);
        Assert.Equal(1, harness.Platform.RestoreFromBackupCalls);

        // 落库失败也要回滚 + 清 pending（同一条口径：失败后必须能重试）。
        Assert.Equal(1, harness.Platform.CommitPendingCalls);
        Assert.Contains(result.Evidence, line => line.StartsWith("persist-failed=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 全过时顺序为快照_阶段A_摆位_校验_落库_提交()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.StateAfterStageA = ExtendedState();
        harness.Platform.StateAfterPositions = ArrangedState();

        var result = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInRight);

        Assert.True(result.Ok);

        var capture = harness.IndexOf("CaptureBackup");
        var stageA = harness.IndexOf("SetExtendedTopology");
        var persist = harness.IndexOf("ApplyPositions(Persist)");
        var commit = harness.IndexOf("CommitPending");

        Assert.True(capture >= 0 && stageA > capture, "快照必须先于阶段 A。");
        Assert.True(persist > stageA, "落库必须在阶段 A 之后。");
        Assert.True(commit > persist, "提交必须在落库之后。");

        // 只有一次落库，且它是最后一次摆位：中途的 Exact/AllowChanges 都不许带 SAVE_TO_DATABASE。
        Assert.Single(harness.Platform.PositionModes.FindAll(mode => mode == PositionApplyMode.Persist));
    }

    [Fact]
    public async Task 外接已在原点且不重叠时跳过阶段B只做落库()
    {
        // §5.2 步骤 4：读回成立就跳到六条校验。此时不需要再摆一次位（少闪一次屏），
        // 但仍要落库——阶段 A 刻意没写数据库。
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.StateAfterStageA = ArrangedState();

        var result = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInRight);

        Assert.True(result.Ok);
        Assert.Equal(new[] { PositionApplyMode.Persist }, harness.Platform.PositionModes);
        Assert.Contains(result.Evidence, line => line.Contains("stageB=skipped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 内置在左侧时按负的内置宽算坐标()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.StateAfterStageA = ExtendedState();

        // 摆完之后的读回必须与请求一致，否则六条校验会拦在"主屏与预期不符"上（外接持主屏标志）。
        harness.Platform.StateAfterPositions = DisplayTestData.State(
            new[]
            {
                DisplayTestData.Internal(bounds: new DisplayRect(-1920, 0, 0, 1080)),
                DisplayTestData.External(bounds: DisplayTestData.FullHd, isPrimary: true),
            },
            hasPhysicalExternal: true);

        var result = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInLeft);

        Assert.True(result.Ok);
        AssertPosition(harness.Platform.PositionCalls[0], @"\\.\DISPLAY1", -1920, 0);
        AssertPosition(harness.Platform.PositionCalls[0], @"\\.\DISPLAY2", 0, 0);
    }

    // ---------- displayUsesAllowChanges 的缓存与复用 ----------

    [Fact]
    public async Task 一次AllowChanges成功后第二次直接从AllowChanges起步()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.StateAfterStageA = ExtendedState();
        harness.Platform.StateAfterPositions = ArrangedState();
        harness.Platform.ExactResult = DisplayOperationResult.Failure(DisplayCode.InvalidConfig, "拒绝", "rc=87");

        var first = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInRight);
        Assert.True(first.Ok);

        harness.Platform.PositionModes.Clear();

        var second = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInRight);
        Assert.True(second.Ok);

        // 已知本机必须带 ALLOW_CHANGES：再按 Exact 起步就是每次多闪一次屏（§5.2 末段）。
        Assert.Equal(PositionApplyMode.AllowChanges, harness.Platform.PositionModes[0]);
        Assert.DoesNotContain(PositionApplyMode.Exact, harness.Platform.PositionModes);
    }

    [Fact]
    public async Task 证据没写allow_changes为真时不缓存()
    {
        // 缓存只认实现层写下的证据串，不按"用了哪一档"推：AllowChanges 被原样接受
        // 不代表本机必须用它（§5.1 把这条事实的唯一来源钉在证据里）。
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.StateAfterStageA = ExtendedState();
        harness.Platform.StateAfterPositions = ArrangedState();
        harness.Platform.ExactResult = DisplayOperationResult.Failure(DisplayCode.InvalidConfig, "拒绝", "rc=87");
        harness.Platform.AllowChangesResult = DisplayOperationResult.Success("已摆位", "allow-changes=false");

        var first = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInRight);
        Assert.True(first.Ok);

        harness.Platform.PositionModes.Clear();

        await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInRight);

        Assert.Equal(PositionApplyMode.Exact, harness.Platform.PositionModes[0]);
    }

    // ---------- 六条校验逐条失败 ----------

    [Fact]
    public async Task 第一条_两块没有同时活动时回滚()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.StateAfterStageA = ExtendedState();
        harness.Platform.StateAfterPositions = DisplayTestData.State(
            new[]
            {
                DisplayTestData.Internal(active: false),
                DisplayTestData.External(bounds: DisplayTestData.FullHd),
            },
            hasPhysicalExternal: true);

        var result = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInRight);

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.ReadbackMismatch, result.Code);
        Assert.Contains(result.Evidence, line => line.Contains("check=1-active", StringComparison.Ordinal));
        Assert.Equal(1, harness.Platform.RestoreFromBackupCalls);
    }

    [Fact]
    public async Task 第二条_读回主屏与预期不符时报PrimaryMismatch()
    {
        // B1.5-d §3.5 第 2 条：主屏可任一屏后，"外接在原点"降级为默认布局；
        // 六条校验第 2 条改判"读回的 MONITORINFOF_PRIMARY 屏 == 本次应用的预期主屏"。
        // 这里模拟"摆位后 Windows 把主屏标到了内置屏上"：预期主屏是外接（锚），读回是内置 → 拦。
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.StateAfterStageA = ExtendedState();

        harness.Platform.StateAfterPositions = DisplayTestData.State(
            new[]
            {
                DisplayTestData.Internal(bounds: DisplayTestData.FullHd, isPrimary: true),
                DisplayTestData.External(bounds: DisplayTestData.RightScreen),
            },
            hasPhysicalExternal: true);

        var result = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInRight);

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.PrimaryMismatch, result.Code);
        Assert.Contains(result.Evidence, line => line.Contains("check=2-primary", StringComparison.Ordinal));
        Assert.Equal(1, harness.Platform.RestoreFromBackupCalls);
    }

    [Fact]
    public async Task 第三条_两块矩形重叠时回滚()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.StateAfterStageA = ExtendedState();
        harness.Platform.StateAfterPositions = DisplayTestData.State(
            new[]
            {
                DisplayTestData.Internal(bounds: DisplayTestData.FullHd),
                DisplayTestData.External(bounds: DisplayTestData.FullHd, isPrimary: true),
            },
            hasPhysicalExternal: true);

        var result = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInRight);

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.ReadbackMismatch, result.Code);
        Assert.Contains(result.Evidence, line => line.Contains("check=3-overlap", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 第四条_拓扑不是扩展时回滚()
    {
        // 两块都活动、位置也对，但形态是复制：桌面上只有一份画面，扩展没有成立。
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.StateAfterStageA = ExtendedState();
        harness.Platform.StateAfterPositions = DisplayTestData.State(
            new[]
            {
                DisplayTestData.Internal(bounds: DisplayTestData.RightScreen),
                DisplayTestData.External(bounds: DisplayTestData.FullHd, isPrimary: true),
            },
            hasPhysicalExternal: true,
            topology: TopologyKind.Cloned);

        var result = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInRight);

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.ReadbackMismatch, result.Code);
        Assert.Contains(result.Evidence, line => line.Contains("check=4-topology", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 第五条_触控仍指向别的屏且重绑失败时报TouchRebindFailed不回滚()
    {
        // B1.5-d §3.2：拓扑变更后触控由自动重绑负责，其结论是部分成功形态——
        // 重绑失败（读回仍指向外接）时不再判整体失败、更不回滚拓扑（P2-5）：
        // 回滚只会让屏幕再黑一次而触控问题依旧。旧的 TouchIdentityMismatch 回滚语义
        // 被"重绑在前 + 失败不阻断"取代（§3.2 插入点对第 5 条的冲突消解）。
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.StateAfterStageA = ExtendedState();
        harness.Platform.StateAfterPositions = ArrangedState();
        harness.Platform.Bindings = new[]
        {
            // 设备自报映射到外接屏（DISPLAY2）：重绑会尝试写映射并读回。
            DisplayTestData.Bound(
                DisplayTestData.PhysicalTouch(monitorGdiName: @"\\.\DISPLAY2"),
                @"\\.\DISPLAY2"),
        };

        var result = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInRight);

        Assert.True(result.Ok);
        Assert.Equal(DisplayCode.TouchRebindFailed, result.Code);
        Assert.Equal(1, harness.Platform.BindTouchToCalls);
        Assert.Equal(0, harness.Platform.RestoreFromBackupCalls);
        Assert.Contains(result.Evidence, line => line.Contains("touch-rebind=failed:ReadbackMismatch", StringComparison.Ordinal));

        // 日志 code 带部分成功码（状态条据此给黄色），证据里没有回滚行。
        Assert.Contains("\"code\":\"TouchRebindFailed\"", harness.LogLines[^1]);
        Assert.DoesNotContain(result.Evidence, line => line.StartsWith("rollback=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 第五条_触控仍指向内置时不拦()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.StateAfterStageA = ExtendedState();
        harness.Platform.StateAfterPositions = ArrangedState();
        harness.Platform.Bindings = new[]
        {
            DisplayTestData.Bound(DisplayTestData.PhysicalTouch(), @"\\.\DISPLAY1"),
        };

        var result = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInRight);

        Assert.True(result.Ok);
        Assert.Contains(result.Evidence, line => line.Contains("identity=path", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 第六条_目标屏解析降级时回滚()
    {
        // 改完之后内置屏的 INTERNAL 标识丢了：小屏识别四级全失败，目标屏解析退化成"按主屏兜底"。
        // 此时全屏窗口会跑到外接屏上——锁定模式等于失效，而前五条全都成立。
        var lostFlag = DisplayTestData.Internal(bounds: DisplayTestData.RightScreen) with
        {
            IsInternal = false,
            FriendlyName = "Generic Panel",
        };

        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.StateAfterStageA = ExtendedState();
        harness.Platform.StateAfterPositions = DisplayTestData.State(
            new[] { lostFlag, DisplayTestData.External(bounds: DisplayTestData.FullHd, isPrimary: true) },
            hasPhysicalExternal: true);

        var result = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInRight);

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.ReadbackMismatch, result.Code);
        Assert.Contains(result.Evidence, line => line.Contains("check=6-resolve", StringComparison.Ordinal));
        Assert.Contains(result.Evidence, line => line.Contains("degraded=true", StringComparison.Ordinal));
    }

    // ---------- 夹具 ----------

    /// <summary>阶段 A 之后的典型形态：内置在 (0,0)，外接在右边（还需要阶段 B 摆一次）。</summary>
    private static DisplayState ExtendedState() =>
        DisplayTestData.State(
            new[]
            {
                DisplayTestData.Internal(bounds: DisplayTestData.FullHd),
                DisplayTestData.External(bounds: DisplayTestData.RightScreen),
            },
            hasPhysicalExternal: true);

    /// <summary>已经摆好的形态：外接在 (0,0)（持主屏标志 = 预期主屏），内置在右（阶段 B 无事可做）。</summary>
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
