using AOOSTAR.AgentService.Host;
using AOOSTAR.Adapters.Lhm;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Infrastructure.Devices;

namespace AOOSTAR.AgentService.Composition;

/// <summary>
/// 驱动可用性探测的生产实现：<b>能不能打开设备</b>就是唯一判据。
/// </summary>
/// <remarks>
/// <para>
/// SDS §6.1 的「探测 PawnIO 状态」在实现上等价于「<c>LhmDeviceSession.OpenAsync</c> 是否成功」：
/// 未安装 PawnIO / 被 HVCI 拒绝 / 打开超预算，三种情形在会话里都已经折叠成
/// <c>IsOpen=false</c> + <c>LastError</c>。再单独去校验 PawnIO 的发布者/版本/哈希是
/// <b>另一件事</b>（SDS §8「驱动」那一行），M4-C 不做，见报告里的缺口项。
/// </para>
/// <para>
/// <c>Computer.Open()</c> 实测 9805 ms，所以这一步必须容忍十秒级耗时；这也正是
/// <see cref="HostStateMachine.StartPendingWaitHint"/> 取 30 s 的依据。
/// </para>
/// </remarks>
public sealed class LhmDriverProbe : IDriverProbe
{
    private readonly ILhmDeviceSession _session;

    /// <summary>按设备会话创建。</summary>
    public LhmDriverProbe(ILhmDeviceSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
    }

    /// <inheritdoc />
    public async Task<DriverProbeResult> ProbeAsync(CancellationToken ct)
    {
        try
        {
            await _session.OpenAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：会话契约是「打开失败不抛」（只记 LastError）。真抛了（例如门被释放）
            // 对调用方而言与「打不开」是同一件事：只读降级。异常类型进 Detail 便于定位。
            return DriverProbeResult.Unavailable("open-fault:" + ex.GetType().Name);
        }

        return _session.IsOpen
            ? DriverProbeResult.Available("lhm-open")
            : DriverProbeResult.Unavailable(_session.LastError ?? "open-failed");
    }
}

/// <summary>
/// 设备栈的生产实现：把 LHM 会话、传感器 provider 与风扇 provider 的生命周期收成一处。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么 <see cref="OpenAsync"/> 调的是 <c>ILhmSensorProvider.InitializeAsync</c></b>：
/// 它会打开 LHM 会话并设置健康度（M3 的契约），而驱动探测已经提前打开过一次（幂等）。
/// 两处都调 <c>OpenAsync</c> 不是冗余 —— 前者回答「能不能用」，后者回答「provider 就绪了吗」。
/// </para>
/// <para>
/// <b>回退的读回判据</b>：<c>SetDefault</c> 之后只有 <see cref="FanControlModes.Default"/>
/// 才算「已交还固件」。<see cref="FanControlModes.Unknown"/> 与未来新增模式一律验证失败：
/// 「没有判定出来」不等于「已交还固件」，安全校验不能通过猜来放行。
/// </para>
/// </remarks>
public sealed class DeviceStack : IDeviceStack
{
    /// <summary>
    /// 同一硬件的跳过告警最小间隔（M9.1 A4）。
    /// </summary>
    /// <remarks>
    /// <b>为什么要限频</b>：采样是 1 Hz，一个坏掉的 SuperIO 会<b>每秒</b>产生一条同样的告警，
    /// 一天 8.6 万条——那会把主机日志里真正的异常淹掉。60 s 的依据与
    /// <c>SamplingBridge.ReinitializeInterval</c> 同一口径：一次真正的硬件失联不会在 60 s 内
    /// 自愈，而 60 s 一条对日志量与定位能力都足够。
    /// </remarks>
    private static readonly TimeSpan CaptureSkipWarnInterval = TimeSpan.FromSeconds(60);

    private readonly ILhmDeviceSession _session;
    private readonly LhmSensorProvider _sensor;
    private readonly IFanControlProvider _fan;
    private readonly DeviceAccessGate _gate;
    private readonly IHostDiagnostics _diagnostics;
    private readonly TimeProvider _time;

    /// <summary>provider 重建与关闭/释放串行，且关闭会取消重建（包括 SamplingBridge 传入 None 的那一条）。</summary>
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly CancellationTokenSource _stopCts = new();
    private int _closing;

    /// <summary>每个硬件最近一次告警的时间（只在采样线程上访问）。</summary>
    private readonly Dictionary<string, DateTimeOffset> _skipWarnAt = new(StringComparer.Ordinal);

    private bool _disposed;

    /// <summary>按已构造好的组件创建（组合根负责接线，本类不 new 任何 LHM 类型）。</summary>
    /// <param name="session">LHM 会话（打开/关闭句柄）。</param>
    /// <param name="sensor">传感器 provider（初始化与采样）。</param>
    /// <param name="fan">风扇 provider（回退与读回）。</param>
    /// <param name="gate">设备访问门（本类持有并负责释放）。</param>
    /// <param name="diagnostics">诊断。</param>
    /// <param name="time">时钟（限频判据；单测可注入，<c>null</c> = 系统时钟）。</param>
    public DeviceStack(
        ILhmDeviceSession session,
        LhmSensorProvider sensor,
        IFanControlProvider fan,
        DeviceAccessGate gate,
        IHostDiagnostics diagnostics,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sensor);
        ArgumentNullException.ThrowIfNull(fan);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(diagnostics);

        _session = session;
        _sensor = sensor;
        _fan = fan;
        _gate = gate;
        _diagnostics = diagnostics;
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public bool IsOpen => _session.IsOpen;

    /// <inheritdoc />
    public async Task OpenAsync(CancellationToken ct)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopCts.Token);
        await _lifecycleGate.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        try
        {
            await _sensor.InitializeAsync(linkedCts.Token).ConfigureAwait(false);

            if (!_session.IsOpen)
            {
                // driver-probe 刚说过「可用」，这里却打不开：把事实说清楚，然后照常继续 ——
                // 采样会返回空帧，能力与会话状态由 UI 显示为「驱动不可用」。
                // 直接抛会把「驱动中途失效」升级成「服务启动失败」，而前者是可以只读服务下去的。
                _diagnostics.Warn("device-open-failed:" + (_session.LastError ?? "unknown"));
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SensorReading>> SampleOnceAsync(CancellationToken ct)
    {
        var readings = await _sensor.ReadAsync(ct).ConfigureAwait(false);

        // A4 留痕的消费点：采样成功但<b>有硬件整块被跳过</b>时必须留一条痕迹，
        // 否则「部分读数凭空消失」在日志里永远找不到原因（成功帧本身不写任何东西）。
        ReportCaptureSkips();
        return readings;
    }

    /// <summary>
    /// 把本帧「有硬件被跳过」写成一条限频诊断（同一硬件 60 s 内最多一条）。
    /// </summary>
    /// <remarks>
    /// <b>为什么读 provider 而不是会话</b>：装配层只拿得到 <see cref="LhmSensorProvider"/>；
    /// 它已经把会话的留痕透出来（会话没实现诊断接口时按「没跳过」处理，不抛也不猜）。
    /// </remarks>
    private void ReportCaptureSkips()
    {
        if (_sensor.SkippedHardwareCount <= 0)
        {
            return;
        }

        // 硬件名未知（整帧失败/元数据不可读）时用一个固定键，避免每个未知都各发一条。
        var hardware = _sensor.LastSkippedHardware ?? "<unknown>";
        var now = _time.GetUtcNow();
        if (_skipWarnAt.TryGetValue(hardware, out var last) && now - last < CaptureSkipWarnInterval)
        {
            return;
        }

        _skipWarnAt[hardware] = now;
        _diagnostics.Warn("lhm-capture-skip:" + hardware + ":" + (_sensor.LastSkipReason ?? "unknown"));
    }

    /// <inheritdoc />
    public async Task<FallbackOutcome> RestoreToFirmwareAsync(CancellationToken ct)
    {
        ErrorCode code;
        try
        {
            code = await _fan.RestoreAllAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：适配器已经把可预期的失败映射成错误码；能抛到这里的只剩设备门/句柄类异常。
            // 对调用方而言这与「没写成」等价，但必须留类型名（否则「回退失败」永远查不到原因）。
            _diagnostics.Error("restore-exception:" + ex.GetType().Name, ErrorCode.ControlUnavailable);
            return new FallbackOutcome(Written: false, Verified: false, ReadbackPercent: null, ErrorCode.ControlUnavailable);
        }

        if (code != ErrorCode.Ok)
        {
            return new FallbackOutcome(Written: false, Verified: false, ReadbackPercent: null, code);
        }

        FanControlInfo info;
        try
        {
            info = await _fan.ProbeAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not ObjectDisposedException and not OutOfMemoryException)
        {
            // 收敛理由：写已经成功、读回失败 —— 按 fail-closed 判「已验证不成立」
            // （M4-A 裁决 1：Written=true, Verified=false 比没写更危险）。
            _diagnostics.Error("restore-probe-failed:" + ex.GetType().Name, ErrorCode.WriteVerifyFailed);
            return new FallbackOutcome(Written: true, Verified: false, ReadbackPercent: null, ErrorCode.WriteVerifyFailed);
        }

        var verified = string.Equals(info.ControlMode, FanControlModes.Default, StringComparison.Ordinal);
        var readback = await ReadFirstReadbackAsync(info, ct).ConfigureAwait(false);

        return new FallbackOutcome(
            Written: true,
            Verified: verified,
            ReadbackPercent: readback,
            Error: verified ? ErrorCode.Ok : ErrorCode.ReadbackMismatch);
    }

    /// <inheritdoc />
    public async Task ReinitializeAsync(CancellationToken ct)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopCts.Token);
        await _lifecycleGate.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _closing) != 0)
            {
                throw new OperationCanceledException(linkedCts.Token);
            }

            await _sensor.ReinitializeAsync(linkedCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task CloseAsync(CancellationToken ct)
    {
        // 先关门再取消：已经排在门后的重建不会趁 Close 等门时重新开始。
        Interlocked.Exchange(ref _closing, 1);
        TryCancelStop();
        // 关门必须先证明重建已经收敛；调用方令牌只能约束 Close 本身，不能遗弃仍在飞的重建。
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _session.CloseAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Interlocked.Exchange(ref _closing, 1);
        TryCancelStop();

        // 与 Close 同一门：必须等所有 provider 重建真正退出，才能释放会话与设备访问门。
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // LhmSensorProvider.Dispose 会释放会话（句柄），它自己不再抛。
            await _sensor.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            // 门是专用线程 + 跨进程互斥体：必须释放，否则下一次启动会抢不到 Global 锁。
            _gate.Dispose();
            _lifecycleGate.Dispose();
            _stopCts.Dispose();
        }
    }

    private void TryCancelStop()
    {
        try
        {
            _stopCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (AggregateException)
        {
            // 取消回调失败不改变取消态；Close/Dispose 仍会等待门上的重建收敛。
        }
    }

    /// <summary>读回第一路可写通道的占空比（仅供诊断/审计，不参与判定）。</summary>
    private async Task<double?> ReadFirstReadbackAsync(FanControlInfo info, CancellationToken ct)
    {
        foreach (var channel in info.Channels)
        {
            if (channel.TachIndex is null)
            {
                continue;
            }

            try
            {
                return await _fan.ReadDutyAsync(channel.ControlIndex, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // 收敛理由：读回值只是诊断信息（判定已经由 ControlMode 完成），
                // 读不到时返回 null 即可，不影响 Written/Verified。
                _diagnostics.Warn("restore-readback-failed:" + ex.GetType().Name);
                return null;
            }
        }

        return null;
    }
}

/// <summary>
/// 回退执行器（<see cref="IFallbackExecutor"/>）：把状态机的「需要回退」变成一次真实写入 + 读回。
/// </summary>
/// <remarks>
/// <b>为什么它只是薄薄一层</b>：回退的判定（<c>Written &amp;&amp; Verified</c>）与副作用都在
/// <see cref="IDeviceStack"/> 里，<c>ControlWorker</c> 负责「成功不投事件、失败投
/// <c>FallbackFailedEvent</c>」。这里只补两件宿主才有的东西：审计与诊断。
/// 把判定再写一遍会让「到底谁在判回退成功」出现两个可能不一致的答案。
/// </remarks>
public sealed class DeviceFallbackExecutor : IFallbackExecutor
{
    private readonly IDeviceStack _devices;
    private readonly IAuditSink _audit;
    private readonly IHostDiagnostics _diagnostics;
    private readonly TimeProvider _time;

    /// <summary>按设备栈创建。</summary>
    public DeviceFallbackExecutor(
        IDeviceStack devices,
        IAuditSink audit,
        IHostDiagnostics diagnostics,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(time);

        _devices = devices;
        _audit = audit;
        _diagnostics = diagnostics;
        _time = time;
    }

    /// <inheritdoc />
    public async Task<FallbackOutcome> SetFirmwareDefaultAsync(
        IReadOnlyList<SensorId> critical,
        CancellationToken ct)
    {
        var outcome = await _devices.RestoreToFirmwareAsync(ct).ConfigureAwait(false);

        var verified = outcome.Written && outcome.Verified;
        _audit.TryAppend(
            _time.GetUtcNow(),
            "fallback",
            "critical=" + (critical?.Count ?? 0) +
            ":written=" + outcome.Written +
            ":verified=" + outcome.Verified +
            ":code=" + outcome.Error,
            verified ? ErrorCode.Ok : outcome.Error);

        if (!verified)
        {
            _diagnostics.Error(
                "fallback-unverified:written=" + outcome.Written + ":code=" + outcome.Error,
                outcome.Error);
        }

        return outcome;
    }
}
