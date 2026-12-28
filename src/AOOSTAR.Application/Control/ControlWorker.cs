using System.Threading.Channels;
using AOOSTAR.Application.Lease;
using AOOSTAR.Application.Safety;
using AOOSTAR.Application.State;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Application.Control;

/// <summary><c>fan.set</c> 的应用层结果（SDS §4.4.4：<c>applied / readback / stateVersion</c>）。</summary>
/// <param name="Code">结果码，由协议层原样映射到响应的 <c>code</c>。</param>
/// <param name="AppliedPercent">
/// 实际下发的占空比（可能是适配器限斜率 / 量化后的值）。<b>调用方必须以它作为下一拍基线</b>，
/// 否则每拍都会把量化误差当成斜率越界再修一次（SDS §4.2 <c>DutyWriteResult</c> 的 remarks）。
/// 失败时它是"尝试下发的值"，不代表已生效。
/// </param>
/// <param name="ReadbackPercent">写后读回；硬件不报值为 <c>null</c>。</param>
/// <param name="StateVersion">本次调用完成时刻的 <see cref="ControlSnapshot.StateVersion"/>，供 UI 判新鲜度。</param>
public sealed record ManualTargetResult(
    ErrorCode Code,
    double AppliedPercent,
    double? ReadbackPercent,
    long StateVersion);

/// <summary><see cref="ControlWorker.PostAsync"/> 的投递结果（M4 修订 B1）。</summary>
/// <remarks>
/// <b>为什么不是一个 bool</b>：M4-B 要把"队满"映射成 <see cref="ErrorCode.RateLimited"/>、
/// "已停止"映射成 <see cref="ErrorCode.ControlUnavailable"/>，两者对一个布尔值都是
/// <see langword="false"/>，协议层只能靠猜或者读内部状态来判断该回哪个码 ——
/// 而猜错的方向是有代价的：把"服务正在停止"报成"你太快了"，UI 会去重试，
/// 把"你太快了"报成"服务不可用"，UI 会弹"服务未运行"并停止重连。
/// </remarks>
public enum ControlPostResult
{
    /// <summary>已入队（安全事件入无界通道，其它入 64 容量队列）。</summary>
    Accepted = 0,

    /// <summary>用户请求队列已满（容量 <see cref="ControlWorker.EventQueueCapacity"/>）。丢一条用户请求比卡住 IPC 线程好。</summary>
    QueueFull = 1,

    /// <summary>控制循环已停止或调用方已取消，通道不再接受写入。</summary>
    Stopped = 2,
}

/// <summary>
/// 控制编排者（SDS §3.6、§5.4、§6.3、§6.5；里程碑 M4-A 约束 1–4）。<b>唯一</b>能改
/// <see cref="ControlCoordinator"/> 状态的地方。
/// </summary>
/// <remarks>
/// <para>
/// <b>职责边界</b>：把并发到达的事件串行化（单线程消费），在每次决策前组装
/// <see cref="ControlContext"/>，在决策后执行副作用（回退、审计、快照同步、进入手动的基线）。
/// 它<b>不做</b> IPC、不做曲线计算、不碰设备门 —— 那些分别属于 M4-B 与 M3。
/// </para>
/// <para>
/// <b>为什么单线程</b>：<see cref="ControlCoordinator"/> 明确"只允许单线程调用，内部无锁"
/// 。给它加锁不如给它一个队列：加锁只能保证不撕裂，不能保证
/// "温度失效事件一定在读回失败事件之前被处理"这类顺序语义，而顺序恰恰是安全链路的意义所在。
/// </para>
/// <para>
/// <b>两条通道而不是一条</b>：普通事件（用户点"手动"、点"解锁"）用有界队列，满了就
/// <see cref="PostAsync"/> 返回 <see langword="false"/> —— 丢一条用户请求比把 IPC 线程卡住好
/// （用户可以再点一次，而 IPC 卡住会让整个界面失去响应）。
/// 但<b>安全事件不能丢</b>：丢一条 <see cref="TempInvalidatedEvent"/> 意味着温度已经坏了却仍在手动控制，
/// 这正是 §6.3 要防的事故形态。因此安全事件走独立的<b>无界</b>通道：
/// <list type="bullet">
/// <item>无界：安全事件由状态迁移与 1 Hz 采样产生，量级是"每分钟几条"，不会把内存吃穿；
/// 用 <c>DropOldest</c> 之类的策略会丢掉最老的那条 —— 而最老的往往正是"温度从什么时候开始坏"的证据。</item>
/// <item>消费时<b>优先</b>取安全通道：一条刚到的 <see cref="TempInvalidatedEvent"/> 可以插到
/// 64 条积压的用户请求之前，回退不会被"用户连点 60 次手动"堵住。</item>
/// <item>但优先必须有<b>上界</b>（M4 修订 B2）：每轮最多连取 <see cref="SafetyBurstLimit"/> 条安全事件，
/// 之后必须尝试取一条用户事件。没有上界时，只要安全通道持续有货（预置几千条温度失效、
/// 或某个组件在循环里回灌事件），用户请求就会被排到队尾、永远轮不到 ——
/// 活锁的表现是"界面点了没反应"，而它看起来像 UI bug，不像队列饥饿。</item>
/// </list>
/// 判据是"会不会导致控制器停在错误的状态上"：两个用户请求都不会，所有非用户请求都可能。
/// </para>
/// <para>
/// <b>回退期间为什么快速失败而不是排队</b>：回退走设备的 <c>Fallback</c> 优先级，
/// 会清空写队列并软抢占在飞写。此时排队的写<b>注定会被丢弃</b>，
/// 让 IPC 线程等一个必然失败的结果，只会把"风扇没变"变成"界面卡住"。
/// 直接返回 <see cref="ErrorCode.ControlUnavailable"/> 让 UI 立刻重取状态。
/// </para>
/// </remarks>
public sealed partial class ControlWorker : IAsyncDisposable
{
    /// <summary>用户请求队列容量（M4-A 约束 1 的 64）。</summary>
    public const int EventQueueCapacity = 64;

    /// <summary>
    /// 每轮最多连取多少条安全事件，之后必须给用户请求一次机会（M4 修订 B2）。
    /// </summary>
    /// <remarks>
    /// <b>取 8 的理由</b>：安全事件是"每分钟几条"的量级，正常情况下连取 8 条就意味着
    /// 一次突发（例如进 Manual 后连续三拍温度失效 + 回退失败回灌）。8 条足够把一次突发处理完，
    /// 又不会让用户请求等超过 "8 × 单条处理耗时"。取更大值等于恢复无限优先，
    /// 取 1 会让"安全优先"这条性质基本失效（每次回退都要排在一条用户请求之后）。
    /// </remarks>
    public const int SafetyBurstLimit = 8;

    private const int NoChannel = -1;

    /// <summary>"从未下发过任何值"的哨兵：<see cref="double.NaN"/> 的位模式。</summary>
    /// <remarks>
    /// 合法下发值恒在 1–100 之间（<see cref="SetManualTargetAsync"/> 的绝对边界），不可能是 NaN，
    /// 所以哨兵与任何真实值都不撞车。不用 <c>0</c> 或 <c>-1</c> 是因为 0 % 是"停转"这个有意义的
    /// 异常值，用它当哨兵会让"下发过 0"与"从未下发"无法区分。
    /// </remarks>
    private static readonly long NoAppliedBits = BitConverter.DoubleToInt64Bits(double.NaN);

    private readonly ControlCoordinator _coordinator;
    private readonly IFallbackExecutor _fallback;
    private readonly StateStore _stateStore;
    private readonly CriticalTemperatureMonitor _temps;
    private readonly WriteFailureTracker _writeFailures;
    private readonly LeaseService _leases;
    private readonly IFanControlProvider _fan;
    private readonly TimeProvider _time;
    private readonly Func<bool> _capabilitySupported;
    private readonly Action<string>? _audit;

    private readonly Channel<ControlEvent> _userEvents;
    private readonly Channel<ControlEvent> _safetyEvents;
    private readonly SemaphoreSlim _signal = new(0);

    private readonly object _idleGate = new();
    private TaskCompletionSource _idle = CompletedSource();
    private int _outstanding;

    private CancellationTokenSource? _cts;
    private Task? _loop;

    // "还接受写入吗"。停止时先置 0 再取消：通道的 TryWrite 在 Writer 被 Complete 之后
    // 与"队列满"返回同一个 false，光看返回值无法区分 QueueFull 与 Stopped（B1 要的正是这个区分）。
    private int _accepting = 1;

    // 跨线程可读字段一律走 Volatile：IPC 线程读 State / IsFallingBack，消费线程写。
    private int _state = (int)ControlState.Auto;
    private int _manualChannel = NoChannel;
    private bool _fallingBack;
    private int _stalePosted;
    private int _suspended;

    public void SetSuspended(bool suspended)
    {
        if (suspended) Volatile.Write(ref _suspended, 1);
        _temps.ResetWindow();
        if (!suspended) Volatile.Write(ref _suspended, 0);
    }

    // Runs on the host clock even when the sampling provider has stopped returning frames.
    public bool CheckTemperature()
    {
        var now = _time.GetUtcNow();
        if (Volatile.Read(ref _suspended) != 0 || Volatile.Read(ref _stalePosted) != 0) return false;
        if (_temps.IsCurrentlyValid(now))
        {
            RetryProtectiveCooling(now);
            return true;
        }
        if (State == ControlState.Manual && Interlocked.CompareExchange(ref _stalePosted, 1, 0) == 0)
        {
            if (_stateStore.Snapshot.DegradedReason != ControlSnapshot.CoolingOverride)
                Audit("critical-temps-invalid:source=host-check");
            if (Enqueue(new TempInvalidatedEvent(_temps.Critical, now)) != ControlPostResult.Accepted)
                Volatile.Write(ref _stalePosted, 0);
        }
        return false;
    }

    // 最近一次状态机准入拒绝串（missing:*）。消费线程写、IPC 线程读，走 Volatile 发布——
    // 与上面的状态字段同款约束：引用整体替换，读者永远看到某一版完整串。
    private string? _lastAdmissionRejection;

    // F-4（SDS #107）联合证据的只读事实源：最近一次 SetManualTargetAsync 的 AppliedPercent，
    // 以 long 位表示存放。用 double? 而非 long 的后果不是崩溃而是"读到半个 double"——
    // 64 位字段的读写在 32 位进程上不原子，nullable 结构更大；观测值一变随机，
    // 接管检测就会根据一个不存在的读回偏离误报接管。Interlocked 只能作用于 long/引用，故用位表示。
    private long _lastAppliedBits = NoAppliedBits;

    // 只由消费线程读写（Take 只在 RunAsync 里被调用），因此不需要 Volatile：
    // 它是"本轮已经连取了几条安全事件"的局部节奏，不是一个对外可观测的事实。
    private int _safetyStreak;

    /// <summary>创建控制编排者。</summary>
    /// <param name="coordinator">领域状态机（由本类独占调用）。</param>
    /// <param name="fallback">回退执行器（<c>SetDefault</c> + 读回校验，SDS §6.3）。</param>
    /// <param name="stateStore">可观测状态快照的落点。</param>
    /// <param name="temps">关键温度窗口组装器（唯一的数据来源）。</param>
    /// <param name="writeFailures">写失败滑窗（SDS §3.3 规则 5）。</param>
    /// <param name="leases">租约服务（提供 <c>LeaseHeld</c> 与丢租消费）。</param>
    /// <param name="fan">风扇控制端口（进 Manual 时读基线、<c>fan.set</c> 时下发）。</param>
    /// <param name="time">时钟，必须与 <c>TelemetryPump</c> / <c>LeaseService</c> 同源。</param>
    /// <param name="capabilitySupported">
    /// <c>FR-06.fan.manual</c> 是否为 <see cref="CapabilityState.Supported"/>。
    /// <b>必填且是委托</b>：能力会在运行期被探测收紧（SDS §4.5 规则 4），
    /// 传一个布尔值等于把"配置初值"当成"运行期事实"；而给个默认 <c>true</c>
    /// 会让"M4-A 用常量 AllValid 组装上下文"这个坑重新出现。
    /// </param>
    /// <param name="audit">审计钩子（M4-C 接审计链）。文案只含固定串与枚举名，不含用户输入。</param>
    public ControlWorker(
        ControlCoordinator coordinator,
        IFallbackExecutor fallback,
        StateStore stateStore,
        CriticalTemperatureMonitor temps,
        WriteFailureTracker writeFailures,
        LeaseService leases,
        IFanControlProvider fan,
        TimeProvider time,
        Func<bool> capabilitySupported,
        Action<string>? audit = null)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(fallback);
        ArgumentNullException.ThrowIfNull(stateStore);
        ArgumentNullException.ThrowIfNull(temps);
        ArgumentNullException.ThrowIfNull(writeFailures);
        ArgumentNullException.ThrowIfNull(leases);
        ArgumentNullException.ThrowIfNull(fan);
        ArgumentNullException.ThrowIfNull(time);

        _coordinator = coordinator;
        _fallback = fallback;
        _stateStore = stateStore;
        _temps = temps;
        _writeFailures = writeFailures;
        _leases = leases;
        _fan = fan;
        _time = time;
        _capabilitySupported = capabilitySupported ?? throw new ArgumentNullException(nameof(capabilitySupported));
        _audit = audit;

        if (!leases.HasLeaseObserver)
        {
            // A3 的接线自检：本类只在"处理控制事件"时顺手同步租约视图，
            // 而 lease.acquire/renew/release 由 IPC 线程直调、不产生控制事件。
            // 漏接线的后果是静默的（state.get 在 acquire 之后仍返回 lease:null，
            // 且 StateVersion 的"租约身份变化 +1"永不生效），所以在装配期炸掉。
            throw new ArgumentException(
                "租约服务必须把视图变化通知接到 StateStore（构造 LeaseService 时传 onLeaseChanged）。",
                nameof(leases));
        }

        _userEvents = Channel.CreateBounded<ControlEvent>(new BoundedChannelOptions(EventQueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            // TryWrite 在满时返回 false，不阻塞写入方（IPC 线程）。
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });

        // 安全通道无界：见类型注释（丢一条安全事件 = 停在错误状态上）。
        _safetyEvents = Channel.CreateUnbounded<ControlEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
    }

    /// <summary>每次 <c>Handle</c> 之后（含内部回灌的 <see cref="FallbackFailedEvent"/>）的回调。</summary>
    public Action<ControlEvent, StateChange>? AfterHandle { get; set; }

    /// <summary>当前控制状态（跨线程可读）。</summary>
    public ControlState State => (ControlState)Volatile.Read(ref _state);

    /// <summary>是否正在执行回退（此期间写命令快速失败，见类型注释）。</summary>
    public bool IsFallingBack => Volatile.Read(ref _fallingBack);

    // The UI can offer a deliberate retry. The worker still checks the lease,
    // temperature window, latch and capability again when handling the request.
    public bool CanResumeLease => (CanRunSavedCurve && _leases.Current is null) ||
        State == ControlState.Auto && !IsFallingBack &&
        _stateStore.Snapshot is { SafeMode: false, ManualEntryBlocked: false, ControlState: ControlState.Auto,
            LastTrigger: FallbackTrigger.LeaseLost } &&
        TemperaturesReady(ControlState.Auto, _time.GetUtcNow()) && _capabilitySupported();

    public bool CanRequestUnlock => State == ControlState.Locked && !IsFallingBack &&
        _stateStore.Snapshot is { SafeMode: false, ManualEntryBlocked: false, ControlState: ControlState.Locked } &&
        TemperaturesReady(ControlState.Locked, _time.GetUtcNow()) && _capabilitySupported();

    private bool TemperaturesReady(ControlState state, DateTimeOffset now, bool initialEntry = false) =>
        Volatile.Read(ref _suspended) == 0 && Volatile.Read(ref _stalePosted) == 0 &&
        _temps.IsSatisfied(state, now, initialEntry);

    /// <summary>当前手动通道（LHM <c>ControlIndex</c>）；不在 Manual 时为 <c>null</c>。</summary>
    public int? ManualChannel
    {
        get
        {
            var channel = Volatile.Read(ref _manualChannel);
            return channel == NoChannel ? null : channel;
        }
    }

    /// <summary>最近一次 <see cref="SetManualTargetAsync"/> 实际下发的占空比；从未下发过为 <c>null</c>。</summary>
    /// <remarks>
    /// <para>
    /// <b>F-4 联合证据的只读事实源</b>：通道模式报 <see cref="FanControlModes.Default"/>
    /// 时，只有"读回值与本成员记录的实发值偏离"才说明我们 manual 期间写的值被固件覆盖了。
    /// 单凭模式在 370 够用（manual 期间模式恒 Unknown），但<b>聚合</b>模式在多通道机器上会误报：
    /// 受控通道 Unknown + 未受控通道 Default → 聚合恒 Default。而误报的后果很重：
    /// Manual → Auto 的 <see cref="StateChange.RequiresFallback"/> 为 <see langword="false"/>，
    /// 不写 <c>SetDefaultAsync</c>，而 manual 写入是锁存稳定的（实测 15 %×40 s 仍 311 rpm）——
    /// 状态宣称"固件已控制"，硬件却停在最后一个下发值上，曲线泵又被状态闸挡住不再重写。
    /// </para>
    /// <para>
    /// <b>本批为独立 tag</b>：本成员是冻结核心的<b>只读</b>扩展（连同既有的
    /// <see cref="ManualChannel"/> 构成联合证据的两半），不改任何控制流、状态迁移或写路径语义，
    /// 只是把一个已经算出来、此前被丢弃的值暴露出来。
    /// </para>
    /// </remarks>
    public double? LastAppliedPercent
    {
        get
        {
            var bits = Interlocked.Read(ref _lastAppliedBits);
            return bits == NoAppliedBits ? null : BitConverter.Int64BitsToDouble(bits);
        }
    }

    /// <summary>
    /// 最近一次被状态机准入拒绝的原因串（<c>missing:temps,confirm,lease,capability,blocked</c>）；
    /// 从未发生拒绝为 <c>null</c>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么需要它</b>：<c>fan.takeover</c> 超时的唯一可观测事实是"状态没转"，而准入矩阵
    /// 拒绝时的原因（<see cref="ControlCoordinator.DescribeMissingAdmission"/> 的产出）此前被丢弃——
    /// UI 只能回 <c>ControlUnavailable/timeout</c>，用户无从知道"还差哪一项"（真机 10 次接管 3 次
    /// timeout 无法归因，m9 真机证据）。本成员把已经算出来的拒绝串暴露出来，供
    /// <c>ControlWorkerManualEntry</c> 在超时路径取用、经 <c>data.reason</c> 回传。
    /// </para>
    /// <para>
    /// <b>本批为冻结核心的只读扩展（与 <see cref="LastAppliedPercent"/> 同模式）</b>：
    /// 不改任何控制流、状态迁移或写路径语义，只是把一次决策已经产出、此前被丢弃的
    /// <see cref="StateChange.Reason"/> 存下来。写入点在消费线程（<see cref="ProcessAsync"/>），
    /// 读取在 IPC 线程，用 Volatile 发布保证整体可见。串本身是
    /// <see cref="ControlCoordinator.DescribeMissingAdmission"/> 的固定词表产出，
    /// 不含任何异常消息或设备名。
    /// </para>
    /// </remarks>
    public string? LastAdmissionRejection => Volatile.Read(ref _lastAdmissionRejection);

    /// <summary>
    /// 投递一个事件。<b>不阻塞</b>：用户请求队列满时返回 <see cref="ControlPostResult.QueueFull"/>；
    /// 安全事件走无界通道，只有进程停止后才可能返回 <see cref="ControlPostResult.Stopped"/>。
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="e"/> 为 <c>null</c>。</exception>
    public ValueTask<ControlPostResult> PostAsync(ControlEvent e, CancellationToken ct)
    {
        // 保持"非空"是不变量而不是返回值：M4-B 反序列化出 null 事件属协议层缺陷，
        // 静默丢弃只会让"某类请求永远没反应"变成不可查的谜。它的失败形态与"队满""已停止"
        // 都不同（那两者是正常业务结果），因此不该挤进同一个枚举。
        ArgumentNullException.ThrowIfNull(e);

        if (ct.IsCancellationRequested)
        {
            // 调用方已经在关连接：对调用方而言效果等价于"这个 worker 不再为我接收"，
            // 映射到 ControlUnavailable 也符合 UI 的处置（停止重试、等重连）。
            return ValueTask.FromResult(ControlPostResult.Stopped);
        }

        return ValueTask.FromResult(Enqueue(e));
    }

    /// <summary>启动单线程消费循环。重复启动、或在已停止后重启，抛 <see cref="InvalidOperationException"/>。</summary>
    public Task StartAsync(CancellationToken ct)
    {
        if (_loop is not null)
        {
            throw new InvalidOperationException("控制循环已启动。");
        }

        if (Volatile.Read(ref _accepting) == 0)
        {
            // 停止时写入端已 TryComplete，通道不可复用；允许"重启"只会得到一个立刻退出的空循环，
            // 那比抛异常更难查。worker 的生命周期 = 服务生命周期。
            throw new InvalidOperationException("控制循环已停止，不能重启。");
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Task.Run(() => RunAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>停止消费循环（幂等）。未处理的事件被丢弃——停机路径由 <c>ShutdownEvent</c> 收敛。</summary>
    public async Task StopAsync()
    {
        // 先关"接受写入"的闸门再取消：这样并发的 PostAsync 立刻拿到 Stopped，
        // 而不是在 TryComplete 的窗口里被误报成 QueueFull（B1 的区分只有在这一点上才成立）。
        // 即使从未启动过也要关闸：一个"已停止"的 worker 不该继续接收请求。
        Volatile.Write(ref _accepting, 0);

        if (_cts is null)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);

        // 关掉写入端，让等待中的 WaitToReadAsync 立刻返回 false（而不是等到取消）。
        _userEvents.Writer.TryComplete();
        _safetyEvents.Writer.TryComplete();

        var loop = _loop;
        _loop = null;
        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 收敛理由：这是本类自己发起的取消，属 StopAsync 的正常出口。
            }
        }

        _cts.Dispose();
        _cts = null;
    }

    /// <summary>
    /// 等待队列排空（测试用）。
    /// </summary>
    /// <remarks>
    /// 用 <see cref="TaskCompletionSource"/> + <c>WaitAsync(timeout, TimeProvider)</c>：
    /// 事件驱动而不是轮询，且超时由注入的时钟控制 —— 测试推进假时钟即可，不需要真等。
    /// </remarks>
    /// <exception cref="TimeoutException">超时仍未排空。</exception>
    public async Task DrainAsync(TimeSpan timeout, CancellationToken ct)
    {
        Task idle;
        lock (_idleGate)
        {
            idle = _idle.Task;
        }

        if (idle.IsCompleted)
        {
            return;
        }

        await idle.WaitAsync(timeout, _time, ct).ConfigureAwait(false);
    }

    /// <summary>下发手动占空比（<c>fan.set</c> 的应用层入口，SDS §6.2）。</summary>
    /// <remarks>
    /// <para>
    /// <b>限斜率不做在这里</b>：SDS §3.4 与 <see cref="IFanControlProvider.SetDutyAsync"/> 的契约
    /// 已经规定适配器按「当前硬件读回值 ± <c>MaxStepPerSecond</c>」夹取，并如实回报
    /// <see cref="DutyWriteResult.AppliedPercent"/>。应用层再夹一次会：
    /// ①用可能已经过期的缓存基线去夹，与适配器刚读到的硬件值不一致，
    /// 于是每拍都多修一次、控制环永远差一个常数（这个常数最后会被误读成"固件在抢控制权"）；
    /// ②把"被夹住"（不是失败）与"越界"（是失败）混成同一种结果。
    /// 契约里明确留给应用层的那一半（按真实间隔累积）属于 1 Hz 曲线循环，M4-A 不实现曲线；
    /// 短时间内的重复 <c>fan.set</c> 由 M4-B 的 <c>ControlWriteQueue</c>（深度 8、满则
    /// <see cref="ErrorCode.RateLimited"/>）限流。
    /// </para>
    /// <para>
    /// <b>校验顺序</b>：回退中 → 状态 → 租约 → <b>调用方会话号</b> → 参数。参数校验放在最后是有意的：
    /// 回退期间即使参数合法也必须拒绝（那次写注定被 <c>SetDefault</c> 覆盖），
    /// 先判参数会让"回退中"被报成 <see cref="ErrorCode.OutOfRange"/>，掩盖真正的原因。
    /// </para>
    /// <para>
    /// <b>为什么必须带 <paramref name="callerSessionId"/>（M4 修订 A5）</b>：SDS §4.6 明文要求
    /// "所有写命令校验 <c>caller.sessionId == lease.holderSessionId</c>，否则 <see cref="ErrorCode.LeaseNotHeld"/>"。
    /// 旧签名只有占空比，等于<b>任何连上管道的会话都能改写持有者的手动占空比</b> ——
    /// 租约从一个"控制权证"退化成了一张"贴纸"：它能挡住诚实客户端自己发起的写，
    /// 却挡不住有意或无意的第二个 UI（例如旧版本客户端、或者用户开了两个窗口）。
    /// 参数由协议层从 <c>auth</c> 建立的会话上下文传入，<b>不得</b>由请求体里的字段决定，
    /// 否则调用方可以自称任何会话号。
    /// </para>
    /// </remarks>
    /// <param name="callerSessionId">调用方会话号（来自 <c>auth</c> 建立的连接上下文）。</param>
    /// <param name="percent">目标占空比（1–100，非有限值一律拒绝）。</param>
    /// <param name="ct">取消。</param>
    public Task<ManualTargetResult> SetManualTargetAsync(
        int callerSessionId,
        double percent,
        CancellationToken ct = default) => ApplyTargetAsync(callerSessionId, percent, ct);

    private async Task<ManualTargetResult> ApplyTargetAsync(int? callerSessionId, double percent, CancellationToken ct)
    {
        await _output.WaitAsync(ct).ConfigureAwait(false);
        try { return await WriteTargetAsync(callerSessionId, percent, ct).ConfigureAwait(false); }
        finally { _output.Release(); }
    }

    private async Task<ManualTargetResult> WriteTargetAsync(int? callerSessionId, double percent, CancellationToken ct)
    {
        if (IsFallingBack || State != ControlState.Manual || _returnPending)
            return Fail(ErrorCode.ControlUnavailable, percent);
        if (callerSessionId.HasValue
            ? _leases.Current?.HolderSessionId != callerSessionId
            : !CanRunSavedCurve)
            return Fail(ErrorCode.LeaseNotHeld, percent);

        var channel = Volatile.Read(ref _manualChannel);
        if (channel == NoChannel)
        {
            return Fail(ErrorCode.ControlUnavailable, percent);
        }

        // 绝对安全边界：1 % 是下界（0 % = 停转 = 散热失效态），NaN/Infinity 一律拒绝
        // （SDS §3.3 规则 4：NaN 会经 Math.Clamp 原样直达硬件）。
        // 每通道的实际窗口由适配器校验（SDS §4.2 的校验顺序），这里不重复实现。
        if (!double.IsFinite(percent) || percent < 1.0 || percent > 100.0)
        {
            return Fail(ErrorCode.OutOfRange, percent);
        }

        DutyWriteResult result;
        try
        {
            if (!CheckTemperature() || State != ControlState.Manual || IsFallingBack ||
                (MaintainCooling && (!_capabilitySupported() || _stateStore.Snapshot.SafeMode)))
                return Fail(ErrorCode.ControlUnavailable, percent);
            result = await _fan.SetDutyAsync(channel, percent, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：适配器契约要求写路径的异常由 provider 收敛成错误码（SDS §5.6），
            // 但应用层是最后一道——异常若穿透到 IPC 会变成协议层 500，更糟的是
            // 写失败滑窗会失去这次失败的计数机会（§3.3 规则 5）。
            // 因此映射成「已下发、结果不明」的 WriteVerifyFailed：保守方向（会计数、可能回退）。
            Audit("manual-write-exception:" + ex.GetType().Name);
            result = new DutyWriteResult(ErrorCode.WriteVerifyFailed, percent, null);
        }

        if (MaintainCooling && result.Code == ErrorCode.Ok &&
            !SafetyPolicy.IsWithinTolerance(result.AppliedPercent, result.ReadbackPercent, SafetyPolicy.DefaultReadbackTolerancePercent))
            result = new DutyWriteResult(ErrorCode.WriteVerifyFailed, result.AppliedPercent, result.ReadbackPercent);

        if (result.Code == ErrorCode.Ok)
        {
            Interlocked.Exchange(ref _lastAppliedBits, BitConverter.DoubleToInt64Bits(result.AppliedPercent));
            if (MaintainCooling && result.ReadbackPercent is { } actual && double.IsFinite(actual))
            {
                Volatile.Write(ref _verifiedOutput, true);
                ClearFanRestriction();
            }
        }

        var now = _time.GetUtcNow();
        if (MaintainCooling && result.Code is ErrorCode.ReadbackMismatch or ErrorCode.WriteVerifyFailed)
            Enqueue(new WriteFailedEvent(now));
        else if (_writeFailures.Record(now, result.Code))
        {
            // 契约：Record 返回 true 的那一次必须投一次 WriteFailedEvent（不得重复投递）。
            Audit($"write-failure-threshold:channel={channel}:code={result.Code}");
            Enqueue(new WriteFailedEvent(now));
        }

        return new ManualTargetResult(
            result.Code,
            result.AppliedPercent,
            result.ReadbackPercent,
            _stateStore.StateVersion);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _signal.Dispose();
        _output.Dispose();
    }

    private static TaskCompletionSource CompletedSource()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }

    private ManualTargetResult Fail(ErrorCode code, double attemptedPercent) =>
        new(code, attemptedPercent, null, _stateStore.StateVersion);

    /// <summary>
    /// 入队。安全事件走无界通道，其它走 64 容量队列。
    /// </summary>
    private ControlPostResult Enqueue(ControlEvent e)
    {
        var isSafety = IsSafetyEvent(e);
        var writer = isSafety ? _safetyEvents.Writer : _userEvents.Writer;
        MarkQueued();
        if (!writer.TryWrite(e))
        {
            CompleteOne();
            // 两种失败形态必须分开（B1）：
            //  - 已停止：`_accepting == 0`（Writer 已 Complete，或 StopAsync 刚关闸）；
            //  - 队满：只有用户通道会满（安全通道无界）。
            // 判据优先看闸门，因为"停止"是终态，误报成 QueueFull 会让 UI 去重试一个永远不会活的 worker。
            return Volatile.Read(ref _accepting) == 0
                ? ControlPostResult.Stopped
                : ControlPostResult.QueueFull;
        }

        _signal.Release();
        return ControlPostResult.Accepted;
    }

    /// <summary>是否安全事件：<b>除了两个用户请求，其余全部是</b>。</summary>
    /// <remarks>
    /// 判据是"丢了它会不会让控制器停在错误状态上"：丢掉用户请求只是用户再点一次；
    /// 丢掉温度失效/回退失败/看门狗/挂起唤醒/固件接管/写失败，任何一种都会让状态机
    /// 与硬件事实脱钩（SDS §3.6 I2 的强制义务）。<see cref="WriteFailedEvent"/> 也算安全事件：
    /// 它是 §6.5 的熔断信号，丢了就等于滑窗白算。
    /// </remarks>
    private static bool IsSafetyEvent(ControlEvent e) => e is not (EnterManualRequest or UnlockRequest);

    private void MarkQueued()
    {
        lock (_idleGate)
        {
            if (_outstanding == 0)
            {
                _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            _outstanding++;
        }
    }

    private void CompleteOne()
    {
        lock (_idleGate)
        {
            _outstanding--;
            if (_outstanding == 0)
            {
                _idle.TrySetResult();
            }
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            // 每取一条就处理一条，异常只影响这一条：若把整批放在一个 try 里，
            // 一次失败会让同一批里剩下的事件留在通道里而信号已被消费，从此没有人再来唤醒循环。
            while (!ct.IsCancellationRequested)
            {
                var next = Take();
                if (next is null)
                {
                    break;
                }

                try
                {
                    await ProcessAsync(next, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // 收敛理由：单条事件处理抛异常（例如回退执行器抛出未收敛的异常）不得让控制循环停摆
                    // —— 停摆意味着此后连温度失效事件都不会被处理，安全链路彻底失效。
                    // 该条事件的计数已在 ProcessAsync 的 finally 里减掉，状态机保持上一拍的结论，下一条继续。
                    Audit("control-loop-fault:" + ex.GetType().Name);
                }
            }
        }
    }

    /// <summary>
    /// 取下一个事件：<b>优先</b>看安全通道，安全事件可以插到积压的用户请求之前，
    /// 但连取条数有上界 <see cref="SafetyBurstLimit"/>（见类型注释的 B2）。
    /// </summary>
    /// <remarks>
    /// 用户队列空、安全通道还有货时仍要回落到安全通道：若此时返回 <see langword="null"/>，
    /// 消费循环会退出内层 while，而外面只剩一条已被消耗的信号 ——
    /// 剩下的安全事件要等下一次投递才被唤醒。"安全事件少处理几条"是不可接受的，
    /// 所以"给用户一次机会"不等于"没用户事件就返回空"。
    /// </remarks>
    private ControlEvent? Take()
    {
        if (_safetyStreak < SafetyBurstLimit && _safetyEvents.Reader.TryRead(out var safety))
        {
            _safetyStreak++;
            return safety;
        }

        // 到这里要么已经连取满 SafetyBurstLimit 条，要么安全通道空了：两种情况都必须给用户请求一次机会。
        _safetyStreak = 0;

        if (_userEvents.Reader.TryRead(out var user))
        {
            return user;
        }

        if (_safetyEvents.Reader.TryRead(out safety))
        {
            // 用户队列空：安全通道继续消费，但连取计数从 1 重新开始，
            // 这样"安全通道有货、用户队列空"的常态不会退化成"每两条就重置一次"的抖动。
            _safetyStreak = 1;
            return safety;
        }

        return null;
    }

    private async Task ProcessAsync(ControlEvent e, CancellationToken ct)
    {
        try
        {
            var now = _time.GetUtcNow();

            // ControlContext 必须来自真实事实，不得用 ControlContext.AllValid：
            // 那会把"温度是否有效""有没有租约""能力是否支持"三条准入全部短路，
            // 于是温度坏了也能进手动（SDS §3.6 I1 的直接违反）。
            var ctx = new ControlContext(
                CriticalTempsValid: TemperaturesReady(_coordinator.State, now,
                    initialEntry: e is EnterManualRequest && _coordinator is { Version: 0, LastTrigger: null }),
                LeaseHeld: _leases.Current is not null,
                CapabilitySupported: _capabilitySupported());

            if (await KeepCoolingAsync(e, ct).ConfigureAwait(false)) return;
            var change = _coordinator.Handle(e, ctx);
            if (change.RequiresFallback) Volatile.Write(ref _fallingBack, true);
            if (change.From == ControlState.Manual && change.To != ControlState.Manual)
            {
                Volatile.Write(ref _verifiedOutput, false);
                if (e is FirmwareTakeoverEvent && ManualChannel.HasValue) ClearFanRestriction();
            }

            // 只读暴露（见 LastAdmissionRejection 的注释）：把准入拒绝串存下来供协议层回传。
            // 判据用前缀而不是"事件是 EnterManualRequest"：Locked 态的 EnterManualRequest 走
            // "locked-reject-enter-manual"（不属于 missing:* 词表），不该被当成准入原因回显。
            if (change.Reason.StartsWith("missing:", StringComparison.Ordinal))
            {
                Volatile.Write(ref _lastAdmissionRejection, change.Reason);
            }

            Volatile.Write(ref _state, (int)change.To);
            AfterHandle?.Invoke(e, change);
            SyncStateStore();

            if (change.From != change.To)
            {
                // B4：状态迁移<b>本身</b>必须落审计，不能只看 RequiresAudit。
                // 反例就在矩阵里：Manual → Auto（FirmwareTakeoverEvent）的 RequiresFallback=false、
                // RequiresAudit 也是 false —— 而"固件把控制权抢回去了"恰恰是最需要追溯的一件事
                // （它意味着有人在 AOOSTARController 之外改了硬件，或者我们的写根本没生效）。
                // 不写审计的话，现场只能看到"手动莫名其妙变回自动了"，没有任何线索指向固件。
                Audit($"state-transition:from={change.From}:to={change.To}:reason={change.Reason}:trigger={change.Trigger}:event={e.GetType().Name}");
            }
            else if (change.RequiresAudit)
            {
                Audit("state-audit:reason=" + change.Reason + ":state=" + change.To + ":event=" + e.GetType().Name);
            }

            if (change.RequiresFallback)
            {
                await RunFallbackAsync(ct).ConfigureAwait(false);
            }

            if (change.To == ControlState.Manual && change.From != ControlState.Manual)
            {
                var channel = e is UnlockRequest unlock ? unlock.Channel : (e as EnterManualRequest)?.Channel;
                await EnterManualAsync(channel, ct).ConfigureAwait(false);
            }
            else if (change.To != ControlState.Manual)
            {
                // 离开 Manual：通道与基线全部作废。下次进入必须重新 ReadDutyAsync
                // 建立基线（SDS §3.3 规则 3：回退后/唤醒后的第一件事）。
                Volatile.Write(ref _manualChannel, NoChannel);
            }
        }
        finally
        {
            if (e is TempInvalidatedEvent) Volatile.Write(ref _stalePosted, 0);
            CompleteOne();
        }
    }

    private void SyncStateStore()
    {
        _stateStore.UpdateControl(_coordinator.State, _coordinator.ManualEntryBlocked, _coordinator.LastTrigger);
        _stateStore.UpdateLease(_leases.Current);
    }

    /// <summary>
    /// Latch failed handoffs on the consumer before another queued request can enter Manual.
    /// </summary>
    private async Task RunFallbackAsync(CancellationToken ct)
    {
        try
        {
            FallbackOutcome outcome;
            try
            {
                outcome = await _fallback.SetFirmwareDefaultAsync(_temps.Critical, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 停机路径：不再往下走，也不投事件——<c>ShutdownEvent</c> 会把状态收敛到 Auto。
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // 收敛理由：回退执行器是最后一道安全动作，它抛出（例如句柄已失效）
                // 必须等价于"回退失败"，走 §6.3 的 ManualEntryBlocked 路径；
                // 让异常穿透会让 ManualEntryBlocked 永远不置位，硬件停在软件占空比而状态却说 Auto。
                Audit("fallback-exception:" + ex.GetType().Name);
                outcome = new FallbackOutcome(Written: false, Verified: false, ReadbackPercent: null, ErrorCode.Internal);
            }

            // A6：判据是 fail-closed 的"写入 ∧ 读回校验都成功"。
            // 旧判据只看 !Verified，于是 `Written=true, Verified=false`（写进去了但不知道写成什么）
            // 和 `Written=false, Verified=true`（自相矛盾：没写却"校验通过"）都被当成回退成功。
            // 前者比"根本没写"更危险：硬件被确认改过、却无法确认改成什么，此时状态机若宣称
            // Auto 并放行，用户看到的是"已回到固件控制"，实际占空比无人知晓。
            // 后者是执行器缺陷，同样不能算成功——一个自相矛盾的 outcome 只可能来自没被正确实现的适配器。
            if (!(outcome.Written && outcome.Verified))
            {
                Audit("fallback-unverified:code=" + outcome.Error + ":written=" + outcome.Written);
                var failed = new FallbackFailedEvent(_time.GetUtcNow());
                var locked = _coordinator.Handle(failed, default);
                Volatile.Write(ref _state, (int)locked.To);
                SyncStateStore();
                AfterHandle?.Invoke(failed, locked);
                Audit($"state-audit:reason={locked.Reason}:state={locked.To}:event={nameof(FallbackFailedEvent)}");
                return;
            }

            Audit("fallback-verified");
        }
        finally
        {
            Volatile.Write(ref _fallingBack, false);
        }
    }

    /// <summary>进入 Manual 的副作用（SDS §6.2 / §3.3 规则 3）：选一个可写通道并读基线。</summary>
    /// <remarks>
    /// 首帧下发由<b>调用方</b>决定（M1 裁决 3：状态机不承载"读基线"职责，本类只负责准备基线）。
    /// 基线读回为 <c>null</c> 是<b>合法</b>的：SDS §3.4 明确"读回为 null 时按请求值下发，
    /// 这一拍是基线建立拍"——固件自动模式下 PWM 寄存器读不到值，此时编一个基线比不编更糟。
    /// </remarks>
    private async Task EnterManualAsync(int? requested, CancellationToken ct)
    {
        int? channel = null;
        try
        {
            var info = await _fan.ProbeAsync(ct).ConfigureAwait(false);
            foreach (var candidate in info.Channels)
            {
                if (info.IsWritable && candidate.TachIndex is not null &&
                    (requested is null || candidate.ControlIndex == requested))
                {
                    // 只有带转速反馈的通道才可写（SDS §3.3 规则 4：没有读回就无法验证）。
                    channel = candidate.ControlIndex;
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：探测失败属"能力此刻不可用"（运行期收紧，SDS §4.5 规则 4），
            // 不是控制循环的错误；下面按"没有可写通道"处理，走同一条退出路径。
            Audit("manual-probe-exception:" + ex.GetType().Name);
        }

        if (channel is null)
        {
            // 能力层说 Supported、实测却无可写通道：不能带着"写不了的手动状态"继续
            // （用户会以为自己在控制）。退回 Auto 并留痕。
            // 用 FirmwareTakeoverEvent 是因为矩阵里只有它做 "Manual → Auto 且 RequiresFallback=false"：
            // 我们从未写过任何值，无需 SetDefault。
            Audit("manual-entry-no-writable-channel");
            Enqueue(new FirmwareTakeoverEvent(_time.GetUtcNow()));
            return;
        }

        // A previous fan's last target cannot serve as drift evidence for this channel.
        Interlocked.Exchange(ref _lastAppliedBits, NoAppliedBits);
        Volatile.Write(ref _returnPending, false);
        Volatile.Write(ref _manualChannel, channel.Value);

        double? baseline = null;
        try
        {
            baseline = await _fan.ReadDutyAsync(channel.Value, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：读基线失败等价于"基线不可用"（null），不是致命错误——
            // SDS §3.4 允许无基线下发首值，硬件下一拍读回后即成为新基线。
            Audit("manual-baseline-exception:" + ex.GetType().Name);
        }

        Audit(baseline is null ? "manual-baseline-unavailable" : "manual-baseline-established");
    }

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
        catch (Exception)
        {
            // 收敛理由：审计写入器（M4-C）可能因磁盘/ACL 失败而抛；控制循环不能因此停摆
            // （§3.6 I2 的强制义务优先于留痕）。写类 op 的 fail-closed 由 M4-C 在协议层做。
        }
    }
}
