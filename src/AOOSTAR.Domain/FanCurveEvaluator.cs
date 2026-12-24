namespace AOOSTAR.Domain;

/// <summary>
/// 风扇曲线求值器（SDS §7.1 / §7.2，修订 #97）：<b>有状态</b>的曲线选择器。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么单独成类，而不是给 <see cref="FanCurve"/> 加求值方法</b>：<see cref="FanCurve"/> 是
/// 「构造即可信」的配置对象（点集合法性 + 点间斜率），必须能被持久化层、UI 与多个测试无副作用地共享；
/// 求值却必须记住「上一拍落在哪一档」才能做滞回，这份状态属于控制环，不属于配置。
/// 两者混在一个类型里，会让同一个曲线实例被两处引用时共享隐式状态。故 <see cref="FanCurve"/>
/// 一行不改（裁决 #97），求值放在这里。
/// </para>
/// <para>
/// <b>阶梯保持，不插值</b>（裁决 A-5）：<c>Temp ∈ [P[i].TempC, P[i+1].TempC)</c> → <c>P[i].DutyPercent</c>；
/// 低于首点用首档，高于末点用末档。线性插值会产出未经验证的中间占空比（P0-R1 只验证 20/50/80/100 %
/// 四点），未验证的占空比意味着未知的风扇转速与噪声表现。
/// </para>
/// <para>
/// <b>为什么这里不做时间域限速</b>：<c>maxSlopePerDegree</c> 是<b>点间斜率</b>校验（%/℃），与时间无关；
/// 时间域限速（<see cref="FanLimits.MaxStepPerSecond"/>）由适配器在「当前实际值 → 目标值」之间按真实
/// 间隔执行。控制环是 1 Hz 固定节拍，若这里再按「每拍最多变 N %」夹一次，两处各夹一次就是双重限速：
/// 实际响应用两倍时间才到位；更糟的是滞回与限速叠加后「评估器以为在 75 %、硬件还停在 45 %」，
/// 档位判断与实际下发值长期不一致。另一个理由是：本类<b>没有时钟</b>——纯求值才能用
/// 「给定温度 → 期望占空比」的确定性用例覆盖，一旦引入时间就变成不可复现的状态机。
/// </para>
/// <para>
/// <b>最低启动占空比只在输出端生效</b>（SDS §7.2）：<c>duty = max(duty, minStartupPercent)</c>，
/// 再夹到 [1,100]。它<b>不进</b> <see cref="FanLimits"/>：那会让 <see cref="FanCurve.Validate"/>
/// 报「占空比超出限值范围 [20,100]」，把「界面策略」说成「设备限值」，语义被污染，
/// 而且改这个数值会连带改变点集是否合法的判定。实测最低有效占空比 15 % 固化在
/// <see cref="DefaultMinStartupPercent"/>。
/// </para>
/// <para>
/// <b>线程模型：单线程假设，无锁。</b>本实例由控制环单线程持有（每拍 <see cref="Evaluate"/> 一次），
/// 不跨线程共享、不入并发容器。若将来要诊断页读当前档位，应复制快照而不是直接读
/// <see cref="LastBandIndex"/>——为了一个纯计算类引入锁，会把它拖进线程语义，得不偿失。
/// </para>
/// </remarks>
public sealed class FanCurveEvaluator
{
    /// <summary>默认滞回带宽（℃）。SDS §7.2：降档需 <c>Temp &lt; P[i].TempC - 2.0</c>。</summary>
    public const double DefaultHysteresisC = 2.0;

    /// <summary>
    /// 默认最低启动占空比（%）= <b>15</b>：实测「地板转速」对应的占空比上沿。
    /// 在输出端抬高，避免下发物理上转不动（或被固件立刻夺回）的极低占空比。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>本机型实测（AOOSTAR G-FLIP / IT8613E，2026-11-01，370 上 FanGate <c>hold</c>，
    /// 1 Hz 持续重写、每档 12 s 取中位）</b>：1 %～15 % 全部落在同一地板 ≈314 rpm，
    /// 16 % 已跳到 393 rpm。即 <b>15 % 是地板的上沿</b>；同转速下取平台最高值，
    /// 对单机差异与风扇老化最鲁棒。
    /// </para>
    /// <para>
    /// <b>抗夺回裕度来自「1 Hz 持续重写」，不来自 duty 高低</b>：单次写入后数秒内会被 EC 固件
    /// 夺回（此时读到的 ≈1500 rpm 是<b>固件自己的曲线</b>，不是 1 % 的真实转速）；
    /// 维持 1 Hz 重写时稳态就是 314 rpm。
    /// </para>
    /// <para>
    /// 因此「低占空比转速不归零」是<b>预期行为</b>（设计不含停转功能），不得作为 stall/异常
    /// 判定依据；真正需要报警的只有「EC 在报数但转速为 0」的异常态（由 F-3 兜底判据覆盖）。
    /// </para>
    /// </remarks>
    public const double DefaultMinStartupPercent = 15.0;

    /// <summary>
    /// 占空比绝对下界：0 % 是停转（散热失效态），不是合法占空比，故永不下发。
    /// </summary>
    /// <remarks>
    /// 本机型（G-FLIP / IT8613E）实测地板转速 ≈314 rpm 对应 duty ≤ 15 %，故 1 % 是
    /// 「能下发的最低值」而不是「停转指令」——只是它<b>不保证被维持</b>：不重写时数秒内
    /// 会被 EC 固件夺回（≈1500 rpm 为固件态），1 Hz 持续重写才稳定在 314 rpm。
    /// 低 duty 不归零属预期设计，不构成缺陷，也不应触发任何异常处理或告警。
    /// </remarks>
    public const double MinDutyPercent = 1.0;

    /// <summary>占空比绝对上界。</summary>
    public const double MaxDutyPercent = 100.0;

    private readonly FanCurve _curve;
    private readonly double _hysteresisC;
    private readonly double _minStartupPercent;

    private int _lastBandIndex = -1;

    /// <summary>创建一个求值器。</summary>
    /// <param name="curve">已通过配置期校验的曲线（结构不变量在 <see cref="FanCurve"/> 构造期已保证）。</param>
    /// <param name="hysteresisC">降档滞回带宽（℃），必须为 <c>[0, +∞)</c> 内的有限值。</param>
    /// <param name="minStartupPercent">最低启动占空比（%），必须落在 <c>[1,100]</c>。</param>
    /// <exception cref="ArgumentNullException"><paramref name="curve"/> 为 null。</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="hysteresisC"/> 为负或非有限，或 <paramref name="minStartupPercent"/> ∉ [1,100]。
    /// </exception>
    /// <remarks>
    /// 越界参数<b>必须抛异常</b>，不得静默兜底成默认值：SDS §7.2 的加载校验要求
    /// 「<c>minStartupPercent ∉ [1,100]</c> → 拒绝加载并回落默认」。若这里悄悄改成 15，
    /// 上层「已拒绝加载」的判断就失去依据，用户配错的值会被静默替换成另一个值继续下发硬件——
    /// 排障时看到的配置与实际生效值不一致，比直接失败更难定位。
    /// </remarks>
    public FanCurveEvaluator(
        FanCurve curve,
        double hysteresisC = DefaultHysteresisC,
        double minStartupPercent = DefaultMinStartupPercent)
    {
        ArgumentNullException.ThrowIfNull(curve);

        // 取反比较：NaN 参与比较恒为 false，因此 NaN 自然落入拒绝分支。
        if (!(hysteresisC >= 0.0) || !double.IsFinite(hysteresisC))
        {
            throw new ArgumentOutOfRangeException(
                nameof(hysteresisC),
                hysteresisC,
                "滞回带宽必须为 [0, +∞) 内的有限值");
        }

        if (!(minStartupPercent >= MinDutyPercent) || !(minStartupPercent <= MaxDutyPercent))
        {
            throw new ArgumentOutOfRangeException(
                nameof(minStartupPercent),
                minStartupPercent,
                $"最低启动占空比必须在 [{MinDutyPercent}, {MaxDutyPercent}]");
        }

        _curve = curve;
        _hysteresisC = hysteresisC;
        _minStartupPercent = minStartupPercent;
    }

    /// <summary>曲线（只读，用于诊断与理由拼装）。</summary>
    public FanCurve Curve => _curve;

    /// <summary>当前所处档位索引（对应 <see cref="FanCurve.Points"/>）；<c>-1</c> = 尚未求值或刚复位。</summary>
    public int LastBandIndex => _lastBandIndex;

    /// <summary>
    /// 求值一拍：给定温度，返回应当下发的占空比（已抬到最低启动值并夹到 [1,100]）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>升档立即、降档滞回</b>：温度越过上边界立刻升档（散热优先——延迟加档等于放任过热）；
    /// 降档必须满足 <c>Temp &lt; P[i].TempC - hysteresisC</c> 才回落到 <c>P[i-1]</c>，
    /// 否则温度在单一阈值上下 ±0.1 ℃ 抖动就会让风扇反复快慢切换（可听、且磨损）。
    /// </para>
    /// <para>
    /// <b>温度非有限（NaN/±Inf）→ 直接请求满速，且不推进档位状态</b>：NaN 参与比较恒为 false，
    /// 若放行会一路落到首档（低占空比）——即「拿一个不存在的读数做决策并要求降速」，
    /// 与 SDS §3.3 规则 4 相反。此处按散热优先返回 <see cref="MaxDutyPercent"/>；
    /// 档位不动，是为了让读数恢复后从原来的档位继续，而不是被一次坏读数重置成低档。
    /// </para>
    /// </remarks>
    public double Evaluate(double tempC)
    {
        if (!double.IsFinite(tempC))
        {
            return MaxDutyPercent;
        }

        var target = LocateBand(tempC);
        _lastBandIndex = ResolveBand(tempC, target);

        var duty = _curve.Points[_lastBandIndex].DutyPercent;

        // 先抬到最低启动值，再夹到绝对范围：启动下限是「能不能转起来」的问题，
        // 与曲线给出的值无关，因此必须在输出端合并，而不是改写曲线点。
        return Math.Clamp(Math.Max(duty, _minStartupPercent), MinDutyPercent, MaxDutyPercent);
    }

    /// <summary>丢弃滞回状态：下一次 <see cref="Evaluate"/> 直接按温度落到对应档位。</summary>
    /// <remarks>
    /// <b>取得 lease、切换曲线、回退（交还固件）之后必须调用。</b>滞回判据依赖「上一拍在哪一档」：
    /// 换了曲线后点集与温度边界全变了，旧索引不再指向同一条边（曲线 A 的第 2 档与曲线 B 的第 2 档
    /// 可能相差几十 ℃），残留索引会让第一拍要么锁在过高档位（吵、费电），要么因为「降档需要
    /// <c>Temp &lt; P[i].TempC - h</c>」而卡在高位下不来。回退后同理：这段时间硬件由固件控制，
    /// 用户再次接管时必须从「此刻温度该给的档位」重新开始，而不是从几小时前的档位慢慢滑回去。
    /// </remarks>
    public void Reset() => _lastBandIndex = -1;

    /// <summary>按阶梯语义定位温度所属档位（不含滞回）：最高满足 <c>Temp &gt;= P[i].TempC</c> 的 <c>i</c>。</summary>
    private int LocateBand(double tempC)
    {
        // 点数上限 8（FanCurve.MaxPoints），从高往低线性找即可，无需二分。
        for (var i = _curve.Points.Count - 1; i > 0; i--)
        {
            if (tempC >= _curve.Points[i].TempC)
            {
                return i;
            }
        }

        return 0;
    }

    /// <summary>叠加滞回：升档立即，降档逐档检查「已低于下边界减滞回」。</summary>
    private int ResolveBand(double tempC, int target)
    {
        if (_lastBandIndex < 0)
        {
            // 首次求值（或刚 Reset）：没有历史档位可保持，直接落到温度对应的档。
            return target;
        }

        if (target >= _lastBandIndex)
        {
            return target;
        }

        // 逐档回退：每一道边都要过自己的滞回判据，而不是"温度一低就直接回 target"。
        // 注意本循环<b>确实会在一次调用内连降多档</b>（陡降时每道边都同时满足），因此它不是
        // "防转速跳水"的机制——真正限制变化速率的是适配器按 FanLimits.MaxStepPerSecond
        // 在「当前实际值 → 目标值」之间做的限速；本类只负责选档，不对时间域做任何承诺。
        var band = _lastBandIndex;
        while (band > target && tempC < _curve.Points[band].TempC - _hysteresisC)
        {
            band--;
        }

        return band;
    }
}
