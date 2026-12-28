using AOOSTAR.Application.Control;
using AOOSTAR.Application.Lease;
using AOOSTAR.Application.Safety;
using AOOSTAR.Application.State;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using Microsoft.Extensions.Time.Testing;

namespace AOOSTAR.Application.Tests;

/// <summary>共用的固定时刻与构造助手（任何用例都不得依赖真实时钟）。</summary>
internal static class TestData
{
    /// <summary>所有用例的统一时间原点。</summary>
    public static readonly DateTimeOffset At = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>首发唯一关键传感器。</summary>
    public static SensorId Cpu => SafetyPolicy.DefaultCriticalSensor;

    /// <summary>
    /// 缩短窗口的策略：<see cref="SafetyPolicy.Default"/> 的 30 s 窗口在多数用例里只是噪音，
    /// 真正的 30 s 边界由 <c>CriticalTemperatureMonitorTests</c> 专门用默认策略验证。
    /// 阈值/滑窗仍取默认（3 次 / 5 min），因为它们是被断言的对象本身。
    /// </summary>
    public static SafetyPolicy FastPolicy() => new(
        CriticalSensors: new[] { SafetyPolicy.DefaultCriticalSensor },
        StaleTimeout: TimeSpan.FromSeconds(5),
        WriteFailureThreshold: SafetyPolicy.Default.WriteFailureThreshold,
        WriteFailureWindow: SafetyPolicy.Default.WriteFailureWindow,
        ReadbackTolerancePercent: SafetyPolicy.DefaultReadbackTolerancePercent,
        ReentryValidDuration: TimeSpan.FromSeconds(2),
        ManualUnlockValidDuration: TimeSpan.FromSeconds(2));

    /// <summary>
    /// 构造一条温度读数。<paramref name="hardware"/> 用于验证硬件名沿陈旧帧/保留层传播，
    /// 默认 <c>null</c>（与 Mock 一致：没有真实硬件对象）。
    /// </summary>
    public static SensorReading Temp(
        double? value,
        DateTimeOffset at,
        SensorId? id = null,
        string? hardware = null) => new(
        id ?? Cpu,
        SensorKind.Temperature,
        value,
        "°C",
        at,
        value is null ? CapabilityState.UnavailableStale : CapabilityState.Supported,
        value is null ? ErrorCode.Stale : ErrorCode.Ok,
        hardware);

    /// <summary>一帧只含关键温度的读数。</summary>
    public static IReadOnlyList<SensorReading> Frame(DateTimeOffset at, double? cpuTemp = 60.0) =>
        new[] { Temp(cpuTemp, at) };
}

/// <summary>按拍号脚本化的传感器源；可抛异常、可返回空帧。</summary>
internal sealed class StubSensorProvider : ISensorProvider
{
    public Func<int, IReadOnlyList<SensorReading>> OnRead { get; set; } = _ => Array.Empty<SensorReading>();

    public int ReadCount { get; private set; }

    public string ProviderName => "stub";

    public ProviderHealth Health => ProviderHealth.Healthy;

    public Task InitializeAsync(CancellationToken ct) => Task.CompletedTask;

    public Task ReinitializeAsync(CancellationToken ct) => Task.CompletedTask;

    public Task<IReadOnlyList<SensorReading>> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var index = ReadCount;
        ReadCount++;
        return Task.FromResult(OnRead(index));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>记录调用的回退执行器；可注入成功/失败/抛出/阻塞。</summary>
internal sealed class RecordingFallbackExecutor : IFallbackExecutor
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource? Gate { get; set; }

    public FallbackOutcome Outcome { get; set; } = new(Written: true, Verified: true, ReadbackPercent: 50.0, ErrorCode.Ok);

    public Exception? Throw { get; set; }

    public int Calls { get; private set; }

    public IReadOnlyList<SensorId>? LastCritical { get; private set; }

    public async Task<FallbackOutcome> SetFirmwareDefaultAsync(IReadOnlyList<SensorId> critical, CancellationToken ct)
    {
        Calls++;
        LastCritical = critical;
        Entered.TrySetResult();

        if (Gate is not null)
        {
            await Gate.Task.ConfigureAwait(false);
        }

        if (Throw is not null)
        {
            throw Throw;
        }

        return Outcome;
    }
}

/// <summary>记录写入的风扇端口；返回值由用例决定。</summary>
internal sealed class SpyFanControlProvider : IFanControlProvider
{
    private readonly object _gate = new();
    private readonly List<(int Channel, double Percent)> _writes = new();

    public List<FanChannel> Channels { get; } = new()
    {
        new FanChannel(1, "Control #1", 1, "Fan #2", 1, 100),
    };

    public Func<int, double, DutyWriteResult>? OnWrite { get; set; }

    /// <summary>
    /// 探测上报的汇总模式（F-4 接管检测的脚本钩子：逐拍切换 Default / Unknown / Software）。
    /// 默认 <see cref="FanControlModes.Software"/>，既有用例语义不变。
    /// </summary>
    public string ControlMode { get; set; } = FanControlModes.Software;

    public double? Baseline { get; set; } = 50.0;

    /// <summary>
    /// 读回脚本钩子（F-4 联合证据用例）：返回本次读回值，也可在<b>读回窗口内</b>推动状态变化
    /// （例如投递前复查状态的竞态用例）。为 <c>null</c> 时返回 <see cref="Baseline"/>。
    /// </summary>
    public Func<int, Task<double?>>? OnReadDuty { get; set; }

    public Exception? ProbeError { get; set; }

    public Exception? ReadError { get; set; }

    public Exception? WriteError { get; set; }

    public int ProbeCalls { get; private set; }

    public int ReadCalls { get; private set; }

    public IReadOnlyList<(int Channel, double Percent)> Writes
    {
        get
        {
            lock (_gate)
            {
                return _writes.ToList();
            }
        }
    }

    public Task<FanControlInfo> ProbeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ProbeCalls++;

        if (ProbeError is not null)
        {
            throw ProbeError;
        }

        return Task.FromResult(new FanControlInfo(
            IsWritable: Channels.Any(c => c.TachIndex is not null),
            ControlMode: ControlMode,
            MinPercent: 1,
            MaxPercent: 100,
            Channels: Channels));
    }

    public Task<DutyWriteResult> SetDutyAsync(int controlIndex, double percent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            _writes.Add((controlIndex, percent));
        }

        if (WriteError is not null)
        {
            throw WriteError;
        }

        return Task.FromResult(OnWrite is null
            ? new DutyWriteResult(ErrorCode.Ok, percent, percent)
            : OnWrite(controlIndex, percent));
    }

    public Task<double?> ReadDutyAsync(int controlIndex, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ReadCalls++;

        if (ReadError is not null)
        {
            throw ReadError;
        }

        return OnReadDuty is null ? Task.FromResult(Baseline) : OnReadDuty(controlIndex);
    }

    public Task<ErrorCode> SetDefaultAsync(int? controlIndex, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(ErrorCode.Ok);
    }

    public Task<ErrorCode> RestoreAllAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(ErrorCode.Ok);
    }
}

/// <summary>
/// ControlWorker 的整套装配（真实组件 + 假时钟 + 假端口）。
/// </summary>
internal sealed class WorkerHarness : IAsyncDisposable
{
    private readonly object _auditGate = new();
    private readonly List<string> _audit = new();
    private readonly object _handledGate = new();
    private readonly List<(ControlEvent Event, StateChange Change)> _handled = new();

    public WorkerHarness(SafetyPolicy? policy = null, bool maintainCooling = false)
    {
        Policy = policy ?? TestData.FastPolicy();
        Time = new FakeTimeProvider(TestData.At);
        Temps = new CriticalTemperatureMonitor(Policy.CriticalSensors, Policy);
        Failures = new WriteFailureTracker(Policy, Audit);
        // A3：租约视图必须由租约服务自己推进 StateStore，不能等控制事件。
        Leases = new LeaseService(
            LeaseOptions.Default,
            Time,
            audit: null,
            onLeaseChanged: view => Store.UpdateLease(view));

        Worker = new ControlWorker(
            Coordinator,
            Fallback,
            Store,
            Temps,
            Failures,
            Leases,
            Fan,
            Time,
            () => Capability,
            Audit)
        {
            MaintainCooling = maintainCooling,
            AfterHandle = (controlEvent, change) =>
            {
                lock (_handledGate)
                {
                    _handled.Add((controlEvent, change));
                }
            },
        };
    }

    public SafetyPolicy Policy { get; }

    public FakeTimeProvider Time { get; }

    public ControlCoordinator Coordinator { get; } = new();

    public StateStore Store { get; } = new();

    public CriticalTemperatureMonitor Temps { get; }

    public WriteFailureTracker Failures { get; }

    public LeaseService Leases { get; }

    public SpyFanControlProvider Fan { get; } = new();

    public RecordingFallbackExecutor Fallback { get; } = new();

    public ControlWorker Worker { get; }

    public bool Capability { get; set; } = true;

    public int SessionId { get; set; } = 3;

    public IReadOnlyList<string> AuditMessages
    {
        get
        {
            lock (_auditGate)
            {
                return _audit.ToArray();
            }
        }
    }

    public IReadOnlyList<(ControlEvent Event, StateChange Change)> Handled
    {
        get
        {
            lock (_handledGate)
            {
                return _handled.ToArray();
            }
        }
    }

    public Task StartAsync() => Worker.StartAsync(CancellationToken.None);

    public Task<ControlPostResult> PostAsync(ControlEvent e) =>
        Worker.PostAsync(e, CancellationToken.None).AsTask();

    /// <summary>审计收集器（同时接给租约服务与写失败滑窗）。</summary>
    private void Audit(string message)
    {
        lock (_auditGate)
        {
            _audit.Add(message);
        }
    }

    /// <summary>
    /// 等到队列排空。<b>额外挂一个真实时间的兜底取消</b>（10 s）：DrainAsync 的超时由假时钟驱动，
    /// 若循环卡死，假时钟永远不会推进，用例会挂在那里而不是失败——那样一个 bug 会表现为 CI 超时。
    /// </summary>
    public async Task DrainAsync()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Worker.DrainAsync(TimeSpan.FromSeconds(5), guard.Token);
    }

    /// <summary>记录一拍有效温度并推进时钟 1 s（"连续有效"的唯一合法构造方式）。</summary>
    public void TickValid(double celsius = 60.0)
    {
        Time.Advance(TimeSpan.FromSeconds(1));
        Temps.Record(Time.GetUtcNow(), TestData.Frame(Time.GetUtcNow(), celsius));
    }

    /// <summary>记录一拍无效温度并推进 1 s。</summary>
    public void TickInvalid()
    {
        Time.Advance(TimeSpan.FromSeconds(1));
        Temps.Record(Time.GetUtcNow(), TestData.Frame(Time.GetUtcNow(), cpuTemp: null));
    }

    /// <summary>推进到"空闲态再入窗口"已满足（策略里的 <see cref="SafetyPolicy.ReentryValidDuration"/>）。</summary>
    public void MakeTempsReady()
    {
        TickValid();
        for (var i = 0; i < (int)Policy.ReentryValidDuration.TotalSeconds + 1; i++)
        {
            TickValid();
        }
    }

    /// <summary>申请租约 + 满足温度窗口 + 投 EnterManualRequest 并等它处理完。</summary>
    public async Task EnterManualAsync()
    {
        var lease = await Leases.AcquireAsync(SessionId, force: false, userConfirmed: false, CancellationToken.None)
            .ConfigureAwait(false);
        Assert.Equal(ErrorCode.Ok, lease.Code);

        MakeTempsReady();
        var posted = await PostAsync(new EnterManualRequest(UserConfirmed: true, Time.GetUtcNow())).ConfigureAwait(false);
        Assert.Equal(ControlPostResult.Accepted, posted);
        await DrainAsync().ConfigureAwait(false);
        Assert.Equal(ControlState.Manual, Coordinator.State);
    }

    public async ValueTask DisposeAsync()
    {
        await Worker.DisposeAsync().ConfigureAwait(false);
    }
}
