using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Infrastructure.Devices;

namespace AOOSTAR.Adapters.Lhm;

/// <summary>
/// 基于 LibreHardwareMonitor 的传感器源（SDS §4.1、§5.6）。<b>薄壳</b>：
/// 句柄交给 <see cref="ILhmDeviceSession"/>，映射交给 <see cref="SensorMap"/>，这里只做健康度与降级。
/// </summary>
/// <remarks>
/// <para>
/// <b>失败不外抛</b>：LHM 驱动不在（未装 PawnIO、被 HVCI 拒绝、服务账户没有权限）是<b>部署形态</b>，
/// 不是代码缺陷。SDS §6.1 要求此时转只读降级并把 <see cref="ErrorCode.DriverUnavailable"/> 报给上层，
/// 因此 <see cref="InitializeAsync"/> 失败只改 <see cref="Health"/>，不抛异常。
/// 抛异常的只有契约规定的两条：取消 → <see cref="OperationCanceledException"/>；
/// 释放后再调用 → <see cref="ObjectDisposedException"/>。
/// </para>
/// <para>
/// <b>空快照 ≠ 立刻判死</b>：单帧读空可能只是这一秒被回退抢占或 <c>Update()</c> 撞上门预算；
/// 连续 <see cref="EmptyFrameThreshold"/> 帧都空才判 <see cref="ProviderHealth.Unavailable"/>，
/// 之后任何一帧有数据即自动恢复——把瞬时抖动判成驱动丢失会引发无意义的重建循环。
/// </para>
/// </remarks>
public sealed class LhmSensorProvider : ISensorProvider
{
    /// <summary>连续空帧达到此数判 <see cref="ProviderHealth.Unavailable"/>。</summary>
    public const int EmptyFrameThreshold = 3;

    private readonly ILhmDeviceSession _session;
    private readonly SensorMap _map;
    private readonly TimeProvider _time;
    private readonly IGpuThermalSource? _gpuThermals;

    private ProviderHealth _health = ProviderHealth.Unknown;
    private bool _initialized;
    private bool _disposed;
    private int _consecutiveEmptyFrames;

    /// <summary>上次"原生 AV 触发的自动重扫"时刻（<see cref="TimeProvider"/> 的 Ticks）。</summary>
    /// <remarks>
    /// 防抖用：AV 出现后的每一秒采样都会带着信号，不设间隔就会"每秒关/开一次硬件树"——
    /// 关开各要占用门、Open 最长 60 s 预算，等于把采样循环拖死。10 s 间隔让重建机会保留，
    /// 又不会忙成风车（用例 <c>原生故障在防抖窗口内只触发一次重扫</c> 钉住）。
    /// </remarks>
    private long _lastNativeRescanTicks;


    /// <summary>按设备会话创建（测试注入 <see cref="ILhmDeviceSession"/> 的假实现）。</summary>
    public LhmSensorProvider(
        ILhmDeviceSession session,
        TimeProvider? timeProvider = null,
        IGpuThermalSource? gpuThermals = null)
    {
        ArgumentNullException.ThrowIfNull(session);

        _session = session;
        _map = new SensorMap();
        _time = timeProvider ?? TimeProvider.System;

        // 可空是刻意的：WDDM 是一条"有更好、没有也能跑"的增强通道，测试与不支持的系统
        // 都不该被迫构造一个假实现。
        _gpuThermals = gpuThermals;
    }

    /// <summary>
    /// 宿主装配点使用的构造：<b>显式要求调用方在同一处给出门与会话</b>，让「所有 LHM 调用必须经门」
    /// 在装配代码上可见（SDS §4.1）。门由会话持有，本类不重复使用它，也不释放它。
    /// </summary>
    public LhmSensorProvider(
        IDeviceAccessGate gate,
        ILhmDeviceSession session,
        TimeProvider? timeProvider = null,
        IGpuThermalSource? gpuThermals = null)
        : this(session, timeProvider, gpuThermals)
    {
        ArgumentNullException.ThrowIfNull(gate);
    }

    /// <inheritdoc />
    public string ProviderName => "LibreHardwareMonitor";

    /// <inheritdoc />
    public ProviderHealth Health => _disposed ? ProviderHealth.Unknown : _health;

    /// <summary>
    /// 最近一帧被整节点跳过的硬件数（0 = 整棵树都读到了）。
    /// </summary>
    /// <remarks>
    /// <b>为什么在 provider 上再暴露一次</b>：装配层（<c>DeviceStack</c>）与真机诊断只拿得到
    /// <see cref="ISensorProvider"/> 这一层；跳过发生在会话里，但要用得着的地方在更上层。
    /// 会话没实现 <see cref="ILhmCaptureDiagnostics"/>（测试假件、未来的其他实现）时按「没有跳过」处理，
    /// 不抛也不猜。
    /// </remarks>
    public int SkippedHardwareCount => (_session as ILhmCaptureDiagnostics)?.SkippedHardwareCount ?? 0;

    /// <summary>最近一次被跳过的硬件名（全树正常时 <c>null</c>）。</summary>
    public string? LastSkippedHardware => (_session as ILhmCaptureDiagnostics)?.LastSkippedHardware;

    /// <summary>最近一次跳过的原因（异常类型 + 消息，或失败位置）。</summary>
    public string? LastSkipReason => (_session as ILhmCaptureDiagnostics)?.LastSkipReason;

    /// <inheritdoc />
    public async Task InitializeAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        if (_initialized)
        {
            // 端口约定：已初始化时重复调用等价于重建（SDS §4.1）。增量修补在这里没有意义——
            // 句柄一旦失效就整体重建，这是唤醒路径与"初始化被重复调用"共用的唯一正确形态。
            await ReinitializeAsync(ct).ConfigureAwait(false);
            return;
        }

        _initialized = true;
        _consecutiveEmptyFrames = 0;

        await OpenAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SensorReading>> ReadAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        if (!_initialized)
        {
            // 调用顺序错误是代码缺陷（配置期错误），显式炸掉比返回一屏空读数容易定位。
            throw new InvalidOperationException("必须先调用 InitializeAsync。");
        }

        if (!_session.IsOpen)
        {
            // 驱动本就不在：读路径给出空集合而不是异常（只读降级形态，SDS §6.1）。
            return Array.Empty<SensorReading>();
        }

        IReadOnlyList<LhmSensorSnapshot> snapshot;
        try
        {
            snapshot = await _session.SnapshotAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 取消绝不吞掉：吞掉再返回空数组会让宿主以为"采样正常但没数据"（SDS §5.1 软抢占的前提）。
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception)
        {
            snapshot = Array.Empty<LhmSensorSnapshot>();
        }

        // 原生 AV（eGPU 热拔 → nvml.dll 对失效句柄解引用）意味着整棵硬件树的句柄都可能过期：
        // 必须整树重建（RescanAsync 的 Close/Open），旧 NVML 设备句柄只有重开时才重新解析。
        // 不能在会话的门回调里直接调（同线程重入死锁），所以会话只举牌子、在这里取走并触发。
        if (_session.TryConsumeNativeFaultSignal())
        {
            await RescanAfterNativeFaultAsync(ct).ConfigureAwait(false);
        }

        if (snapshot.Count == 0)
        {
            _consecutiveEmptyFrames++;

            if (_consecutiveEmptyFrames >= EmptyFrameThreshold)
            {
                SetHealth(ProviderHealth.Unavailable);
            }
            else
            {
                SetHealth(ProviderHealth.Degraded);
            }

            return Array.Empty<SensorReading>();
        }

        _consecutiveEmptyFrames = 0;

        var readings = _map.Map(snapshot, _time.GetUtcNow(), ReadGpuThermals());
        if (readings.Count == 0)
        {
            // 树在，但没有一条能映射到标准 ID：映射表与固件形态不匹配，属于「能读但没用」。
            SetHealth(ProviderHealth.Degraded);
            return readings;
        }

        SetHealth(readings.Any(r => r.Value is null) ? ProviderHealth.Degraded : ProviderHealth.Healthy);
        return readings;
    }

    /// <summary>取一拍系统层显卡热数据；实现违约（抛异常）也不能影响采样主链路。</summary>
    private IReadOnlyList<GpuThermalSample>? ReadGpuThermals()
    {
        if (_gpuThermals is null)
        {
            return null;
        }

        try
        {
            return _gpuThermals.Read();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 温度是增强项：读不到就不补，主流程照常返回 LHM 的那些读数。
            return null;
        }
    }

    /// <inheritdoc />
    public async Task ReinitializeAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        _initialized = true;
        _consecutiveEmptyFrames = 0;

        try
        {
            await _session.CloseAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // 关闭失败不应阻止重建：句柄可能就是坏的，这正是要重建的理由。
        }

        await OpenAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        _health = ProviderHealth.Unknown;

        try
        {
            _session.Dispose();
        }
        catch (Exception)
        {
            // Dispose 不得抛：此时已无法向任何人报告。
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>打开会话并把结果折叠成健康度（不抛，见类型注释）。</summary>
    private async Task OpenAsync(CancellationToken ct)
    {
        try
        {
            await _session.OpenAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception)
        {
            // 会话自身已经把细节记进 LastError；这里只负责形态。
            SetHealth(ProviderHealth.Unavailable);
            return;
        }

        SetHealth(_session.IsOpen ? ProviderHealth.Healthy : ProviderHealth.Unavailable);
    }

    /// <summary>原生 AV 后的整树重建：带 10 s 防抖（见 <see cref="_lastNativeRescanTicks"/>）。</summary>
    /// <remarks>
    /// 重扫走 <see cref="ILhmDeviceSession.RescanAsync"/>（关 + 开同一次门占用）。
    /// 取时间统一走注入的 <see cref="TimeProvider"/>：GetTimestamp 的单位是 TimestampFrequency
    /// 而不是 10^7/s，直接当 Ticks 用会差 1–3 个数量级——这里用 <c>GetUtcNow().Ticks</c>。
    /// </remarks>
    private async Task RescanAfterNativeFaultAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().Ticks;

        if (Interlocked.Read(ref _lastNativeRescanTicks) != 0
            && now - Interlocked.Read(ref _lastNativeRescanTicks) < TimeSpan.FromSeconds(10).Ticks)
        {
            return;
        }

        Interlocked.Exchange(ref _lastNativeRescanTicks, now);

        try
        {
            await _session.RescanAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception)
        {
            // 重扫失败不抛：ReadAsync 的契约是"读不到就给空帧"，重扫失败留给下一帧的信号重试
            // （防抖过了 10 s 还在 AV，信号会再次置位）。在这里抛出去反而会把一次原生故障
            // 变成"采样循环被打断"，让连续空帧计数一路涨到 Unavailable。
        }
    }

    private void SetHealth(ProviderHealth health) => _health = health;

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
