namespace AOOSTAR.Domain.Tests;

/// <summary>
/// Manual 准入四项（SDS §3.6）：①关键温度连续有效 ②用户确认 ③持租约
/// ④能力 Supported 且 !ManualEntryBlocked。任一不满足 → 状态不变，Reason 必须列出<b>全部</b>未满足项。
/// </summary>
public sealed class ManualAdmissionTests
{
    [Fact]
    public void Auto态四项全满足_进入Manual且不要求回退()
    {
        var coordinator = new ControlCoordinator();

        var change = coordinator.Handle(
            new EnterManualRequest(UserConfirmed: true, TestData.At),
            TestData.GoodContext);

        Assert.Equal(ControlState.Manual, change.To);
        Assert.False(change.RequiresFallback);
        Assert.Equal(1L, change.Version);
        Assert.Equal("manual-entry-granted", change.Reason);
    }

    [Theory]
    [InlineData(false, true, true, true, "missing:temps")]
    [InlineData(true, true, true, false, "missing:confirm")]
    [InlineData(true, false, true, true, "missing:lease")]
    [InlineData(true, true, false, true, "missing:capability")]
    public void Auto态缺一项_拒绝进入Manual并指出缺哪项(
        bool tempsValid,
        bool leaseHeld,
        bool capabilitySupported,
        bool userConfirmed,
        string expectedReason)
    {
        var coordinator = new ControlCoordinator();
        var context = new ControlContext(tempsValid, leaseHeld, capabilitySupported);

        var change = coordinator.Handle(new EnterManualRequest(userConfirmed, TestData.At), context);

        Assert.Equal(ControlState.Auto, change.To);
        Assert.Equal(0L, change.Version);
        Assert.Equal(expectedReason, change.Reason);
    }

    [Fact]
    public void Auto态四项全缺_Reason按固定顺序列出全部未满足项()
    {
        var coordinator = new ControlCoordinator();

        var change = coordinator.Handle(
            new EnterManualRequest(UserConfirmed: false, TestData.At),
            TestData.BadContext);

        Assert.Equal(ControlState.Auto, change.To);
        Assert.Equal("missing:temps,confirm,lease,capability", change.Reason);
    }

    [Fact]
    public void Auto态准入被拒_版本号不变()
    {
        var coordinator = new ControlCoordinator();

        coordinator.Handle(new EnterManualRequest(false, TestData.At), TestData.BadContext);
        coordinator.Handle(new EnterManualRequest(false, TestData.At), TestData.BadContext);

        Assert.Equal(0L, coordinator.Version);
        Assert.Equal(ControlState.Auto, coordinator.State);
    }

    [Fact]
    public void 回退失败后即使其余三项满足_Manual入口仍被拒绝()
    {
        // Locked + FallbackFailed → ManualEntryBlocked；再经 SuspendResume 回 Auto，封锁状态必须粘住。
        var coordinator = TestData.CoordinatorIn(ControlState.Locked);
        coordinator.Handle(TestData.Create(EventKind.FallbackFailed), TestData.GoodContext);
        var exit = coordinator.Handle(TestData.Create(EventKind.SuspendResume), TestData.GoodContext);
        Assert.Equal(ControlState.Auto, exit.To);
        Assert.True(coordinator.ManualEntryBlocked);

        var change = coordinator.Handle(
            new EnterManualRequest(UserConfirmed: true, TestData.At),
            TestData.GoodContext);

        Assert.Equal(ControlState.Auto, change.To);
        Assert.Equal("missing:blocked", change.Reason);
    }

    [Fact]
    public void Locked态解锁_四项满足则回Manual且不要求回退()
    {
        var coordinator = TestData.CoordinatorIn(ControlState.Locked);
        var versionBefore = coordinator.Version;

        var change = coordinator.Handle(
            new UnlockRequest(UserConfirmed: true, TestData.At),
            TestData.GoodContext);

        Assert.Equal(ControlState.Manual, change.To);
        Assert.False(change.RequiresFallback);
        Assert.Equal(versionBefore + 1, change.Version);
        Assert.Equal("unlock-granted", change.Reason);
        Assert.Null(change.Trigger);
    }

    [Theory]
    [InlineData(false, true, true, true, "missing:temps")]
    [InlineData(true, true, true, false, "missing:confirm")]
    [InlineData(true, false, true, true, "missing:lease")]
    [InlineData(true, true, false, true, "missing:capability")]
    public void Locked态解锁缺一项_保持Locked并指出缺哪项(
        bool tempsValid,
        bool leaseHeld,
        bool capabilitySupported,
        bool userConfirmed,
        string expectedReason)
    {
        var coordinator = TestData.CoordinatorIn(ControlState.Locked);
        var versionBefore = coordinator.Version;
        var context = new ControlContext(tempsValid, leaseHeld, capabilitySupported);

        var change = coordinator.Handle(new UnlockRequest(userConfirmed, TestData.At), context);

        Assert.Equal(ControlState.Locked, change.To);
        Assert.Equal(versionBefore, change.Version);
        Assert.Equal(expectedReason, change.Reason);
    }

    [Fact]
    public void Locked态被封锁后解锁被拒_Reason指出blocked()
    {
        var coordinator = TestData.CoordinatorIn(ControlState.Locked);
        coordinator.Handle(TestData.Create(EventKind.FallbackFailed), TestData.GoodContext);

        var change = coordinator.Handle(
            new UnlockRequest(UserConfirmed: true, TestData.At),
            TestData.GoodContext);

        Assert.Equal(ControlState.Locked, change.To);
        Assert.Equal("missing:blocked", change.Reason);
    }

    [Fact]
    public void Locked态收到进入手动请求_Reason为locked()
    {
        var coordinator = TestData.CoordinatorIn(ControlState.Locked);

        var change = coordinator.Handle(
            new EnterManualRequest(UserConfirmed: true, TestData.At),
            TestData.GoodContext);

        Assert.Equal(ControlState.Locked, change.To);
        Assert.Equal("locked-reject-enter-manual", change.Reason);
    }

    [Fact]
    public void 缺失项描述函数_四项满足时返回空串()
    {
        var missing = ControlCoordinator.DescribeMissingAdmission(
            userConfirmed: true,
            TestData.GoodContext,
            manualEntryBlocked: false);

        Assert.Equal(string.Empty, missing);
    }

    [Fact]
    public void 缺失项描述函数_标识顺序固定为温度确认租约能力封锁()
    {
        var missing = ControlCoordinator.DescribeMissingAdmission(
            userConfirmed: false,
            TestData.BadContext,
            manualEntryBlocked: true);

        Assert.Equal("missing:temps,confirm,lease,capability,blocked", missing);
    }

    /// <summary>
    /// SDS v3.1 §3.6 <b>I2</b>：进入 Manual 后若 ctx 变差（例如丢了租约），状态机<b>不自省</b>——
    /// 矩阵只认事件。这是规格行为，不是缺陷；调用方的强制义务是「失租约必须投 LeaseLostEvent」。
    /// 本测试把「不自省」钉住，防止有人好心加隐式退出逻辑。
    /// </summary>
    [Fact]
    public void I2_Manual态后续上下文变差_不自动退出()
    {
        var coordinator = TestData.CoordinatorIn(ControlState.Manual);

        var change = coordinator.Handle(
            new EnterManualRequest(UserConfirmed: true, TestData.At),
            TestData.BadContext);

        Assert.Equal(ControlState.Manual, change.To);
        Assert.Equal(ControlState.Manual, coordinator.State);
        Assert.Equal("already-manual", change.Reason);
    }

    /// <summary>
    /// I2 的另一半：退出只能由事件驱动。失租约必须投 <see cref="LeaseLostEvent"/>，
    /// 投了就一定退出（Manual → Auto + 回退）。
    /// </summary>
    [Fact]
    public void I2_Manual态失租约必须由LeaseLost事件驱动退出()
    {
        var coordinator = TestData.CoordinatorIn(ControlState.Manual);

        var change = coordinator.Handle(TestData.Create(EventKind.LeaseLost), TestData.BadContext);

        Assert.Equal(ControlState.Auto, change.To);
        Assert.True(change.RequiresFallback);
        Assert.Equal(FallbackTrigger.LeaseLost, change.Trigger);
    }
}
