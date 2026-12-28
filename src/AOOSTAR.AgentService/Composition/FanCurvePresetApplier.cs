using AOOSTAR.Domain.Ports;
using AOOSTAR.Application.Control;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Ipc;

namespace AOOSTAR.AgentService.Composition;

/// <summary>
/// <see cref="IFanPresetApplier"/> 的生产实现：把三档预设转成曲线实例装进
/// <see cref="FanCurvePump"/> 的既有 1 Hz 路径，并求首拍占空比。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么放在组合根</b>：首拍求值需要"关键传感器集合"（配置事实）与"最新一帧读数"
/// （<see cref="ILiveFactsSink"/> 的运行期事实），1 Hz 装载需要泵实例——三者都是装配层的连线，
/// 协议层（分派器）不该也不需要知道。本类<b>不写硬件</b>：写由分派器经既有写队列做，
/// 持续重写由泵做，这里只回答"值是多少"与"曲线装进去"。
/// </para>
/// <para>
/// <b>首拍为什么新建求值器而不复用泵的</b>：泵的 <see cref="FanCurveEvaluator"/> 只归泵线程
/// （无锁、滞回状态跨线程共享即失效，见泵类型注释）。求首拍是一次性的纯计算，用
/// 一次性求值器最便宜；泵自己的求值器在 <see cref="FanCurvePump.SwapCurve"/> 触发的
/// Reset 之后从头落档，两处结果一致（同一条曲线、同一温度规则）。
/// </para>
/// </remarks>
internal sealed class FanCurvePresetApplier : IFanPresetApplier, IFanCurveApplier
{
    private readonly FanCurvePump _pump;
    private readonly IProtocolFacts _facts;
    private readonly IReadOnlyList<SensorId> _criticalSensors;

    public FanCurvePresetApplier(
        FanCurvePump pump,
        IProtocolFacts facts,
        IReadOnlyList<SensorId> criticalSensors)
    {
        ArgumentNullException.ThrowIfNull(pump);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(criticalSensors);

        if (criticalSensors.Count == 0)
        {
            // 与 FanCurvePump 同口径：空集合让"取温"恒失败，预设永远只停在"已启用、未写入"。
            throw new ArgumentException("关键传感器集合不能为空。", nameof(criticalSensors));
        }

        _pump = pump;
        _facts = facts;
        _criticalSensors = criticalSensors;
    }

    /// <inheritdoc />
    public double? EvaluateFirstDuty(string presetKey)
    {
        if (!FanCurvePresets.TryGet(presetKey, out var preset))
        {
            return null;
        }

        // 取最热关键温度：散热优先，与泵的取温规则一致（宁吵不过热）——
        // 两处口径分叉会让"首拍值"与"下一拍值"跳档。
        var temp = SelectHottestCritical(_facts.LatestReadings);
        if (temp is null)
        {
            return null;
        }

        var evaluator = new FanCurveEvaluator(preset.Curve, preset.HysteresisC, preset.MinStartupPercent);
        return evaluator.Evaluate(temp.Value);
    }

    /// <inheritdoc />
    public void Arm(string presetKey)
    {
        if (!FanCurvePresets.TryGet(presetKey, out var preset))
        {
            throw new ArgumentException("未知预设键：" + presetKey, nameof(presetKey));
        }

        // Enabled=true：op 本身就是"启用这条曲线"的用户显式动作（SDS §7.7 的二次确认
        // 由"先 takeover、再选档"的两步交互承担）；出厂默认 profile 仍是 Enabled=false。
        _pump.SwapCurve(new FanCurveService(new FanCurveProfile(
            FanCurveProfile.CurrentVersion,
            preset.Name,
            preset.Points,
            preset.HysteresisC,
            preset.MinStartupPercent,
            Enabled: true)));
    }

    private double? SelectHottestCritical(IReadOnlyList<SensorReading> readings)
    {
        double? hottest = null;
        foreach (var reading in readings)
        {
            if (!_criticalSensors.Contains(reading.Id))
            {
                continue;
            }

            if (reading.Value is not { } value || !double.IsFinite(value))
            {
                continue;
            }

            if (hottest is null || value > hottest.Value)
            {
                hottest = value;
            }
        }

        return hottest;
    }

    /// <inheritdoc />
    public double? EvaluateFirstDuty(IReadOnlyList<FanCurvePoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);

        // 与预设路径同一套口径（滞回 2 ℃、最低启动 15 %）：同一条 1 Hz 泵会接着用其中一种
        // 参数持续求值，首拍若用另一组参数，用户会看到"刚应用时的占空比"与"一秒后的占空比"跳档。
        var evaluator = new FanCurveEvaluator(
            new FanCurve(points),
            FanCurveEvaluator.DefaultHysteresisC,
            FanCurvePresets.MinStartupPercent);

        var temp = SelectHottestCritical(_facts.LatestReadings);
        return temp is null ? null : evaluator.Evaluate(temp.Value);
    }

    /// <inheritdoc />
    public void Arm(IReadOnlyList<FanCurvePoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);

        // Name 只给人看（profile 落盘/诊断），不参与任何判断；用户曲线没有档位名，
        // 故意不用"安静/平衡/性能"——那会让日志里的曲线来源看起来是三档预设之一。
        _pump.SwapCurve(new FanCurveService(new FanCurveProfile(
            FanCurveProfile.CurrentVersion,
            "自定义",
            points,
            FanCurveEvaluator.DefaultHysteresisC,
            FanCurvePresets.MinStartupPercent,
            Enabled: true)));
    }
}

/// <summary>
/// <see cref="IFirmwareTakeoverRequestor"/> 的生产实现：向控制循环投递既有的
/// <see cref="FirmwareTakeoverEvent"/>（<c>fan.default</c> 写成功后的状态收敛，SDS #109）。
/// </summary>
/// <remarks>
/// 只做投递、不改任何状态逻辑——Manual → Auto 的迁移完全由既有状态机分支完成
/// （<see cref="ControlCoordinator"/> 的 FirmwareTakeoverEvent 行，requiresFallback:false）。
/// </remarks>
internal sealed class ControlWorkerFirmwareTakeoverRequestor : IFirmwareTakeoverRequestor
{
    private readonly ControlWorker _worker;
    private readonly TimeProvider _time;

    public ControlWorkerFirmwareTakeoverRequestor(ControlWorker worker, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(worker);
        ArgumentNullException.ThrowIfNull(time);
        _worker = worker;
        _time = time;
    }

    /// <inheritdoc />
    public ValueTask<ControlPostResult> PostFirmwareTakeoverAsync(CancellationToken ct) =>
        _worker.PostAsync(new FirmwareTakeoverEvent(_time.GetUtcNow()), ct);

    public Task<ErrorCode> ReturnByUserAsync(IFanControlProvider fan, int? channel, CancellationToken ct) =>
        _worker.ReturnByUserAsync(channel, ct);

    public ValueTask<ControlPostResult> PostHandoffFailureAsync(CancellationToken ct) =>
        _worker.PostAsync(new WriteFailedEvent(_time.GetUtcNow()), ct);
}
