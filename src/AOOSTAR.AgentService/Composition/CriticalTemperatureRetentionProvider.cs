using AOOSTAR.Application.Telemetry;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.AgentService.Composition;

/// <summary>
/// 关键温度「短时保留」装饰器：某一路关键温度<b>单拍抖没</b>时，把内存里缓存的
/// 最近一次有效读数<b>带原时间戳</b>补回这一帧。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么存在（370 真机证据）</b>：LHM 读 NVMe 复合温度要发 admin 命令，间歇超时
/// 表现为「每 5-10 s 就有一拍某路关键温度读空」。后果链：a) <c>sense.read</c> 缺键 →
/// UI 显示 <c>--</c>；b) <see cref="CriticalTemperatureMonitor"/> 判定该拍无效 →
/// 连续有效窗口清零 → Auto 态 <c>fan.takeover</c> 恒 <c>missing:temps</c> 超时。
/// 保留窗口把「单拍抖动」与「真失效」区分开：抖一下的拍由缓存补齐，Monitor 视角的
/// 帧不缺键，连续有效窗口不再被打断。
/// </para>
/// <para>
/// <b>为什么是 provider 装饰器而不是改 Pump/Bridge</b>：<see cref="CriticalTemperatureMonitor.Record"/>
/// 发生在 <see cref="TelemetryPump"/> 内部、帧回调之前——在桥（<c>SamplingBridge.OnFrame</c>）
/// 里补就晚了，Monitor 已经看过缺键的帧。补齐必须发生在 provider 读取之后、
/// <c>Record</c> 之前，即采样组装处（组合根）的这一层装饰器。
/// Monitor / ControlWorker / Coordinator <b>零改动</b>（冻结层不碰；安全语义不稀释）。
/// </para>
/// <para>
/// <b>安全性不变的三条边界</b>：
/// <list type="bullet">
/// <item>只补 <see cref="SafetyPolicy.StaleTimeout"/> 以内的：<c>now - ts &gt; StaleTimeout</c>
/// 的缓存条目直接删除、不补——超时后的读数 <see cref="CriticalTemperatureMonitor.IsUsable"/>
/// 本来就会拒（带原时间戳），安全硬上限不变；保留只消除「单拍抖动」，不延长陈旧读数的寿命。</item>
/// <item>只覆盖关键温度集合（来自 <see cref="SafetyPolicy.CriticalSensors"/>，与 Monitor 同一份配置，
/// 不硬编码）：非关键传感器缺失照旧透传，UI 的 Stale 语义不受影响。</item>
/// <item>缓存只存「最近一次有效值」：读到非空且有限（<c>NaN/±Infinity</c> 同 <c>null</c>，SDS §3.3 规则 4）
/// 的值才更新；补回的读数带<b>原时间戳</b>——绝不能用当前时间戳，否则下游的陈旧判定被绕过，
/// 「5 s 硬上限」变成「永远新鲜」。缓存键即关键 id（固定集合），无淘汰压力。</item>
/// </list>
/// </para>
/// <para>
/// <b>与故障注入的顺序</b>：本装饰器在最内层（贴着真实 provider），注入器包在它外面——
/// <c>fault=stale</c> 伪造的陈旧数据不会被缓存「治好」，诊断注入保持全部效力。
/// </para>
/// </remarks>
public sealed class CriticalTemperatureRetentionProvider : ISensorProvider
{
    private readonly ISensorProvider _inner;
    private readonly IReadOnlyList<SensorId> _critical;
    private readonly SafetyPolicy _policy;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    public Func<CancellationToken, Task<SensorReading?>>? ReadCpuOnly { get; init; }
    private readonly Dictionary<SensorId, SensorReading> _lastValid = [];

    /// <summary>创建保留装饰器（包在真实 provider 外侧）。</summary>
    public CriticalTemperatureRetentionProvider(
        ISensorProvider inner,
        IReadOnlyList<SensorId> critical,
        SafetyPolicy policy,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(critical);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(time);

        if (critical.Count == 0)
        {
            // 与 CriticalTemperatureMonitor 同口径：空关键集合是配置错误，装配期炸出来。
            throw new ArgumentException("关键传感器集合为空：保留层没有可覆盖的对象。", nameof(critical));
        }

        _inner = inner;
        _critical = critical.ToArray();
        _policy = policy;
        _time = time;
    }

    /// <inheritdoc />
    public string ProviderName => _inner.ProviderName;

    /// <inheritdoc />
    public ProviderHealth Health => _inner.Health;

    /// <inheritdoc />
    public Task InitializeAsync(CancellationToken ct) => _inner.InitializeAsync(ct);

    /// <inheritdoc />
    public Task ReinitializeAsync(CancellationToken ct)
    {
        lock (_gate) _lastValid.Clear();
        return _inner.ReinitializeAsync(ct);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await _inner.DisposeAsync().ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<SensorReading>> ReadAsync(CancellationToken ct)
    {
        var frame = await _inner.ReadAsync(ct).ConfigureAwait(false);
        var cpu = SafetyPolicy.DefaultCriticalSensor;
        var indexCpu = IndexOf(frame, cpu);
        if (ReadCpuOnly is { } retry && _critical.Contains(cpu) &&
            (indexCpu < 0 || !Fresh(frame[indexCpu], _time.GetUtcNow())))
        {
            var recovered = await retry(ct).ConfigureAwait(false);
            if (recovered is { Kind: SensorKind.Temperature } && recovered.Id == cpu && Fresh(recovered, _time.GetUtcNow()))
            {
                var copy = new List<SensorReading>(frame);
                if (indexCpu < 0) copy.Add(recovered);
                else copy[indexCpu] = recovered;
                frame = copy;
            }
        }
        var now = _time.GetUtcNow();

        lock (_gate)
        {
            List<SensorReading>? patched = null;

            foreach (var id in _critical)
            {
                var index = IndexOf(frame, id);
                if (index >= 0 && Fresh(frame[index], now))
                {
                    // 本拍有效：更新缓存（只有有效值才进缓存），帧原样。
                    _lastValid[id] = frame[index];
                    continue;
                }

                // 本拍缺失/无值：StaleTimeout 以内用「最近一次有效值 + 原时间戳」补回；
                // 超时的条目顺带删除（键集合固定，这就是全部的清理）。
                if (!_lastValid.TryGetValue(id, out var cached))
                {
                    continue;
                }

                if (ReadingStateMachine.IsStale(cached.Timestamp, now, _policy.StaleTimeout))
                {
                    _lastValid.Remove(id);
                    continue;
                }

                patched ??= [.. frame];
                if (index >= 0)
                {
                    patched[index] = cached;
                }
                else
                {
                    patched.Add(cached);
                }
            }

            return patched ?? frame;
        }
    }

    private static int IndexOf(IReadOnlyList<SensorReading> readings, SensorId id)
    {
        for (var i = 0; i < readings.Count; i++)
        {
            if (readings[i].Id == id)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>与 <c>CriticalTemperatureMonitor.IsUsable</c> 同口径的「有值」判定（不含陈旧性）。</summary>
    private bool Fresh(SensorReading reading, DateTimeOffset now) =>
        IsUsableValue(reading) && !ReadingStateMachine.IsStale(reading.Timestamp, now, _policy.StaleTimeout);

    private static bool IsUsableValue(in SensorReading reading) =>
        reading.Value is { } value && double.IsFinite(value);
}
