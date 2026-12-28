using AOOSTAR.Application.Lease;
using AOOSTAR.Application.State;
using AOOSTAR.Domain;
using Microsoft.Extensions.Time.Testing;

namespace AOOSTAR.Application.Tests.Lease;

/// <summary>
/// 租约状态机（SDS §4.6、M4-A 约束 4）。
/// <para>
/// 必须钉死的四条：两 UI 同时申请恰好一个成功；持有者被 Kill（不续租）后 15 s 可被接管；
/// <c>force</c> 缺 <c>userConfirmed</c> 必须拒绝并留审计；<b>连续 2 次</b>续租失败才丢租（1 次不丢）。
/// </para>
/// </summary>
public sealed class LeaseServiceTests
{
    [Fact]
    public async Task 无人持有时直接授予()
    {
        var harness = new Harness();

        var result = await harness.AcquireAsync(3);

        Assert.Equal(ErrorCode.Ok, result.Code);
        Assert.Equal(LeaseHolders.Self, result.Holder);
        Assert.Equal(3, result.HolderSessionId);
        Assert.Equal(15000, result.TtlMs);
    }

    [Fact]
    public async Task 自己重复申请幂等_持有者不变()
    {
        var harness = new Harness();
        var first = await harness.AcquireAsync(3);

        var second = await harness.AcquireAsync(3);

        Assert.Equal(ErrorCode.Ok, second.Code);
        Assert.Equal(3, harness.Service.Current!.HolderSessionId);
        Assert.Equal(first.HolderSessionId, second.HolderSessionId);
        Assert.Equal(first.Token!.Value, second.Token!.Value);
    }

    [Fact]
    public async Task 他人持有且未过期时拒绝()
    {
        var harness = new Harness();
        await harness.AcquireAsync(3);

        var result = await harness.AcquireAsync(7);

        Assert.Equal(ErrorCode.LeaseHeldByOther, result.Code);
        Assert.Equal(LeaseHolders.Other, result.Holder);
        Assert.Equal(3, result.HolderSessionId);
    }

    [Fact]
    public async Task force但缺用户确认时拒绝并写审计()
    {
        var harness = new Harness();
        await harness.AcquireAsync(3);

        var result = await harness.Service.AcquireAsync(7, force: true, userConfirmed: false, CancellationToken.None);

        Assert.Equal(ErrorCode.LeaseHeldByOther, result.Code);
        Assert.Equal(3, harness.Service.Current!.HolderSessionId);
        Assert.Contains(
            harness.Audit,
            entry => entry.StartsWith("lease-force-rejected-missing-confirm", StringComparison.Ordinal));
    }

    [Fact]
    public async Task force且用户确认时抢占成功并写审计()
    {
        var harness = new Harness();
        await harness.AcquireAsync(3);

        var result = await harness.Service.AcquireAsync(7, force: true, userConfirmed: true, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, result.Code);
        Assert.Equal(7, harness.Service.Current!.HolderSessionId);
        Assert.Contains(harness.Audit, entry => entry.StartsWith("lease-force-takeover", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 他人持有但已过期时直接授予无需force()
    {
        var harness = new Harness();
        await harness.AcquireAsync(3);

        // 持有者被 Kill：不再续租，TTL 15 s 到期。
        harness.Time.Advance(TimeSpan.FromSeconds(15));

        var result = await harness.AcquireAsync(7);

        Assert.Equal(ErrorCode.Ok, result.Code);
        Assert.Equal(7, harness.Service.Current!.HolderSessionId);
    }

    [Fact]
    public async Task 过期前一毫秒仍不可被接管()
    {
        var harness = new Harness();
        await harness.AcquireAsync(3);

        harness.Time.Advance(TimeSpan.FromSeconds(15) - TimeSpan.FromMilliseconds(1));

        var result = await harness.AcquireAsync(7);

        Assert.Equal(ErrorCode.LeaseHeldByOther, result.Code);
    }

    [Fact]
    public async Task 两会话并发申请恰好一个成功()
    {
        // 判定与授予必须在同一临界区：任何"先查再写"的实现都会在这里出现两个成功。
        for (var round = 0; round < 20; round++)
        {
            var harness = new Harness();

            var a = Task.Run(() => harness.AcquireAsync(3));
            var b = Task.Run(() => harness.AcquireAsync(7));
            var results = await Task.WhenAll(a, b);

            Assert.Equal(1, results.Count(r => r.Code == ErrorCode.Ok));
            Assert.Equal(1, results.Count(r => r.Code == ErrorCode.LeaseHeldByOther));
            Assert.NotNull(harness.Service.Current);
        }
    }

    [Fact]
    public async Task 续租成功延长到期时间()
    {
        var harness = new Harness();
        var held = await harness.AcquireAsync(3);
        Assert.Equal(TestData.At.AddSeconds(15), held.ExpiresAt);

        harness.Time.Advance(TimeSpan.FromSeconds(5));
        var renewed = await harness.Service.RenewAsync(harness.Token, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, renewed.Code);
        Assert.Equal(harness.Time.GetUtcNow().AddSeconds(15), harness.Service.Current!.ExpiresAt);
    }

    [Fact]
    public async Task 续租让租约在原到期时刻之后仍然有效()
    {
        var harness = new Harness();
        await harness.AcquireAsync(3);

        harness.Time.Advance(TimeSpan.FromSeconds(10));
        await harness.Service.RenewAsync(harness.Token, CancellationToken.None);

        // 原 TTL 在 At+15 到期，但续租发生在 At+10，因此到 At+20 仍有效。
        harness.Time.Advance(TimeSpan.FromSeconds(10));
        Assert.NotNull(harness.Service.Current);
    }

    [Fact]
    public async Task 续租token不匹配时返回LeaseNotHeld()
    {
        var harness = new Harness();
        await harness.AcquireAsync(3);

        var result = await harness.Service.RenewAsync(
            new LeaseToken("not-the-token", 3, TestData.At.AddSeconds(15)),
            CancellationToken.None);

        Assert.Equal(ErrorCode.LeaseNotHeld, result.Code);
    }

    [Fact]
    public async Task 一次续租失败不丢租()
    {
        // 一次网络/调度抖动不该让控制权自己飞走。这里用的是"别人的 token"，
        // 它连"失败"都不算（A1）：既不作废租约，也不留任何计数。
        var harness = new Harness();
        await harness.AcquireAsync(3);

        var result = await harness.Service.RenewAsync(new LeaseToken("bad", 3, TestData.At), CancellationToken.None);

        Assert.Equal(ErrorCode.LeaseNotHeld, result.Code);
        Assert.False(harness.Service.IsLost);
        Assert.NotNull(harness.Service.Current);
        Assert.False(harness.Service.TryConsumeLost());
    }

    [Fact]
    public async Task 持有者一次续租来晚不丢租()
    {
        // 持有者本人在过期后第一次续租：只记一次失败，不作废登记（1 次可能只是调度抖动）。
        var harness = new Harness();
        await harness.AcquireAsync(3);
        harness.Time.Advance(TimeSpan.FromSeconds(15));

        var result = await harness.Service.RenewAsync(harness.Token, CancellationToken.None);

        Assert.Equal(ErrorCode.LeaseNotHeld, result.Code);
        Assert.False(harness.Service.IsLost);
    }

    [Fact]
    public async Task 连续两次续租失败才丢租()
    {
        // "续租失败"必须是<b>持有者本人</b>的失败：token 对、但租约已经过期（续租来晚了）。
        // 别人的 token 不算失败（见 他人用非当前token续租两次_当前持有者不受影响）。
        var harness = new Harness();
        await harness.AcquireAsync(3);
        harness.Time.Advance(TimeSpan.FromSeconds(15));
        var token = harness.Token;

        var first = await harness.Service.RenewAsync(token, CancellationToken.None);
        Assert.Equal(ErrorCode.LeaseNotHeld, first.Code);
        Assert.False(harness.Service.IsLost);

        var second = await harness.Service.RenewAsync(token, CancellationToken.None);

        Assert.Equal(ErrorCode.LeaseNotHeld, second.Code);
        Assert.True(harness.Service.IsLost);
        Assert.Null(harness.Service.Current);
    }

    [Fact]
    public async Task 他人用非当前token续租两次_当前持有者不受影响()
    {
        // A1 的事故链：A 持租 → B force 抢占 → A 的 UI 继续自动续租、拿旧 token 连打两次。
        // 若失败计数是全局的、且 token 不匹配也递增，B 的租约会被这两次"别人的续租"清空：
        // B 的界面显示"手动"、Current 却是 null、所有 fan.set 返回 LeaseNotHeld，
        // 状态机不迁移也不回退 —— 屏幕写"手动"、风扇再也不动。
        var harness = new Harness();
        await harness.AcquireAsync(3);
        var oldToken = harness.Token;

        await harness.Service.AcquireAsync(7, force: true, userConfirmed: true, CancellationToken.None);
        Assert.Equal(7, harness.Service.Current!.HolderSessionId);

        await harness.Service.RenewAsync(oldToken, CancellationToken.None);
        var second = await harness.Service.RenewAsync(oldToken, CancellationToken.None);

        Assert.Equal(ErrorCode.LeaseNotHeld, second.Code);
        Assert.False(harness.Service.IsLost);
        Assert.NotNull(harness.Service.Current);
        Assert.Equal(7, harness.Service.Current!.HolderSessionId);
        Assert.False(harness.Service.TryConsumeLost());
    }

    [Fact]
    public async Task 其他人用过的token续租不影响持有者的续租()
    {
        // 反向断言：B 抢到之后，B 自己的续租必须照常成功（A 的无效续租不能变成"污染"）。
        var harness = new Harness();
        await harness.AcquireAsync(3);
        var oldToken = harness.Token;
        await harness.Service.AcquireAsync(7, force: true, userConfirmed: true, CancellationToken.None);
        await harness.Service.RenewAsync(oldToken, CancellationToken.None);

        harness.Time.Advance(TimeSpan.FromSeconds(5));
        var renewed = await harness.Service.RenewAsync(harness.Token, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, renewed.Code);
        Assert.False(harness.Service.IsLost);
    }

    [Fact]
    public async Task 丢租事实只能被消费一次()
    {
        var harness = new Harness();
        await harness.TripLostByLateRenewAsync();

        Assert.True(harness.Service.TryConsumeLost());
        Assert.False(harness.Service.TryConsumeLost());
    }

    [Fact]
    public async Task 租约静默到期后TryConsumeLost返回一次true()
    {
        // A2：UI 冻结（进程活着、管道不断、就是不再发 renew）不会产生任何 RenewAsync 调用，
        // 所以 IsLost 原先恒为 false —— 15 s 后 Current 变 null，却没有任何组件会投 LeaseLostEvent，
        // 状态机永远停在 Manual，硬件停在最后一次软件占空比上。
        var harness = new Harness();
        await harness.AcquireAsync(3);

        harness.Time.Advance(TimeSpan.FromSeconds(15));
        Assert.Null(harness.Service.Current);
        Assert.False(harness.Service.IsLost);

        Assert.True(harness.Service.EvaluateExpiry());

        Assert.True(harness.Service.IsLost);
        Assert.True(harness.Service.TryConsumeLost());
        Assert.False(harness.Service.TryConsumeLost());
    }

    [Fact]
    public async Task EvaluateExpiry重复调用只产生一次丢租信号()
    {
        // 幂等：宿主是 1 s tick，一秒钟要调很多次；若每次都"重新置位"，
        // TryConsumeLost 的"同一轮只一次"就被破坏，状态机会被同一件事反复刷。
        var harness = new Harness(new StateStore());
        await harness.AcquireAsync(3);
        var versionBeforeExpiry = harness.Store!.StateVersion;

        harness.Time.Advance(TimeSpan.FromSeconds(15));

        Assert.True(harness.Service.EvaluateExpiry());
        Assert.False(harness.Service.EvaluateExpiry());
        Assert.False(harness.Service.EvaluateExpiry());

        Assert.Equal(versionBeforeExpiry + 1, harness.Store.StateVersion);
        Assert.True(harness.Service.TryConsumeLost());
        Assert.False(harness.Service.TryConsumeLost());
    }

    [Fact]
    public async Task 未到期时EvaluateExpiry不产生信号()
    {
        var harness = new Harness();
        await harness.AcquireAsync(3);

        harness.Time.Advance(TimeSpan.FromSeconds(14));

        Assert.False(harness.Service.EvaluateExpiry());
        Assert.False(harness.Service.IsLost);
        Assert.False(harness.Service.TryConsumeLost());
        Assert.NotNull(harness.Service.Current);
    }

    [Fact]
    public async Task 过期后Current为null()
    {
        var harness = new Harness();
        await harness.AcquireAsync(3);

        harness.Time.Advance(TimeSpan.FromSeconds(15));

        Assert.Null(harness.Service.Current);
    }

    [Fact]
    public async Task 过期后续租返回LeaseNotHeld()
    {
        var harness = new Harness();
        await harness.AcquireAsync(3);

        harness.Time.Advance(TimeSpan.FromSeconds(15));

        var result = await harness.Service.RenewAsync(harness.Token, CancellationToken.None);
        Assert.Equal(ErrorCode.LeaseNotHeld, result.Code);
    }

    [Fact]
    public async Task 重复释放是幂等的()
    {
        var harness = new Harness();
        await harness.AcquireAsync(3);
        var token = harness.Token;

        await harness.Service.ReleaseAsync(token, ReleaseReason.UserExplicit, CancellationToken.None);
        await harness.Service.ReleaseAsync(token, ReleaseReason.UserExplicit, CancellationToken.None);

        Assert.Null(harness.Service.Current);
    }

    [Fact]
    public async Task BrokenControlPipeSignalsFanFallbackOnce()
    {
        var harness = new Harness();
        await harness.AcquireAsync(3);
        await harness.Service.ReleaseAsync(harness.Token, ReleaseReason.PipeBroken, CancellationToken.None);
        Assert.Null(harness.Service.Current);
        Assert.True(harness.Service.TryConsumeLost());
        Assert.False(harness.Service.TryConsumeLost());
    }

    [Fact]
    public async Task 释放后他人可立即申请()
    {
        var harness = new Harness();
        await harness.AcquireAsync(3);

        await harness.Service.ReleaseAsync(harness.Token, ReleaseReason.PipeBroken, CancellationToken.None);
        var result = await harness.AcquireAsync(7);

        Assert.Equal(ErrorCode.Ok, result.Code);
        Assert.Equal(7, harness.Service.Current!.HolderSessionId);
    }

    [Fact]
    public async Task 释放原因被记录()
    {
        var harness = new Harness();
        await harness.AcquireAsync(3);

        await harness.Service.ReleaseAsync(harness.Token, ReleaseReason.SessionLock, CancellationToken.None);

        Assert.Equal(ReleaseReason.SessionLock, harness.Service.LastReleaseReason);
    }

    [Fact]
    public async Task 用旧token释放不影响新持有者()
    {
        // 幂等不等于"谁调都算数"：旧 UI 的退出不能把新用户的控制权踢掉。
        var harness = new Harness();
        await harness.AcquireAsync(3);
        var stale = harness.Token;

        harness.Time.Advance(TimeSpan.FromSeconds(15));
        await harness.AcquireAsync(7);

        await harness.Service.ReleaseAsync(stale, ReleaseReason.UserExplicit, CancellationToken.None);

        Assert.NotNull(harness.Service.Current);
        Assert.Equal(7, harness.Service.Current!.HolderSessionId);
    }

    [Fact]
    public async Task 丢租后可以重新申请并拿到新租约()
    {
        var harness = new Harness();
        await harness.TripLostByLateRenewAsync();
        Assert.True(harness.Service.IsLost);

        var result = await harness.AcquireAsync(3);

        Assert.Equal(ErrorCode.Ok, result.Code);
        Assert.False(harness.Service.IsLost);
        Assert.NotNull(harness.Service.Current);
    }

    [Fact]
    public async Task 静默到期后他人可直接接管()
    {
        // 到期被 EvaluateExpiry 判定之后，登记已作废：别人下一次申请走"无人持有"路径，无需 force。
        var harness = new Harness();
        await harness.AcquireAsync(3);
        harness.Time.Advance(TimeSpan.FromSeconds(15));
        harness.Service.EvaluateExpiry();

        var result = await harness.AcquireAsync(7);

        Assert.Equal(ErrorCode.Ok, result.Code);
        Assert.Equal(7, harness.Service.Current!.HolderSessionId);
    }

    [Fact]
    public async Task 按调用方会话投影持有者()
    {
        var harness = new Harness();
        await harness.AcquireAsync(3);

        var asHolder = harness.Service.ProjectFor(3);
        var asOther = harness.Service.ProjectFor(7);

        Assert.Equal(LeaseHolders.Self, asHolder!.Holder);
        Assert.Equal(LeaseHolders.Other, asOther!.Holder);
        Assert.Equal(asHolder.HolderSessionId, asOther.HolderSessionId);
    }

    [Fact]
    public async Task 无人持有时投影为null()
    {
        var harness = new Harness();
        await harness.AcquireAsync(3);

        await harness.Service.ReleaseAsync(harness.Token, ReleaseReason.ServiceStop, CancellationToken.None);

        Assert.Null(harness.Service.ProjectFor(3));
    }

    [Fact]
    public async Task 只做acquire不发任何控制事件_stateget必须看到租约且StateVersion加一()
    {
        // A3：lease.acquire 由 IPC 线程直调、不产生控制事件。若视图只在
        // ControlWorker 处理控制事件时同步，"刚 acquire 完就查状态"会看到 lease:null，
        // 状态快照的"租约身份变化 +1"规则实际上不生效。
        var harness = new Harness(new StateStore());
        var before = harness.Store!.StateVersion;

        await harness.AcquireAsync(3);

        var snapshot = harness.Store.Snapshot;
        Assert.Equal(3, snapshot.Lease?.HolderSessionId);
        Assert.Equal(before + 1, snapshot.StateVersion);
    }

    [Fact]
    public async Task release后快照立刻反映()
    {
        var harness = new Harness(new StateStore());
        await harness.AcquireAsync(3);
        var afterAcquire = harness.Store!.StateVersion;

        await harness.Service.ReleaseAsync(harness.Token, ReleaseReason.UserExplicit, CancellationToken.None);

        var snapshot = harness.Store.Snapshot;
        Assert.Null(snapshot.Lease);
        Assert.Equal(afterAcquire + 1, snapshot.StateVersion);
    }

    [Fact]
    public async Task 续期只推进到期时间不推进状态版本()
    {
        // 续租每 5 s 一次：若它也 +1，UI 手里的 expectedStateVersion 每 5 s 失效一次。
        var harness = new Harness(new StateStore());
        await harness.AcquireAsync(3);
        var afterAcquire = harness.Store!.StateVersion;

        harness.Time.Advance(TimeSpan.FromSeconds(5));
        await harness.Service.RenewAsync(harness.Token, CancellationToken.None);

        Assert.Equal(afterAcquire, harness.Store.StateVersion);
        Assert.Equal(TestData.At.AddSeconds(20), harness.Store.Snapshot.Lease?.ExpiresAt);
    }

    [Fact]
    public async Task 第二会话从快照读到holder为other()
    {
        // Holder 的定义是"相对调用方"：同一个租约对持有者本人是 self、对第二个 UI 是 other。
        var harness = new Harness(new StateStore());
        await harness.AcquireAsync(3);

        Assert.Equal(LeaseHolders.Self, harness.Store!.ProjectFor(3).Lease!.Holder);
        Assert.Equal(LeaseHolders.Other, harness.Store.ProjectFor(7).Lease!.Holder);
        Assert.Equal(3, harness.Store.ProjectFor(7).Lease!.HolderSessionId);
    }

    [Fact]
    public async Task 授予结果里带服务端凭证()
    {
        // B8：避免"先读结果、再读 CurrentToken"之间被抢占，从而拿到别人的 token。
        var harness = new Harness();

        var result = await harness.AcquireAsync(3);

        Assert.NotNull(result.Token);
        Assert.Equal(harness.Service.CurrentToken!.Value, result.Token!.Value);
    }

    [Fact]
    public async Task 被拒绝的结果里不带凭证()
    {
        var harness = new Harness();
        await harness.AcquireAsync(3);

        var denied = await harness.AcquireAsync(7);

        Assert.Equal(ErrorCode.LeaseHeldByOther, denied.Code);
        Assert.Null(denied.Token);
    }

    [Fact]
    public async Task 文本形式里不出现凭证()
    {
        // record 生成的 ToString() 会连 Token 一起打，而这个类型会进日志/工单。
        // 一条日志等于一次凭证外泄：拿到 token 就能替持有者续租或释放。
        var harness = new Harness();
        var granted = await harness.AcquireAsync(3);

        var text = granted.ToString();

        Assert.DoesNotContain(granted.Token!.Value, text, StringComparison.Ordinal);
        Assert.Contains("<redacted>", text, StringComparison.Ordinal);
        Assert.Contains("HolderSessionId = 3", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 同一连接重复申请幂等且不复制新凭据()
    {
        var harness = new Harness();
        var first = await harness.Service.AcquireAsync("conn-a", 3, false, false, CancellationToken.None);
        harness.Time.Advance(TimeSpan.FromSeconds(5));

        var second = await harness.Service.AcquireAsync("conn-a", 3, false, false, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, second.Code);
        Assert.Equal(first.Token!.Value, second.Token!.Value);
        Assert.Equal(TestData.At.AddSeconds(20), second.ExpiresAt);
    }

    [Fact]
    public async Task 同会话不同连接在有效期内不能取得凭据_force也不能绕过()
    {
        var harness = new Harness();
        var first = await harness.Service.AcquireAsync("conn-a", 3, false, false, CancellationToken.None);

        var denied = await harness.Service.AcquireAsync("conn-b", 3, true, true, CancellationToken.None);

        Assert.Equal(ErrorCode.LeaseHeldByOther, denied.Code);
        Assert.Null(denied.Token);
        Assert.Equal(first.Token!.Value, harness.Service.CurrentToken!.Value);
        Assert.Contains(harness.Audit, entry => entry.StartsWith("lease-connection-owner-conflict", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 旧连接显式释放后同会话新连接可立即取得新凭据()
    {
        var harness = new Harness();
        var first = await harness.Service.AcquireAsync("conn-a", 3, false, false, CancellationToken.None);

        await harness.Service.ReleaseAsync("conn-a", first.Token!, ReleaseReason.UserExplicit, CancellationToken.None);
        var second = await harness.Service.AcquireAsync("conn-b", 3, false, false, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, second.Code);
        Assert.NotEqual(first.Token!.Value, second.Token!.Value);
    }

    [Fact]
    public async Task 租约失效后同会话新连接可无需force直接取得凭据()
    {
        var harness = new Harness();
        var first = await harness.Service.AcquireAsync("conn-a", 3, false, false, CancellationToken.None);
        harness.Time.Advance(TimeSpan.FromSeconds(15));

        var second = await harness.Service.AcquireAsync("conn-b", 3, false, false, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, second.Code);
        Assert.NotEqual(first.Token!.Value, second.Token!.Value);
    }

    [Fact]
    public async Task 非持有连接不能续租释放或延长持有连接租约()
    {
        var harness = new Harness();
        var first = await harness.Service.AcquireAsync("conn-a", 3, false, false, CancellationToken.None);
        var expires = first.ExpiresAt;

        var renewed = await harness.Service.RenewAsync("conn-b", first.Token!, CancellationToken.None);
        await harness.Service.ReleaseAsync("conn-b", first.Token!, ReleaseReason.UserExplicit, CancellationToken.None);
        var extended = harness.Service.ExtendForHardwareTransaction("conn-b", TimeSpan.FromSeconds(90));

        Assert.Equal(ErrorCode.LeaseNotHeld, renewed.Code);
        Assert.False(extended);
        Assert.NotNull(harness.Service.Current);
        Assert.Equal(expires, harness.Service.Current!.ExpiresAt);
        Assert.True(harness.Service.ExtendForHardwareTransaction("conn-a", TimeSpan.FromSeconds(90)));
    }

    [Fact]
    public async Task 硬件事务超过豁免上界仍锁定owner且阻止其它连接强制接管()
    {
        var harness = new Harness();
        var first = await harness.Service.AcquireAsync("conn-a", 3, false, false, CancellationToken.None);
        var token = first.Token!;

        Assert.True(harness.Service.TryBeginHardwareTransaction("conn-a", token, TimeSpan.FromSeconds(90)));
        Assert.Equal(TestData.At.AddSeconds(90), harness.Service.Current!.ExpiresAt);

        // 即使实际写入超过 90 s，严格事务仍优先于 TTL/过期判定。
        harness.Time.Advance(TimeSpan.FromSeconds(100));
        Assert.NotNull(harness.Service.Current);
        Assert.False(harness.Service.EvaluateExpiry());
        Assert.False(harness.Service.IsLost);
        Assert.True(harness.Service.ExtendForHardwareTransaction("conn-a", TimeSpan.FromSeconds(90)));

        var takeover = await harness.Service.AcquireAsync("conn-b", 7, true, true, CancellationToken.None);
        Assert.Equal(ErrorCode.LeaseHeldByOther, takeover.Code);
        Assert.Null(takeover.Token);
        Assert.Equal(3, takeover.HolderSessionId);
        Assert.Equal(token.Value, harness.Service.CurrentToken!.Value);
        Assert.Contains(harness.Audit, entry => entry.StartsWith("lease-transaction-takeover-rejected", StringComparison.Ordinal));

        // 非 owner 即使拿到 token 副本，也不能续租/释放/延长/开始或结束事务。
        Assert.Equal(
            ErrorCode.LeaseNotHeld,
            (await harness.Service.RenewAsync("conn-b", token, CancellationToken.None)).Code);
        await harness.Service.ReleaseAsync("conn-b", token, ReleaseReason.UserExplicit, CancellationToken.None);
        Assert.False(harness.Service.ExtendForHardwareTransaction("conn-b", TimeSpan.FromSeconds(90)));
        Assert.False(harness.Service.TryBeginHardwareTransaction("conn-b", token, TimeSpan.FromSeconds(90)));
        Assert.False(harness.Service.CompleteHardwareTransaction("conn-b", token));
        Assert.Equal(token.Value, harness.Service.CurrentToken!.Value);

        // owner 仍可续租；事务结束后其它连接才可按既有 force 规则接管。
        Assert.Equal(
            ErrorCode.Ok,
            (await harness.Service.RenewAsync("conn-a", token, CancellationToken.None)).Code);
        Assert.True(harness.Service.CompleteHardwareTransaction("conn-a", token));
        Assert.False(harness.Service.CompleteHardwareTransaction("conn-a", token));

        var after = await harness.Service.AcquireAsync("conn-b", 7, true, true, CancellationToken.None);
        Assert.Equal(ErrorCode.Ok, after.Code);
        Assert.NotEqual(token.Value, after.Token!.Value);
    }

    [Fact]
    public async Task 硬件事务中owner释放后仍阻止接管_事务结束后才可接管()
    {
        var harness = new Harness();
        var first = await harness.Service.AcquireAsync("conn-a", 3, false, false, CancellationToken.None);
        var token = first.Token!;
        Assert.True(harness.Service.TryBeginHardwareTransaction("conn-a", token, TimeSpan.FromSeconds(90)));

        await harness.Service.ReleaseAsync("conn-a", token, ReleaseReason.PipeBroken, CancellationToken.None);
        Assert.Null(harness.Service.Current);
        Assert.Equal(ReleaseReason.PipeBroken, harness.Service.LastReleaseReason);

        harness.Time.Advance(TimeSpan.FromSeconds(100));
        var during = await harness.Service.AcquireAsync("conn-b", 7, true, true, CancellationToken.None);
        Assert.Equal(ErrorCode.LeaseHeldByOther, during.Code);
        Assert.Equal(3, during.HolderSessionId);
        Assert.Null(harness.Service.CurrentToken);

        Assert.True(harness.Service.CompleteHardwareTransaction("conn-a", token));
        var after = await harness.Service.AcquireAsync("conn-b", 7, false, false, CancellationToken.None);
        Assert.Equal(ErrorCode.Ok, after.Code);
        Assert.Equal(7, harness.Service.Current!.HolderSessionId);
    }

    [Fact]
    public async Task 硬件事务开始必须同时匹配连接与凭证且拒绝过期和嵌套事务()
    {
        var harness = new Harness();
        var first = await harness.Service.AcquireAsync("conn-a", 3, false, false, CancellationToken.None);
        var token = first.Token!;
        var expires = first.ExpiresAt;

        Assert.False(harness.Service.TryBeginHardwareTransaction("conn-b", token, TimeSpan.FromSeconds(90)));
        Assert.False(harness.Service.TryBeginHardwareTransaction(
            "conn-a",
            new LeaseToken("wrong-token", 3, expires),
            TimeSpan.FromSeconds(90)));
        Assert.Equal(expires, harness.Service.Current!.ExpiresAt);

        // 失败的 Begin 不能留下事务锁，原有 force 接管规则仍生效。
        var takeover = await harness.Service.AcquireAsync("conn-b", 7, true, true, CancellationToken.None);
        Assert.Equal(ErrorCode.Ok, takeover.Code);

        harness.Time.Advance(TimeSpan.FromSeconds(15));
        Assert.False(harness.Service.TryBeginHardwareTransaction("conn-b", takeover.Token!, TimeSpan.FromSeconds(90)));

        var fresh = await harness.Service.AcquireAsync("conn-c", 9, false, false, CancellationToken.None);
        Assert.True(harness.Service.TryBeginHardwareTransaction("conn-c", fresh.Token!, TimeSpan.FromSeconds(90)));
        Assert.False(harness.Service.TryBeginHardwareTransaction("conn-c", fresh.Token!, TimeSpan.FromSeconds(90)));
        Assert.True(harness.Service.CompleteHardwareTransaction("conn-c", fresh.Token!));
    }

    [Fact]
    public async Task 跨会话force仍可抢占但签发新凭据且旧连接失效()
    {
        var harness = new Harness();
        var first = await harness.Service.AcquireAsync("conn-a", 3, false, false, CancellationToken.None);

        var takeover = await harness.Service.AcquireAsync("conn-b", 7, true, true, CancellationToken.None);
        var staleRenew = await harness.Service.RenewAsync("conn-a", first.Token!, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, takeover.Code);
        Assert.NotEqual(first.Token!.Value, takeover.Token!.Value);
        Assert.Equal(ErrorCode.LeaseNotHeld, staleRenew.Code);
        Assert.Equal(7, harness.Service.Current!.HolderSessionId);
    }

    [Fact]
    public void 默认参数取自SDS()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), LeaseOptions.Default.Ttl);
        Assert.Equal(TimeSpan.FromSeconds(5), LeaseOptions.Default.RenewInterval);
        Assert.Equal(2, LeaseOptions.Default.MaxConsecutiveRenewFailures);
    }

    [Fact]
    public async Task 申请时已取消则抛出取消异常()
    {
        var harness = new Harness();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => harness.Service.AcquireAsync(3, false, false, cts.Token));
    }

    [Fact]
    public async Task 持租约时豁免把过期点推后_原TTL后不丢_新过期点后丢失()
    {
        // E3b：61 s 的 power 硬件事务 vs 15 s TTL 的结构性冲突——持有者自己的长事务
        // 堵住了自己的续租，不是掉线。豁免后原 TTL（T0+15）处静默到期不得触发；
        // 新过期点（T0+90）处照常触发，豁免不是永生。
        var harness = new Harness();
        await harness.AcquireAsync(3);

        Assert.True(harness.Service.ExtendForHardwareTransaction(TimeSpan.FromSeconds(90)));
        Assert.Contains(
            harness.Audit,
            entry => entry.StartsWith("lease-extend-transaction", StringComparison.Ordinal));

        harness.Time.Advance(TimeSpan.FromSeconds(15));
        Assert.NotNull(harness.Service.Current);
        Assert.False(harness.Service.EvaluateExpiry());
        Assert.False(harness.Service.IsLost);

        harness.Time.Advance(TimeSpan.FromSeconds(74));
        Assert.False(harness.Service.EvaluateExpiry());

        harness.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(harness.Service.EvaluateExpiry());
        Assert.True(harness.Service.IsLost);
        Assert.True(harness.Service.TryConsumeLost());
    }

    [Fact]
    public async Task 豁免后持有者的续租仍照常成功()
    {
        // 豁免只推后一次到期点，不改变续租协议：apply 进行中排队的 renew（时钟已推进）
        // 必须按 Ok 处理，并把过期点收敛回 now+Ttl 的正常节奏。
        var harness = new Harness();
        await harness.AcquireAsync(3);
        Assert.True(harness.Service.ExtendForHardwareTransaction(TimeSpan.FromSeconds(90)));

        harness.Time.Advance(TimeSpan.FromSeconds(20));
        var renewed = await harness.Service.RenewAsync(harness.Token, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, renewed.Code);
        Assert.Equal(harness.Time.GetUtcNow().AddSeconds(15), harness.Service.Current!.ExpiresAt);
    }

    [Fact]
    public void 无租约时豁免是no_op返回false()
    {
        // 豁免一个不存在的租约等于凭空续命：无人持有时必须拒绝。
        var harness = new Harness();

        Assert.False(harness.Service.ExtendForHardwareTransaction(TimeSpan.FromSeconds(90)));
        Assert.Null(harness.Service.Current);
        Assert.DoesNotContain(
            harness.Audit,
            entry => entry.StartsWith("lease-extend-transaction", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 已过期时豁免是no_op返回false()
    {
        // 已过期 = 上一个持有者已放弃（管道断/进程亡），豁免它会把控制权复活给一个可能已被接管的世界。
        var harness = new Harness();
        await harness.AcquireAsync(3);
        harness.Time.Advance(TimeSpan.FromSeconds(15));

        Assert.False(harness.Service.ExtendForHardwareTransaction(TimeSpan.FromSeconds(90)));

        // 过期判定不受豁免调用影响：登记照常作废。
        Assert.True(harness.Service.EvaluateExpiry());
        Assert.True(harness.Service.IsLost);
    }

    /// <summary>装配：假时钟 + 审计收集器 + 服务实例（可选地接到真实 <see cref="StateStore"/>）。</summary>
    private sealed class Harness
    {
        public Harness(StateStore? store = null)
        {
            Time = new FakeTimeProvider(TestData.At);
            Store = store;

            Action<LeaseView?>? observe = store is null ? null : view => store.UpdateLease(view);
            Service = new LeaseService(LeaseOptions.Default, Time, Collect, observe);
        }

        public FakeTimeProvider Time { get; }

        /// <summary>仅在用例显式传入时非空：A3 的"租约自己推进状态快照"需要真实落点。</summary>
        public StateStore? Store { get; }

        public List<string> Audit { get; } = new();

        public LeaseService Service { get; }

        /// <summary>服务端侧当前凭证（模拟 M4-B 连接状态里保存的那一份）。</summary>
        public LeaseToken Token => Service.CurrentToken ?? throw new InvalidOperationException("当前无租约。");

        public Task<LeaseResult> AcquireAsync(int sessionId) =>
            Service.AcquireAsync(sessionId, force: false, userConfirmed: false, CancellationToken.None);

        /// <summary>
        /// 用"持有者自己的续租来晚"把租约弄丢：token 正确、已过期，连续两次续租失败。
        /// 不能用"别人的 token"来构造 —— 按 A1，那种调用连失败都不算。
        /// </summary>
        public async Task TripLostByLateRenewAsync()
        {
            await AcquireAsync(3);
            Time.Advance(TimeSpan.FromSeconds(15));
            var token = Token;
            await Service.RenewAsync(token, CancellationToken.None);
            await Service.RenewAsync(token, CancellationToken.None);
            Assert.True(Service.IsLost);
        }

        private void Collect(string message)
        {
            lock (Audit)
            {
                Audit.Add(message);
            }
        }
    }
}
