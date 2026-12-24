using FsCheck;

namespace AOOSTAR.Domain.Tests;

/// <summary>测试用事件分类，避免在 <c>InlineData</c> 里塞对象。</summary>
public enum EventKind
{
    TempInvalidated,
    WriteFailed,
    Watchdog,
    SuspendResume,
    LeaseLost,
    FirmwareTakeover,
    FallbackFailed,
    EnterManualRequest,
    UnlockRequest,
    Shutdown,
}

/// <summary>固定时刻，避免任何 <c>Now</c> 依赖。</summary>
internal static class TestData
{
    public static readonly DateTimeOffset At = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static readonly ControlContext GoodContext = ControlContext.AllValid;

    public static readonly ControlContext BadContext = new(
        CriticalTempsValid: false,
        LeaseHeld: false,
        CapabilitySupported: false);

    public static ControlEvent Create(EventKind kind, bool userConfirmed = true, DateTimeOffset? at = null)
    {
        var when = at ?? At;
        return kind switch
        {
            EventKind.TempInvalidated =>
                new TempInvalidatedEvent(new[] { new SensorId("cpu.temperature.package") }, when),
            EventKind.WriteFailed => new WriteFailedEvent(when),
            EventKind.Watchdog => new WatchdogEvent(when),
            EventKind.SuspendResume => new SuspendResumeEvent(when),
            EventKind.LeaseLost => new LeaseLostEvent(when),
            EventKind.FirmwareTakeover => new FirmwareTakeoverEvent(when),
            EventKind.FallbackFailed => new FallbackFailedEvent(when),
            EventKind.EnterManualRequest => new EnterManualRequest(userConfirmed, when),
            EventKind.UnlockRequest => new UnlockRequest(userConfirmed, when),
            EventKind.Shutdown => new ShutdownEvent(when),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    /// <summary>构造一个处于目标状态的协调器（走合法迁移，不反射改状态）。</summary>
    public static ControlCoordinator CoordinatorIn(ControlState state) => state switch
    {
        ControlState.Auto => new ControlCoordinator(),
        ControlState.Manual => Manual(),
        ControlState.Locked => Locked(),
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    private static ControlCoordinator Manual()
    {
        var coordinator = new ControlCoordinator();
        var change = coordinator.Handle(new EnterManualRequest(true, At), GoodContext);
        if (change.To != ControlState.Manual)
        {
            throw new InvalidOperationException($"构造 Manual 前置失败：{change.Reason}");
        }

        return coordinator;
    }

    private static ControlCoordinator Locked()
    {
        var coordinator = Manual();
        var change = coordinator.Handle(new TempInvalidatedEvent(Array.Empty<SensorId>(), At), GoodContext);
        if (change.To != ControlState.Locked || !change.RequiresFallback)
        {
            throw new InvalidOperationException($"构造 Locked 前置失败：{change.Reason}");
        }

        return coordinator;
    }
}

/// <summary>一次「事件 + 事实快照」的随机步。</summary>
/// <remarks>
/// <see cref="Kind"/> 是生成时的分类（<see cref="ControlEvent"/> 的运行时类型也能反推，但
/// 覆盖率统计要的是"生成器真的产出了这一类"，而不是"事后猜出来"）。
/// </remarks>
internal readonly record struct Step(EventKind Kind, ControlEvent Event, ControlContext Context);

internal static class Generator
{
    public static Gen<Step> StepGen =>
        from kind in FsCheck.Gen.Elements(Enum.GetValues<EventKind>())
        from confirmed in FsCheck.Gen.Elements(true, false)
        from temps in FsCheck.Gen.Elements(true, false)
        from lease in FsCheck.Gen.Elements(true, false)
        from capability in FsCheck.Gen.Elements(true, false)
        select new Step(
            kind,
            TestData.Create(kind, confirmed),
            new ControlContext(temps, lease, capability));

    public static Gen<Step[]> Sequence(int length) => FsCheck.Gen.ArrayOf(length, StepGen);
}
