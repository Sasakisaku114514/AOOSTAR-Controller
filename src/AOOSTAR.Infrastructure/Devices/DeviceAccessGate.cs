using System.Diagnostics;
using AOOSTAR.Domain;

namespace AOOSTAR.Infrastructure.Devices;

/// <summary>
/// 设备访问门（SDS §5.1）：<b>单个专用线程</b>消费优先队列，任何时刻至多一个 op 触碰设备。
/// </summary>
/// <remarks>
/// <para>
/// 实现取舍（三条都与「不许把调用方挂死」有关）：
/// </para>
/// <list type="number">
/// <item>
/// <b>专用线程而非 <c>Task.Run</c></b>：op 触碰的是 COM / 内核驱动对象，
/// 线程必须是稳定的、可命名的、可 <see cref="Thread.Join"/> 的；线程池线程做不到「绝不并发」的强保证。
/// </item>
/// <item>
/// <b>硬超时 = 调用方等待上限，不是 op 的中断</b>：<see cref="Thread.Abort"/> 已不可用，
/// 也不能安全抢占正在执行的非托管调用。因此超时只让<b>调用方</b>以
/// <see cref="ErrorCode.DeviceBusy"/> 结束等待；那个 op 仍会在专用线程上跑完，
/// 结果被丢弃，线程随后继续服务下一个 op。<b>并发数依然恒为 1</b>。
/// 代价：一个卡死很久的 op 会推迟后续所有 op（它们各自按自己的预算超时失败），
/// 这比「两个线程同时进 LHM」安全得多。
/// </item>
/// <item>
/// <b>抢占分两层</b>：<see cref="DeviceOpPriority.Fallback"/> 入队时清空
/// <see cref="DeviceOpPriority.Write"/> / <see cref="DeviceOpPriority.Sample"/> 待执行项，
/// 并让它们以 <see cref="DeviceAccessPreemptedException"/> 结束（静默丢弃会让调用方的写命令永久悬挂）；
/// 同时<b>软抢占</b>正在执行的那一条——取消其门内链接令牌，让 op 自己尽快退出。
/// 单线程 + 不 Abort 意味着无法硬杀 op，所以「正在执行」这一层只能靠协作：
/// 不响应取消的 op 会让回退按 500 ms 预算以 <see cref="ErrorCode.DeviceBusy"/> 失败
/// （可接受的最坏情况，最终由 Guardian 抢跨进程锁兜底）。
/// </item>
/// </list>
/// <para>
/// 完成语义用「一次认领（claim）」实现：op 的结果、超时、取消、释放、抢占五条路径
/// 通过 <see cref="Interlocked.CompareExchange(ref int, int, int)"/> 竞争唯一的完成权，
/// 因此任何 Task 都只会完成一次，且不会出现「先超时后又冒出一个结果」的撕裂。
/// </para>
/// </remarks>
public sealed class DeviceAccessGate : IDeviceAccessGate
{
    /// <summary>采样硬超时（SDS §5.1）。</summary>
    public static readonly TimeSpan SampleTimeout = TimeSpan.FromMilliseconds(200);

    /// <summary>写入硬超时（SDS §5.1）。</summary>
    public static readonly TimeSpan WriteTimeout = TimeSpan.FromMilliseconds(200);

    /// <summary>回退的<b>执行期</b>硬超时（SDS §5.1）：从开始执行起算，500 ms。</summary>
    public static readonly TimeSpan FallbackTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// 回退的排队总上限（SDS §5.1）：排队超过它就没必要再执行了，直接 <see cref="ErrorCode.DeviceBusy"/>。
    /// </summary>
    /// <remarks>
    /// 单独设上限的理由（SDS §5.1 表格）：回退的 500 ms 从<b>开始执行</b>起算，
    /// 若不给排队设界，一个卡死的低优先级 op 会让回退在队列里无限等——安全生产路径不能这么设计；
    /// 反过来若把 500 ms 从提交起算，"回退不抢占回退"这条规则会让后到的回退<b>注定失败</b>。
    /// </remarks>
    public static readonly TimeSpan FallbackQueueCap = TimeSpan.FromSeconds(5);

    /// <summary><see cref="Dispose"/> 等待专用线程退出的上限；超时则放手（线程是后台线程，不阻塞进程退出）。</summary>
    private static readonly TimeSpan DisposeJoinTimeout = TimeSpan.FromSeconds(5);

    private readonly object _sync = new();
    private readonly PriorityQueue<PendingOp, (int Priority, long Sequence)> _queue = new();
    private readonly Thread _worker;

    private long _sequence;
    private int _workerThreadId;
    private volatile bool _executing;

    /// <summary>
    /// 正在执行的 op（出队即登记，执行完毕清空）。软抢占靠它找到「占着设备的那一位」。
    /// </summary>
    private volatile PendingOp? _current;

    private bool _disposed;

    /// <summary>创建门并启动专用线程（线程立即就绪，空队列时阻塞等待）。</summary>
    public DeviceAccessGate()
    {
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "AOOSTAR.DeviceAccessGate",
        };
        _worker.Start();
    }

    /// <summary>是否已释放（诊断用）。</summary>
    public bool IsDisposed
    {
        get
        {
            lock (_sync)
            {
                return _disposed;
            }
        }
    }

    /// <summary>专用线程的托管线程 ID；启动完成前为 0（诊断用）。</summary>
    public int WorkerThreadId => Volatile.Read(ref _workerThreadId);

    /// <inheritdoc />
    public Task<T> RunAsync<T>(DeviceOpPriority priority, Func<CancellationToken, T> op, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(op);

        if (!Enum.IsDefined(priority))
        {
            throw new ArgumentOutOfRangeException(nameof(priority), priority, "未知的设备操作优先级。");
        }

        // 重入检测：op 内部再排队 = 执行器等待自己 = 死锁。
        // 这里同步抛（不返回 Task），让调用点在栈上失败，不要把一个注定挂死的任务传下去。
        if (_executing && Environment.CurrentManagedThreadId == Volatile.Read(ref _workerThreadId))
        {
            throw new InvalidOperationException(
                "设备访问门的 op 内部不得再次调用 RunAsync：单线程执行器会等待自己，必然死锁。");
        }

        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(ct);
        }

        var callerWait = CallerWaitOf(priority);
        var stopwatch = Stopwatch.StartNew();
        var pending = new PendingOp<T>(
            priority,
            Interlocked.Increment(ref _sequence),
            callerWait,
            Stopwatch.GetTimestamp(),
            op,
            ct,
            unbudgeted: false);

        List<PendingOp>? preempted = null;
        PendingOp? preemptedRunning = null;
        PendingOp? runningToCancel = null;
        lock (_sync)
        {
            if (_disposed)
            {
                return Task.FromException<T>(
                    new ObjectDisposedException(nameof(DeviceAccessGate), "设备访问门已释放。"));
            }

            if (priority == DeviceOpPriority.Fallback)
            {
                // 清空动作与「回退入队」在同一把锁内完成：不存在「回退已入队、写命令又挤进来」的空窗。
                preempted = TakeLowerPriorityLocked();

                // 软抢占：正在执行的 Write/Sample 也要让路。
                // 「撤销完成权」与「请求取消」是<b>两件独立的事</b>，不能用一个 TryClaim 结果同时决定：
                // 一个卡住的 op 必然已经超时（或已被调用方取消），完成权早已被消耗——
                // 而那一刻恰恰是唯一需要软抢占的时刻。抢不到完成权时仍必须撤销在飞 op。
                var running = _current;
                if (running is not null && running.Priority != DeviceOpPriority.Fallback)
                {
                    if (running.TryClaim())
                    {
                        // 抢到了：调用方还没结束，立刻用抢占异常收尾。
                        preemptedRunning = running;
                    }

                    runningToCancel = running;
                }
            }

            _queue.Enqueue(pending, ((int)priority, pending.Sequence));
            Monitor.Pulse(_sync);
        }

        if (preempted is not null)
        {
            // 出锁后再 fault：调用方的延续（RunContinuationsAsynchronously）不会在锁内跑。
            foreach (var item in preempted)
            {
                if (item.TryClaim())
                {
                    item.TrySetException(new DeviceAccessPreemptedException(item.Priority));
                }
            }
        }

        if (preemptedRunning is not null)
        {
            // 先让调用方立刻拿到抢占异常，再请求协作式取消让 op 尽快退出。
            preemptedRunning.TrySetException(new DeviceAccessPreemptedException(preemptedRunning.Priority));
        }

        // 取消请求与是否抢到完成权无关；且在锁外发（取消回调可能很慢，不能占着队列的锁）。
        runningToCancel?.RequestPreemption();

        var remaining = callerWait - stopwatch.Elapsed;
        if (remaining < TimeSpan.Zero)
        {
            remaining = TimeSpan.Zero;
        }

        return CompleteAsync(pending, remaining, ct);
    }

    /// <inheritdoc />
    public Task<T> RunUnbudgetedAsync<T>(Func<CancellationToken, T> op, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(op);

        // 重入检测与 RunAsync 完全一致：op 内部再排队 = 执行器等待自己 = 死锁。
        if (_executing && Environment.CurrentManagedThreadId == Volatile.Read(ref _workerThreadId))
        {
            throw new InvalidOperationException(
                "设备访问门的 op 内部不得再次调用 RunUnbudgetedAsync：单线程执行器会等待自己，必然死锁。");
        }

        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(ct);
        }

        // 无预算：CallerWait 只作为诊断信息存在（TimeSpan.MaxValue = 没有上界），
        // 真正的界由 ct 提供。
        var pending = new PendingOp<T>(
            DeviceOpPriority.Fallback,
            Interlocked.Increment(ref _sequence),
            TimeSpan.MaxValue,
            Stopwatch.GetTimestamp(),
            op,
            ct,
            unbudgeted: true);

        lock (_sync)
        {
            if (_disposed)
            {
                return Task.FromException<T>(
                    new ObjectDisposedException(nameof(DeviceAccessGate), "设备访问门已释放。"));
            }

            // 只入队：不清队列、不软抢占正在跑的项（见接口注释：初始化不是安全事件）。
            // 优先级仍是 Fallback，因此它一定排在所有 Write/Sample 之前，也不会被后来的 Fallback 抢占
            //（既有规则：Fallback 之间不互抢）。
            _queue.Enqueue(pending, ((int)DeviceOpPriority.Fallback, pending.Sequence));
            Monitor.Pulse(_sync);
        }

        return CompleteAsync(pending, remaining: null, ct);
    }

    /// <summary>释放门：队列中未执行项全部以 <see cref="ObjectDisposedException"/> 完成，线程优雅退出。</summary>
    public void Dispose()
    {
        List<PendingOp> pending = new();
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            while (_queue.TryDequeue(out var item, out _))
            {
                pending.Add(item);
            }

            Monitor.PulseAll(_sync);
        }

        // 队列由 Dispose 自己清空：即使专用线程正卡在某个 op 里，调用方的 Task 也不会悬挂。
        foreach (var item in pending)
        {
            if (item.TryClaim())
            {
                item.TrySetException(
                    new ObjectDisposedException(nameof(DeviceAccessGate), "设备访问门已释放，未执行的 op 全部终止。"));
            }
        }

        // 不在 op 内部 Join 自己（那才是真死锁）。
        if (Environment.CurrentManagedThreadId != Volatile.Read(ref _workerThreadId))
        {
            _worker.Join(DisposeJoinTimeout);
        }
    }

    /// <summary>
    /// 调用方等待的<b>绝对</b>上限：Sample/Write 从提交起算 200 ms；
    /// Fallback = 排队上限 5 s + 执行预算 500 ms（SDS §5.1：500 ms 从开始执行起算）。
    /// </summary>
    private static TimeSpan CallerWaitOf(DeviceOpPriority priority) => priority switch
    {
        DeviceOpPriority.Fallback => FallbackQueueCap + FallbackTimeout,
        DeviceOpPriority.Write => WriteTimeout,
        DeviceOpPriority.Sample => SampleTimeout,
        _ => throw new ArgumentOutOfRangeException(nameof(priority), priority, "未知的设备操作优先级。"),
    };

    /// <summary>
    /// 等待 op 完成，并在预算内未完成时把<b>调用方</b>以 <see cref="ErrorCode.DeviceBusy"/> 结束。
    /// </summary>
    /// <param name="pending">排队项。</param>
    /// <param name="remaining">
    /// 调用方等待上限；<c>null</c> = <b>无预算</b>（<see cref="RunUnbudgetedAsync{T}"/>）：不挂定时器，
    /// 只保留取消注册。这条分支<b>不是</b>第二套完成逻辑，只是同一个完成权竞争里少了一个竞争者。
    /// </param>
    /// <param name="ct">调用方令牌。</param>
    private static async Task<T> CompleteAsync<T>(PendingOp<T> pending, TimeSpan? remaining, CancellationToken ct)
    {
        // 无预算时连定时器对象都不建：一个空转的 Timer 在 net10 上是无谓的分配，
        // 更重要的是"没有这个参与者"比"参与者被设为无穷大"更难被误用。
        Timer? timeoutTimer = remaining is TimeSpan wait
            ? new Timer(
                static state =>
                {
                    var op = (PendingOp)state!;
                    if (op.TryClaim())
                    {
                        op.TrySetException(new DeviceAccessException(
                            ErrorCode.DeviceBusy,
                            $"设备操作超时（优先级 {op.Priority}，调用方等待上限 {op.CallerWait.TotalMilliseconds:0} ms）。op 已放弃等待，设备线程跑完该 op 后继续。"));
                    }
                },
                pending,
                wait,
                Timeout.InfiniteTimeSpan)
            : null;

        using var _ = timeoutTimer;

        using var registration = ct.CanBeCanceled
            ? ct.Register(
                static state =>
                {
                    var cancelState = (CancelState)state!;
                    if (cancelState.Op.TryClaim())
                    {
                        cancelState.Op.TrySetCanceled(cancelState.Token);
                    }
                },
                new CancelState(pending, ct))
            : default;

        return await pending.Task.ConfigureAwait(false);
    }

    private void WorkerLoop()
    {
        Volatile.Write(ref _workerThreadId, Environment.CurrentManagedThreadId);
        try
        {
            while (true)
            {
                PendingOp op;
                lock (_sync)
                {
                    while (_queue.Count == 0 && !_disposed)
                    {
                        Monitor.Wait(_sync);
                    }

                    if (_disposed)
                    {
                        break;
                    }

                    op = _queue.Dequeue();

                    // 与出队同锁登记「正在执行的 op」：抢占方由此看到它，窗口只剩「已登记未开跑」，
                    // 那种情况下认领会赢，Execute 进门就会跳过，一次设备访问都不会做。
                    _current = op;
                }

                try
                {
                    // 入队后、开跑前已被放弃（超时 / 取消 / 抢占）的项直接跳过：
                    // 不为一个没人等的 op 去动设备。
                    if (!op.IsClaimed)
                    {
                        Execute(op);
                    }
                }
                finally
                {
                    _current = null;
                }
            }
        }
        finally
        {
            Volatile.Write(ref _workerThreadId, 0);

            // 兜底：Dispose 通常已清空队列，这里覆盖「线程异常退出」等极端路径。
            DrainQueue(static () => new ObjectDisposedException(
                nameof(DeviceAccessGate),
                "设备访问门已释放，未执行的 op 全部终止。"));
        }
    }

    private void Execute(PendingOp op)
    {
        var queued = Stopwatch.GetElapsedTime(op.EnqueuedAt);

        // 回退：500 ms 从开始执行起算（SDS §5.1），排队另有 5 s 总上限。
        // 排队超限就不必再执行了——设备马上要交给 Guardian，这里多动一次反而更危险。
        //
        // 无预算项（RunUnbudgetedAsync）两条都不适用：它的唯一上界是 ct，
        // 排队也不受 5 s 限制（前面有别的 Fallback 时"等它"是对的）。
        Timer? executionTimer = null;
        if (op.Priority == DeviceOpPriority.Fallback && !op.Unbudgeted)
        {
            if (queued > FallbackQueueCap)
            {
                if (op.TryClaim())
                {
                    op.TrySetException(new DeviceAccessException(
                        ErrorCode.DeviceBusy,
                        $"回退排队超过上限 {FallbackQueueCap.TotalSeconds:0} s（实际 {queued.TotalMilliseconds:0} ms），放弃执行。"));
                }

                return;
            }

            executionTimer = new Timer(
                static state =>
                {
                    var target = (PendingOp)state!;
                    if (target.TryClaim())
                    {
                        target.TrySetException(new DeviceAccessException(
                            ErrorCode.DeviceBusy,
                            $"回退执行超过 {FallbackTimeout.TotalMilliseconds:0} ms 预算。"));
                    }
                },
                op,
                FallbackTimeout,
                Timeout.InfiniteTimeSpan);
        }

        using var _ = executionTimer;

        // 每个 op 一个内部 CTS（链接调用方 token）：软抢占只在这里取消，不碰调用方自己的令牌。
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(op.CallerToken);
        op.AttachInternalToken(cts);

        // 抢占可能发生在「出队登记」与「CTS 建好」之间：那一下 Cancel 无处可发，
        // 所以用 PreemptRequested 补一次，避免漏掉。
        if (op.PreemptRequested)
        {
            TryCancel(cts);
        }

        _executing = true;
        try
        {
            // 结果由 TrySet* 写入：若这期间调用方已超时/取消/被抢占（认领成功），结果被丢弃，
            // 线程继续服务下一个 op——这就是「不中断 op、但也不让调用方多等」的落点。
            op.TrySetResult(op.Invoke(cts.Token));
        }
        catch (OperationCanceledException canceled)
        {
            op.TrySetException(canceled);
        }
        catch (Exception exception)
        {
            // 适配器异常必须回到调用方（由它决定回退），不能吞在这里，也不能杀掉专用线程。
            op.TrySetException(exception);
        }
        finally
        {
            _executing = false;
            op.DetachInternalToken();
        }
    }

    private static void TryCancel(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // op 已经结束、CTS 已释放：没有要取消的东西。
        }
        catch (AggregateException)
        {
            // 某个取消回调自己抛了：不能让抢占方（回退路径）因此失败。
        }
    }

    /// <summary>取出所有回退项、只留 <see cref="DeviceOpPriority.Fallback"/>，保持相对顺序（序号不回退）。</summary>
    private List<PendingOp> TakeLowerPriorityLocked()
    {
        var keep = new List<PendingOp>();
        var drop = new List<PendingOp>();

        while (_queue.TryDequeue(out var item, out _))
        {
            if (item.Priority == DeviceOpPriority.Fallback)
            {
                keep.Add(item);
            }
            else
            {
                drop.Add(item);
            }
        }

        foreach (var item in keep)
        {
            _queue.Enqueue(item, ((int)item.Priority, item.Sequence));
        }

        return drop;
    }

    private void DrainQueue(Func<Exception> exceptionFactory)
    {
        var drained = new List<PendingOp>();
        lock (_sync)
        {
            while (_queue.TryDequeue(out var item, out _))
            {
                drained.Add(item);
            }
        }

        foreach (var item in drained)
        {
            if (item.TryClaim())
            {
                item.TrySetException(exceptionFactory());
            }
        }
    }

    /// <summary>
    /// 取消回调的状态。<b>必须用具体类型而不是元组</b>：<c>(PendingOp&lt;T&gt;, CancellationToken)</c>
    /// 装箱后无法转成 <c>(PendingOp, CancellationToken)</c>（值类型无继承），会在取消回调里抛 InvalidCastException。
    /// </summary>
    private readonly record struct CancelState(PendingOp Op, CancellationToken Token);

    /// <summary>
    /// 一条排队中的设备操作。完成权由 <c>_claim</c> 唯一决定（见类型备注）。
    /// </summary>
    private abstract class PendingOp
    {
        private int _claim;
        private CancellationTokenSource? _internalCts;
        private volatile bool _preemptRequested;

        protected PendingOp(
            DeviceOpPriority priority,
            long sequence,
            TimeSpan callerWait,
            long enqueuedAt,
            CancellationToken callerToken,
            bool unbudgeted)
        {
            Priority = priority;
            Sequence = sequence;
            CallerWait = callerWait;
            EnqueuedAt = enqueuedAt;
            CallerToken = callerToken;
            Unbudgeted = unbudgeted;
        }

        /// <summary>优先级（数值小者先执行）。</summary>
        internal DeviceOpPriority Priority { get; }

        /// <summary>
        /// 是否走无预算通道（<see cref="RunUnbudgetedAsync{T}"/>）：<c>Execute</c> 因此跳过排队上限与执行期定时器，
        /// 调用方等待也跳过超时定时器。
        /// </summary>
        internal bool Unbudgeted { get; }

        /// <summary>提交序号：同优先级按它 FIFO，用来抵消 <see cref="PriorityQueue{TElement, TPriority}"/> 的不稳定性。</summary>
        internal long Sequence { get; }

        /// <summary>调用方等待的绝对上限（Sample/Write 含排队；Fallback = 排队上限 + 执行预算）。</summary>
        internal TimeSpan CallerWait { get; }

        /// <summary>入队时刻（<see cref="Stopwatch.GetTimestamp"/>），用来算排队时长。</summary>
        internal long EnqueuedAt { get; }

        /// <summary>调用方原始令牌（超时/取消判定用它，不下发给 op）。</summary>
        internal CancellationToken CallerToken { get; }

        /// <summary>是否已有路径认领完成权。</summary>
        internal bool IsClaimed => Volatile.Read(ref _claim) != 0;

        /// <summary>是否已请求过软抢占（补发 Cancel 用）。</summary>
        internal bool PreemptRequested => _preemptRequested;

        /// <summary>认领完成权；只有第一个调用者能拿到 true。</summary>
        internal bool TryClaim() => Interlocked.CompareExchange(ref _claim, 1, 0) == 0;

        /// <summary>登记执行期的内部 CTS（只在专用线程上调用）。</summary>
        internal void AttachInternalToken(CancellationTokenSource cts) => Volatile.Write(ref _internalCts, cts);

        /// <summary>注销内部 CTS（op 结束，随后由 <c>using</c> 释放）。</summary>
        internal void DetachInternalToken() => Volatile.Write(ref _internalCts, null);

        /// <summary>
        /// 请求软抢占：置标记并取消内部令牌。CTS 尚未建好时只留标记，由 <c>Execute</c> 补发。
        /// </summary>
        internal void RequestPreemption()
        {
            _preemptRequested = true;

            var cts = Volatile.Read(ref _internalCts);
            try
            {
                cts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // op 已结束：没有要取消的东西。
            }
            catch (AggregateException)
            {
                // 某个取消回调自己抛了：抢占方（回退路径）不能因此失败。
            }
        }

        internal abstract object? Invoke(CancellationToken token);

        internal abstract void TrySetResult(object? value);

        internal abstract void TrySetException(Exception exception);

        internal abstract void TrySetCanceled(CancellationToken token);
    }

    private sealed class PendingOp<T> : PendingOp
    {
        private readonly Func<CancellationToken, T> _op;

        // RunContinuationsAsynchronously：调用方的 await 延续绝不跑在设备专用线程上，
        // 否则一段长延续就把后面所有 op 顶住了（等于把并发问题换了个位置）。
        private readonly TaskCompletionSource<T> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal PendingOp(
            DeviceOpPriority priority,
            long sequence,
            TimeSpan callerWait,
            long enqueuedAt,
            Func<CancellationToken, T> op,
            CancellationToken ct,
            bool unbudgeted)
            : base(priority, sequence, callerWait, enqueuedAt, ct, unbudgeted)
        {
            _op = op;
        }

        internal Task<T> Task => _tcs.Task;

        internal override object? Invoke(CancellationToken token) => _op(token);

        internal override void TrySetResult(object? value) => _tcs.TrySetResult((T)value!);

        internal override void TrySetException(Exception exception) => _tcs.TrySetException(exception);

        internal override void TrySetCanceled(CancellationToken token) => _tcs.TrySetCanceled(token);
    }
}
