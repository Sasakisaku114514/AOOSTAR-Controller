using AOOSTAR.Application.Safety;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Application.Telemetry;

/// <summary>
/// 一拍采样结果（SDS §5.3 的 1 s 采样循环产物）。
/// </summary>
/// <param name="Readings">
/// 本轮读数。采样失败时是"上一帧的 ID 集合 + 全部 <see cref="CapabilityState.UnavailableStale"/>"
/// （从未成功过则为空集合）——<b>ID 集合不得因失败而消失</b>，否则 UI 卡片会闪（SDS §4.1）。
/// </param>
/// <param name="At">本拍时刻。</param>
/// <param name="AnyCriticalInvalid">关键温度是否至少有一个无效（供投 <see cref="TempInvalidatedEvent"/>）。</param>
/// <param name="InvalidCritical">无效的关键传感器集合（投事件时原样塞进 <c>Bad</c>）。</param>
/// <param name="DegradedReason">
/// 本拍降级原因，例如 <c>provider-threw:IOException</c> / <c>empty-frame</c>；
/// 正常帧为 <c>null</c>。串里带异常类型名，是为了让宿主能区分
/// "驱动暂时取不到值"（重试即可）与"句柄已失效"（必须 <c>ReinitializeAsync</c>），
/// 后者是 <see cref="FirmwareTakeoverEvent"/> 的判断依据之一。
/// </param>
/// <param name="ConsecutiveFailures">
/// 连续失败拍数（成功一帧即归零）。SDS §10 的"连续 10 次 → provider 不健康 → 重建"用它计数。
/// </param>
public sealed record TelemetryFrame(
    IReadOnlyList<SensorReading> Readings,
    DateTimeOffset At,
    bool AnyCriticalInvalid,
    IReadOnlyList<SensorId> InvalidCritical,
    string? DegradedReason,
    int ConsecutiveFailures);

/// <summary>
/// 1 s 采样泵（SDS §5.3 / §4.1 / §10）：唯一的采样循环，产出 <see cref="TelemetryFrame"/>。
/// </summary>
/// <remarks>
/// <para>
/// <b>不引入设备访问门（这是刻意的，不要"补上"）</b>：SDS §5.1 的设备门在
/// <c>AOOSTAR.Infrastructure</c>，而应用层不允许反向依赖基础设施（分层方向
/// <c>Domain ← Application ← Infrastructure</c>）。真正的串行化在
/// <see cref="ISensorProvider"/> 的实现内部完成 —— M3 已经保证 LHM/PawnIO 的每次调用都经门，
/// 且以 <c>Sample</c> 优先级入队。若在这里再包一层门，就会出现
/// 「门的队列里套着门的队列」：外层占用 200 ms 预算等内层，内层再等真实设备，
/// 两次预算叠加既无意义又会让超时归因错误。应用层只负责"按时调用"，不负责"谁来串行"。
/// </para>
/// <para>
/// <b>一次失败不得让循环停摆</b>（SDS §10：采样单次异常只记录并继续）：
/// <see cref="ISensorProvider"/> 的契约要求运行期失败折叠成读数，但它仍允许
/// <see cref="ObjectDisposedException"/> 之类的例外穿透，且"返回空集合"也是可能的。
/// 因此本类把两种情况都收敛成一帧"全部陈旧"，继续下一拍；
/// 异常类型与连续失败次数通过 <see cref="TelemetryFrame.DegradedReason"/> /
/// <see cref="TelemetryFrame.ConsecutiveFailures"/> 交给宿主判断是否要重建 provider 或投
/// <see cref="FirmwareTakeoverEvent"/>。
/// </para>
/// <para>
/// <b>等待必须由 <see cref="TimeProvider"/> 驱动</b>：用 <c>TimeProvider.CreateTimer</c> 而不是
/// <c>Task.Delay</c> 直调，否则测试只能真等 1 s，30 s 窗口的用例就要跑几十秒且不稳定。
/// 定时器回调只做一件事——往<b>有界（容量 2）</b>的 tick 通道里放一个记号，真正的采样在消费循环里做：
/// 这样即使一次采样比 1 s 还慢，也不会因为"tick 被合并"而少采一帧（周期性定时器会合并错过的拍）。
/// 容量之所以是 2 而不是无界（M4 修订 B7③）：一次采样慢 10 s 就会积压 10 个 tick，
/// 恢复后零间隔连采 10 帧 —— 那是"补采风暴"，会把设备门与 IPC 一起压住，
/// 而且补采出来的历史帧对安全判定毫无价值（它们的 <c>at</c> 全是同一个"现在"）。
/// 留 2 个余量是为了容忍"刚好又一拍到期"的边界，超过就丢弃最老的。
/// </para>
/// <para>
/// <b>与 <see cref="CriticalTemperatureMonitor"/> 的关系</b>：本类是<b>唯一</b>的
/// <c>Record</c> 调用者。监视器的时间基准因此与泵完全一致：
/// 同一帧的时间戳既进读数、又进窗口起点，不会出现"读数说 3 s 前有效、窗口说 30 s 已满"。
/// </para>
/// <para>
/// <b>停止必须有超时（M4 修订 B7④）</b>：<see cref="StopAsync"/> 不能无限等采样循环退出。
/// provider 是第三方/内核态实现，"忽略取消令牌"是完全可能的失败形态；
/// 若无超时，服务停止会挂在这里，而 Windows 服务控制管理器等不到
/// <c>SERVICE_STOPPED</c> 就会强杀进程（SDS §6.4 的优雅停机路径直接失效）。
/// 超时后放弃等待并记一条诊断——不投异常，因为停机路径不该因为"关不掉一个泵"而失败。
/// </para>
/// </remarks>
public sealed class TelemetryPump : IAsyncDisposable
{
    /// <summary><see cref="StopAsync"/> 等待采样循环退出的上界（用注入的时钟计时）。</summary>
    public static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private readonly ISensorProvider _provider;
    private readonly TimeProvider _time;
    private readonly CriticalTemperatureMonitor _monitor;
    private readonly Action<TelemetryFrame> _onFrame;
    private readonly Action<string>? _audit;
    private readonly TimeSpan _period;
    private readonly System.Threading.Channels.Channel<byte> _ticks;

    private CancellationTokenSource? _cts;
    private ITimer? _timer;
    private Task? _loop;
    private IReadOnlyList<SensorReading> _lastGood = Array.Empty<SensorReading>();
    private int _consecutiveFailures;
    private string? _callbackFault;
    private bool _stopTimedOut;
    private bool _disposed;

    /// <summary>创建采样泵。</summary>
    /// <param name="provider">传感器源（其实现内部已保证经设备门）。</param>
    /// <param name="time">时钟；必须与 <c>ControlWorker</c> 用同一个实例。</param>
    /// <param name="monitor">关键温度监视器，本类每拍喂它一次。</param>
    /// <param name="onFrame">
    /// 每拍回调。<b>不得在其中阻塞</b>：它在采样循环线程上同步执行，
    /// 一段慢逻辑会直接把采样节拍拖长（而这正是"1 s 采样"要保证的东西）。
    /// </param>
    /// <param name="period">采样周期，默认 1 s（SDS §5.3）。</param>
    /// <param name="audit">诊断钩子（M4-C 接审计/结构化日志）；只收固定串。</param>
    public TelemetryPump(
        ISensorProvider provider,
        TimeProvider time,
        CriticalTemperatureMonitor monitor,
        Action<TelemetryFrame> onFrame,
        TimeSpan? period = null,
        Action<string>? audit = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(monitor);
        ArgumentNullException.ThrowIfNull(onFrame);

        _provider = provider;
        _time = time;
        _monitor = monitor;
        _onFrame = onFrame;
        _audit = audit;
        _period = period ?? TimeSpan.FromSeconds(1);

        if (_period <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(period), _period, "采样周期必须为正。");
        }

        // 有界 + DropOldest：见类型注释（B7③ 的"补采风暴"）。
        // 丢弃最老而不是最新：最新的 tick 代表"现在该采了"，老的那几个已经没有意义。
        _ticks = System.Threading.Channels.Channel.CreateBounded<byte>(
            new System.Threading.Channels.BoundedChannelOptions(TickCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest,
                AllowSynchronousContinuations = false,
            });
    }

    /// <summary>tick 通道容量：2 拍余量（见类型注释）。</summary>
    public const int TickCapacity = 2;

    /// <summary>最近一次 <see cref="StopAsync"/> 是否因为循环不退出而放弃等待（诊断用）。</summary>
    public bool StopTimedOut => Volatile.Read(ref _stopTimedOut);

    /// <summary>启动采样循环。重复启动抛 <see cref="InvalidOperationException"/>。</summary>
    public Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_loop is not null)
        {
            throw new InvalidOperationException("采样泵已启动。");
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // dueTime 与 period 都等于采样周期：不立刻采一帧。理由：启动时的第一帧由宿主
        // 显式调用一次 ReadAsync 完成（SDS §6.1 的"首次采样"在 provider 初始化之后），
        // 泵只负责"此后每秒一帧"。若这里也立刻采一帧，启动瞬间会出现两帧同秒数据。
        _timer = _time.CreateTimer(OnTick, state: null, _period, _period);
        _loop = Task.Run(() => RunAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>停止采样循环（幂等）。循环在 <see cref="StopTimeout"/> 内没退出就放弃等待并记诊断。</summary>
    public async Task StopAsync()
    {
        if (_cts is null)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);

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
                // 用注入的时钟计时：真实时间在这里没有意义（测试要用假时钟推进），
                // 而且"超时"这个判据必须与其余超时同源，否则现场无法复现。
                await loop.WaitAsync(StopTimeout, _time).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 收敛理由：这是本类自己发起的取消，是 StopAsync 的正常出口，不是错误。
            }
            catch (TimeoutException)
            {
                // 收敛理由：provider 忽略取消令牌属第三方缺陷（见类型注释 B7④）。
                // 停机路径不能因此失败，但必须留下可查的痕迹 —— 否则"服务停得慢"永远查不到原因。
                Volatile.Write(ref _stopTimedOut, true);
                Audit("telemetry-stop-timeout");
            }
        }

        _cts.Dispose();
        _cts = null;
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

    /// <summary>定时器回调：只投一个记号，绝不在这里做 IO（回调线程是定时器线程）。</summary>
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

                await SampleOnceAsync(ct).ConfigureAwait(false);
            }
        }
    }

    private async Task SampleOnceAsync(CancellationToken ct)
    {
        var at = _time.GetUtcNow();
        IReadOnlyList<SensorReading> readings;
        string? degraded;

        try
        {
            var frame = await _provider.ReadAsync(ct).ConfigureAwait(false);
            if (frame is null || frame.Count == 0)
            {
                // 空帧是"这次没读到"，不是"设备上什么都没有"：按失败记录，并沿用上一帧的 ID 集合。
                _consecutiveFailures++;
                degraded = "empty-frame";
                readings = StaleFrame(at);
            }
            else
            {
                _consecutiveFailures = 0;
                _lastGood = frame;
                degraded = null;
                readings = frame;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由（SDS §10）：采样循环是安全链路唯一的数据来源，一次异常就停摆
            // 等于把"一个传感器没插好"升级成"整机无读数、温度窗口永远不满足"。
            // 这里只记录异常类型交给上层，不做任何补偿动作（重建 provider 是宿主的决定）。
            // `when (ex is not OutOfMemoryException)` 与本仓其余收敛点口径一致：
            // OOM 之后进程已无意义继续，吞掉只会让它以更糟的方式崩。
            _consecutiveFailures++;
            degraded = "provider-threw:" + ex.GetType().Name;
            readings = StaleFrame(at);
        }

        _monitor.Record(at, readings);

        // 上一拍的宿主回调异常在这一帧里带出去（见 Publish）。
        var fault = _callbackFault;
        _callbackFault = null;
        degraded = Combine(degraded, fault is null ? null : "onFrame-threw:" + fault);

        var invalid = _monitor.LastInvalid;
        var telemetryFrame = new TelemetryFrame(
            readings,
            at,
            invalid.Count > 0,
            invalid,
            degraded,
            _consecutiveFailures);

        try
        {
            _onFrame(telemetryFrame);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 只有<b>外部</b>取消（宿主停机）才允许穿透：此时循环本来就该结束。
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：回调是宿主代码，抛异常属于宿主缺陷；但采样循环不能因此停摆
            // （同上）。记下类型，下一帧通过 DegradedReason 报出去，让缺陷可见而不是被静默吞掉。
            // B7② 的关键点：宿主回调<b>自己的</b> OperationCanceledException（例如它内部
            // 取消了一个子操作）也走这条分支。原先的 `when (ex is not OperationCanceledException)`
            // 会让这个 OCE 穿出 RunAsync，采样循环永久停摆 —— 而本文件的注释恰恰写着要防这件事。
            _callbackFault = ex.GetType().Name;
        }
    }

    /// <summary>
    /// 构造"全部陈旧"的一帧：沿用上一帧的 ID 集合、单位与<b>硬件名</b>，值置 <c>null</c>。
    /// <b>不得</b>返回空集合或 0——空集合会让 UI 丢卡片，0 会被当成真实读数（SDS §3.5）。
    /// </summary>
    /// <remarks>
    /// <c>Hardware</c> 必须继承：一次读失败不等于那张卡/那块盘被拔掉，硬件名丢了会让保留层
    /// 的「按硬件在场过滤」（SDS §3.1 规则 5）把在插的卡也判成缺席，3 帧后从 GPU 列表里消失。
    /// </remarks>
    private IReadOnlyList<SensorReading> StaleFrame(DateTimeOffset at)
    {
        if (_lastGood.Count == 0)
        {
            return Array.Empty<SensorReading>();
        }

        var stale = new SensorReading[_lastGood.Count];
        for (var i = 0; i < _lastGood.Count; i++)
        {
            var previous = _lastGood[i];
            stale[i] = new SensorReading(
                previous.Id,
                previous.Kind,
                null,
                previous.Unit,
                previous.Timestamp,
                CapabilityState.UnavailableStale,
                ErrorCode.Stale,
                previous.Hardware);
        }

        return stale;
    }

    private static string? Combine(string? first, string? second) => (first, second) switch
    {
        (null, null) => null,
        (not null, null) => first,
        (null, not null) => second,
        _ => first + ";" + second,
    };

    /// <summary>调诊断钩子；失败被收敛（停机路径不能因为写日志失败而抛）。</summary>
    private void Audit(string message)
    {
        if (_audit is null)
        {
            return;
        }

        try
        {
            _audit(message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：钩子是宿主代码；一条诊断失败不该改变停机流程的结论。
        }
    }
}
