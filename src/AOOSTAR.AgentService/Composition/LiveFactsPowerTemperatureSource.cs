using AOOSTAR.Application.Power;
using AOOSTAR.Application.Safety;
using AOOSTAR.Domain;

namespace AOOSTAR.AgentService.Composition;

/// <summary>
/// 温度闸的取数实现（SDS v1.2 §8.8.2）：<see cref="LiveFacts"/> 最新帧的封装温度 +
/// <see cref="CriticalTemperatureMonitor.IsCurrentlyValid"/>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么温度值和有效性判据要分开取</b>：监视器只回答"关键温度链路此刻是否健康"
/// （它不保存数值，M10-2 计划 v0.2 P0-3），数值只能从最新帧拿。两者必须同时成立才返回温度——
/// 只看数值不看有效性，会把"链路已坏但 retention 留着旧低温"当成可用读数。
/// </para>
/// <para>
/// <b>陈旧帧必须当"读不到"</b>（P1-10）：retention 会保留旧帧，用旧低温放行上浮等于没有温度闸。
/// 因此这里在监视器判据之外再对<b>读数自身的时间戳</b>做一次陈旧判定——帧是旧的，
/// 即使监视器因为更晚的一拍仍然健康，这个具体的温度值也不可用。
/// </para>
/// <para>
/// <b>为什么无阻塞</b>：与 <see cref="LiveFacts"/> 的其余成员同一约束——温度闸在写路径上被同步调用，
/// 这里只做内存读（最新帧已在采样线程放好），绝不做设备 IO。
/// </para>
/// </remarks>
public sealed class LiveFactsPowerTemperatureSource : IPowerTemperatureSource
{
    private readonly LiveFacts _facts;
    private readonly CriticalTemperatureMonitor _monitor;
    private readonly TimeSpan _staleTimeout;
    private readonly TimeProvider _time;

    /// <summary>创建温度源。</summary>
    /// <param name="facts">最新帧宿主（采样线程每拍回填）。</param>
    /// <param name="monitor">关键温度监视器（有效性判据）。</param>
    /// <param name="policy">安全策略（取 <see cref="SafetyPolicy.StaleTimeout"/>，与监视器同口径）。</param>
    /// <param name="time">时钟（<b>与采样/监视器同源</b>，否则新鲜度判定横跨两个时间基准）。</param>
    public LiveFactsPowerTemperatureSource(
        LiveFacts facts,
        CriticalTemperatureMonitor monitor,
        SafetyPolicy policy,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(monitor);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(time);

        _facts = facts;
        _monitor = monitor;
        _staleTimeout = policy.StaleTimeout;
        _time = time;
    }

    /// <inheritdoc />
    public double? TryReadFreshPackageC()
    {
        var now = _time.GetUtcNow();

        // 关键温度链路失效（无数据 / 最近一拍陈旧 / 本轮关键读数缺失）→ 一律视同读不到。
        if (!_monitor.IsCurrentlyValid(now))
        {
            return null;
        }

        SensorReading? found = null;
        var packageId = SafetyPolicy.DefaultCriticalSensor;
        foreach (var reading in _facts.LatestReadings)
        {
            if (reading.Id == packageId)
            {
                found = reading;
                break;
            }
        }

        if (found is not { } candidate
            || candidate.Value is not { } value
            || !double.IsFinite(value))
        {
            return null;
        }

        // 读数自身的时间戳陈旧 → 视同读不到（等号算新鲜，与监视器同一口径）。
        if (ReadingStateMachine.IsStale(candidate.Timestamp, now, _staleTimeout))
        {
            return null;
        }

        return value;
    }
}
