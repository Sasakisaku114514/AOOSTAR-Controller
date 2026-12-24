using AOOSTAR.Domain;

namespace AOOSTAR.Application.Control;

/// <summary>
/// 一拍曲线求值的结论（SDS §7.1 下发段之前的最后一个纯逻辑产物）。
/// </summary>
/// <param name="DutyPercent">应当下发的占空比（已含最低启动与 [1,100] 夹取）。</param>
/// <param name="Reason">可审计的理由文本（档位 + 是否被最低启动占空比抬高），供日志与 UI 显示。</param>
public sealed record FanCurveDecision(double DutyPercent, string Reason);

/// <summary>
/// 风扇曲线的应用层编排（SDS §7.1：选择器 → 下发）：把温度折成「下发值 + 理由」。
/// </summary>
/// <remarks>
/// <para>
/// <b>本类不碰硬件，也不引用 <c>IFanControlProvider</c></b>。写硬件需要 lease、capability 闸、
/// 设备访问锁与时间域限速，全是「有副作用的执行」；把它们混进求值路径，就会让
/// 「给定温度该给多少占空比」这件纯逻辑无法脱离真实机器测试（A 类用例）。
/// 调用方拿到 <see cref="FanCurveDecision"/> 后自行决定下发、限速与失败处理。
/// </para>
/// <para>
/// <b>为什么不在这里判断「能不能写」</b>：SDS §7.3 的执行前置（<c>Enabled</c> ∧ capability ∧ lease ∧
/// 未检测到固件接管）属于控制环的准入逻辑，其中三项本类无从得知。本类只回答
/// 「<c>Enabled</c> 为真时曲线此刻要求多少」，其余拦截交给控制环——一处判断，一处唯一。
/// </para>
/// <para>
/// <b>线程模型</b>：单线程（控制环）。<see cref="FanCurveEvaluator"/> 的滞回状态无锁，
/// 跨线程共享会让「上一拍在第 2 档」这件事在任何一次并发求值后失去意义。
/// </para>
/// </remarks>
public sealed class FanCurveService
{
    private readonly FanCurveProfile _profile;
    private readonly FanCurve _curve;
    private readonly FanCurveEvaluator _evaluator;

    /// <summary>用一条已校验的曲线配置创建服务。</summary>
    /// <param name="profile">曲线配置（含启用位）。</param>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> 为 null。</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="profile"/> 未通过 <see cref="FanCurveProfile.Validate"/>（配置期错误，快速失败）。
    /// </exception>
    /// <remarks>
    /// 这里主动让非法配置炸掉，而不是「带着坏配置继续跑」：一旦放过，越界的
    /// <c>MinStartupPercent</c> 会在构造 <see cref="FanCurveEvaluator"/> 时抛异常，
    /// 而那时可能已经在控制环的节拍里——抛点离错误来源越远，越难定位。
    /// </remarks>
    public FanCurveService(FanCurveProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var validation = profile.Validate();
        if (!validation.IsValid)
        {
            throw new ArgumentException(
                "曲线配置不合法：" + string.Join("；", validation.Errors),
                nameof(profile));
        }

        _profile = profile;
        _curve = new FanCurve(profile.Points);
        _evaluator = new FanCurveEvaluator(_curve, profile.HysteresisC, profile.MinStartupPercent);
    }

    /// <summary>当前配置是否启用曲线接管。</summary>
    public bool IsEnabled => _profile.Enabled;

    /// <summary>
    /// 求值一拍。
    /// </summary>
    /// <returns>
    /// 启用时返回下发目标与理由；<b>未启用时返回 <see langword="null"/></b>。
    /// </returns>
    /// <remarks>
    /// <b>返回 <see langword="null"/> 而不是「原样返回当前占空比」</b>：交还固件是一个动作
    /// （调用方必须走 <c>SetDefaultAsync</c>），不是一个数值。若这里返回一个具体占空比，
    /// 调用方就无法区分「曲线要求 30 %」与「曲线关着」，最终会把「已关闭」当成「要求 30 %」下发，
    /// 让关闭开关失效——而这种失效只在真机上表现为「关了还在控制风扇」。
    /// </remarks>
    public FanCurveDecision? Tick(double tempC)
    {
        if (!_profile.Enabled)
        {
            return null;
        }

        var duty = _evaluator.Evaluate(tempC);

        return new FanCurveDecision(
            duty,
            double.IsFinite(tempC)
                ? DescribeBand(duty)
                : "温度读数非有限（NaN/Inf）：按散热优先请求满速，档位状态不推进");
    }

    /// <summary>
    /// 复位选择器状态。取得 lease、切换曲线、回退（交还固件）之后<b>必须</b>调用，
    /// 否则第一拍会沿用旧曲线的档位索引（理由见 <see cref="FanCurveEvaluator.Reset"/>）。
    /// </summary>
    public void Reset() => _evaluator.Reset();

    private string DescribeBand(double dutyPercent)
    {
        var band = _evaluator.LastBandIndex;
        var point = _curve.Points[band];

        var text = FormattableString.Invariant(
            $"曲线档 {band + 1}/{_curve.Points.Count}（{point.TempC:0.#} ℃ → {point.DutyPercent:0.#} %）");

        return dutyPercent > point.DutyPercent
            ? text + FormattableString.Invariant(
                $"；已抬到最低启动 {_profile.MinStartupPercent:0.#} %")
            : text;
    }
}
