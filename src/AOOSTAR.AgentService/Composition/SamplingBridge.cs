using AOOSTAR.AgentService.Host;
using AOOSTAR.Application.Control;
using AOOSTAR.Application.Telemetry;
using AOOSTAR.Domain;

namespace AOOSTAR.AgentService.Composition;

/// <summary>采样帧 → 控制事件的桥（<c>TelemetryPump.onFrame</c> 的实现）。</summary>
/// <remarks>
/// <para>
/// <b>为什么必须存在</b>：SDS §3.6 I2 把「关键温度失效 → 必须投 <c>TempInvalidatedEvent</c>」
/// 写成了调用方的<b>强制义务</b>。状态机不会自省：Auto 态下温度坏了它不会自己迁移，
/// Manual 态下也不会自己回退。这条义务的落点就是这里 —— 采样线程发现异常后投事件。
/// </para>
/// <para>
/// <b>回调里不得阻塞</b>：它在采样循环线程上同步执行，一段慢逻辑会直接把 1 s 的采样节拍拖长。
/// 因此 <see cref="Post"/> 只在 <c>Task</c> 未同步完成时才挂一个观察者，绝不等它。
/// </para>
/// <para>
/// <b>为什么连续失败 10 次才重建 provider</b>：SDS §10「采样单次异常 → 记录 + 继续；
/// 连续 10 次 → provider 不健康 → <c>ReinitializeAsync</c>」。阈值不能更小：
/// 一次正常的回退会把采样挤到门外（<c>DeviceBusy</c>），把「这一拍没抢到设备」当成
/// 「句柄坏了」会引发无意义的重建循环，而重建本身有 60 s 的预算。
/// </para>
/// </remarks>
public sealed class SamplingBridge
{
    /// <summary>连续失败多少拍后重建 provider。</summary>
    public const int ReinitializeAfterFailures = 10;

    /// <summary>
    /// 重建前的清理动作（组合根传保留层的 <c>Clear</c>）。
    /// </summary>
    /// <remarks>
    /// 为什么挂在桥上而不是让保留层自己重写 <c>ReinitializeAsync</c>：生产链里
    /// <c>DeviceStack</c> 持的是**原始** provider，装饰器只挂在采样泵上，
    /// 所以装饰器的 <c>ReinitializeAsync</c> 永远不会被调用（370 真机确诊）。
    /// 重建意味着"设备状态不可信"，此时保留 30 分钟前的读数就是在撒谎。
    /// </remarks>
    private readonly Action? _beforeReinitialize;
    private readonly Func<bool>? _fanActive;

    /// <summary>
    /// 两次重建之间的最小间隔。
    /// </summary>
    /// <remarks>
    /// <b>为什么需要它</b>：<c>ConsecutiveFailures</c> 只在「读到非空帧」时归零，所以一旦越过 10，
    /// 之后每一拍都会满足条件 —— 没有间隔限制就会变成「每拍重建一次」，而重建本身要
    /// <c>Computer.Open()</c>（目标机实测 9805 ms）。那不是「自愈」，是把服务钉在重建循环里。
    /// 60 s 的依据：一次真正的驱动丢失（PawnIO 被 HVCI 拒绝、驱动崩溃）不会在 60 s 内自愈，
    /// 而 60 s 一次的重建对 CPU 与设备门的影响可以忽略。
    /// </remarks>
    public static readonly TimeSpan ReinitializeInterval = TimeSpan.FromSeconds(60);

    private readonly IControlLoop _control;
    private readonly ILiveFactsSink _facts;
    private readonly Action<IReadOnlyList<SensorReading>> _updateGpuAdapters;
    private readonly IDeviceStack _devices;
    private readonly IHostDiagnostics _diagnostics;
    private readonly IAuditSink _audit;
    private readonly TimeProvider _time;

    private int _reinitializing;
    private string? _lastInvalidSignature;
    private DateTimeOffset? _lastReinitializeAt;
    private Task? _reinitializationForTest;

    /// <summary>测试同步点：最近一次后台重建任务；生产代码不等待它。</summary>
    internal Task? ReinitializationForTest => Volatile.Read(ref _reinitializationForTest);

    /// <summary>创建桥。</summary>
    /// <param name="control">控制事件入口。</param>
    /// <param name="facts">只读事实汇集（最新帧）。</param>
    /// <param name="updateGpuAdapters">
    /// 按帧推进 GPU 适配器列表的动作（生产 = <see cref="LiveFacts.UpdateGpuAdapters"/>）。
    /// <b>为什么是显式参数而不是 <see cref="ILiveFactsSink"/> 上的方法</b>：宿主契约
    /// （<c>HostParts.cs</c>）本轮不为 GPU 列表开新成员，而「漏接线就静默空列表」是本项目最怕的失败形态——
    /// 必填参数让编译器替装配点把关，测试也能传一个捕获动作来断言「每帧恰好推进一次」。
    /// 也不能放进 <c>RequestDispatcher</c>：那是每连接新建 + 请求驱动，同一帧被两个客户端读两次
    /// 会算两个「缺席」。
    /// </param>
    public SamplingBridge(
        IControlLoop control,
        ILiveFactsSink facts,
        Action<IReadOnlyList<SensorReading>> updateGpuAdapters,
        IDeviceStack devices,
        IHostDiagnostics diagnostics,
        IAuditSink audit,
        TimeProvider time,
        Action? beforeReinitialize = null,
        Func<bool>? fanActive = null)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(updateGpuAdapters);
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(time);

        _control = control;
        _facts = facts;
        _updateGpuAdapters = updateGpuAdapters;
        _beforeReinitialize = beforeReinitialize;
        _fanActive = fanActive;
        _devices = devices;
        _diagnostics = diagnostics;
        _audit = audit;
        _time = time;
    }

    /// <summary>采样泵每拍回调（<b>不得阻塞</b>）。</summary>
    public void OnFrame(TelemetryFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        _facts.UpdateReadings(frame.Readings);

        // GPU 列表按帧推进：与 UpdateReadings 同一帧、同一线程，两者不会看到「读数新、卡片旧」的拼盘。
        _updateGpuAdapters(frame.Readings);

        PublishTemperatureState(frame);

        if (frame.ConsecutiveFailures >= ReinitializeAfterFailures)
        {
            TryReinitializeAsync(frame);
        }
    }

    /// <summary>关键温度失效 → <c>TempInvalidatedEvent</c>，<b>只在「失效集合发生变化的那一拍」投递</b>。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不是每拍都投</b>：SDS §3.6 的矩阵里，Auto 态收到 <c>TempInvalidated</c>
    /// 会置 <c>RequiresAudit = true</c>，<c>ControlWorker</c> 因此每拍写一条审计。
    /// 采样是 1 Hz —— 一台「关键温度读不到」的机器（例如未安装 capability.json、
    /// 或传感器真的坏了）会以 <b>每秒一条</b>的速度往哈希链里灌记录，一天 8.6 万条。
    /// 那会让审计链从「谁在什么时候改了什么」退化成「温度坏了多久」的心跳。
    /// </para>
    /// <para>
    /// <b>边沿投递不削弱安全义务</b>：状态机是纯决策、无自省，它需要的是「失效这件事发生了变化」；
    /// 持续的失效事实由 <c>CriticalTemperatureMonitor.IsSatisfied</c> 在每次 <c>Handle</c> 前提供
    /// （那是 <c>ControlWorker</c> 组装 <c>ControlContext</c> 的唯一来源），不依赖事件重复投递。
    /// 从「失效」回到「有效」不需要事件：解锁要用户显式 <c>UnlockRequest</c> + 30 s 窗口。
    /// </para>
    /// </remarks>
    private void PublishTemperatureState(TelemetryFrame frame)
    {
        var signature = frame.AnyCriticalInvalid ? string.Join('|', frame.InvalidCritical) : null;
        if (string.Equals(signature, _lastInvalidSignature, StringComparison.Ordinal))
        {
            return;
        }

        _lastInvalidSignature = signature;

        if (signature is null)
        {
            // 恢复有效：投一次 SuspendResume 是错的（它会让 Manual 回退），
            // 因此这里只留审计，让「什么时候恢复的」可追溯。
            _audit.TryAppend(_time.GetUtcNow(), "sampling", "critical-temps-recovered", ErrorCode.Ok);
            return;
        }

        foreach (var id in frame.InvalidCritical)
        {
            var reading = frame.Readings.FirstOrDefault(r => r.Id == id);
            var detail = reading is null ? "missing" :
                $"state={reading.State}:error={reading.Error}:has-value={reading.Value.HasValue}:age-ms={(long)(frame.At - reading.Timestamp).TotalMilliseconds}";
            _audit.TryAppend(_time.GetUtcNow(), "sampling",
                $"critical-temps-invalid:id={id}:{detail}:provider={frame.DegradedReason ?? "ok"}:failures={frame.ConsecutiveFailures}",
                reading?.Error ?? ErrorCode.ControlUnavailable);
        }
        Post(new TempInvalidatedEvent(frame.InvalidCritical, frame.At));
    }

    private void TryReinitializeAsync(TelemetryFrame frame)
    {
        // Reopening LHM closes its fan controls and loses the active PWM session.
        if (_fanActive?.Invoke() == true) return;
        var now = _time.GetUtcNow();
        if (_lastReinitializeAt is { } last && now - last < ReinitializeInterval)
        {
            return;
        }

        if (Interlocked.Exchange(ref _reinitializing, 1) != 0)
        {
            return;
        }

        _lastReinitializeAt = now;
        _diagnostics.Warn("sampling-unhealthy:consecutive=" + frame.ConsecutiveFailures);
        _audit.TryAppend(
            _time.GetUtcNow(),
            "sampling",
            "reinitialize:consecutive=" + frame.ConsecutiveFailures,
            ErrorCode.DriverUnavailable);

        // 不能 await：这是采样线程。重建本身有 60 s 预算，等它会把采样彻底卡死。
        var reinitialization = ReinitializeAsync(frame.At);
        Volatile.Write(ref _reinitializationForTest, reinitialization);
        _ = reinitialization;
    }

    private async Task ReinitializeAsync(DateTimeOffset at)
    {
        try
        {
            // 先清保留层缓存：重建说明设备状态已不可信，继续补旧值等于伪造读数。
            _beforeReinitialize?.Invoke();
            await _devices.ReinitializeAsync(CancellationToken.None).ConfigureAwait(false);

            // 重建后设备基线作废（SDS §3.3 规则 3）：状态机停在 Auto，下一次进 Manual 会重新
            // ReadDutyAsync 建基线；这里投一个 SuspendResumeEvent 只为了让「需要重建」这件事
            // 落进状态机的记录（Auto 下矩阵行为是「不变 + 原因注明需重建 provider」）。
            if (_fanActive?.Invoke() != true) Post(new SuspendResumeEvent(at));
            _diagnostics.Info("sampling-reinitialized");
        }
        catch (OperationCanceledException)
        {
            // DeviceStack 关闭/释放会取消这条后台重建。停机取消不是新的采样故障，
            // 尤其不能在 service-stop 审计尾后再追加一条 reinitialize-failed。
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：重建失败只能等下一条失败帧再重试（阈值仍然是 10 拍之后）。
            // 这里吞掉异常是为了保住采样线程；事实已经写进审计与诊断。
            _audit.TryAppend(_time.GetUtcNow(), "sampling", "reinitialize-failed:" + ex.GetType().Name, ErrorCode.Internal);
            _diagnostics.Error("sampling-reinitialize-failed:" + ex.GetType().Name, ErrorCode.Internal);
        }
        finally
        {
            Volatile.Write(ref _reinitializing, 0);
        }
    }

    private void Post(ControlEvent controlEvent)
    {
        var pending = _control.PostAsync(controlEvent, CancellationToken.None);
        if (pending.IsCompletedSuccessfully)
        {
            var result = pending.Result;
            if (result != ControlPostResult.Accepted)
            {
                _diagnostics.Warn("sample-event-post:" + result + ":" + controlEvent.GetType().Name);
            }

            return;
        }

        Observe(pending, controlEvent);
    }

    private async void Observe(ValueTask<ControlPostResult> pending, ControlEvent controlEvent)
    {
        try
        {
            var result = await pending.ConfigureAwait(false);
            if (result != ControlPostResult.Accepted)
            {
                _diagnostics.Warn("sample-event-post:" + result + ":" + controlEvent.GetType().Name);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：投递失败（控制循环已停止）在停机路径上是正常的，不能让它变成
            // async void 里的未观测异常 —— 那会直接终止进程。
            _diagnostics.Warn("sample-event-post-fault:" + ex.GetType().Name);
        }
    }
}
