using AOOSTAR.Guardian;
using AOOSTAR.Infrastructure;
using AOOSTAR.Infrastructure.Devices;
using AOOSTAR.Infrastructure.Heartbeat;
using Microsoft.Extensions.Time.Testing;

namespace AOOSTAR.Guardian.Tests;

/// <summary>
/// Guardian 停机尾（M5 批次 2 独立审核修订 C / W4 幸存者）的判据：
/// 经 <see cref="GuardianProcess"/> 的 internal 构造接缝注入临时审计链与本地名互斥体，
/// 模拟停止序列（tick 已停 → 释放兜底 → 写尾），断言<b>审计日志末行</b>是
/// <c>op=guardian-stop</c>。W4 变异（删掉 guardian-stop 追加）会让本用例变红。
/// </summary>
public sealed class GuardianStopTailTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly DeviceAccessMutex _deviceLock;
    private readonly GuardianAliveMutex _aliveMutex;

    public GuardianStopTailTests()
    {
        // 本地名互斥体（Global\ 需要 SeCreateGlobalPrivilege，单测不该要求管理员权限）。
        _deviceLock = new DeviceAccessMutex("AOOSTARTest.StopTail.Lock." + Guid.NewGuid().ToString("N"));
        _aliveMutex = new GuardianAliveMutex("AOOSTARTest.StopTail.Alive." + Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        _deviceLock.Dispose();
        _aliveMutex.Dispose();
    }

    [Fact]
    public void 停止序列后审计日志末行是guardian_stop()
    {
        var audit = GuardianTestSupport.CreateAuditSink(_directory);
        var runtime = new GuardianRuntime(new GuardianRuntimeParts
        {
            Time = new FakeTimeProvider(GuardianTestSupport.BaseTime),
            Probe = new LivenessProbe(
                new HeartbeatReader(System.IO.Path.Combine(_directory.Path, "heartbeat.bin")).Read,
                serviceAlivePresent: static () => false),
            Machine = new GuardianStateMachine(),
            Fallback = new FallbackExecutor(_deviceLock, new FakeCapabilityGate(), static () => new FakeDeviceStack()),
            Restarter = new ServiceRestarter(new FakeStartAttempt()),
            Audit = audit,
            Status = new FakeStatusQuery(),
            TargetServiceName = "AOOSTARControllerAgentService",
        });

        // 生产入口固定 HostPaths.Default + RegistryAuditHeadStore（不可在 CI 直用）；
        // 接缝注入后这里传临时路径，审计链由 CreateAuditSink 提供（内存头存储）。
        var process = new GuardianProcess(
            new HostPaths(_directory.Path, _directory.Path),
            _aliveMutex,
            _deviceLock,
            audit,
            runtime);

        // 模拟停止序列（顺序语义见 GuardianServiceDispatcher.ServiceMain / RunConsole）：
        // tick 已停（本测试从未启动）→ WriteStopTail。
        process.WriteStopTail();

        var lines = _directory.ReadGuardianLogLines();
        Assert.NotEmpty(lines);

        // W4 的判据：末行必须就是 guardian-stop——「尾」之后不允许再有任何记录。
        Assert.Contains("\"op\":\"guardian-stop\"", lines[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void 服务模式启动失败也停运行时写停机尾并释放资源()
    {
        var audit = GuardianTestSupport.CreateAuditSink(_directory);
        var runtime = CreateRuntime(new ThrowingTimerProvider(), audit);
        var process = new GuardianProcess(
            new HostPaths(_directory.Path, _directory.Path),
            _aliveMutex,
            _deviceLock,
            audit,
            runtime);
        var cleanup = new List<string>();
        var reports = new List<uint>();
        var dispatcher = new GuardianServiceDispatcher(
            "AOOSTARControllerGuardian.Tests",
            () => runtime,
            onStopping: _ =>
            {
                cleanup.Add("stop-tail");
                process.WriteStopTail();
            },
            onStopped: _ =>
            {
                cleanup.Add("dispose");
                process.DisposeResources();
            });
        dispatcher.StatusPushedForTest = (state, _) => reports.Add(state);

        dispatcher.RunServiceLifecycle();

        Assert.Equal(1, dispatcher.ExitCode);
        Assert.Equal(new[] { "stop-tail", "dispose" }, cleanup);
        Assert.Equal(new uint[] { 3, 1 }, reports); // STOP_PENDING → STOPPED，且只报一次最终态。
        Assert.Contains("\"op\":\"guardian-stop\"", _directory.ReadGuardianLogLines()[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void 服务模式启动失败_停机尾抛异常仍执行资源释放并报Stopped()
    {
        var runtime = CreateRuntime(new ThrowingTimerProvider(), GuardianTestSupport.CreateAuditSink(_directory));
        var cleanup = new List<string>();
        var reports = new List<uint>();
        var dispatcher = new GuardianServiceDispatcher(
            "AOOSTARControllerGuardian.Tests",
            () => runtime,
            onStopping: _ =>
            {
                cleanup.Add("stop-tail");
                throw new IOException("injected-stop-tail-fault");
            },
            onStopped: _ => cleanup.Add("dispose"));
        dispatcher.StatusPushedForTest = (state, _) => reports.Add(state);

        dispatcher.RunServiceLifecycle();

        Assert.Equal(1, dispatcher.ExitCode);
        Assert.Equal(new[] { "stop-tail", "dispose" }, cleanup);
        Assert.Equal(1u, reports[^1]);
    }

    [Fact]
    public async Task 服务模式成功停止保持停tick再写尾再释放的顺序()
    {
        var runtime = CreateRuntime(new FakeTimeProvider(GuardianTestSupport.BaseTime), GuardianTestSupport.CreateAuditSink(_directory));
        var cleanup = new List<string>();
        var reports = new List<uint>();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new GuardianServiceDispatcher(
            "AOOSTARControllerGuardian.Tests",
            () => runtime,
            onStopping: _ => cleanup.Add("stop-tail"),
            onStopped: _ => cleanup.Add("dispose"));
        dispatcher.StatusPushedForTest = (state, _) =>
        {
            reports.Add(state);
            if (state == 4)
            {
                running.TrySetResult();
            }
        };

        var lifecycle = Task.Run(dispatcher.RunServiceLifecycle);
        await running.Task.WaitAsync(TimeSpan.FromSeconds(5));
        dispatcher.RequestStop();
        await lifecycle.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, dispatcher.ExitCode);
        Assert.Equal(new[] { "stop-tail", "dispose" }, cleanup);
        Assert.Equal(new uint[] { 4, 3, 1 }, reports); // RUNNING → STOP_PENDING → STOPPED。
    }

    private GuardianRuntime CreateRuntime(TimeProvider time, GuardianAuditSink audit) => new(new GuardianRuntimeParts
    {
        Time = time,
        Probe = new LivenessProbe(
            new HeartbeatReader(System.IO.Path.Combine(_directory.Path, "dispatcher-heartbeat.bin")).Read,
            serviceAlivePresent: static () => false),
        Machine = new GuardianStateMachine(),
        Fallback = new FallbackExecutor(_deviceLock, new FakeCapabilityGate(), static () => new FakeDeviceStack()),
        Restarter = new ServiceRestarter(new FakeStartAttempt()),
        Audit = audit,
        Status = new FakeStatusQuery(),
        TargetServiceName = "AOOSTARControllerAgentService",
    });

    private sealed class ThrowingTimerProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => GuardianTestSupport.BaseTime;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            throw new InvalidOperationException("injected-start-failure");
    }
}
