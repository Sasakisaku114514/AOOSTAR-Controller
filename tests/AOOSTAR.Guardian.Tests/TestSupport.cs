using System.ServiceProcess;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Guardian;
using AOOSTAR.Infrastructure.Audit;
using AOOSTAR.Infrastructure.Devices;
using AOOSTAR.Infrastructure.Heartbeat;

namespace AOOSTAR.Guardian.Tests;

/// <summary>
/// 用例专用临时目录（与 Infrastructure.Tests 同约定）：
/// 审计日志等磁盘产物落在这里，不碰 %ProgramData%、不碰 HKLM。
/// </summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "aoostar-guardian-tests",
            Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(Path);
    }

    /// <summary>目录绝对路径。</summary>
    public string Path { get; }

    /// <summary>读出 guardian 链全部日志行（按文件名字序）。</summary>
    public IReadOnlyList<string> ReadGuardianLogLines()
    {
        if (!Directory.Exists(Path))
        {
            return Array.Empty<string>();
        }

        return Directory.GetFiles(Path, "guardian-*.log")
            .OrderBy(static f => f, StringComparer.Ordinal)
            .SelectMany(File.ReadAllLines)
            .Where(static line => !string.IsNullOrWhiteSpace(line))
            .ToArray();
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // 清理失败不影响断言结果（临时目录由 OS 兜底清理）。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Guardian 测试的公共支持：心跳写盘、审计链、假件。</summary>
internal static class GuardianTestSupport
{
    /// <summary>测试基准时刻（任取的固定 UTC 时刻，假时钟从这里推进）。</summary>
    public static readonly DateTimeOffset BaseTime = new(2026, 10, 30, 0, 0, 0, TimeSpan.Zero);

    /// <summary>把一份心跳快照写到磁盘（16 字节布局，SDS §7）。</summary>
    public static void WriteHeartbeat(string path, DateTimeOffset timestamp, uint seq)
    {
        Span<byte> buffer = stackalloc byte[HeartbeatFile.Size];
        HeartbeatFile.Encode(timestamp.ToUnixTimeMilliseconds(), seq, buffer);
        File.WriteAllBytes(path, buffer.ToArray());
    }

    /// <summary>建一条落临时目录的 guardian 审计链（头存储用内存实现，不碰 HKLM）。</summary>
    public static GuardianAuditSink CreateAuditSink(TempDirectory directory) =>
        new(new AuditWriter("guardian", directory.Path, new InMemoryAuditHeadStore()));

    /// <summary>日志里是否出现过指定 op（审计链按 JSON 行存储，op 字段串行在固定位置）。</summary>
    public static bool HasOp(TempDirectory directory, string op) =>
        directory.ReadGuardianLogLines().Any(line => line.Contains("\"op\":\"" + op + "\"", StringComparison.Ordinal));
}

/// <summary>
/// 在<b>专用线程</b>上持有命名互斥体直至释放（测试用来占住 <see cref="DeviceAccessMutex"/> 的目标锁）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不能在测试方法里直接 WaitOne/ReleaseMutex</b>：Windows 互斥体属主是<b>线程</b>，
/// 而测试方法是 async 的——<c>await</c> 之后的续体可能落在另一个线程池线程上，
/// <c>ReleaseMutex</c> 会报「非属主线程」。<see cref="FallbackExecutor"/> 自己也正因同一约束
/// 才把整条回退管线钉在专用线程上（生产代码与测试代码必须遵守同一条内核规则）。
/// </para>
/// </remarks>
internal sealed class MutexHoldScope : IDisposable
{
    private const int WaitMilliseconds = 10_000;

    private readonly Thread _holder;
    private readonly ManualResetEventSlim _acquired = new(false);
    private readonly ManualResetEventSlim _release = new(false);

    public MutexHoldScope(string name)
    {
        _holder = new Thread(() =>
        {
            using var mutex = new Mutex(initiallyOwned: false, name, out _);
            Assert.True(mutex.WaitOne(WaitMilliseconds), "持锁线程未能在等待上限内拿到互斥体。");
            _acquired.Set();
            _release.Wait(WaitMilliseconds);

            try
            {
                mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // 理论不可达（同线程配对）；留空避免清理路径反噬测试结果。
            }
        })
        {
            IsBackground = true,
            Name = "AOOSTAR.Guardian.Tests.MutexHold",
        };

        _holder.Start();
        Assert.True(_acquired.Wait(WaitMilliseconds), "持锁线程未能在等待上限内确认持锁。");
    }

    public void Dispose()
    {
        _release.Set();
        _holder.Join(WaitMilliseconds);
        _acquired.Dispose();
        _release.Dispose();
    }
}

/// <summary>能力门控假件：Supported 与 detail 由用例控制。</summary>
internal sealed class FakeCapabilityGate : IFallbackCapabilityGate
{
    public int EvaluationCount;

    public bool Supported { get; set; } = true;

    public string Detail { get; set; } = "fake-gate";

    public FallbackCapabilityDecision Evaluate()
    {
        EvaluationCount++;
        return new FallbackCapabilityDecision(Supported, Detail);
    }
}

/// <summary>风扇控制假 provider：SetDefault 与读回模式由用例控制。</summary>
internal sealed class FakeFanProvider : IFanControlProvider
{
    /// <summary>SetDefault 的行为；null = 直接返回 <see cref="SetDefaultCode"/>。</summary>
    public Func<int?, CancellationToken, Task<ErrorCode>>? OnSetDefault { get; set; }

    /// <summary>
    /// 交还固件时直接抛异常（模拟硬件写不进去），与"返回非 Ok"是不同的失败形态。
    /// </summary>
    /// <remarks>
    /// 之前只有 <see cref="SetDefaultCode"/> / <see cref="OnSetDefault"/>：前者只能模拟"返回失败码"，
    /// 后者要写一段 lambda。真实适配器在硬件异常时是<b>抛</b>出来的，执行器必须把它收敛成
    /// <see cref="FallbackOutcome.Failed"/> 而不是让异常穿透（那样回退线程会带着未释放的锁死掉）。
    /// </remarks>
    public Exception? SetDefaultFailure { get; set; }

    public ErrorCode SetDefaultCode { get; set; } = ErrorCode.Ok;

    public string ControlMode { get; set; } = FanControlModes.Default;

    public Task<FanControlInfo> ProbeAsync(CancellationToken ct) => Task.FromResult(new FanControlInfo(
        IsWritable: false,
        ControlMode: ControlMode,
        MinPercent: 1,
        MaxPercent: 100,
        Channels: Array.Empty<FanChannel>()));

    public Task<DutyWriteResult> SetDutyAsync(int controlIndex, double percent, CancellationToken ct) =>
        throw new NotSupportedException("回退路径不写占空比。");

    public Task<double?> ReadDutyAsync(int controlIndex, CancellationToken ct) =>
        throw new NotSupportedException("回退路径不读单通道。");

    public Task<ErrorCode> SetDefaultAsync(int? controlIndex, CancellationToken ct)
    {
        if (SetDefaultFailure is not null)
        {
            throw SetDefaultFailure;
        }

        return OnSetDefault?.Invoke(controlIndex, ct) ?? Task.FromResult(SetDefaultCode);
    }

    public Task<ErrorCode> RestoreAllAsync(CancellationToken ct) => SetDefaultAsync(null, ct);
}

/// <summary>回退设备栈假件：记录 Open/Dispose 次数，Open 行为可注入。</summary>
internal sealed class FakeDeviceStack : IFallbackDeviceStack
{
    public int OpenCount;
    public int DisposeCount;

    /// <summary>Open 行为；null = 立即完成。</summary>
    public Func<CancellationToken, Task>? OnOpen { get; set; }

    public FakeFanProvider Provider { get; } = new();

    IFanControlProvider IFallbackDeviceStack.Provider => Provider;

    public async Task OpenAsync(CancellationToken ct)
    {
        OpenCount++;
        if (OnOpen is not null)
        {
            await OnOpen(ct).ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync()
    {
        DisposeCount++;
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// 必抛假回退（M5 批次 2 独立审核修订 A 的回归接缝）：
/// <see cref="FallbackExecutor.ExecuteAsync"/> 是 virtual，测试子类覆写为直接抛——
/// 钉死「回退执行器的意外异常不得让状态机卡死在 Recovering」。
/// </summary>
internal sealed class ThrowingFallbackExecutor : FallbackExecutor
{
    public ThrowingFallbackExecutor(DeviceAccessMutex deviceLock)
        : base(deviceLock, new FakeCapabilityGate(), static () => new FakeDeviceStack())
    {
    }

    public override Task<FallbackResult> ExecuteAsync(CancellationToken ct) =>
        throw new InvalidOperationException("fake-fallback-fault");
}

/// <summary>
/// 服务状态查询假件：<b>默认 <c>Stopped = false</c></b>。
/// </summary>
/// <remarks>
/// 默认值刻意是"不在 Stopped"：引入 adopt 之前的所有用例都假设"Guardian 不会主动拉起"，
/// 默认 true 会让它们在第一拍就多出一次 <c>Start</c>，把断言里的 AttemptCount 全部改写成 2。
/// 需要 adopt 的用例显式把 <see cref="Stopped"/> 置 true。
/// </remarks>
internal sealed class FakeStatusQuery : IServiceStatusQuery
{
    /// <summary>用例可翻转：true = SCM 报"停着"。</summary>
    public bool Stopped { get; set; }

    /// <summary>非 null 时由状态查询直接返回（独立于 Stopped 的 adopt 判据）。</summary>
    public ServiceControllerStatus? Status { get; set; }

    /// <summary>被查询次数（验证三次上限后的停手）。</summary>
    public int QueryCount { get; private set; }

    public bool IsStopped(string serviceName)
    {
        QueryCount++;
        return Stopped;
    }

    public ServiceControllerStatus? GetStatus(string serviceName)
    {
        QueryCount++;
        return Status ?? (Stopped ? ServiceControllerStatus.Stopped : null);
    }
}

/// <summary>SCM 启动尝试假件：结果与调用记录由用例控制。</summary>
internal sealed class FakeStartAttempt : IServiceStartAttempt
{
    public int AttemptCount;

    public ServiceStartResult Result { get; set; } =
        new(ServiceStartStatus.Accepted, "fake-accepted");

    /// <summary>在返回结果前改变 SCM 状态，确定性模拟 IsStopped → Start 之间的已有启动竞态。</summary>
    public Action? OnAttempt { get; set; }

    /// <summary>非 null 时抛出（验证 ServiceRestarter 的异常收敛）。</summary>
    public Exception? Thrown { get; set; }

    public ServiceStartResult TryStart(string serviceName)
    {
        AttemptCount++;
        OnAttempt?.Invoke();
        if (Thrown is not null)
        {
            throw Thrown;
        }

        return Result;
    }
}
