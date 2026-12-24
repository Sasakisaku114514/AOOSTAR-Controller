using AOOSTAR.Application.State;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Tests.State;

/// <summary>
/// 状态快照与双版本号（SDS §3.6 I5、§4.4.4、M4-A 约束 5）。
/// <para>
/// 本文件的核心不是"字段能存住"，而是<b>两个版本号必须不同</b>：
/// <see cref="StateStore"/> 的 <c>StateVersion</c> 覆盖全部可观测事实（含租约、安全模式、降级原因），
/// <see cref="ControlCoordinator.Version"/> 只覆盖状态与封锁位。若两者被"简化"成同一个号，
/// 第一个用例之后的所有租约用例都会失效。
/// </para>
/// </summary>
public sealed class StateStoreTests
{
    /// <summary>
    /// B4-N43：产品默认控制态是 <see cref="ControlState.Auto"/>，这条账只由生产类型说了算。
    /// </summary>
    /// <remarks>
    /// 审核报告原本记的是"<c>FakeStates</c> 默认非 Auto，与生产不一致"——事实正好相反：
    /// 真实 <see cref="StateStore"/> 的初始态就是 Auto，所以那条"改假件默认值"的修法被否掉了。
    /// 假件的默认值应当按用例需要来（想抓"把假件默认值当产品契约"的写法时，把它改成 Locked 更好用），
    /// 产品契约则钉在这里：只要有人把 <c>_state</c> 的初值改成别的，本用例立刻红。
    /// </remarks>
    [Fact]
    public void 生产状态存储的默认状态是Auto()
    {
        var store = new StateStore();

        Assert.Equal(ControlState.Auto, store.Snapshot.ControlState);
    }

    [Fact]
    public void 初始快照为全默认值()
    {
        var store = new StateStore();

        var snapshot = store.Snapshot;

        Assert.Equal(ControlState.Auto, snapshot.ControlState);
        Assert.Equal(0, snapshot.StateVersion);
        Assert.False(snapshot.ManualEntryBlocked);
        Assert.Null(snapshot.LastTrigger);
        Assert.False(snapshot.SafeMode);
        Assert.Null(snapshot.Lease);
        Assert.Null(snapshot.DegradedReason);
    }

    [Fact]
    public void 状态变化让版本加一()
    {
        var store = new StateStore();

        var bumped = store.UpdateControl(ControlState.Manual, manualEntryBlocked: false, lastTrigger: null);

        Assert.True(bumped);
        Assert.Equal(1, store.StateVersion);
        Assert.Equal(ControlState.Manual, store.Snapshot.ControlState);
    }

    [Fact]
    public void 状态未变时不推进版本()
    {
        var store = new StateStore();
        store.UpdateControl(ControlState.Manual, false, null);

        var bumped = store.UpdateControl(ControlState.Manual, false, null);

        Assert.False(bumped);
        Assert.Equal(1, store.StateVersion);
    }

    [Fact]
    public void 封锁位翻转让版本加一()
    {
        var store = new StateStore();

        Assert.True(store.UpdateControl(ControlState.Locked, manualEntryBlocked: true, lastTrigger: FallbackTrigger.FallbackFailed));
        Assert.Equal(1, store.StateVersion);

        Assert.True(store.UpdateControl(ControlState.Locked, manualEntryBlocked: false, lastTrigger: null));
        Assert.Equal(2, store.StateVersion);
    }

    [Fact]
    public void 状态与封锁位同时变化只加一()
    {
        var store = new StateStore();

        store.UpdateControl(ControlState.Manual, manualEntryBlocked: false, lastTrigger: null);
        var before = store.StateVersion;

        // 回退失败：Locked + 封锁位同时置位，属于"同一次决策"，版本只 +1（SDS §3.6 I5 取并集不叠加）。
        store.UpdateControl(ControlState.Locked, manualEntryBlocked: true, lastTrigger: FallbackTrigger.FallbackFailed);

        Assert.Equal(before + 1, store.StateVersion);
    }

    [Fact]
    public void LastTrigger变化不单独推进版本()
    {
        var store = new StateStore();
        store.UpdateControl(ControlState.Auto, false, lastTrigger: null);

        store.UpdateControl(ControlState.Auto, false, lastTrigger: FallbackTrigger.TemperatureInvalid);

        Assert.Equal(0, store.StateVersion);
        Assert.Equal(FallbackTrigger.TemperatureInvalid, store.Snapshot.LastTrigger);
    }

    [Fact]
    public void 安全模式翻转让版本加一()
    {
        var store = new StateStore();

        Assert.True(store.UpdateSafeMode(true));
        Assert.Equal(1, store.StateVersion);

        Assert.False(store.UpdateSafeMode(true));
        Assert.Equal(1, store.StateVersion);

        Assert.True(store.UpdateSafeMode(false));
        Assert.Equal(2, store.StateVersion);
    }

    [Fact]
    public void 降级原因变化让版本加一_重复相同值不再推进()
    {
        var store = new StateStore();

        Assert.True(store.UpdateDegradedReason("driver-unavailable"));
        Assert.Equal(1, store.StateVersion);

        Assert.False(store.UpdateDegradedReason("driver-unavailable"));
        Assert.Equal(1, store.StateVersion);

        Assert.True(store.UpdateDegradedReason("capability-unsupported"));
        Assert.Equal(2, store.StateVersion);
        Assert.Equal("capability-unsupported", store.Snapshot.DegradedReason);

        Assert.True(store.UpdateDegradedReason(null));
        Assert.Equal(3, store.StateVersion);
        Assert.Null(store.Snapshot.DegradedReason);
    }

    [Fact]
    public void 租约由无变有让版本加一()
    {
        var store = new StateStore();

        Assert.True(store.UpdateLease(View(3)));

        Assert.Equal(1, store.StateVersion);
        Assert.Equal(3, store.Snapshot.Lease?.HolderSessionId);
    }

    [Fact]
    public void 租约续期不推进版本()
    {
        var store = new StateStore();
        store.UpdateLease(View(3));
        var before = store.StateVersion;

        // 续租只推进到期时间：若它也 +1，UI 手里的 expectedStateVersion 每 5 s 就失效一次。
        store.UpdateLease(View(3, expiresIn: 30));

        Assert.Equal(before, store.StateVersion);
        Assert.Equal(TestData.At.AddSeconds(30), store.Snapshot.Lease?.ExpiresAt);
    }

    [Fact]
    public void 租约换会话让版本加一()
    {
        var store = new StateStore();
        store.UpdateLease(View(3));
        var before = store.StateVersion;

        store.UpdateLease(View(7));

        Assert.Equal(before + 1, store.StateVersion);
        Assert.Equal(7, store.Snapshot.Lease?.HolderSessionId);
    }

    [Fact]
    public void 租约由有变无让版本加一()
    {
        var store = new StateStore();
        store.UpdateLease(View(3));
        var before = store.StateVersion;

        store.UpdateLease(null);

        Assert.Equal(before + 1, store.StateVersion);
        Assert.Null(store.Snapshot.Lease);
    }

    [Fact]
    public void 租约变化推进状态版本而状态机版本不变()
    {
        // 这是"两个版本号不得合并"的判据：状态机完全没被调用，Coordinator.Version 必须停在 0。
        var coordinator = new ControlCoordinator();
        var store = new StateStore();
        store.UpdateControl(coordinator.State, coordinator.ManualEntryBlocked, coordinator.LastTrigger);
        var before = store.StateVersion;

        store.UpdateLease(View(3));

        Assert.Equal(before + 1, store.StateVersion);
        Assert.Equal(0, coordinator.Version);
    }

    [Fact]
    public void 快照里的租约恒定是self视角()
    {
        // 存储层不知道"谁在读"，因此它只保存本进程的登记（self）。
        // 相对投影必须走 ProjectFor，否则第二个 UI 也会读到 self 并以为自己能写。
        var store = new StateStore();
        store.UpdateLease(View(3));

        Assert.Equal(LeaseHolders.Self, store.Snapshot.Lease!.Holder);
    }

    [Fact]
    public void 按会话投影时他人读到other()
    {
        var store = new StateStore();
        store.UpdateLease(View(3));

        Assert.Equal(LeaseHolders.Self, store.ProjectFor(3).Lease!.Holder);
        Assert.Equal(LeaseHolders.Other, store.ProjectFor(7).Lease!.Holder);
    }

    [Fact]
    public void 投影不改变会话号与版本号()
    {
        var store = new StateStore();
        store.UpdateLease(View(3));
        var version = store.StateVersion;

        var asOther = store.ProjectFor(7);

        Assert.Equal(3, asOther.Lease!.HolderSessionId);
        Assert.Equal(version, asOther.StateVersion);
        Assert.Equal(version, store.StateVersion);
    }

    [Fact]
    public void 无人持有时投影也是null()
    {
        var store = new StateStore();

        Assert.Null(store.ProjectFor(7).Lease);
    }

    [Fact]
    public void 状态变化时两个版本号同时推进但语义不同()
    {
        var coordinator = new ControlCoordinator();
        var store = new StateStore();
        var change = coordinator.Handle(
            new EnterManualRequest(UserConfirmed: true, TestData.At),
            ControlContext.AllValid);

        store.UpdateControl(change.To, change.ManualEntryBlocked, coordinator.LastTrigger);

        Assert.Equal(ControlState.Manual, change.To);
        Assert.Equal(coordinator.Version, store.StateVersion);
    }

    [Fact]
    public void 期望版本匹配时通过校验()
    {
        var store = new StateStore();
        store.UpdateControl(ControlState.Locked, true, FallbackTrigger.FallbackFailed);

        Assert.True(store.MatchesExpectedVersion(store.StateVersion));
    }

    [Fact]
    public void 期望版本校验可以重复进行_它只比较不消费()
    {
        // 原方法名 TryConsumeExpectedVersion 暗示"用掉一次"，实现里根本没有这个语义。
        // 若实现真的做成消费式，UI 重试一次同一份状态就会莫名失败。
        var store = new StateStore();

        Assert.True(store.MatchesExpectedVersion(0));
        Assert.True(store.MatchesExpectedVersion(0));
        Assert.Equal(0, store.StateVersion);
    }

    [Fact]
    public void 期望版本不匹配时拒绝且不推进版本()
    {
        var store = new StateStore();
        store.UpdateControl(ControlState.Locked, true, FallbackTrigger.FallbackFailed);
        var version = store.StateVersion;

        Assert.False(store.MatchesExpectedVersion(version - 1));
        Assert.Equal(version, store.StateVersion);
    }

    [Fact]
    public void 期望版本为负或零在初始态的行为()
    {
        var store = new StateStore();

        Assert.True(store.MatchesExpectedVersion(0));
        Assert.False(store.MatchesExpectedVersion(-1));
    }

    [Fact]
    public void 单次更新内的多字段变化对读者是原子的()
    {
        // 读者永远不该看到 "Manual 但未封锁" 或 "Auto 但已封锁" —— 那说明快照是拼出来的。
        var store = new StateStore();
        var stop = false;
        var bad = 0;

        var writer = Task.Run(() =>
        {
            try
            {
                for (var i = 0; i < 4000; i++)
                {
                    store.UpdateControl(ControlState.Manual, manualEntryBlocked: true, lastTrigger: null);
                    store.UpdateControl(ControlState.Auto, manualEntryBlocked: false, lastTrigger: null);
                }
            }
            finally
            {
                Volatile.Write(ref stop, true);
            }
        });

        while (!Volatile.Read(ref stop))
        {
            var snapshot = store.Snapshot;
            if ((snapshot.ControlState == ControlState.Manual) != snapshot.ManualEntryBlocked)
            {
                bad++;
            }
        }

        Assert.Equal(0, bad);
    }

    [Fact]
    public void 并发读的版本单调不减()
    {
        var store = new StateStore();
        var stop = false;
        var regressions = 0;

        var writer = Task.Run(() =>
        {
            try
            {
                for (var i = 0; i < 2000; i++)
                {
                    store.UpdateControl(i % 2 == 0 ? ControlState.Manual : ControlState.Auto, false, null);
                    store.UpdateSafeMode(i % 3 == 0);
                }
            }
            finally
            {
                Volatile.Write(ref stop, true);
            }
        });

        long last = 0;
        while (!Volatile.Read(ref stop))
        {
            var version = store.Snapshot.StateVersion;
            if (version < last)
            {
                regressions++;
            }

            last = version;
        }

        Assert.Equal(0, regressions);
    }

    [Fact]
    public async Task 并发写入后版本等于实际变化次数()
    {
        // 4 个线程各把状态设为同一个值一次，真正的变化只有 1 次（Auto → Manual），
        // 其余 3 次是"同一值的重复写入"，不得推进版本。
        var store = new StateStore();
        var workers = Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() => store.UpdateControl(ControlState.Manual, false, null)))
            .ToArray();

        var results = await Task.WhenAll(workers);

        Assert.Equal(1, store.StateVersion);
        Assert.Equal(1, results.Count(bumped => bumped));
    }

    private static LeaseView View(int sessionId, int expiresIn = 15) =>
        new(LeaseHolders.Self, 15000, TestData.At.AddSeconds(expiresIn), sessionId);
}
