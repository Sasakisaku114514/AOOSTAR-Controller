using FsCheck;
using FsCheck.Xunit;

namespace AOOSTAR.Domain.Tests;

/// <summary>
/// 状态机不变式（SDS v3.1 §3.6 的 I1–I5）。随机「事件 + 事实快照」序列，
/// <b>200 个序列 × 500 步 = 100 000 步</b>。
/// </summary>
public sealed class ControlCoordinatorPropertyTests
{
    private const int SequenceCount = 200;
    private const int StepsPerSequence = 500;

    /// <summary>
    /// 期望生成器必须产出的 10 类事件——<b>故意写死，不从 <see cref="EventKind"/> 取</b>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 旧版用 <c>Enum.GetValues&lt;EventKind&gt;()</c> 当"期望集合"，而
    /// <see cref="Generator.StepGen"/> 也是从同一个枚举取候选——两边同源，"缺项 = 0"在结构上
    /// 必然成立。把 <c>StepGen</c> 改成 <c>Gen.Elements(EventKind.Watchdog)</c> 只产出一类，
    /// 这条断言照样绿。
    /// </para>
    /// <para>
    /// 写死之后：<c>StepGen</c> 退化成子集 → <c>kindsSeen</c> 缺项 → 红；
    /// 往枚举里加一类却忘了补本清单 → 下面那条 <c>Enum.GetValues&lt;EventKind&gt;().Length</c>
    /// 对不上 → 红；从枚举删一类 → 本清单引用不到成员，编译期就断。
    /// </para>
    /// </remarks>
    private static readonly EventKind[] ExpectedKinds =
    [
        EventKind.TempInvalidated,
        EventKind.WriteFailed,
        EventKind.Watchdog,
        EventKind.SuspendResume,
        EventKind.LeaseLost,
        EventKind.FirmwareTakeover,
        EventKind.FallbackFailed,
        EventKind.EnterManualRequest,
        EventKind.UnlockRequest,
        EventKind.Shutdown,
    ];

    [Property(MaxTest = SequenceCount, QuietOnSuccess = true)]
    public Property 任意随机事件序列_I1到I5恒成立() =>
        Prop.ForAll(
            Arb.From(Generator.Sequence(StepsPerSequence)),
            (Step[] steps) =>
            {
                VerifySequence(steps);
                return true;
            });

    /// <summary>
    /// 显式累计步数（≥ 10 万），并断言生成器真实产出了全部 10 类事件（期望清单硬编码）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>原来的断言是重言式</b>：<c>Gen.Sample(StepsPerSequence, SequenceCount, …)</c> 的契约就是
    /// 返回 <c>SequenceCount</c> 个元素，断言 <c>total == SequenceCount * StepsPerSequence</c>
    /// 是把入参抄一遍——把生成器换成任何"每步都产出同样事件"的东西都不会红。
    /// </para>
    /// <para>
    /// <b>现在断言的是生成器真的覆盖了全部 10 类事件</b>：期望清单写死在
    /// <see cref="ExpectedKinds"/>，不从 <see cref="EventKind"/> 反推（理由见该字段的注释）。
    /// `StepGen` 一旦退化成只发其中几类，<c>kindsSeen</c> 就会缺项，这条立刻红。
    /// </para>
    /// <para>
    /// <b>为什么不再断言"（事件类型 × 状态）组合数 ≥ 事件类型数"</b>：缺项断言通过时，
    /// 每一类都至少贡献了一个组合，而不同事件类型的组合必不相同，所以那条下界恒被蕴含——
    /// 它只是把前一条重说一遍，不提供任何额外约束（B4 审核 N22）。
    /// </para>
    /// <para>
    /// <b>为什么不钉满 10 × 6 = 60 个组合</b>：状态维度由随机游走决定，不是生成器的契约。
    /// 实测（2026-11-13，20 轮 × 10 万步）：命中组合数在 10–22 之间波动，个别轮次整轮停在 Auto
    /// （进 Manual 要求四项准入事实全为 true 且事件带确认位，单步概率约 3‰）。
    /// 把它钉成"必须 30/60"就是给自己造一条 flaky 断言——绿不绿取决于当次随机种子，
    /// 而 flaky 断言最后一定会被改成"忽略"。Manual / Locked 的可达性由确定性用例负责
    /// （见 I1/I3 的专项用例），这里只负责"生成器没有退化成只能产出 Auto 态的一类事件"。
    /// </para>
    /// </remarks>
    [Fact]
    public void 随机事件序列_累计步数不少于十万且生成器覆盖全部事件类型()
    {
        var total = 0;
        var kindsSeen = new HashSet<EventKind>();

        foreach (var steps in FsCheck.Gen.Sample(StepsPerSequence, SequenceCount, Generator.Sequence(StepsPerSequence)))
        {
            var coordinator = new ControlCoordinator();
            foreach (var step in steps)
            {
                kindsSeen.Add(step.Kind);
                VerifySequenceStep(coordinator, step);
            }

            total += steps.Length;
        }

        Assert.True(total >= 100_000, "累计步数 " + total + " 少于 10 万（验收项退化）");

        // 硬编码清单不会自动跟上枚举：新增一类事件却忘了补 ExpectedKinds 时，这里先红。
        Assert.Equal(ExpectedKinds.Length, Enum.GetValues<EventKind>().Length);

        // 清单里也不能有重复项（B4 复核）：`[A, A, B, …]` 的长度和枚举一致，但被顶掉的那一类
        // 永远不在清单里，缺项断言自然也不会查它——"长度相等"这一个条件挡不住这种抄错。
        Assert.Equal(ExpectedKinds.Length, ExpectedKinds.Distinct().Count());

        var missingKinds = ExpectedKinds.Where(kind => !kindsSeen.Contains(kind)).ToArray();
        Assert.True(
            missingKinds.Length == 0,
            "随机序列没有产出这些事件类型：" + string.Join("、", missingKinds)
                + "——Generator.StepGen 漏掉了它们，事件矩阵的这部分没有被任何随机路径压过");
    }

    /// <summary>I5：版本单调不减，且仅在状态变化或封锁位翻转时 +1。</summary>
    [Fact]
    public void I5_版本单调不减_且只在状态变化或封锁位翻转时加一()
    {
        var coordinator = new ControlCoordinator();
        var version = coordinator.Version;
        var state = coordinator.State;
        var blocked = coordinator.ManualEntryBlocked;

        for (var i = 0; i < 10_000; i++)
        {
            var kind = (EventKind)(i % 10);
            var context = new ControlContext(
                CriticalTempsValid: i % 3 != 0,
                LeaseHeld: i % 5 != 0,
                CapabilitySupported: i % 7 != 0);

            var change = coordinator.Handle(TestData.Create(kind, userConfirmed: i % 2 == 0), context);

            var moved = state != change.To;
            var blockedFlipped = change.ManualEntryBlocked != blocked;

            Assert.True(change.Version >= version);
            Assert.Equal(version + ((moved || blockedFlipped) ? 1 : 0), change.Version);

            version = change.Version;
            state = change.To;
            blocked = change.ManualEntryBlocked;
        }
    }

    private static void VerifySequence(Step[] steps)
    {
        var coordinator = new ControlCoordinator();

        foreach (var step in steps)
        {
            VerifySequenceStep(coordinator, step);
        }
    }

    private static void VerifySequenceStep(ControlCoordinator coordinator, Step step)
    {
        var stateBefore = coordinator.State;
        var versionBefore = coordinator.Version;
        var blockedBefore = coordinator.ManualEntryBlocked;

        var change = coordinator.Handle(step.Event, step.Context);

        Assert.Equal(stateBefore, change.From);
        Assert.Equal(coordinator.State, change.To);
        Assert.Equal(coordinator.ManualEntryBlocked, change.ManualEntryBlocked);

        var moved = change.From != change.To;
        var blockedFlipped = change.ManualEntryBlocked != blockedBefore;

        // I5：Version 单调不减，且仅在状态变化或封锁位翻转时 +1。
        Assert.Equal(versionBefore + ((moved || blockedFlipped) ? 1 : 0), change.Version);
        Assert.Equal(change.Version, coordinator.Version);

        // I1：入口条件——任何 To == Manual 都必须四项准入 + 用户确认。
        //     （只在「迁入」时断言；I2 明确说明 Manual 稳态不再校验 ctx）
        if (moved && change.To == ControlState.Manual)
        {
            Assert.True(step.Context.CriticalTempsValid);
            Assert.True(step.Context.LeaseHeld);
            Assert.True(step.Context.CapabilitySupported);
            Assert.False(blockedBefore);
            Assert.True(IsConfirmed(step.Event));
        }

        // I3：Locked 且 ManualEntryBlocked 时，只有四个事件能迁出。
        if (stateBefore == ControlState.Locked && blockedBefore && moved)
        {
            Assert.True(step.Event
                is SuspendResumeEvent
                or LeaseLostEvent
                or FirmwareTakeoverEvent
                or ShutdownEvent);
        }

        // I4：不得落到未实现分支。
        Assert.False(
            change.Reason is ControlCoordinator.UnknownEventReason or ControlCoordinator.UnknownStateReason);

        // 封锁位只能由 FallbackFailedEvent 置位，且一旦置位不再清除。
        if (!blockedBefore && coordinator.ManualEntryBlocked)
        {
            Assert.True(step.Event is FallbackFailedEvent);
        }

        if (blockedBefore)
        {
            Assert.True(coordinator.ManualEntryBlocked);
        }

        // A failed handoff is already the result of fallback. Never request another one recursively.
        // Locked→Auto 由锁存位决定；其余迁移一律不回退。
        if (RequiresFallback(change, step.Event, blockedBefore))
        {
            Assert.True(change.RequiresFallback);
        }
        else
        {
            Assert.False(change.RequiresFallback);
        }
    }

    private static bool RequiresFallback(StateChange change, ControlEvent e, bool blockedBefore)
    {
        if (change.From == change.To)
        {
            return false;
        }

        return (change.To == ControlState.Locked && e is not FallbackFailedEvent)
            || (change.From == ControlState.Manual
                && change.To == ControlState.Auto
                && e is SuspendResumeEvent or LeaseLostEvent or ShutdownEvent)
            || (change.From == ControlState.Locked && change.To == ControlState.Auto && blockedBefore);
    }

    private static bool IsConfirmed(ControlEvent e) => e switch
    {
        EnterManualRequest request => request.UserConfirmed,
        UnlockRequest request => request.UserConfirmed,
        _ => false,
    };
}
