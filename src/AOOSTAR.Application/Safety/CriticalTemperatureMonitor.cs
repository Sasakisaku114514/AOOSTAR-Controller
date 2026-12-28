using AOOSTAR.Domain;

namespace AOOSTAR.Application.Safety;

/// <summary>
/// 关键温度「是否已满足再入窗口」的组装器：把每拍读数折算成
/// <see cref="ControlContext.CriticalTempsValid"/>。
/// </summary>
/// <remarks>
/// <para>
/// <b>它为什么存在</b>：状态机（<see cref="ControlCoordinator"/>）按设计<b>不持时钟、不累计时间</b>，
/// 只消费一个布尔量。<c>ControlContext</c> 的 remarks 明确写着「重组窗口是 ControlWorker 的强制义务」。
/// 这条义务需要一个有状态的组件来承担，并且要被 <c>TelemetryPump</c> 与 <c>ControlWorker</c>
/// 两个线程共享 —— 就是本类。
/// </para>
/// <para>
/// <b>按状态选窗口（不可统一成 30 s）</b>：
/// <list type="bullet">
/// <item><see cref="ControlState.Locked"/> → <see cref="SafetyPolicy.ManualUnlockValidDuration"/>（30 s）。
/// 解锁是"重新把手动控制权交给用户"，必须确认温度真的稳住了，否则用户一点解锁就再次触发回退，
/// 形成"解锁—回退"抖动。</item>
/// <item><see cref="ControlState.Auto"/> 首次接管可使用连续两次新采样。发生断档、休眠或回退后，
/// 按 <see cref="SafetyPolicy.ReentryValidDuration"/> 检查连续有效时间。</item>
/// <item><see cref="ControlState.Manual"/> → <b>只要"此刻有效"</b>，<b>不等任何窗口</b>。
/// 理由：Manual 下温度失效是回退的触发条件（SDS §6.3「最高优先级」），
/// 若这里也要求"连续 30 s 有效"，那么温度刚坏掉的那一刻会返回 false —— 这是对的；
/// 但真正的危险在另一头：如果实现成"必须连续 30 s 有效才算 valid"，
/// 那么一个刚进 Manual、有效时长才 3 s 的用户会在下一拍被误判为"温度失效"而强制回退。
/// 所以 Manual 用的不是"窗口"，而是"即时有效性"，判定必须<b>立刻</b>跟随失效，
/// 不能有 30 s 的滞后或前置要求。</item>
/// </list>
/// </para>
/// <para>
/// <b>边界语义（半开/闭区间必须钉死）</b>：
/// <list type="bullet">
/// <item>连续有效时长用<b>闭区间</b>：<c>now - validSince &gt;= 窗口</c> 即满足。
/// 依据是 SDS §3.6 迁移矩阵原文「温度连续有效 <b>≥</b> 30 s」—— 恰好 30.000 s 就应当放行；
/// 用 <c>&gt;</c> 会让"30 s 稳定窗口"实际变成"30 s + 一拍"，与规格不符，
/// 且在 1 Hz 采样下会稳定地多等一拍。</item>
/// <item>读数新鲜度用<b>与 <see cref="ReadingStateMachine.IsStale"/> 相同的口径</b>：
/// <c>now - timestamp &gt; StaleTimeout</c> 才判陈旧（等号算新鲜）。
/// 两处口径必须一致，否则会出现"读数状态机说 Supported、温度监视器说失效"的分裂判定。</item>
/// </list>
/// </para>
/// <para>
/// <b>连续有效时长的起点</b>是「<b>第一次连续有效的那一拍</b>」，不是"上一拍"。
/// 中间任何一拍无效即清零重计 —— 若只在"上一次有效"上累加，稀疏采样（比如 10 s 才来一拍）
/// 会让 3 拍就凑够 30 s，而实际上中间 20 s 根本没有数据。
/// </para>
/// <para>
/// <b>陈旧数据不得"沿用上一次的结论"</b>：即使 <c>validSince</c> 很老，只要最近一拍已经超过
/// <see cref="SafetyPolicy.StaleTimeout"/>，就必须判为不满足。否则采样线程停摆 10 分钟后，
/// 一个十分钟前的"有效"标记仍然允许用户进入手动 —— 这正是 §3.3 规则 4 要防的"拿不存在的读数做决策"。
/// </para>
/// <para>
/// <b>线程安全</b>：<c>TelemetryPump</c> 每拍 <see cref="Record"/>，<c>ControlWorker</c> 在每次
/// <c>Handle</c> 前 <see cref="IsSatisfied"/>，两者不同线程。用 <see langword="lock"/>：
/// 临界区只有几次比较与一次列表赋值，没有 IO；读写都必须互斥（读到的 <c>validSince</c> 与
/// <c>lastAt</c> 必须来自同一拍，否则会出现"起点是新的、时刻是旧的"这种不自洽）。
/// </para>
/// </remarks>
public sealed class CriticalTemperatureMonitor
{
    private readonly object _gate = new();
    private readonly IReadOnlyList<SensorId> _critical;
    private readonly SafetyPolicy _policy;

    private IReadOnlyList<SensorId> _lastInvalid = Array.Empty<SensorId>();
    private DateTimeOffset? _validSince;
    private DateTimeOffset? _lastRecordAt;
    private DateTimeOffset? _oldestSample;
    private bool _lastRoundValid;
    private bool _cleanStart = true;

    /// <summary>创建监视器。</summary>
    /// <param name="critical">
    /// 关键传感器集合。<b>从构造参数传入、不在此硬编码</b>：它是 <c>capability.json</c> / 平台配置的一部分，
    /// 写死会让"换 SKU 只改配置"这条承诺失效。正常应由 <see cref="SafetyPolicy.CriticalSensors"/> 传入。
    /// </param>
    /// <param name="policy">安全策略（取 <see cref="SafetyPolicy.StaleTimeout"/> 与两个窗口）。</param>
    /// <exception cref="ArgumentException">关键传感器集合为空。</exception>
    /// <remarks>
    /// <para>
    /// <b>本类不持时钟</b>：所有时刻都由调用方传入。这不是"图省事"——
    /// <c>TelemetryPump</c> 记录的时间戳与 <c>ControlWorker</c> 判定的 <c>now</c> 必须来自
    /// <b>同一个</b> <c>TimeProvider</c>，否则 30 s 窗口会横跨两个时间基准；
    /// 把时钟留在调用方，这个约束就是可见的（构造处必须传同一个实例）。
    /// </para>
    /// <para>
    /// <b>空集合为什么必须抛（M4 修订 A4）</b>：整条温度安全链路只在这一个地方判"关键温度是否有效"。
    /// 若集合为空，<see cref="Record"/> 每一拍都会得到"全部有效"（没有可判的传感器），
    /// 30 s 后窗口无条件满足 —— 用户可以在<b>零温度依据</b>下进入手动，
    /// 而进入 Manual 之后也永远不会因为温度失效被拉回来（没有任何关键传感器能失效）。
    /// 这不是"配置少了一项"，而是把 SDS §6.3 的安全闸门静默拆掉了；
    /// 一个配错的 capability.json 就能做到这件事，所以必须在构造期炸出来，
    /// 而不是等到现场表现为"风扇再也不动"。空集合没有合法用途：
    /// 真要"没有关键温度"，正确做法是不构造本类，让上层显式拒绝进入 Manual。
    /// </para>
    /// </remarks>
    public CriticalTemperatureMonitor(IReadOnlyList<SensorId> critical, SafetyPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(critical);
        ArgumentNullException.ThrowIfNull(policy);

        if (critical.Count == 0)
        {
            // 消息写清"为什么"，因为它迟早会出现在现场日志里，而现场看到的症状只是"手动挡用不了"。
            throw new ArgumentException(
                "关键传感器集合是唯一的安全闸门，空集合等于关闭温度回退（SDS §6.3）。",
                nameof(critical));
        }

        _critical = critical.ToArray();
        _policy = policy;
    }

    /// <summary>关键传感器集合（只读）。回退执行器需要它（<c>SetFirmwareDefaultAsync(critical)</c>）。</summary>
    public IReadOnlyList<SensorId> Critical => _critical;

    /// <summary>最近一轮<b>无效</b>的关键传感器；全部有效时为空集合。</summary>
    /// <remarks>
    /// 供 <see cref="TempInvalidatedEvent.Bad"/> 使用 —— 回退与审计都要知道"坏的是哪一个"，
    /// 只报"温度失效"会让目标机上的诊断变成猜谜。
    /// </remarks>
    public IReadOnlyList<SensorId> LastInvalid
    {
        get
        {
            lock (_gate)
            {
                return _lastInvalid;
            }
        }
    }

    /// <summary>记录一轮采样（由 <c>TelemetryPump</c> 每拍调用）。</summary>
    /// <param name="at">采样时刻（必须与时钟同源）。</param>
    /// <param name="readings">本轮全部读数；关键传感器缺失即视为无效。</param>
    /// <remarks>
    /// <b>迟到的帧一律丢弃（M4 修订 B3）</b>：比最近一次记录更早的帧不得改变"本轮是否有效"的结论。
    /// 原先只保护了 <c>validSince</c> 不被拉回，<c>_lastRoundValid</c> 却会被一个迟到的旧帧覆盖：
    /// 先记 t=31 失效（Manual 下这意味着必须回退），再记 t=11 有效，判据就变回"有效"，
    /// 回退被一个乱序包抹掉。采样线程与 IPC 回调不同线程、设备门也可能重排，
    /// 因此这条保护必须覆盖<b>全部</b>字段，而不只是一个。
    /// </remarks>
    public void ResetWindow()
    {
        lock (_gate)
        {
            _validSince = null;
            _lastRoundValid = false;
            _cleanStart = false;
            _lastRecordAt = null;
            _oldestSample = null;
            _lastInvalid = _critical;
        }
    }

    public void Record(DateTimeOffset at, IReadOnlyList<SensorReading> readings)
    {
        ArgumentNullException.ThrowIfNull(readings);

        lock (_gate)
        {
            if (_lastRecordAt is { } last && at < last)
            {
                // 迟到帧：整帧丢弃（不更新 validSince / lastRoundValid / lastInvalid / lastRecordAt）。
                return;
            }

            var oldest = at;
            var invalid = new List<SensorId>(_critical.Count);
            foreach (var id in _critical)
            {
                if (!IsUsable(id, readings, at, ref oldest))
                {
                    invalid.Add(id);
                }
            }

            // 时刻只前进：这里已保证 at >= last，等号（同一时刻重复记录）允许覆盖，
            // 因为那通常是同拍的补充帧，而不是乱序。
            if (_lastRecordAt is { } previous && at - previous > _policy.StaleTimeout)
            {
                _cleanStart = false;
                _validSince = null;
            }
            _lastRecordAt = at;
            _oldestSample = oldest;

            _lastRoundValid = invalid.Count == 0;
            if (!_lastRoundValid) _cleanStart = false;
            _lastInvalid = invalid.Count == 0 ? Array.Empty<SensorId>() : invalid.ToArray();

            if (_lastRoundValid)
            {
                // 起点 = 第一次连续有效的那一拍（不是"上一拍"）。
                _validSince ??= at;
            }
            else
            {
                // 中间断一拍即清零重计。
                _validSince = null;
            }
        }
    }

    /// <summary>
    /// 按当前状态给出 <see cref="ControlContext.CriticalTempsValid"/>。
    /// </summary>
    /// <param name="state">当前控制状态（决定用哪个窗口）。</param>
    /// <param name="now">判定时刻。</param>
    /// <param name="initialEntry">服务启动后首次进入手动控制，期间未触发保护。</param>
    public bool IsSatisfied(ControlState state, DateTimeOffset now, bool initialEntry = false)
    {
        lock (_gate)
        {
            if (!IsFresh(now))
            {
                // 无数据、或最近一拍已经超出 StaleTimeout：一律不满足。
                return false;
            }

            return state switch
            {
                // Manual：无窗口，只要求"此刻有效"——失效必须立刻反映，不能滞后 30 s（见类型注释）。
                ControlState.Manual => _lastRoundValid,
                // A clean first start needs two distinct samples from every critical sensor.
                // Repeated cached values, gaps, suspend and fault recovery retain the full window.
                ControlState.Auto => WindowElapsed(_policy.ReentryValidDuration, now) ||
                    (initialEntry && _cleanStart && _validSince is { } first && _oldestSample > first && _lastRecordAt > first),
                ControlState.Locked => WindowElapsed(_policy.ManualUnlockValidDuration, now),
                _ => false,
            };
        }
    }

    /// <summary>
    /// 「此刻关键温度是否全部有效」的即时判定（供 <c>state.get</c> 的降级标记与诊断用）。
    /// </summary>
    public bool IsCurrentlyValid(DateTimeOffset now)
    {
        lock (_gate)
        {
            return IsFresh(now) && _lastRoundValid;
        }
    }

    /// <summary>
    /// 在已持有 <c>_gate</c> 时判定最近一拍的陈旧性（等号算新鲜，与 §3.5 一致）。
    /// </summary>
    /// <remarks>
    /// <b>时间戳在未来也判不新鲜</b>（N33，与 <c>ReadingStateMachine.IsStale</c> 同口径）：
    /// 只看"过去多久"会让一次时钟回拨把最后一拍永久冻结在"刚刚读过"——关键温度保护
    /// 会拿着一个十年前的读数继续放行。容忍窗口取一个 <c>StaleTimeout</c>，吸收正常抖动。
    /// </remarks>
    private bool IsFresh(DateTimeOffset now)
    {
        if (_lastRecordAt is not { } at)
        {
            return false;
        }

        if (_oldestSample is { } oldest && now - oldest > _policy.StaleTimeout) return false;
        var age = now - at;
        return age >= -_policy.StaleTimeout && age <= _policy.StaleTimeout;
    }

    /// <summary>在已持有 <c>_gate</c> 时判定连续有效时长是否已达窗口（闭区间，见类型注释）。</summary>
    private bool WindowElapsed(TimeSpan window, DateTimeOffset now) =>
        _validSince is { } since && now - since >= window;

    /// <summary>单个关键传感器在这一轮是否可用。</summary>
    /// <remarks>
    /// 四个条件缺一不可：①读数存在；②<see cref="SensorReading.Value"/> 非 <c>null</c>；
    /// ③可参与运算（<c>NaN</c>/<c>±Infinity</c> 与 <c>null</c> 同义，SDS §3.3 规则 4）；
    /// ④读数自身新鲜。第 ① 条覆盖"关键传感器根本不在这一帧里"——与
    /// <see cref="SafetyPolicy.IsCriticalSensorUsable"/> 的口径一致：缺失不等于可用。
    /// </remarks>
    private bool IsUsable(SensorId id, IReadOnlyList<SensorReading> readings, DateTimeOffset at, ref DateTimeOffset oldest)
    {
        SensorReading? found = null;
        foreach (var reading in readings)
        {
            if (reading.Id == id)
            {
                found = reading;
                break;
            }
        }

        if (found is null || found.Value is null || !double.IsFinite(found.Value.Value))
        {
            return false;
        }

        if (found.Timestamp < oldest) oldest = found.Timestamp;
        return !ReadingStateMachine.IsStale(found.Timestamp, at, _policy.StaleTimeout);
    }
}
