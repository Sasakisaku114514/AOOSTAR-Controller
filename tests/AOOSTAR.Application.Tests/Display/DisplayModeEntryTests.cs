using AOOSTAR.Application.Display;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Tests.Display;

/// <summary>
/// B1.5 设置页「显示」区需要的服务入口（SDS §5.9）：显式三态拓扑、钉住目标屏的分辨率、
/// 以及"恢复上次配置但保留锁定模式"（§5.8 互锁第 2/3 条）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么这些能力要在服务层而不是视图模型里拼</b>：三态拓扑与双态开关共用同一套前置
/// （远程会话、看门狗、快照、回滚、读回、触控口径）。在视图模型里用"先切一次再判断要不要再切一次"
/// 拼出来，等于把回滚链复制一份——那种副本一旦与主链分叉，症状是"点一次改两次屏"。
/// </para>
/// <para>
/// 每条用例的判据都是<b>落到哪个硬件调用、调用了几次</b>，而不是返回值文案：
/// 返回值只说明服务自己的结论，改错屏时它同样会报 Ok。
/// </para>
/// </remarks>
public sealed class DisplayModeEntryTests
{
    // ---------- 三选一：方向是入参，不是"当前状态的反面" ----------

    [Fact]
    public async Task 扩展态下选仅内置关的是外接屏()
    {
        // 双态开关在扩展态下只会给「仅外接」（内置是活动的 → 反面就是关它）。
        // 设置页的三选一必须能把"扩展"直接改成"仅内置"，否则用户在锁定模式里点「仅内置」
        // 会得到相反的结果——这是六条互锁之外最容易做错的一处。
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.StateAfterInternal = InternalOnlyState();

        var result = await harness.Service.ShowOnlyInternalAsync();

        Assert.True(result.Ok);
        Assert.Equal(1, harness.Platform.ShowOnlyInternalCalls);
        Assert.Equal(0, harness.Platform.ShowOnlyExternalCalls);
    }

    [Fact]
    public async Task 仅内置态下选仅外接关的是自带屏()
    {
        // 反向同理：内置不活动时双态开关会"开内置"，而用户明确要的是「仅外接」。
        // 前置必须真的有一块物理外接（否则 S3③ 会拦下：关了小屏就无屏可用）。
        using var harness = new DisplayHarness();
        harness.Platform.State = InternalWithIdleExternalState();
        harness.Platform.StateAfterExternal = ExternalOnlyState();

        var result = await harness.Service.ShowOnlyExternalAsync();

        Assert.True(result.Ok);
        Assert.Equal(1, harness.Platform.ShowOnlyExternalCalls);
        Assert.Equal(0, harness.Platform.ShowOnlyInternalCalls);
    }

    [Fact]
    public async Task 显式入口仍然走完整的回滚链()
    {
        // 共用 Core 的意义就在这一条：端口失败 → 回滚 + 结算 pending，不能因为换了入口就少一段。
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.ShowInternalResult = DisplayOperationResult.Failure(DisplayCode.InvalidConfig, "拒绝", "rc=87");

        var result = await harness.Service.ShowOnlyInternalAsync();

        Assert.False(result.Ok);
        Assert.Equal(1, harness.Platform.RestoreFromBackupCalls);
        Assert.Equal(1, harness.Platform.CommitPendingCalls);
    }

    // ---------- 互锁第 3 条：锁定模式下分辨率钉在内置屏 ----------

    [Fact]
    public async Task 钉住内置屏时分辨率改的是内置屏()
    {
        // 构造"解析器会选外接"的形态：内置屏的 INTERNAL 标识读不回来（⑤ 兜底）。
        // ⑤ 的落点是"非主屏那块"，所以把内置屏放在原点、外接屏放在右侧——
        // 此时解析器会选外接屏，而锁定模式传进来的目标是内置屏，两者的答案必须不同。
        // 内置屏当前是非原分辨率（1280×720），否则会走幂等分支、根本不会调 SetMode，
        // 那样这条用例就变成"两个分支都零调用"的恒真断言。
        var unidentified = DisplayTestData.Internal(
            bounds: DisplayTestData.FullHd,
            mode: DisplayTestData.Mode720p) with
        {
            IsInternal = false,
            FriendlyName = "Generic Panel",
            TargetId = 400,
        };
        var external = DisplayTestData.External(bounds: DisplayTestData.RightScreen);

        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(
            new[] { unidentified, external },
            hasPhysicalExternal: true);

        var resolved = BuiltInDisplayResolver.ResolveTarget(harness.Platform.State, isRemoteSession: false);
        Assert.Equal(@"\\.\DISPLAY2", resolved.Target?.GdiDeviceName);

        var result = await harness.Service.ApplyNativeResolutionAsync(unidentified);

        Assert.True(result.Ok);
        Assert.Equal(@"\\.\DISPLAY1", harness.Platform.LastSetModeTarget?.GdiDeviceName);
        Assert.Equal((1920, 1080), harness.Platform.LastSetMode);
        Assert.Contains("target-pinned=true", result.Evidence);
    }

    [Fact]
    public async Task 钉住已不活动的屏时明确失败且零调用()
    {
        // 传进来的快照可能已经过期（页面 5 s 复核）。改一块不在活动拓扑里的屏做不到，
        // 必须报"没有活动显示器"而不是"成功"——那种假成功会让用户以为分辨率已经改好了。
        using var harness = new DisplayHarness();
        harness.Platform.State = InternalOnlyState();
        var stale = DisplayTestData.External(active: false);

        var result = await harness.Service.ApplyNativeResolutionAsync(stale);

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.NoActiveDisplay, result.Code);
        Assert.Equal(0, harness.Platform.SetModeCalls);
        Assert.Contains("target-pinned=inactive", result.Evidence);
    }

    // ---------- 互锁第 2 条：恢复上次配置后保留锁定模式 ----------

    [Fact]
    public async Task 恢复配置后仍在锁定模式时会重新扩展()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.Backup = DisplayTestData.Backup();
        harness.Platform.StateAfterStageA = ExtendedState();
        harness.Platform.StateAfterPositions = ArrangedState();

        var result = await harness.Service.RestoreLastConfigKeepLockAsync();

        Assert.True(result.Ok);
        Assert.Equal(1, harness.Platform.RestoreFromBackupCalls);
        Assert.Equal(1, harness.Platform.SetExtendedTopologyCalls);
        Assert.Contains("lock=reapplied-after-restore", result.Evidence);
    }

    [Fact]
    public async Task 非锁定模式恢复后不会自动扩展()
    {
        // 用户本来就只要内置屏：恢复之后又给他扩上去，等于这次恢复没做。
        using var harness = new DisplayHarness();
        harness.Platform.State = InternalOnlyState();
        harness.Platform.Backup = DisplayTestData.Backup();

        var result = await harness.Service.RestoreLastConfigKeepLockAsync();

        Assert.True(result.Ok);
        Assert.Equal(1, harness.Platform.RestoreFromBackupCalls);
        Assert.Equal(0, harness.Platform.SetExtendedTopologyCalls);
    }

    [Fact]
    public async Task 恢复后重锁失败时把两件事分开报()
    {
        // 屏幕确实回到了快照那份配置（恢复成功），但扩展没重上（看门狗不在）。
        // 只报"恢复失败"会让用户以为屏幕还是坏的；只报"成功"会让用户以为还在锁定模式。
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.Backup = DisplayTestData.Backup();
        harness.Platform.WatchdogAlive = false;

        var result = await harness.Service.RestoreLastConfigKeepLockAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.WatchdogNotAlive, result.Code);
        Assert.Equal(1, harness.Platform.RestoreFromBackupCalls);
        Assert.Contains("lock=reapplied-after-restore", result.Evidence);
        Assert.Contains("已恢复上次显示配置", result.Message);
    }

    [Fact]
    public async Task 恢复失败时不再尝试重锁()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.Backup = null;

        var result = await harness.Service.RestoreLastConfigKeepLockAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.NoBackup, result.Code);
        Assert.Equal(0, harness.Platform.SetExtendedTopologyCalls);
    }

    [Fact]
    public async Task 重锁沿用户选过的相对位置()
    {
        // 用户把内置屏放在左边，恢复之后重新扩展不能把他改成右边——那是一次无声的布局变更。
        using var harness = new DisplayHarness();
        harness.Platform.State = ExtendedState();
        harness.Platform.StateAfterStageA = ExtendedState();
        harness.Platform.StateAfterPositions = DisplayTestData.State(
            new[]
            {
                DisplayTestData.Internal(bounds: new DisplayRect(-1920, 0, 0, 1080)),
                DisplayTestData.External(bounds: DisplayTestData.FullHd, isPrimary: true),
            },
            hasPhysicalExternal: true);

        var first = await harness.Service.EnsureExtendedAsync(ExtendedLayout.BuiltInLeft);
        Assert.True(first.Ok);

        harness.Platform.PositionCalls.Clear();
        harness.Platform.Backup = DisplayTestData.Backup();
        harness.Platform.State = ExtendedState();

        var restored = await harness.Service.RestoreLastConfigKeepLockAsync();
        Assert.True(restored.Ok);

        // 重锁那一次会摆两遍同一组坐标（Exact 一次、落库一次）：两次都必须是"内置在左侧"。
        Assert.NotEmpty(harness.Platform.PositionCalls);
        foreach (var positions in harness.Platform.PositionCalls)
        {
            Assert.Contains(positions, position =>
                position.GdiDeviceName == @"\\.\DISPLAY1" && position.X == -1920);
        }
    }

    // ---------- 夹具 ----------

    private static DisplayState ExtendedState() =>
        DisplayTestData.State(
            new[]
            {
                DisplayTestData.Internal(bounds: DisplayTestData.FullHd),
                DisplayTestData.External(bounds: DisplayTestData.RightScreen),
            },
            hasPhysicalExternal: true);

    private static DisplayState ArrangedState() =>
        DisplayTestData.State(
            new[]
            {
                DisplayTestData.Internal(bounds: DisplayTestData.RightScreen),
                DisplayTestData.External(bounds: DisplayTestData.FullHd, isPrimary: true),
            },
            hasPhysicalExternal: true);

    private static DisplayState InternalOnlyState() =>
        DisplayTestData.State(
            new[] { DisplayTestData.Internal() },
            topology: TopologyKind.InternalOnly);

    /// <summary>内置屏亮着、外接屏插着但没点亮：这正是「仅内置 → 仅外接」的起点。</summary>
    private static DisplayState InternalWithIdleExternalState() =>
        DisplayTestData.State(
            new[]
            {
                DisplayTestData.Internal(),
                DisplayTestData.External(bounds: DisplayTestData.RightScreen, active: false),
            },
            hasPhysicalExternal: true,
            topology: TopologyKind.InternalOnly);

    private static DisplayState ExternalOnlyState() =>
        DisplayTestData.State(
            new[] { DisplayTestData.External(bounds: DisplayTestData.FullHd, active: true) },
            hasPhysicalExternal: true,
            topology: TopologyKind.ExternalOnly);
}
