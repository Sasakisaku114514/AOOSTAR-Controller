using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.AgentService.Composition;

/// <summary>
/// 非关键读数「长时保留」装饰器（V0.07 #1/#5）：某一路传感器本拍无值时，
/// 用最近一次有效读数<b>带原时间戳</b>补回，30 min 内不让 UI 掉到「无数据」。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要它</b>：LHM 的很多传感器（显存、磁盘温度、部分负载项）本来就不是每拍都有值——
/// 传感器在、这一拍读空是常态。UI 看到缺键/空值就显示 <c>--</c> 或「数据过期」，
/// 于是「这台机器没有该项数据」与「这一拍没读到」在界面上长成同一个样子（370 真机反馈的 <c>--</c> 风暴）。
/// 保留层把「单拍抖动」和「真的没有」分开：抖动由缓存补齐，真的没有（硬件消失）继续缺席。
/// </para>
/// <para>
/// <b>五条规则（SDS §3.1，缺一不可）</b>：
/// <list type="number">
/// <item><b>空帧 / 全空帧原样透传</b>：<c>Count == 0</c>，或整帧<b>没有任何</b>有效值（<c>TelemetryPump</c>
/// 折叠出的 <c>StaleFrame</c> 形状）。此时补任何东西都会把「整帧失败」粉饰成「数据正常」，
/// 采样泵的连续失败计数永远涨不上去，10 拍重建的自愈链失效——那是最危险的一种「修好」。
/// <b>判据只看「有没有有效值」，不看它是不是关键项</b>：LHM 部分硬件读空时常出现
/// 「整帧只剩一条关键温度」的形态（370 实测 <c>sense.read count=1</c>），那是局部抖动，
/// 不是整帧失败；把它当 StaleFrame 透传会让 75 条读数瞬间塌成 1 条——正是本层要治的丢数据。</item>
/// <item><b>关键传感器完全不参与</b>（不读也不写缓存）：关键温度由内层
/// <see cref="CriticalTemperatureRetentionProvider"/> 按 <see cref="SafetyPolicy.StaleTimeout"/>（5 s）
/// 严格保留，风扇写路径只判「有没有值」不看时间戳，30 min 的旧温度一旦流进去就是安全隐患。</item>
/// <item><b>本拍有值 → 刷新缓存</b>；<b>键在但值无效（null/非有限）→ 记为待补</b>（<c>SensorMap</c>
/// 对「传感器在、本次无值」产出的正是 <c>value=null</c> 的键）。</item>
/// <item><b>遍历缓存而不是遍历帧</b>：帧里完全没有的 id 也要追加到帧尾——「键消失」与「键在值空」
/// 是两种真机形态，只补后者会漏掉一半的 <c>--</c>。</item>
/// <item><b>按硬件在场过滤（带 3 帧宽限）</b>：缓存项带 <c>Hardware</c> 且该硬件已<b>连续
/// <see cref="HardwareAbsenceFrames"/> 帧</b>不在帧里 → 不补。必须让它最终消失（否则 GPU 列表的
/// 「连续 3 帧缺席移除」永远不会成立，复审 P0-1：保留层复活拔掉的卡），但不能一帧就断：
/// LHM 部分帧只回 CPU 是常态（370 实测 <c>count=1</c>），一帧缺席就丢整卡会让界面每秒闪一次
/// 「--」。宽限帧数与 LiveFacts 的缺席阈值同值，两处一起构成"3 秒内真的消失"。</item>
/// </list>
/// </para>
/// <para>
/// <b>不变式</b>：不修改任何 <see cref="SensorReading.Timestamp"/>（补回的是历史读数，时间戳必须如实）；
/// 不接触关键传感器；缓存只在进程内，不跨重启。
/// </para>
/// <para>
/// <b>装配位置</b>：<c>FaultInjection.WrapSensorProvider</c> 内侧、<see cref="CriticalTemperatureRetentionProvider"/>
/// 外侧。放在注入器内侧，<c>fault=stale</c> 伪造的陈旧帧才不会被本层「治好」（诊断注入保持全部效力）；
/// 放在关键温度装饰器外侧，是因为两层的窗口与受众不同（5 s 安全 vs 30 min 展示）。
/// </para>
/// </remarks>
public sealed class SensorRetentionProvider : ISensorProvider
{
    /// <summary>保留窗口（SDS §3.1：30 min）。</summary>
    public static readonly TimeSpan RetentionHorizon = TimeSpan.FromMinutes(30);

    /// <summary>
    /// 风扇转速的保留窗口：5 s（与 <c>SafetyPolicy.StaleTimeout</c> 同量级）。
    /// </summary>
    /// <remarks>
    /// <b>为什么要给这一类单独缩窗</b>（2026-11-26 真机 204 实测）：<c>fan.rpm.2</c> 某段读空后，
    /// 30 min 的补值让界面 RPM 停在 <c>1477</c> 十分钟以上，而同一时刻硬件已是 <c>1171–1229</c>
    /// （停服单读者复核）——用户看到的是"转速卡住不动"，却没有任何陈旧迹象。
    /// 转速是"持续变化"的读数，5 s 足够压掉单拍抖动（规则 0/3 已覆盖整帧失败与单帧缺失），
    /// 又不会让十分钟前的旧值冒充实时。温度/功耗/负载仍走 <see cref="RetentionHorizon"/>。
    /// </remarks>
    public static readonly TimeSpan FanRpmHorizon = TimeSpan.FromSeconds(5);

    /// <summary>硬件连续缺席多少帧后放弃补值（3 帧 ≈ 3 s；与 <c>LiveFacts</c> 的 GPU 缺席阈值一致）。</summary>
    public const int HardwareAbsenceFrames = 3;

    private readonly ISensorProvider _inner;
    private readonly HashSet<SensorId> _critical;
    private readonly TimeProvider _time;
    private readonly object _gate = new();

    /// <summary>id → 最近一次有效读数（时钟与时间戳都来自读数本身，不做任何改写）。</summary>
    private readonly Dictionary<SensorId, SensorReading> _lastValid = [];

    /// <summary>硬件连续缺席帧数（连续达到该值才放弃补值；与 GPU 列表的缺席阈值同值）。</summary>
    private readonly Dictionary<string, int> _hardwareMisses = new(StringComparer.Ordinal);

    /// <summary>创建保留装饰器。</summary>
    /// <param name="inner">被装饰的传感器源（关键温度装饰器或真实 provider）。</param>
    /// <param name="critical">关键传感器集合（来自 <see cref="SafetyPolicy.CriticalSensors"/>，与风扇路径同一份配置）。</param>
    /// <param name="time">时钟（补值窗口按它计算，测试可注入）。</param>
    public SensorRetentionProvider(ISensorProvider inner, IReadOnlyList<SensorId> critical, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(critical);
        ArgumentNullException.ThrowIfNull(time);

        _inner = inner;
        _critical = [.. critical];
        _time = time;
    }

    /// <inheritdoc />
    public string ProviderName => _inner.ProviderName;

    /// <inheritdoc />
    public ProviderHealth Health => _inner.Health;

    /// <inheritdoc />
    public Task InitializeAsync(CancellationToken ct) => _inner.InitializeAsync(ct);

    /// <summary>
    /// 重建内层并<b>先清空缓存</b>：唤醒/驱动重置后继续补 30 min 前的值，是「看起来正常」的假读数
    /// （SDS §3.1 / 审核 P1-2）。清缓存必须与读路径用同一把锁，否则竞态下会出现「刚读到的旧值又被写回」。
    /// </summary>
    /// <summary>清空缓存（采样桥在 provider 重建前调用；重建后继续补旧值等于伪造读数）。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _lastValid.Clear();
            _hardwareMisses.Clear();
        }
    }

    public Task ReinitializeAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            _lastValid.Clear();
            _hardwareMisses.Clear();
        }

        return _inner.ReinitializeAsync(ct);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await _inner.DisposeAsync().ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<SensorReading>> ReadAsync(CancellationToken ct)
    {
        var frame = await _inner.ReadAsync(ct).ConfigureAwait(false);

        if (frame.Count == 0)
        {
            // 规则 0（空帧）：不补、不更新缓存。
            return frame;
        }

        var now = _time.GetUtcNow();

        lock (_gate)
        {
            if (!HasAnyUsableValue(frame))
            {
                // 规则 0（全空帧，StaleFrame 形状）：同上——保留层不许把「这一拍全挂了」补成「一切正常」。
                // 注意判据是「整帧一条有效值都没有」：只剩关键温度的部分帧仍要补全（见类注释规则 0）。
                return frame;
            }

            var indexOf = new Dictionary<SensorId, int>(frame.Count);
            var presentHardware = new HashSet<string>(StringComparer.Ordinal);

            for (var i = 0; i < frame.Count; i++)
            {
                var reading = frame[i];

                // 同一 id 重复出现时保留首条：SensorMap 已按 id 去重，这里只做防御，绝不让后出现的副本
                // 把前面那条有效值替换成空值。
                indexOf.TryAdd(reading.Id, i);

                if (reading.Hardware is { Length: > 0 } hardware)
                {
                    presentHardware.Add(hardware);
                }

                // 规则 1 + 规则 2：关键传感器连缓存都不碰；非关键的有效值刷新缓存。
                if (!_critical.Contains(reading.Id) && IsUsableValue(reading))
                {
                    _lastValid[reading.Id] = reading;
                }
            }

            // 规则 5 的计数：本帧缺席的硬件 +1，在场的清零。先算再补，于是"第一帧缺席"仍算 1 次宽限。
            foreach (var hardware in presentHardware)
            {
                _hardwareMisses.Remove(hardware);
            }

            // Storage indexes are positional. Never carry a departed disk into another slot.
            var slots = frame.Where(r => r.Id.ToString().StartsWith("storage.capacity.total.", StringComparison.Ordinal))
                .GroupBy(r => r.Id.Canonical.Split('.')[^1])
                .ToDictionary(group => group.Key, group => group.First().Hardware);
            if (slots.Count > 0 || _lastValid.Keys.Any(k => k.Canonical.StartsWith("storage.capacity.total.", StringComparison.Ordinal)))
            {
                foreach (var pair in _lastValid.ToArray())
                {
                    var name = pair.Key.ToString();
                    if (name.StartsWith("storage.", StringComparison.Ordinal) &&
                        (!slots.TryGetValue(name.Split('.')[^1], out var hw) ||
                         !string.Equals(hw, pair.Value.Hardware, StringComparison.Ordinal)))
                        _lastValid.Remove(pair.Key);
                }
            }

            var cachedHardware = new HashSet<string>(StringComparer.Ordinal);
            foreach (var cached in _lastValid.Values)
            {
                if (cached.Hardware is { Length: > 0 } hardware)
                {
                    cachedHardware.Add(hardware);
                }
            }

            foreach (var hardware in cachedHardware)
            {
                if (!presentHardware.Contains(hardware))
                {
                    _hardwareMisses[hardware] = _hardwareMisses.GetValueOrDefault(hardware) + 1;
                }
            }

            // 已经没有任何缓存项引用的硬件不必继续计数（拔掉的卡 30 min 后缓存自然过期）。
            List<string>? staleHardware = null;
            foreach (var hardware in _hardwareMisses.Keys)
            {
                if (!cachedHardware.Contains(hardware))
                {
                    (staleHardware ??= []).Add(hardware);
                }
            }

            if (staleHardware is not null)
            {
                foreach (var hardware in staleHardware)
                {
                    _hardwareMisses.Remove(hardware);
                }
            }

            List<SensorReading>? patched = null;
            List<SensorId>? expired = null;

            // 规则 4：遍历缓存（不是遍历帧）——「帧里没有的 id」与「值无效的 id」都要补。
            foreach (var (id, cached) in _lastValid)
            {
                if (_critical.Contains(id))
                {
                    // 规则 1 的防御分支：装配期配置热更新后旧缓存可能残留关键 id，直接丢弃。
                    (expired ??= []).Add(id);
                    continue;
                }

                // 风扇转速按 5 s 缩窗（见 FanRpmHorizon 的实测依据），其余按 30 min。
                var horizon = cached.Kind == SensorKind.FanRpm ? FanRpmHorizon : RetentionHorizon;
                if (now - cached.Timestamp > horizon)
                {
                    (expired ??= []).Add(id);
                    continue;
                }

                // 规则 5：硬件连续缺席达到阈值 → 不补（拔卡/拔盘最终必须真的缺席）。
                // 未达阈值的单帧缺席照常补：LHM 的"这一拍只回了 CPU"不是拔卡。
                if (cached.Hardware is { Length: > 0 } hardware
                    && _hardwareMisses.GetValueOrDefault(hardware) >= HardwareAbsenceFrames)
                {
                    continue;
                }

                var inFrame = indexOf.TryGetValue(id, out var index);
                if (inFrame && IsUsableValue(frame[index]))
                {
                    // 本拍已有有效值（刚在规则 2 刷新过），不需要补。
                    continue;
                }

                patched ??= [.. frame];

                if (inFrame)
                {
                    // 键在但值无效：原位替换，保持帧内顺序（顺序是 UI 表格的稳定序）。
                    patched[index] = cached;
                }
                else
                {
                    patched.Add(cached);
                }
            }

            if (expired is not null)
            {
                foreach (var id in expired)
                {
                    _lastValid.Remove(id);
                }
            }

            return patched ?? frame;
        }
    }

    /// <summary>
    /// 帧里是否还有<b>任何</b>有效读数（规则 0 的判据，关键与非关键都算）。
    /// </summary>
    /// <remarks>
    /// 为什么把关键项也算进来：LHM 偶发「其余硬件全部读空、只剩一条 CPU 温度」，
    /// 若只看非关键项，这种部分帧会被误判成 StaleFrame 而原样透传——缓存里几十条
    /// 传感器一条都补不上，界面上就是整页塌成「--」。整帧真失败时连关键温度也没有值，
    /// 因此放宽判据不会削弱自愈链（空帧与全空帧仍原样透传）。
    /// </remarks>
    private static bool HasAnyUsableValue(IReadOnlyList<SensorReading> frame)
    {
        for (var i = 0; i < frame.Count; i++)
        {
            if (IsUsableValue(frame[i]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>「有值」的唯一判据：非 null 且有限（<c>NaN</c>/<c>±Infinity</c> 与 null 同义）。</summary>
    private static bool IsUsableValue(in SensorReading reading) =>
        reading.State == CapabilityState.Supported && reading.Error == ErrorCode.Ok &&
        reading.Value is { } value && double.IsFinite(value);
}
