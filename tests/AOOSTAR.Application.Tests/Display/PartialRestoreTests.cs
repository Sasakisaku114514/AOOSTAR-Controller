using AOOSTAR.Application.Display;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Tests.Display;

/// <summary>
/// 部分回滚（SDS §5.4 / U-70 · BL-2）：拓扑回去了、主屏位置没回去。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么它必须是一条独立的结束形态</b>：把它判成功，UI 会说"已按快照回滚"（位置其实错了）；
/// 判失败，用户会以为屏幕还在黑着、去找逃生口。两种谎报都会让用户做错事。
/// </para>
/// <para>
/// <b>日志契约不动</b>：<c>rollback</c> 仍是 <c>false</c>（回滚未完全成立），partial 只体现在
/// <c>code</c> 与证据串里——不新增 JSON 键、不改任何字段类型。
/// </para>
/// </remarks>
public sealed class PartialRestoreTests
{
    [Fact]
    public async Task 回滚落到部分状态时返回PartialRestore并清pending()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(
            new[] { DisplayTestData.Internal(), DisplayTestData.External() },
            hasPhysicalExternal: true);

        // 端口"受理了但拓扑没变" → 触发回滚；回滚本身只回了拓扑。
        harness.Platform.RestoreResult = DisplayOperationResult.Failure(
            DisplayCode.PartialRestore,
            "已恢复显示模式，但主屏位置未恢复",
            "position-not-restored",
            "rollback-state=partial");

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.PartialRestore, result.Code);
        Assert.Contains("已恢复显示模式，但主屏位置未恢复", result.Message, StringComparison.Ordinal);

        // 拓扑已经回去了 → pending 必须结算，否则用户下一次切换会被"另一个变更尚未结算"永久挡住。
        Assert.Equal(1, harness.Platform.CommitPendingCalls);

        Assert.Contains(result.Evidence, line => line == "rollback=PartialRestore");
        Assert.Contains(result.Evidence, line => line == "rollback-state=partial");
        Assert.Contains(result.Evidence, line => line.StartsWith("pending=cleared-after-partial-rollback", StringComparison.Ordinal));

        // 日志契约：rollback 保持 false，partial 只落在 code 上。
        var line = harness.LogLines[^1];
        Assert.Contains("\"rollback\":false", line, StringComparison.Ordinal);
        Assert.Contains("\"code\":\"PartialRestore\"", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 部分回滚也把码透传给状态条()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(
            new[] { DisplayTestData.Internal(), DisplayTestData.External() },
            hasPhysicalExternal: true);
        harness.Platform.RestoreResult = DisplayOperationResult.Failure(DisplayCode.PartialRestore, "已恢复显示模式，但主屏位置未恢复");

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        // 状态条按这个码选黄色（UiText.DescribeCode → "位置未恢复"），而不是红色。
        Assert.Equal(DisplayCode.PartialRestore, result.Code);
    }

    [Fact]
    public async Task 残留pending回滚到部分状态时把码透给调用方()
    {
        using var harness = new DisplayHarness();
        harness.Platform.Pending = DisplayTestData.Pending();
        harness.Platform.ResolvePendingResult = DisplayOperationResult.Failure(
            DisplayCode.PartialRestore,
            "已按残留 pending 回滚（主屏位置未恢复），pending 已清理",
            "rollback-state=partial");

        var result = await harness.Service.TryResolvePendingAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.PartialRestore, result.Code);
        Assert.Contains(result.Evidence, line => line == "resolve=PartialRestore");

        // ResolvePending 的 rollback 字段照旧是 false（端口也可能只是"清了一个没生效的 pending"）。
        Assert.Contains("\"rollback\":false", harness.LogLines[^1], StringComparison.Ordinal);
    }
}
