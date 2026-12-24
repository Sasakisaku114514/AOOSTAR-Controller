namespace AOOSTAR.Domain.Tests;

/// <summary>
/// 迁移矩阵穷举（SDS v3.1 §3.6）：3 状态 × 10 事件 = 30 格，逐格<b>精确</b>断言
/// 目标状态、<see cref="StateChange.RequiresFallback"/>、<see cref="StateChange.Version"/> 增量、
/// <see cref="StateChange.ManualEntryBlocked"/>、<see cref="StateChange.RequiresAudit"/> 与
/// <see cref="StateChange.Reason"/>。
/// <para>
/// Reason 用 <see cref="Assert.Equal(string, string)"/> 精确匹配，不用子串——
/// 子串匹配下 <c>"locked"</c> 命中 <c>"locked-idempotent"</c>，两格 Reason 互换测试仍会全绿。
/// </para>
/// 除特别说明外统一使用「四项准入全满足 + 用户已确认」的上下文。
/// </summary>
public sealed class ControlCoordinatorMatrixTests
{
    [Theory]
    // ---- Auto ----
    [InlineData(ControlState.Auto, EventKind.TempInvalidated, ControlState.Auto, false, 0, false, true, "auto-temperature-invalidated-recorded")]
    [InlineData(ControlState.Auto, EventKind.WriteFailed, ControlState.Auto, false, 0, false, false, "auto-write-failed-ignored")]
    [InlineData(ControlState.Auto, EventKind.Watchdog, ControlState.Auto, false, 0, false, false, "auto-watchdog-ignored")]
    [InlineData(ControlState.Auto, EventKind.SuspendResume, ControlState.Auto, false, 0, false, false, "auto-suspend-resume-provider-rebuild")]
    [InlineData(ControlState.Auto, EventKind.LeaseLost, ControlState.Auto, false, 0, false, false, "auto-lease-lost-ignored")]
    [InlineData(ControlState.Auto, EventKind.FirmwareTakeover, ControlState.Auto, false, 0, false, false, "auto-already-firmware-controlled")]
    [InlineData(ControlState.Auto, EventKind.FallbackFailed, ControlState.Auto, false, 0, false, true, "auto-unexpected-fallback-failed")]
    [InlineData(ControlState.Auto, EventKind.EnterManualRequest, ControlState.Manual, false, 1, false, false, "manual-entry-granted")]
    [InlineData(ControlState.Auto, EventKind.UnlockRequest, ControlState.Auto, false, 0, false, false, "not-locked")]
    [InlineData(ControlState.Auto, EventKind.Shutdown, ControlState.Auto, false, 0, false, false, "auto-shutdown-no-change")]
    // ---- Manual ----
    [InlineData(ControlState.Manual, EventKind.TempInvalidated, ControlState.Locked, true, 1, false, false, "fallback-required")]
    [InlineData(ControlState.Manual, EventKind.WriteFailed, ControlState.Locked, true, 1, false, false, "fallback-required")]
    [InlineData(ControlState.Manual, EventKind.Watchdog, ControlState.Locked, true, 1, false, false, "fallback-required")]
    [InlineData(ControlState.Manual, EventKind.SuspendResume, ControlState.Auto, true, 1, false, false, "fallback-required")]
    [InlineData(ControlState.Manual, EventKind.LeaseLost, ControlState.Auto, true, 1, false, false, "fallback-required")]
    [InlineData(ControlState.Manual, EventKind.FirmwareTakeover, ControlState.Auto, false, 1, false, false, "firmware-takeover")]
    [InlineData(ControlState.Manual, EventKind.FallbackFailed, ControlState.Manual, false, 0, false, true, "unexpected-fallback-failed")]
    [InlineData(ControlState.Manual, EventKind.EnterManualRequest, ControlState.Manual, false, 0, false, false, "already-manual")]
    [InlineData(ControlState.Manual, EventKind.UnlockRequest, ControlState.Manual, false, 0, false, false, "already-manual")]
    [InlineData(ControlState.Manual, EventKind.Shutdown, ControlState.Auto, true, 1, false, false, "fallback-required")]
    // ---- Locked（RequiresFallback 由锁存位决定；此表未封锁 → false）----
    [InlineData(ControlState.Locked, EventKind.TempInvalidated, ControlState.Locked, false, 0, false, false, "locked-idempotent")]
    [InlineData(ControlState.Locked, EventKind.WriteFailed, ControlState.Locked, false, 0, false, false, "locked-idempotent")]
    [InlineData(ControlState.Locked, EventKind.Watchdog, ControlState.Locked, false, 0, false, false, "locked-idempotent")]
    [InlineData(ControlState.Locked, EventKind.SuspendResume, ControlState.Auto, false, 1, false, false, "locked-exit")]
    [InlineData(ControlState.Locked, EventKind.LeaseLost, ControlState.Auto, false, 1, false, false, "locked-exit")]
    [InlineData(ControlState.Locked, EventKind.FirmwareTakeover, ControlState.Auto, false, 1, false, false, "locked-exit")]
    [InlineData(ControlState.Locked, EventKind.FallbackFailed, ControlState.Locked, false, 1, true, true, "manual-entry-blocked")]
    [InlineData(ControlState.Locked, EventKind.EnterManualRequest, ControlState.Locked, false, 0, false, false, "locked-reject-enter-manual")]
    [InlineData(ControlState.Locked, EventKind.UnlockRequest, ControlState.Manual, false, 1, false, false, "unlock-granted")]
    [InlineData(ControlState.Locked, EventKind.Shutdown, ControlState.Auto, false, 1, false, false, "locked-exit")]
    public void 迁移矩阵_逐格断言(
        ControlState initialState,
        EventKind kind,
        ControlState expectedTo,
        bool expectedRequiresFallback,
        int expectedVersionDelta,
        bool expectedBlocked,
        bool expectedRequiresAudit,
        string expectedReason)
    {
        var coordinator = TestData.CoordinatorIn(initialState);
        var versionBefore = coordinator.Version;

        var change = coordinator.Handle(TestData.Create(kind), TestData.GoodContext);

        Assert.Equal(initialState, change.From);
        Assert.Equal(expectedTo, change.To);
        Assert.Equal(expectedTo, coordinator.State);
        Assert.Equal(versionBefore + expectedVersionDelta, change.Version);
        Assert.Equal(change.Version, coordinator.Version);
        Assert.Equal(change.ManualEntryBlocked, coordinator.ManualEntryBlocked);

        // Reason 精确匹配：格子之间互换会立刻失败。
        Assert.Equal(expectedReason, change.Reason);

        AssertBool(change.RequiresFallback, expectedRequiresFallback);
        AssertBool(change.ManualEntryBlocked, expectedBlocked);
        AssertBool(change.RequiresAudit, expectedRequiresAudit);
    }

    /// <summary>
    /// Locked 由「回退失败」进入（ManualEntryBlocked=true）后，四个迁出事件都必须补写固件默认值：
    /// 硬件可能仍停在软件占空比，而状态已宣称 Auto（SDS v3.1 §3.6 注）。
    /// </summary>
    [Theory]
    [InlineData(EventKind.SuspendResume, "locked-exit")]
    [InlineData(EventKind.LeaseLost, "locked-exit")]
    [InlineData(EventKind.FirmwareTakeover, "locked-exit")]
    [InlineData(EventKind.Shutdown, "locked-exit")]
    public void Locked态被封锁后迁出_按锁存位要求回退(EventKind kind, string expectedReason)
    {
        var coordinator = TestData.CoordinatorIn(ControlState.Locked);
        coordinator.Handle(TestData.Create(EventKind.FallbackFailed), TestData.GoodContext);
        Assert.True(coordinator.ManualEntryBlocked);
        var versionBefore = coordinator.Version;

        var change = coordinator.Handle(TestData.Create(kind), TestData.GoodContext);

        Assert.Equal(ControlState.Auto, change.To);
        Assert.Equal(expectedReason, change.Reason);
        Assert.True(change.RequiresFallback);
        Assert.Equal(versionBefore + 1, change.Version);
    }

    [Fact]
    public void Locked态回退失败_不迁状态但关闭手动入口并计版本()
    {
        var coordinator = TestData.CoordinatorIn(ControlState.Locked);
        var versionBefore = coordinator.Version;

        var change = coordinator.Handle(TestData.Create(EventKind.FallbackFailed), TestData.GoodContext);

        Assert.Equal(ControlState.Locked, change.To);
        Assert.Equal(versionBefore + 1, change.Version);
        Assert.True(change.ManualEntryBlocked);
        Assert.True(change.RequiresAudit);
        Assert.Equal(FallbackTrigger.FallbackFailed, change.Trigger);
        Assert.Equal(FallbackTrigger.FallbackFailed, coordinator.LastTrigger);
    }

    [Fact]
    public void Locked态已封锁后再次回退失败_锁存位不再翻转故版本不变()
    {
        var coordinator = TestData.CoordinatorIn(ControlState.Locked);
        coordinator.Handle(TestData.Create(EventKind.FallbackFailed), TestData.GoodContext);
        var versionBefore = coordinator.Version;

        var change = coordinator.Handle(TestData.Create(EventKind.FallbackFailed), TestData.GoodContext);

        Assert.Equal(versionBefore, change.Version);
        Assert.True(change.ManualEntryBlocked);
        Assert.True(change.RequiresAudit);
    }

    [Fact]
    public void Auto态温度失效_只记录诱因不迁状态但必须留痕()
    {
        var coordinator = new ControlCoordinator();

        var change = coordinator.Handle(TestData.Create(EventKind.TempInvalidated), TestData.GoodContext);

        Assert.Equal(ControlState.Auto, change.To);
        Assert.Equal(0L, change.Version);
        Assert.Equal(FallbackTrigger.TemperatureInvalid, change.Trigger);
        Assert.Equal(FallbackTrigger.TemperatureInvalid, coordinator.LastTrigger);
        Assert.True(change.RequiresAudit);
        Assert.False(change.RequiresFallback);
    }

    [Fact]
    public void Manual态温度失效_触发诱因记录为温度且要求回退()
    {
        var coordinator = TestData.CoordinatorIn(ControlState.Manual);

        var change = coordinator.Handle(TestData.Create(EventKind.TempInvalidated), TestData.GoodContext);

        Assert.Equal(FallbackTrigger.TemperatureInvalid, change.Trigger);
        Assert.Equal(FallbackTrigger.TemperatureInvalid, coordinator.LastTrigger);
        Assert.True(change.RequiresFallback);
    }

    [Fact]
    public void 迁移后回退诱因_按事件类型记录()
    {
        Assert.Equal(FallbackTrigger.WriteFailure, TransitionTrigger(ControlState.Manual, EventKind.WriteFailed));
        Assert.Equal(FallbackTrigger.Watchdog, TransitionTrigger(ControlState.Manual, EventKind.Watchdog));
        Assert.Equal(FallbackTrigger.SuspendResume, TransitionTrigger(ControlState.Manual, EventKind.SuspendResume));
        Assert.Equal(FallbackTrigger.LeaseLost, TransitionTrigger(ControlState.Manual, EventKind.LeaseLost));
        Assert.Equal(FallbackTrigger.FirmwareTakeover, TransitionTrigger(ControlState.Manual, EventKind.FirmwareTakeover));
        Assert.Equal(FallbackTrigger.Shutdown, TransitionTrigger(ControlState.Manual, EventKind.Shutdown));
    }

    [Fact]
    public void 用户请求类迁移_不带回退诱因()
    {
        var enter = TestData.CoordinatorIn(ControlState.Auto)
            .Handle(TestData.Create(EventKind.EnterManualRequest), TestData.GoodContext);
        Assert.Null(enter.Trigger);

        var unlock = TestData.CoordinatorIn(ControlState.Locked)
            .Handle(TestData.Create(EventKind.UnlockRequest), TestData.GoodContext);
        Assert.Null(unlock.Trigger);
    }

    /// <summary>
    /// Reason 白名单：30 格产生的 Reason 必须全部落在白名单内，且白名单不得有冗余项
    /// （防止「白名单写得比实现宽」让错串静默通过），并且任何一格都不得落到
    /// <c>"unknown-event"</c> / <c>"unknown-state"</c>（I4 拦截）。
    /// </summary>
    [Fact]
    public void 矩阵Reason落在白名单内_且白名单无冗余()
    {
        var produced = new HashSet<string>(StringComparer.Ordinal);

        foreach (var state in new[] { ControlState.Auto, ControlState.Manual, ControlState.Locked })
        {
            foreach (var kind in Enum.GetValues<EventKind>())
            {
                var change = TestData.CoordinatorIn(state)
                    .Handle(TestData.Create(kind), TestData.GoodContext);

                Assert.DoesNotContain(change.Reason, ReasonWhitelist.Forbidden);
                Assert.Contains(change.Reason, ReasonWhitelist.All);
                produced.Add(change.Reason);
            }
        }

        Assert.True(produced.SetEquals(ReasonWhitelist.All), "白名单与实现产出的 Reason 集合必须一一对应");
    }

    /// <summary>
    /// 白名单内的 Reason 互不为前缀（更不用说互为子串）：即便有人把断言退回子串匹配，
    /// 也不能靠前缀关系蒙混过关。
    /// </summary>
    [Fact]
    public void 白名单内Reason互不为前缀()
    {
        var reasons = ReasonWhitelist.All.OrderBy(r => r, StringComparer.Ordinal).ToArray();

        for (var i = 0; i < reasons.Length; i++)
        {
            for (var j = 0; j < reasons.Length; j++)
            {
                if (i == j)
                {
                    continue;
                }

                Assert.False(
                    reasons[j].StartsWith(reasons[i], StringComparison.Ordinal),
                    $"Reason 互为前缀：'{reasons[i]}' 是 '{reasons[j]}' 的前缀");
            }
        }
    }

    private static FallbackTrigger? TransitionTrigger(ControlState state, EventKind kind) =>
        TestData.CoordinatorIn(state).Handle(TestData.Create(kind), TestData.GoodContext).Trigger;

    /// <summary>xUnit 分析器不允许 <c>Assert.Equal(bool, bool)</c>，这里统一封装成 True/False。</summary>
    private static void AssertBool(bool actual, bool expected)
    {
        if (expected)
        {
            Assert.True(actual);
        }
        else
        {
            Assert.False(actual);
        }
    }
}

/// <summary>迁移矩阵允许出现的 Reason 全集（30 格的去重结果）。</summary>
internal static class ReasonWhitelist
{
    /// <summary>绝不允许出现在返回值里的串：出现即说明有事件忘了落实现。</summary>
    public static readonly string[] Forbidden =
    {
        ControlCoordinator.UnknownEventReason,
        ControlCoordinator.UnknownStateReason,
    };

    public static readonly HashSet<string> All = new(StringComparer.Ordinal)
    {
        "auto-temperature-invalidated-recorded",
        "auto-write-failed-ignored",
        "auto-watchdog-ignored",
        "auto-suspend-resume-provider-rebuild",
        "auto-lease-lost-ignored",
        "auto-already-firmware-controlled",
        "auto-unexpected-fallback-failed",
        "auto-shutdown-no-change",
        "manual-entry-granted",
        "not-locked",
        "fallback-required",
        "firmware-takeover",
        "unexpected-fallback-failed",
        "already-manual",
        "locked-idempotent",
        "locked-exit",
        "locked-reject-enter-manual",
        "manual-entry-blocked",
        "unlock-granted",
    };
}
