using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Adapters.Mock;

/// <summary>
/// 按脚本产出读数的传感器源，供 UI 开发、单测与故障注入使用（SDS §5.6）。
/// </summary>
/// <remarks>
/// <para>
/// <b>它存在的理由是复刻目标机形态，不是「随机造点数据」</b>：
/// 默认实例给出的 8 个传感器、缺失/坏值/驱动丢失三种故障，都是从 G-FLIP 实测里抠出来的形状。
/// 契约测试跑在它上面，等于先把「真实适配器必须满足的形状」写死。
/// </para>
/// <para>
/// <b>适配器义务在这里也要守</b>：<c>NaN</c> 在边界收敛为 <c>null</c>（<see cref="NormalizeNaN"/>
/// 默认开），因为 NaN 一旦流过曲线计算就会直达硬件（SDS §3.3 规则 4）。关掉它只为测试上游状态机的
/// NaN 分支时使用，生产适配器不允许有这条路径。
/// </para>
/// <para>
/// <b>ID 集合恒定</b>：驱动丢失、坏值、能力不支持都只改变每条的 <c>State</c>/<c>Value</c>，
/// 不改变集合本身——UI 的卡片集合不能随读数抖动（SDS §4.1）。
/// </para>
/// </remarks>
public sealed class MockSensorProvider : ISensorProvider
{
    /// <summary>默认能力项：CPU 封装温度（首发唯一关键传感器）。</summary>
    public const string CpuPackageTemperatureId = "cpu.temperature.package";

    private readonly List<MockSensor> _sensors;
    private readonly TimeProvider _time;

    private bool _initialized;
    private bool _disposed;
    private bool _driverLost;
    private bool _lastFrameHadGap;

    /// <summary>默认实例 = G-FLIP 目标机实测形态（见 <see cref="TargetMachine"/>）。</summary>
    public MockSensorProvider()
        : this(TargetMachine())
    {
    }

    /// <summary>按给定传感器集合创建。</summary>
    /// <param name="sensors">传感器集合；不允许为空集合（空集合无法验证「读数非空」契约）。</param>
    /// <param name="timeProvider">时钟，默认系统时钟；测试可注入固定时钟以获得确定的时间戳。</param>
    public MockSensorProvider(IEnumerable<MockSensor> sensors, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(sensors);
        _sensors = sensors.ToList();
        if (_sensors.Count == 0)
        {
            throw new ArgumentException("至少需要一个传感器。", nameof(sensors));
        }

        if (_sensors.Select(s => s.Id).Distinct().Count() != _sensors.Count)
        {
            // 重复 ID 会让「ID 集合稳定」失去意义，也会让 UI 出现两张同键卡片。
            throw new ArgumentException("传感器 ID 不得重复。", nameof(sensors));
        }

        _time = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public string ProviderName => "mock";

    /// <inheritdoc />
    /// <remarks>
    /// 未初始化 → <see cref="ProviderHealth.Unknown"/>；驱动丢失 → <see cref="ProviderHealth.Unavailable"/>；
    /// 上一帧有传感器没取到值 → <see cref="ProviderHealth.Degraded"/>；否则 <see cref="ProviderHealth.Healthy"/>。
    /// 释放后返回 <see cref="ProviderHealth.Unknown"/>（读属性不抛异常，避免日志代码二次失败）。
    /// </remarks>
    public ProviderHealth Health
    {
        get
        {
            if (_disposed || !_initialized)
            {
                return ProviderHealth.Unknown;
            }

            if (_driverLost)
            {
                return ProviderHealth.Unavailable;
            }

            return _lastFrameHadGap ? ProviderHealth.Degraded : ProviderHealth.Healthy;
        }
    }

    /// <summary>传感器集合（只读快照，便于测试断言形态）。</summary>
    public IReadOnlyList<MockSensor> Sensors => _sensors;

    /// <summary>
    /// 是否把 <c>NaN</c>/<c>Infinity</c> 归一化为 <c>null</c>。默认 <c>true</c>（适配器义务）。
    /// 关掉后原始 NaN 会原样出现在 <see cref="SensorReading.Value"/>，仅供测试上层状态机的 NaN 分支。
    /// </summary>
    public bool NormalizeNaN { get; set; } = true;

    /// <summary>模拟驱动消失（SDS §10「驱动不可用 → 只读降级」）。</summary>
    public void SimulateDriverLoss()
    {
        ThrowIfDisposed();
        _driverLost = true;
    }

    /// <summary>模拟驱动恢复。脚本游标不重置——恢复后接着往下走，与真实采样连续推进一致。</summary>
    public void Recover()
    {
        ThrowIfDisposed();
        _driverLost = false;
    }

    /// <summary>替换某个传感器的脚本（游标从头开始）。</summary>
    public void SetScript(string id, params double?[] script)
    {
        ThrowIfDisposed();
        var sensor = _sensors.FirstOrDefault(s => s.Id.Canonical == id)
            ?? throw new ArgumentException($"未登记的传感器 ID：{id}。", nameof(id));

        var replacement = new MockSensor(id, sensor.Kind, sensor.Unit, script) { Capability = sensor.Capability };
        var index = _sensors.IndexOf(sensor);
        _sensors[index] = replacement;
    }

    /// <inheritdoc />
    public Task InitializeAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        foreach (var sensor in _sensors)
        {
            sensor.Rewind();
        }

        // 驱动可用性不在这里重置：那是设备事实，重建句柄不会让不存在的驱动出现。
        // 要恢复请显式调用 Recover()——把「重建」当成「修复」会让故障注入在唤醒路径上悄悄失效。
        _lastFrameHadGap = false;
        _initialized = true;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SensorReading>> ReadAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        if (!_initialized)
        {
            // 未初始化就读属于调用顺序错误（配置期错误），显式炸掉比返回一堆空读数更容易定位。
            throw new InvalidOperationException("必须先调用 InitializeAsync。");
        }

        var now = _time.GetUtcNow();
        var readings = new List<SensorReading>(_sensors.Count);
        var hadGap = false;

        foreach (var sensor in _sensors)
        {
            var reading = Read(sensor, now);
            hadGap |= reading.Value is null;
            readings.Add(reading);
        }

        _lastFrameHadGap = hadGap;
        return Task.FromResult<IReadOnlyList<SensorReading>>(readings);
    }

    /// <inheritdoc />
    public Task ReinitializeAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        // 句柄重建 = 从干净状态重新开始（SDS §6.4）。脚本回到首帧，便于唤醒后复现同一序列。
        return InitializeAsync(ct);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _disposed = true;
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// G-FLIP 实测形态：CPU 温度/功耗、两路风扇转速（Fan#2 / Fan#3，编号与 control 不对称）、
    /// 板载温度、NVMe 温度、GPU 负载与显存占用。
    /// </summary>
    public static IReadOnlyList<MockSensor> TargetMachine() =>
    [
        new(CpuPackageTemperatureId, SensorKind.Temperature, "°C", 61.5),
        new("cpu.power.package", SensorKind.Power, "W", 28.4),
        // 转速通道按硬件编号编号（Fan#2 / Fan#3）——不是从 0 开始的两路，这正是
        // 「tach 编号与 control 编号不对称」的来源，Mock 必须原样保留。
        new("fan.rpm.2", SensorKind.FanRpm, "rpm", 1523),
        new("fan.rpm.3", SensorKind.FanRpm, "rpm", 1814),
        new("board.temperature.superio1", SensorKind.Temperature, "°C", 38.0),
        new("storage.temperature.nvme0", SensorKind.Temperature, "°C", 41.0),
        new("gpu.load.d3d", SensorKind.Load, "%", 12.0),
        new("gpu.memory.used", SensorKind.Memory, "MB", 1024),
    ];

    private SensorReading Read(MockSensor sensor, DateTimeOffset now)
    {
        if (_driverLost)
        {
            // 曾支持 → UnavailableStale（SDS §4.5 规则 4：曾有值不给 Unsupported，避免能力被误收紧）。
            return new SensorReading(
                sensor.Id,
                sensor.Kind,
                null,
                sensor.Unit,
                now,
                CapabilityState.UnavailableStale,
                ErrorCode.DriverUnavailable,
                Hardware: null);
        }

        if (sensor.Capability != CapabilityState.Supported)
        {
            return new SensorReading(
                sensor.Id,
                sensor.Kind,
                null,
                sensor.Unit,
                now,
                CapabilityState.Unsupported,
                ErrorCode.NotSupported,
                Hardware: null);
        }

        var raw = sensor.Next();

        if (raw is null || double.IsInfinity(raw.Value) || (double.IsNaN(raw.Value) && NormalizeNaN))
        {
            // 缺失与坏值同义：Value 保持 null，绝不 0 兜底（SDS §3.3 规则 4 / §3.5）。
            return new SensorReading(
                sensor.Id,
                sensor.Kind,
                null,
                sensor.Unit,
                now,
                CapabilityState.UnavailableStale,
                ErrorCode.Stale,
                Hardware: null);
        }

        if (double.IsNaN(raw.Value))
        {
            // 仅 NormalizeNaN = false 时可达：透出 NaN 供上层状态机测试，State 仍是「不可用」。
            return new SensorReading(
                sensor.Id,
                sensor.Kind,
                double.NaN,
                sensor.Unit,
                now,
                CapabilityState.UnavailableStale,
                ErrorCode.Stale,
                Hardware: null);
        }

        // Hardware 传 null：Mock 没有真实硬件对象，伪造一个名字会让"按硬件在场过滤"的保留规则误判。
        return new SensorReading(
            sensor.Id, sensor.Kind, raw, sensor.Unit, now, CapabilityState.Supported, ErrorCode.Ok, Hardware: null);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
