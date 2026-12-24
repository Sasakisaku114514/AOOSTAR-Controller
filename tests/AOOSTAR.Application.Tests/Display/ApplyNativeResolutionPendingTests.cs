using AOOSTAR.Application.Display;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Tests.Display;

/// <summary>
/// 带 pending 的分辨率设置（B3b-1；审核 P1-2）：15 s 确认 + 超时自动回滚的安全链。
/// </summary>
/// <remarks>
/// <para>
/// 本文件的断言几乎全部落在<b>调用序列、计数与"写没写 pending"</b> 上，而不是返回值上。
/// 这一层的错误形态都是"结果看起来对、过程做错了"：
/// 没写 pending（黑屏时无回滚依据）、先动硬件后写 pending（记录的不是改之前的模式）、
/// 失败不回滚（用户停在 1080p 黑屏）、回滚用了整套快照（把用户的布局一起拆了）。
/// 只断言 <c>Ok</c> 的用例对这些错误全部免疫。
/// </para>
/// <para>
/// 真机上"SetMode 把屏改黑"这条路径只能在 370 验收；395 能钉死的是编排顺序与分支，
/// 端口内部（读回、写盘、原子替换）由 Infrastructure 的用例覆盖。
/// </para>
/// </remarks>
public sealed class ApplyNativeResolutionPendingTests
{
    private static PendingTopology ModePending() =>
        DisplayTestData.Pending() with
        {
            Kind = PendingKind.Mode,
            ModeTarget = new PendingModeTarget(@"\\.\DISPLAY1", 1280, 720),
            Paths = Array.Empty<PathSnapshot>(),
            Modes = Array.Empty<ModeSnapshot>(),
        };

    [Fact]
    public async Task 远程会话时拒绝且不写快照不写pending()
    {
        using var harness = new DisplayHarness();
        harness.RemoteSession = true;
        harness.Platform.State = DisplayTestData.State(new[] { DisplayTestData.Internal(mode: DisplayTestData.Mode720p) });

        var result = await harness.Service.ApplyNativeResolutionWithPendingAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.RemoteSession, result.Code);

        // 远程会话里 SetMode 会写机器级显示库且退出不还原（#74.5 / #81.3）：
        // 连快照都不该写——写了一片"没人会用来回滚"的文件只会误导事后排查。
        Assert.Equal(0, harness.Platform.SetModeWithPendingCalls);
        Assert.Equal(0, harness.Platform.CaptureBackupCalls);
        Assert.Equal(0, harness.Platform.RestorePendingModeCalls);
    }

    [Fact]
    public async Task 看门狗不存活时拒绝且不动硬件()
    {
        using var harness = new DisplayHarness();
        harness.Platform.WatchdogAlive = false;
        harness.Platform.State = DisplayTestData.State(new[] { DisplayTestData.Internal(mode: DisplayTestData.Mode720p) });

        var result = await harness.Service.ApplyNativeResolutionWithPendingAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.WatchdogNotAlive, result.Code);
        Assert.Equal(0, harness.Platform.SetModeWithPendingCalls);
        Assert.Equal(0, harness.Platform.CaptureBackupCalls);
    }

    [Fact]
    public async Task 已在1080p时零调用且不写pending()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(new[] { DisplayTestData.Internal() });

        var result = await harness.Service.ApplyNativeResolutionWithPendingAsync();

        Assert.True(result.Ok);

        // 零调用是硬要求（#74.1）：WM_DISPLAYCHANGE 会把这条入口重新带进来，
        // 每拍一次 ChangeDisplaySettings 就会让屏幕反复闪黑。写 pending 同样算"有副作用"。
        Assert.Equal(0, harness.Platform.SetModeWithPendingCalls);
        Assert.Equal(0, harness.Platform.CaptureBackupCalls);
        Assert.Equal(0, harness.Platform.RestorePendingModeCalls);
    }

    [Fact]
    public async Task 已有pending时拒绝并发修改且不写快照()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(new[] { DisplayTestData.Internal(mode: DisplayTestData.Mode720p) });
        harness.Platform.Pending = DisplayTestData.Pending();

        var result = await harness.Service.ApplyNativeResolutionWithPendingAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.PendingUnresolved, result.Code);
        Assert.Equal(0, harness.Platform.SetModeWithPendingCalls);
        Assert.Equal(0, harness.Platform.CaptureBackupCalls);

        // 证据里必须能看出被哪一类 pending 挡住：拓扑 pending 与模式 pending 的处置方式不同。
        Assert.Contains(result.Evidence, line => line == "pending-kind=Topology");
    }

    [Fact]
    public async Task 快照写在写硬件之前()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(new[] { DisplayTestData.Internal(mode: DisplayTestData.Mode720p) });

        var result = await harness.Service.ApplyNativeResolutionWithPendingAsync();

        Assert.True(result.Ok);
        Assert.Equal(1, harness.Platform.SetModeWithPendingCalls);
        Assert.Equal((1920, 1080), harness.Platform.LastSetModeWithPending);

        // 顺序是安全链本身：没有快照的回滚等于没有回滚（§4.7 第 7 条）。
        var capture = harness.IndexOf("CaptureBackup");
        var apply = harness.IndexOf("SetModeWithPending(1920x1080)");
        Assert.True(capture >= 0, "没有写快照");
        Assert.True(apply > capture, $"顺序错误：capture={capture} apply={apply}");
    }

    [Fact]
    public async Task 锁定模式下钉住内置屏作为目标()
    {
        // SDS §5.8 互锁第 3 条：解析器在降级形态下可能给出外接屏，此时"设为 1920×1080"
        // 会把外接屏改成 1080p，小屏一点没变。带 pending 的入口必须与既有入口同一落点口径。
        using var harness = new DisplayHarness();
        var builtIn = DisplayTestData.Internal(mode: DisplayTestData.Mode720p);
        harness.Platform.State = DisplayTestData.State(new[]
        {
            builtIn,
            DisplayTestData.External(),
        }, hasPhysicalExternal: true);

        var result = await harness.Service.ApplyNativeResolutionWithPendingAsync(builtIn);

        Assert.True(result.Ok);
        Assert.Equal(@"\\.\DISPLAY1", harness.Platform.LastSetModeWithPendingTarget?.GdiDeviceName);
    }

    [Fact]
    public async Task 快照失败时中止且不写pending不改分辨率()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(new[] { DisplayTestData.Internal(mode: DisplayTestData.Mode720p) });
        harness.Platform.CaptureResult = DisplayOperationResult.Failure(DisplayCode.PlatformUnavailable, "磁盘满");

        var result = await harness.Service.ApplyNativeResolutionWithPendingAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.PlatformUnavailable, result.Code);

        // 没有快照就动硬件 = 一次不可回滚的改分辨率。
        Assert.Equal(0, harness.Platform.SetModeWithPendingCalls);
        Assert.Equal(0, harness.Platform.RestorePendingModeCalls);
    }

    [Fact]
    public async Task 端口失败时按pending恢复旧模式()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(new[] { DisplayTestData.Internal(mode: DisplayTestData.Mode720p) });
        harness.Platform.SetModeWithPendingResult =
            DisplayOperationResult.Failure(DisplayCode.ReadbackMismatch, "分辨率读回与请求不符");

        var result = await harness.Service.ApplyNativeResolutionWithPendingAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.ReadbackMismatch, result.Code);

        // #80.8 同一口径：端口报失败只说明"它没确认达成"，屏幕可能已被改动一半。
        // 回滚用 pending 里那份旧宽高，不用整套 display-backup（那会把布局一起拆了）。
        Assert.Equal(1, harness.Platform.RestorePendingModeCalls);
        Assert.Contains(result.Evidence, line => line == "rollback=Ok");

        // rollback 字段只在回滚成立时为 true（SDS §10）。
        Assert.Contains("\"rollback\":true", harness.LogLines[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task 端口失败且回滚失败时说明由看门狗兜底()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(new[] { DisplayTestData.Internal(mode: DisplayTestData.Mode720p) });
        harness.Platform.SetModeWithPendingResult =
            DisplayOperationResult.Failure(DisplayCode.ReadbackMismatch, "分辨率读回与请求不符");
        harness.Platform.RestorePendingModeResult =
            DisplayOperationResult.Failure(DisplayCode.PlatformUnavailable, "拓扑互斥体被占用");

        var result = await harness.Service.ApplyNativeResolutionWithPendingAsync();

        Assert.False(result.Ok);
        Assert.Contains("DisplayWatchdog", result.Message, StringComparison.Ordinal);
        Assert.Contains(result.Evidence, line => line == "rollback=PlatformUnavailable");

        // 回滚没成立 → 日志的 rollback 必须是 false，否则事后统计会以为屏幕已经退回去了。
        Assert.Contains("\"rollback\":false", harness.LogLines[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task 兼容入口不写pending()
    {
        // B3b-1 的边界：ApplyNativeResolutionAsync 保留原名与原语义（UI 的兼容路径仍在用）。
        // 它一旦偷偷写 pending，壳层现有的"设分辨率"按钮就会在用户不知情时弹确认覆盖层。
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(new[] { DisplayTestData.Internal(mode: DisplayTestData.Mode720p) });

        var result = await harness.Service.ApplyNativeResolutionAsync();

        Assert.True(result.Ok);
        Assert.Equal(1, harness.Platform.SetModeCalls);
        Assert.Equal(0, harness.Platform.SetModeWithPendingCalls);
        Assert.Equal(0, harness.Platform.CaptureBackupCalls);
    }

    [Fact]
    public async Task 按pending恢复的入口只处理模式pending()
    {
        using var harness = new DisplayHarness();
        harness.Platform.Pending = ModePending();

        var result = await harness.Service.RestorePendingModeAsync();

        Assert.True(result.Ok);
        Assert.Equal(1, harness.Platform.RestorePendingModeCalls);
        Assert.Contains(result.Evidence, line => line == "kind=Mode");

        // 这是一次回滚，日志的 rollback 字段置 true（与「恢复上次显示配置」同一口径）。
        Assert.Contains("\"rollback\":true", harness.LogLines[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task 拓扑pending不会被分辨率回滚路径消费()
    {
        using var harness = new DisplayHarness();
        harness.Platform.Pending = DisplayTestData.Pending();

        var result = await harness.Service.RestorePendingModeAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.PendingUnresolved, result.Code);

        // 拿模式恢复去处理拓扑 pending 只会"回滚一个不存在的模式"，真正的拓扑问题一点没解决。
        Assert.Equal(0, harness.Platform.RestorePendingModeCalls);
        Assert.Contains(result.Evidence, line => line == "pending=topology（拓扑 pending 不由分辨率回滚路径处理）");
    }

    [Fact]
    public async Task 没有pending时按模式恢复是幂等空跑()
    {
        using var harness = new DisplayHarness();
        harness.Platform.Pending = null;

        var result = await harness.Service.RestorePendingModeAsync();

        Assert.True(result.Ok);
        Assert.Equal(0, harness.Platform.RestorePendingModeCalls);
        Assert.Contains(result.Evidence, line => line == "pending=none");
    }

    // ---------- F3 的 pending 互斥（B3b-1 补：别让拓扑动作顶掉模式 pending） ----------

    [Fact]
    public async Task 模式pending存在时点F3被拒且不覆盖pending()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(
            new[] { DisplayTestData.Internal(), DisplayTestData.External() },
            hasPhysicalExternal: true);
        harness.Platform.Pending = ModePending();

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.PendingUnresolved, result.Code);

        // 关外接这条路径本来是通的（内置活动 + 有物理外接）：被拒的唯一理由就是那条 pending。
        Assert.Equal(0, harness.Platform.ShowOnlyExternalCalls);
        Assert.Equal(0, harness.Platform.ShowOnlyInternalCalls);

        // 零副作用：S4a 的快照与 ShowOnly* 内部的 pending 都会顶掉模式 pending，
        // 顶掉之后 15 s 到点的回滚就找不到"改之前是哪个模式"了。
        Assert.Equal(0, harness.Platform.CaptureBackupCalls);
        Assert.Equal(0, harness.Platform.BindTouchToCalls);
        Assert.Equal(PendingKind.Mode, harness.Platform.Pending?.Kind);

        // 证据要能看出被哪一类 pending 挡住（文案与 kind 都按模式说明，避免用户以为拓扑坏了）。
        Assert.Contains(result.Evidence, line => line == "pending=busy");
        Assert.Contains(result.Evidence, line => line == "pending-kind=Mode");
        Assert.Contains("分辨率变更尚未结算", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 拓扑pending存在时点F3同样被拒()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(
            new[] { DisplayTestData.Internal(), DisplayTestData.External() },
            hasPhysicalExternal: true);
        harness.Platform.Pending = DisplayTestData.Pending();

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.PendingUnresolved, result.Code);
        Assert.Equal(0, harness.Platform.CaptureBackupCalls);
        Assert.Contains(result.Evidence, line => line == "pending-kind=Topology");
    }

    // ---------- 看门狗处置计划（纯逻辑） ----------

    [Fact]
    public void 模式pending的处置计划走模式回滚且不重绑触控()
    {
        var plan = PendingSupervision.Plan(ModePending());

        Assert.Equal(PendingKind.Mode, plan.Kind);
        Assert.True(plan.RestoreMode);
        Assert.False(plan.RebindTouchAfterSuccess);

        // 动作名是外部契约（诊断包按 action 统计），必须是既有键之一。
        Assert.Equal(DisplaySessionService.ActionRestorePendingMode, plan.Action);
        Assert.Equal("restore-mode-pending", plan.Action);
    }

    [Fact]
    public void 拓扑pending的处置计划仍走整套快照恢复并重绑触控()
    {
        var plan = PendingSupervision.Plan(DisplayTestData.Pending());

        Assert.Equal(PendingKind.Topology, plan.Kind);
        Assert.False(plan.RestoreMode);
        Assert.True(plan.RebindTouchAfterSuccess);
        Assert.Equal(DisplaySessionService.ActionResolvePending, plan.Action);
    }

    [Fact]
    public void 拓扑pending的日志动作名保持既有键()
    {
        // 模式 pending 是新增形态，不改既有键：拓扑这条路径的 action 必须还是 resolve-pending
        // （历史日志与诊断脚本按它统计"看门狗回滚过多少次"）。
        Assert.Equal("resolve-pending", PendingSupervision.Plan(DisplayTestData.Pending()).Action);
    }
}
