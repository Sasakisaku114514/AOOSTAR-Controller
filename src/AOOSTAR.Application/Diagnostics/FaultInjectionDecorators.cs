using AOOSTAR.Application.Telemetry;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Application.Diagnostics;

/// <summary>
/// 故障注入的统一入口：按启用集合决定「包上装饰器」还是「原样返回内层」。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么注入在数据流上而不在控制逻辑里</b>：安全核心（<c>ControlWorker</c> /
/// <c>ControlCoordinator</c> / <c>CriticalTemperatureMonitor</c> 等）处于冻结名单，
/// 一行都不能改——但更根本的原因是架构性的：注入的价值在于「让真实的下游代码消费伪造的输入」。
/// 把注入分支塞进控制逻辑，被测的就不再是生产代码而是测试钩子，判死/回退的判定质量完全得不到锻炼。
/// 装饰器只改写数据（时间戳、转速、结果对象），下游的状态机、监视器、监督者看到的注入帧
/// 与真实故障帧在形状上不可区分。
/// </para>
/// <para>
/// <b>为什么未启用时原样返回内层实例</b>：生产默认关闭（见 <see cref="FaultInjectionOptions"/> 注释），
/// 而采样是 1 Hz 永不停歇的路径——哪怕一层空转发也意味着每秒一次多余的虚分派与一次额外的分配。
/// 「没配置 = 没有这层对象」是唯一可信的零开销；「配置了但全 false」由装饰器内部的
/// 逐帧短路兜底（公开类允许被直接构造，不能依赖 Wrap 的选择）。
/// </para>
/// </remarks>
public static class FaultInjection
{
    /// <summary>
    /// 包装传感器源（stale / rpm0 两类注入）。未启用相关注入时原样返回 <paramref name="inner"/>。
    /// </summary>
    public static ISensorProvider WrapSensorProvider(ISensorProvider inner, IFaultInjector injector)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(injector);

        return injector.Options.Stale || injector.Options.Rpm0
            ? new FaultInjectingSensorProvider(inner, injector)
            : inner;
    }

    /// <summary>
    /// 包装采样帧出口（loopfreeze 注入：整帧丢弃，控制环拿不到新帧）。
    /// 未启用 loopfreeze 时原样返回 <paramref name="inner"/> 委托本身。
    /// </summary>
    public static Action<TelemetryFrame> WrapFrameSink(Action<TelemetryFrame> inner, IFaultInjector injector)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(injector);

        return injector.Options.LoopFreeze
            ? new FaultInjectingFrameSink(inner, injector).OnFrame
            : inner;
    }

    /// <summary>
    /// 包装回退执行器（restorefail 注入）。未启用时原样返回 <paramref name="inner"/>。
    /// </summary>
    public static IFallbackExecutor WrapFallbackExecutor(IFallbackExecutor inner, IFaultInjector injector)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(injector);

        return injector.Options.RestoreFail
            ? new FaultInjectingFallbackExecutor(inner, injector)
            : inner;
    }
}

/// <summary>
/// 传感器源装饰器：在 <see cref="ISensorProvider.ReadAsync"/> 的返回帧上做 stale / rpm0 改写。
/// </summary>
/// <remarks>
/// <para>
/// 改写发生在「provider 读出之后、泵消费之前」，因此 <see cref="AOOSTAR.Application.Safety.CriticalTemperatureMonitor"/>
/// 与控制环消费到的是同一份伪造帧——这正是真实故障的形态（EC/驱动给出什么，全链路就看到什么）。
/// </para>
/// <para>
/// <b>stale 为什么只改时间戳、不动 State</b>：陈旧与否的判定权在监视器
/// （<c>now - Timestamp &gt; StaleTimeout</c>）。注入器把 <c>Timestamp</c> 钉在启用时刻，
/// 让监视器在自己的判定逻辑里走进失效分支——判定代码得到真实执行，而不是被注入器代劳。
/// </para>
/// <para>
/// <b>rpm0 为什么只改非空读数</b>：<c>ISensorProvider</c> 的契约是
/// <c>State == Supported ⇔ Value != null</c>（SDS §4.1）。把 <c>null</c> 改成 0 会伪造「有读数」，
/// 破坏帧不变量；而 F-3 停转判据需要的是「EC 在报、转速为 0」的真实形态，
/// 所以只把有值的转速读数改写为 0，State/Error 原样保留。
/// </para>
/// </remarks>
public sealed class FaultInjectingSensorProvider : ISensorProvider
{
    private readonly ISensorProvider _inner;
    private readonly IFaultInjector _injector;

    /// <summary>按内层与注入器创建（生产经由 <see cref="FaultInjection.WrapSensorProvider"/>）。</summary>
    public FaultInjectingSensorProvider(ISensorProvider inner, IFaultInjector injector)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(injector);
        _inner = inner;
        _injector = injector;
    }

    /// <inheritdoc />
    public string ProviderName => _inner.ProviderName;

    /// <inheritdoc />
    public ProviderHealth Health => _inner.Health;

    /// <inheritdoc />
    public Task InitializeAsync(CancellationToken ct) => _inner.InitializeAsync(ct);

    /// <inheritdoc />
    public Task ReinitializeAsync(CancellationToken ct) => _inner.ReinitializeAsync(ct);

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await _inner.DisposeAsync().ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<SensorReading>> ReadAsync(CancellationToken ct)
    {
        var frame = await _inner.ReadAsync(ct).ConfigureAwait(false);

        // 逐帧短路：本类可能被直接构造（不经 Wrap），未启用任何帧改写时必须原样返回
        // 同一个集合实例——「透传」不仅是字段相等，还包括引用不变。
        if (!_injector.Options.Stale && !_injector.Options.Rpm0)
        {
            return frame;
        }

        IReadOnlyList<SensorReading> rewritten = frame;
        if (_injector.Options.Stale)
        {
            rewritten = PinTimestamps(rewritten);
        }

        if (_injector.Options.Rpm0)
        {
            rewritten = ZeroRpms(rewritten);
        }

        return rewritten;
    }

    /// <summary>把全部读数的时间戳钉在注入启用时刻（其余字段逐字段保留）。</summary>
    private IReadOnlyList<SensorReading> PinTimestamps(IReadOnlyList<SensorReading> frame)
    {
        var pinned = new SensorReading[frame.Count];
        for (var i = 0; i < frame.Count; i++)
        {
            var reading = frame[i];
            pinned[i] = reading with { Timestamp = _injector.EnabledAt };
        }

        return pinned;
    }

    /// <summary>把全部转速读数的值改写为 0（见类注释「rpm0 为什么只改非空读数」）。</summary>
    private static IReadOnlyList<SensorReading> ZeroRpms(IReadOnlyList<SensorReading> frame)
    {
        var zeroed = new SensorReading[frame.Count];
        var changed = false;
        for (var i = 0; i < frame.Count; i++)
        {
            var reading = frame[i];
            if (reading.Kind == SensorKind.FanRpm && reading.Value is { } value)
            {
                zeroed[i] = reading with { Value = 0.0 };
                changed = true;
            }
            else
            {
                zeroed[i] = reading;
            }
        }

        // 没有任何转速读数被改写时返回原集合：避免每秒都分配一个等值数组。
        return changed ? zeroed : frame;
    }
}

/// <summary>
/// 采样帧出口装饰器：loopfreeze 启用时把整帧丢弃，控制环（与事实视图）拿不到任何新帧。
/// </summary>
/// <remarks>
/// <para>
/// 丢弃点选在泵的 <c>onFrame</c> 回调（帧 → <see cref="AOOSTAR.Application.Control.ControlWorker"/> 事件链
/// 与 <c>LiveFacts</c> 的唯一入口），而不是让 provider 抛异常：provider 抛了泵会自己收敛成
/// 「全陈旧帧」继续投递（SDS §10 的不停摆契约），控制环仍每秒收到一帧——那不是冻结。
/// 只有在这里静默丢弃，「下游什么都没收到」才成立，L-1 监督者的判死输入才被真实构造出来。
/// </para>
/// <para>
/// <b>为什么丢弃不审计</b>：冻结是持续状态，1 Hz 逐帧落审计会把哈希链灌成心跳（SDS §3.6 同款教训）；
/// 启用事实已在装配期由 <c>fault-inject:on:loopfreeze</c> 一条记录钉死。
/// </para>
/// </remarks>
public sealed class FaultInjectingFrameSink
{
    private readonly Action<TelemetryFrame> _inner;
    private readonly FaultInjectionOptions _options;

    /// <summary>按内层回调与注入器创建（生产经由 <see cref="FaultInjection.WrapFrameSink"/>）。</summary>
    public FaultInjectingFrameSink(Action<TelemetryFrame> inner, IFaultInjector injector)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(injector);
        _inner = inner;
        _options = injector.Options;
    }

    /// <summary>泵的每帧回调：loopfreeze 启用时直接丢弃，否则转发内层。</summary>
    public void OnFrame(TelemetryFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        if (_options.LoopFreeze)
        {
            return;
        }

        _inner(frame);
    }
}

/// <summary>
/// 回退执行器装饰器：restorefail 启用时 <see cref="SetFirmwareDefaultAsync"/> 直接返回
/// 「未写」结果，<b>完全不触达内层</b>。
/// </summary>
/// <remarks>
/// <para>
/// 「未写」的具体形状与 <see cref="AOOSTAR.Domain.ControlEvents.FallbackFailedEvent"/> 的产生条件对齐：
/// <c>ControlWorker</c> 以 <c>Written &amp;&amp; Verified</c> 判回退成败，装饰器返回
/// <c>Written=false, Verified=false, ReadbackPercent=null</c>，
/// 错误码沿用设备栈异常路径同款 <see cref="ErrorCode.ControlUnavailable"/>——
/// 下游审计里出现的串与「真实恢复失败」一致，F-2 的恢复失败呈现路径（banner + 证据）得到完整锻炼。
/// </para>
/// <para>
/// <b>为什么必须不触达内层</b>：恢复是写硬件动作。若先写真实硬件再伪造失败，
/// 注入现场就叠加了一次无法撤销的真实状态变更——诊断设施绝不能比它要模拟的故障更具破坏性。
/// </para>
/// </remarks>
public sealed class FaultInjectingFallbackExecutor : IFallbackExecutor
{
    private readonly IFallbackExecutor _inner;
    private readonly FaultInjectionOptions _options;

    /// <summary>按内层与注入器创建（生产经由 <see cref="FaultInjection.WrapFallbackExecutor"/>）。</summary>
    public FaultInjectingFallbackExecutor(IFallbackExecutor inner, IFaultInjector injector)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(injector);
        _inner = inner;
        _options = injector.Options;
    }

    /// <summary>内层执行器（注入态下不会被调用；暴露它让排障能确认这层装饰器包的是谁）。</summary>
    public IFallbackExecutor Inner => _inner;

    /// <inheritdoc />
    public Task<FallbackOutcome> SetFirmwareDefaultAsync(IReadOnlyList<SensorId> critical, CancellationToken ct)
    {
        // 未启用 = 纯透传（公开类允许被直接构造，不能依赖 Wrap 的选择）。
        if (!_options.RestoreFail)
        {
            return _inner.SetFirmwareDefaultAsync(critical, ct);
        }

        // 直接返回未写结果：不触达内层（见类注释「为什么必须不触达内层」）。
        return Task.FromResult(new FallbackOutcome(
            Written: false,
            Verified: false,
            ReadbackPercent: null,
            Error: ErrorCode.ControlUnavailable));
    }
}
