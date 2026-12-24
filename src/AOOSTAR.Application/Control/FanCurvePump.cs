using System.Threading.Channels;
using AOOSTAR.Application.Lease;
using AOOSTAR.Application.State;
using AOOSTAR.Application.Telemetry;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Control;

/// <summary>
/// 曲线泵的生命周期窄接口（M7b1 方案 C）：宿主装配件只看得到「启停」，看不到内部事实源。
/// </summary>
/// <remarks>
/// 放在 <c>AOOSTAR.Application.Control</c> 而不是 AgentService：组合根的 <c>HostParts</c>
/// 要用它做装配自检点名，而宿主程序集引用应用层（分层方向不允许反向）。
/// </remarks>
public interface IFanCurveLoop
{
    /// <summary>启动 1 Hz 节拍。幂等：已在运行时原样返回（评审裁决：Start/Stop 幂等）。</summary>
    Task StartAsync(CancellationToken ct);

    /// <summary>停止节拍。幂等：未启动时原样返回。</summary>
    Task StopAsync();
}

/// <summary>
/// 风扇曲线泵（SDS §7 / 评审方案 C）：自有 1 Hz 节拍消费采样帧，
/// 每拍经 <b>§7.3 四道门</b>自查后，把曲线求值结果经
/// <see cref="ControlWorker.SetManualTargetAsync"/> 下发——「虚拟手动源」。
/// </summary>
/// <remarks>
/// <para>
/// <b>下发唯一入口（评审护栏）</b>：本类只依赖 <see cref="ControlWorker"/>，
/// <b>不引用 <c>IFanControlProvider</c></b>。曲线写复用 <c>SetManualTargetAsync</c>
/// 免费获得 lease/会话/回退中三重校验 + 写失败滑窗 + 适配器限斜率；
/// 直连 provider 会绕过这一切，形成第二套门逻辑分叉（评审明令禁止）。
/// </para>
/// <para>
/// <b>为什么帧通道有界（容量 2）且满时丢旧留新</b>：与 <c>TelemetryPump</c> 的 tick 通道
/// 同款论证——曲线决策只需要「现在多热」，采样停摆恢复后积压的历史帧没有价值；
/// 无界通道反而会逼出一串零间隔的旧温度决策。丢<b>旧</b>留<b>新</b>：最新的帧才代表「现在」。
/// </para>
/// <para>
/// <b>为什么 Reset 走挂起标志而不是直接调</b>：<see cref="FanCurveEvaluator"/> 无锁，
/// 状态只归控制环单线程（SDS §7.1）。lease 换手 / 回退 / 换曲线发生在 IPC、采样、宿主线程上，
/// 直接调 <see cref="FanCurveService.Reset"/> 会与泵线程的求值并发。因此挂点只置位，
/// 真正的 Reset 由泵线程在下一拍开头执行——不变量「evaluator 只被泵线程碰」保持完整。
/// </para>
/// <para>
/// <b>为什么不在这里做时间域限速</b>：SDS §7.1 明确限速归适配器（按「当前硬件读回值 ±
/// <c>MaxStepPerSecond</c>」按真实间隔执行）。应用层再夹一次就是双重限速——两处各夹一次，
/// 实际响应用两倍时间才到位，且「评估值」与「硬件值」会长期不一致。
/// </para>
/// <para>
/// <b>四道门的次序即 §7.3 原文</b>：Enabled ∧ capability Supported ∧ lease 有效 ∧ 非固件接管。
/// 每道门不通过都留一行固定原因（诊断钩子，非审计——曲线每拍都在跑，逐拍落审计链会把
/// 哈希链灌成心跳，SDS §3.6 同款教训）。第 4 道门用 <see cref="ControlWorker.State"/>：
/// 固件接管的全部收敛路径（<c>FirmwareTakeoverEvent</c> 等）都会把状态迁出 Manual，
/// 「State == Manual」就是「未检测到固件接管且处于软件控制」的现有事实源。
/// </para>
/// <para>
/// <b>永不投递 ControlEvent</b>：本类对控制环的全部影响就是那一次
/// <c>SetManualTargetAsync</c> 调用。温度失效 / 租约丢失等安全事件的投递义务
/// 属于 <c>SamplingBridge</c> 与 <c>HostTick</c>（既有链路），本类绝不重复投递——
/// 否则同一事实会有两个投递者，边沿语义（「只在变化那一拍投一次」）被破坏。
/// </para>
/// </remarks>
public sealed class FanCurvePump : IFanCurveLoop, IAsyncDisposable
{
    /// <summary>帧通道容量：2 帧余量（见类型注释；与 TelemetryPump 的 tick 通道同款）。</summary>
    public const int FrameCapacity = 2;

    /// <summary>节拍通道容量：2 拍余量（同款论证：慢拍恢复后不补采）。</summary>
    public const int TickCapacity = 2;

    /// <summary>节拍周期（1 Hz，SDS §7.1：Evaluator 状态只存在于控制环单线程的 1 Hz 节拍）。</summary>
    public static readonly TimeSpan DefaultPeriod = TimeSpan.FromSeconds(1);

    /// <summary><see cref="StopAsync"/> 等待循环退出的上界（用注入的时钟计时）。</summary>
    public static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    /// <summary>启动审计落盘失败后的重试间隔（拍）。</summary>
    /// <remarks>
    /// 60 拍 = 1 min：审计不可用通常是 HKLM 不可写或磁盘满这类运行期状态，可能在几秒内自愈；
    /// 但每次失败都要付一次注定失败的 IO，逐拍重试会把 1 Hz 节拍拖成 IO 节奏。
    /// </remarks>
    private const int AuditRetryInterval = 60;

    private readonly ControlWorker _worker;
    private readonly Func<LeaseView?> _currentLease;
    private readonly Func<bool> _capabilitySupported;
    private readonly HashSet<SensorId> _criticalSensors;
    private readonly Action<string>? _trace;
    private readonly Func<string, bool>? _audit;
    private readonly TimeProvider _time;
    private readonly TimeSpan _period;

    // 启动审计的进度：本轮的 curve-pump:start 成功一次后不再尝试（_startAuditRecorded=1）；
    // 失败只把倒计时重新装满，泵本身照常跑（N10 裁决：散热优先于留痕）。
    // 两个值都在 StartAsync 里复位——重启是新的生命周期，上一轮的成功结论不适用于这一轮。
    private int _startAuditRecorded;
    private int _startAuditCountdown;

    private readonly Channel<TelemetryFrame> _frames;
    private readonly Channel<byte> _ticks;

    // 曲线实例可被组合根在运行期换（profile 重载）。跨线程只做「整体替换引用」，
    // 读侧一律 Volatile.Read——读者永远看到某一版完整实例，不会看到半初始化对象。
    private FanCurveService _curve;

    // Reset 挂起标志：挂点（任意线程）置 1，泵线程在下一拍开头消费。
    private int _resetPending;

    private CancellationTokenSource? _cts;
    private ITimer? _timer;
    private Task? _loop;
    private int _running;
    private bool _disposed;

    /// <summary>创建曲线泵。</summary>
    /// <param name="curve">曲线服务（可经 <see cref="SwapCurve"/> 运行期替换）。</param>
    /// <param name="worker">控制编排者——下发的<b>唯一</b>入口。</param>
    /// <param name="currentLease">当前租约视图（组合根接 <c>LeaseService.Current</c>）。</param>
    /// <param name="capabilitySupported"><c>FR-06.fan.manual</c> 是否 Supported（运行期事实，与 ControlWorker 同源）。</param>
    /// <param name="criticalSensors">关键传感器集合（帧内取温的依据）；为空属配置错误，构造即抛（SDS #47 同口径）。</param>
    /// <param name="time">时钟，必须与其余组件同源（测试用假时钟）。</param>
    /// <param name="period">节拍周期，默认 1 s。</param>
    /// <param name="trace">诊断钩子：每拍的跳过原因与写结果各留一行固定串（非审计）。</param>
    /// <param name="audit">
    /// 审计落盘口（返回是否成功）。<b>失败不会停泵</b>——见 <see cref="EnsureStartAudit"/>。
    /// </param>
    public FanCurvePump(
        FanCurveService curve,
        ControlWorker worker,
        Func<LeaseView?> currentLease,
        Func<bool> capabilitySupported,
        IReadOnlyList<SensorId> criticalSensors,
        TimeProvider time,
        TimeSpan? period = null,
        Action<string>? trace = null,
        Func<string, bool>? audit = null)
    {
        ArgumentNullException.ThrowIfNull(curve);
        ArgumentNullException.ThrowIfNull(worker);
        ArgumentNullException.ThrowIfNull(currentLease);
        ArgumentNullException.ThrowIfNull(capabilitySupported);
        ArgumentNullException.ThrowIfNull(criticalSensors);
        ArgumentNullException.ThrowIfNull(time);

        if (criticalSensors.Count == 0)
        {
            // 收敛理由：空集合让「取温」恒失败，表现为「曲线永远不下发」且无一行日志指向原因。
            // 与 CriticalTemperatureMonitor 同口径（SDS #47）：配置错误在构造期炸掉。
            throw new ArgumentException("关键传感器集合不能为空。", nameof(criticalSensors));
        }

        _period = period ?? DefaultPeriod;
        if (_period <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(period), _period, "曲线节拍周期必须为正。");
        }

        _curve = curve;
        _worker = worker;
        _currentLease = currentLease;
        _capabilitySupported = capabilitySupported;
        _criticalSensors = new HashSet<SensorId>(criticalSensors);
        _time = time;
        _trace = trace;
        _audit = audit;

        _frames = Channel.CreateBounded<TelemetryFrame>(new BoundedChannelOptions(FrameCapacity)
        {
            SingleReader = true,
            SingleWriter = false,

            // DropOldest 的 TryWrite 恒成功：采样线程的 OnFrame 绝不阻塞（帧满丢旧留新）。
            FullMode = BoundedChannelFullMode.DropOldest,
            AllowSynchronousContinuations = false,
        });

        _ticks = Channel.CreateBounded<byte>(new BoundedChannelOptions(TickCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
            AllowSynchronousContinuations = false,
        });
    }

    /// <summary>曲线是否启用（第 1 道门的只读事实；A-9 守卫据此拒绝手动 <c>fan.set</c>）。</summary>
    public bool IsCurveEnabled => Volatile.Read(ref _curve).IsEnabled;

    /// <summary>节拍是否在运行（诊断用）。</summary>
    public bool IsRunning => Volatile.Read(ref _running) == 1;

    /// <summary>启动 1 Hz 节拍。幂等；<see cref="DisposeAsync"/> 之后调用抛 <see cref="ObjectDisposedException"/>。</summary>
    public Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // 幂等（评审裁决）：重复 Start 原样返回。与 TelemetryPump 的「重复启动抛」不同是刻意的：
        // 曲线泵的启停点嵌在采样循环适配层里，幂等让「采样重启」不需要先判断曲线泵的状态。
        if (Interlocked.Exchange(ref _running, 1) == 1)
        {
            return Task.CompletedTask;
        }

        // 每一次启动都是一个新的生命周期起点，所以审计进度必须在这里清零：
        // _startAuditRecorded 是「上一轮已经记过」的结论，留着它会让重启后的泵在审计链里
        // 没有任何起点记录（事后读起来像"泵只启动过一次、之后一直在跑"），
        // 而倒计时留着则会让重启后的第一拍先空等一轮重试间隔才落审计。
        Volatile.Write(ref _startAuditRecorded, 0);
        _startAuditCountdown = 0;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _cts = cts;

        // F1（X1 系审核必改）：排空 Stop 期间残留的帧/节拍。不排空的话，重启后第一拍会
        // 消费停机前的陈旧帧——用最坏无上限时龄的温度向硬件下发一次占空比（四道门拦不住，
        // 门里没有"帧新鲜度"概念）。第一帧到达后自然恢复求值，最多慢 1 s，对 1 Hz 曲线无影响。
        while (_frames.Reader.TryRead(out _))
        {
        }

        while (_ticks.Reader.TryRead(out _))
        {
        }

        // dueTime = period：不立刻打一拍。启动瞬间帧通道是空的，立刻打只会得到一条 no-frame；
        // 第一帧到达后的下一拍自然开始求值（最多慢 1 s，对 1 Hz 曲线无影响）。
        _timer = _time.CreateTimer(OnTick, state: null, _period, _period);

        // 令牌必须在这里捕获：闭包里读 _cts.Token 会在「StopAsync 已置空、线程池才跑 lambda」
        // 的窗口里抛 NRE（Start/Stop 幂等语义允许快速启停）。
        _loop = Task.Run(() => RunAsync(cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>停止节拍。幂等；未启动时原样返回。</summary>
    public async Task StopAsync()
    {
        var cts = _cts;
        if (cts is null)
        {
            return;
        }

        _cts = null;
        Volatile.Write(ref _running, 0);

        await cts.CancelAsync().ConfigureAwait(false);

        if (_timer is not null)
        {
            await _timer.DisposeAsync().ConfigureAwait(false);
            _timer = null;
        }

        var loop = _loop;
        _loop = null;
        if (loop is not null)
        {
            try
            {
                await loop.WaitAsync(StopTimeout, _time).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 收敛理由：这是本类自己发起的取消，属 StopAsync 的正常出口。
            }
            catch (TimeoutException)
            {
                // 收敛理由：循环卡死属缺陷，但停机路径不能因此挂死（与 TelemetryPump 的 B7④ 同口径）。
                // 留一行诊断让「服务停得慢」可查；线程本身由进程退出回收。
                Trace("curve-stop-timeout");
            }
        }

        cts.Dispose();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 采样泵每帧回调（组合根的帧出口多播调用）。<b>绝不阻塞</b>：它在采样循环线程上同步执行。
    /// </summary>
    /// <remarks>DropOldest 的 TryWrite 恒成功（帧满丢旧留新），因此这里没有任何等待路径。</remarks>
    public void OnFrame(TelemetryFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        _frames.Writer.TryWrite(frame);
    }

    /// <summary>
    /// 请求在下一拍开头复位选择器状态（挂点汇入口，任意线程可调、幂等）。
    /// </summary>
    /// <remarks>
    /// 组合根的三个挂点（lease 换手 / AfterHandle 的回退与离开手动与挂起唤醒 / 换曲线实例）
    /// 全部只调这里；真正的 Reset 在泵线程执行（线程模型见类型注释）。
    /// </remarks>
    public void RequestReset() => Interlocked.Exchange(ref _resetPending, 1);

    /// <summary>
    /// 运行期替换曲线实例（profile 重载）。新实例下一拍直接按温度落档（挂点 c）。
    /// </summary>
    /// <remarks>
    /// 新 <see cref="FanCurveService"/> 自带全新 evaluator，但 Reset 仍然显式执行：
    /// 它同时向旧实例兜底（若将来允许复用已预热实例，「旧档位跨曲线残留」就是静默缺陷），
    /// 并让「换曲线 = 状态清零」成为被钉死的显式不变量，而不是依赖构造函数的实现细节。
    /// </remarks>
    public void SwapCurve(FanCurveService next)
    {
        ArgumentNullException.ThrowIfNull(next);
        ObjectDisposedException.ThrowIf(_disposed, this);

        Volatile.Write(ref _curve, next);
        RequestReset();
        Trace("curve-swapped");
    }

    /// <summary>
    /// 执行一拍（公开给测试与诊断直驱；生产由内部 1 Hz 节拍调用）。
    /// </summary>
    /// <remarks>
    /// 单拍流水线（顺序即 §7.3）：复位挂起 → 取最新帧 → 取温 →
    /// 门1 Enabled（Tick 返回 null）→ 门2 capability → 门3 lease → 门4 非固件接管 → 写。
    /// 每个不 下发 的出口都留一行固定原因。
    /// </remarks>
    public async Task TickOnceAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // 首拍（不论通道里有没有帧）先确认审计可用性：这里记的是「泵已启动」（泵的生命周期起点），
        // 而不是「曲线已接管」——曲线 Enabled=false 时这条同样会落，读的人不能把它当成接管事实。
        // 它是"某段时间里有没有曲线泵在跑"的唯一依据，否则事后无法解释某个时刻的转速从哪来。
        EnsureStartAudit();

        // 挂起标志在此消费：evaluator 只被泵线程碰（线程模型见类型注释）。
        if (Interlocked.Exchange(ref _resetPending, 0) == 1)
        {
            Volatile.Read(ref _curve).Reset();
            Trace("curve-reset");
        }

        var curve = Volatile.Read(ref _curve);

        // 排空帧通道、只留最新一帧：旧帧的温度对决策没有价值（通道的 DropOldest 已在源头
        // 丢旧留新，这里再排空一次把「一拍内到达的多帧」收敛成一次决策）。
        TelemetryFrame? frame = null;
        while (_frames.Reader.TryRead(out var next))
        {
            frame = next;
        }

        if (frame is null)
        {
            Trace("curve-skip:no-frame");
            return;
        }

        var temp = frame.AnyCriticalInvalid ? null : SelectCriticalTemperature(frame.Readings);
        if (temp is null)
        {
            // 温度无效不下发：拿一个不存在的读数做决策（哪怕求值器会把 NaN 折成满速）
            // 也会在审计里留下「曲线要求 100%」的假事实。失效事实由 SamplingBridge 投
            // TempInvalidatedEvent 走既有安全链路（状态机会离开 Manual → 门 4 收口）。
            Trace("curve-skip:temp-invalid");
            return;
        }

        // 门 1（Enabled）：曲线关闭。Tick 返回 null 的语义见 FanCurveService.Tick——
        // 「关闭」是一个动作（交还固件），不是一个数值。
        var decision = curve.Tick(temp.Value);
        if (decision is null)
        {
            Trace("curve-skip:curve-disabled");
            return;
        }

        // 门 2（capability Supported）：与 ControlWorker 的 capabilitySupported 委托同源，
        // 能力在运行期被探测收紧时（SDS §4.5 规则 4）这里同步收紧。
        if (!_capabilitySupported())
        {
            Trace("curve-skip:gate-capability");
            return;
        }

        // 门 3（lease 有效）：EvaluateExpiry 已把到期租约清场（M4-A 移交项 1），
        // 「Current 非 null」就是「有效」。下发用持有者的会话号——
        // SetManualTargetAsync 会校验 callerSessionId == lease.holderSessionId（M4 修订 A5）。
        if (_currentLease() is not { } lease)
        {
            Trace("curve-skip:gate-lease");
            return;
        }

        // 门 4（非固件接管）：状态机在 Manual ⇔ 软件控制在手。固件接管事件把状态迁出
        // Manual（Manual → Auto），此后每一拍都在这里停住，不与固件拉锯（SDS §7.3）。
        if (_worker.State != ControlState.Manual)
        {
            Trace("curve-skip:gate-manual");
            return;
        }

        // 唯一写入口（评审护栏）：lease/会话/回退中校验 + 写失败滑窗 + 适配器限斜率全部由它提供。
        // 这里不做任何应用层限速（SDS §7.1：限速归适配器，双重限速是评审点名的防回退项）。
        var result = await _worker
            .SetManualTargetAsync(lease.HolderSessionId, decision.DutyPercent, ct)
            .ConfigureAwait(false);

        Trace(FormattableString.Invariant(
            $"curve-write:code={result.Code}:duty={decision.DutyPercent:0.#}:applied={result.AppliedPercent:0.#}"));
    }

    /// <summary>1 Hz 节拍的定时器回调：只投记号，绝不做 IO（回调线程是定时器线程）。</summary>
    private void OnTick(object? state) => _ticks.Writer.TryWrite(0);

    private async Task RunAsync(CancellationToken ct)
    {
        while (await _ticks.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            while (_ticks.Reader.TryRead(out _))
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    await TickOnceAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 外部取消（停机）才允许穿透：循环本该结束。
                    throw;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // 收敛理由：单拍异常不得让曲线泵停摆——停摆后它不再消费帧也不再复位，
                    // 而「静默停止下发」正是本类要防的失效形态。异常类型留进诊断钩子。
                    Trace("curve-tick-fault:" + ex.GetType().Name);
                }
            }
        }
    }

    /// <summary>
    /// 从帧里取关键温度：取关键传感器中<b>最热</b>的有限读数；没有则 <c>null</c>。
    /// </summary>
    /// <remarks>取最热是散热优先：多个关键传感器在场时，由最热者驱动曲线（宁吵不过热）。</remarks>
    private double? SelectCriticalTemperature(IReadOnlyList<SensorReading> readings)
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

    /// <summary>
    /// 首拍记一条 <c>curve-pump:start</c>；失败只留诊断并在 <see cref="AuditRetryInterval"/> 拍后重试。
    /// </summary>
    /// <remarks>
    /// <b>为什么审计失败不停泵</b>：协议层对写类 op 是 fail-closed（审计不可用 = 拒绝写），
    /// 因为那里「写还没发生」。曲线泵的正事是散热，停泵等于让风扇按固件默认曲线跑，
    /// 而大多数默认曲线比用户配置更保守——用「可能过热」换「留痕完整」是错的取舍。
    /// 因此这里只把失败暴露到诊断（trace）并定期重试，写硬件的通路保持畅通。
    /// </remarks>
    private void EnsureStartAudit()
    {
        if (_audit is null || Volatile.Read(ref _startAuditRecorded) == 1)
        {
            return;
        }

        if (_startAuditCountdown > 0)
        {
            _startAuditCountdown--;
            return;
        }

        _startAuditCountdown = AuditRetryInterval - 1;

        bool recorded;
        try
        {
            recorded = _audit("curve-pump:start");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：审计口是宿主代码，抛异常属于宿主缺陷；曲线泵的心跳不能因此中断，
            // 也不能把异常抛回定时器线程（那会让整个泵死掉）。
            recorded = false;
            Trace("curve-audit:start-fault:" + ex.GetType().Name);
        }

        if (recorded)
        {
            Volatile.Write(ref _startAuditRecorded, 1);
            return;
        }

        Trace("curve-audit:start-failed");
    }

    /// <summary>调诊断钩子；失败被收敛（一条诊断失败不该改变控制节拍的结论）。</summary>
    private void Trace(string message)
    {
        if (_trace is null)
        {
            return;
        }

        try
        {
            _trace(message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：钩子是宿主代码，抛异常属于宿主缺陷；控制节拍不能因此停摆，
            // 也不能把异常再抛回定时器线程（那会让整个泵死掉）。
        }
    }
}
