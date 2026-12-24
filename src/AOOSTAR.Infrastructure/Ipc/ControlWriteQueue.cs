using System.Threading.Channels;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;

namespace AOOSTAR.Infrastructure.Ipc;

/// <summary>
/// 写入被队列拒绝（<b>有明确的 <see cref="ErrorCode"/></b>，不是一个布尔）。
/// </summary>
/// <remarks>
/// <b>为什么用异常而不是 <c>bool</c>/结果枚举</b>：写队列的入口要能包住
/// "任意一段返回 T 的写入逻辑"（<c>fan.set</c> 返回 <c>ManualTargetResult</c>、
/// <c>fan.default</c> 返回 <see cref="ErrorCode"/>）。用结果枚举就得写泛型的
/// <c>Result&lt;T&gt;</c> 或让每个调用点拆包，而拆包点一多必有一处把"拒绝"当"成功"。
/// 拒绝是<b>罕见且必须打断控制流</b>的事件，异常恰好表达这件事，且分派器里只需一个 <c>catch</c>。
/// </remarks>
public sealed class ControlWriteRejectedException : Exception
{
    /// <summary>按拒绝类别与原因创建。</summary>
    /// <param name="rejection">
    /// <see cref="RequestRejection.WriteQueueFull"/>（队满）或
    /// <see cref="RequestRejection.ControlStopped"/>（已停止/被清空）。
    /// </param>
    /// <param name="message">原因。</param>
    /// <remarks>
    /// <b>为什么携带类别而不是 <see cref="ErrorCode"/></b>（M4-B 修订 B2）：错误码在协议层
    /// 只允许有一个来源（<see cref="ProtocolErrors.Map"/>）。异常里直接塞错误码，等于在队列入口
    /// 另开了一套"码 → 客户端处置"的判断，而两套映射迟早会分叉（队满有时报 RateLimited、
    /// 有时报 ControlUnavailable，UI 就会时而重试时而放弃）。
    /// </remarks>
    public ControlWriteRejectedException(RequestRejection rejection, string message)
        : base(message) => Rejection = rejection;

    /// <summary>拒绝类别（唯一来源；协议层用 <see cref="ProtocolErrors.Map"/> 取码）。</summary>
    public RequestRejection Rejection { get; }

    /// <summary>对应错误码（仅用于日志/诊断，不参与客户端处置）。</summary>
    public ErrorCode Code => ProtocolErrors.Map(Rejection);
}

/// <summary>
/// 硬件写入的串行队列（深度 8，M4-A 移交项）。
/// </summary>
/// <remarks>
/// <para>
/// <b>它解决的到底是什么问题</b>：应用层<b>不做</b>累积限斜率（SDS §3.4 把限斜率放在适配器，
/// 按"当前硬件值 ± 5 %"夹取）。于是 1 s 内到达 N 条 <c>fan.set</c> 时，每条都会被单独夹在
/// "上一拍读回值 ± 5 %"里，而<b>读回值在两次写之间没有时间刷新</b>——N 条写会累积成
/// N × 5 %，一次网络抖动批量重发的写就能把风扇从 30 % 推到 100 %。
/// 队列把并发写变成"一条一条串行执行"，累积就被压在"每拍一次"的量级上。
/// </para>
/// <para>
/// <b>为什么深度是 8</b>：控制环 1 Hz，UI 的手势/滑条在一次拖动里最多产生个位数请求。
/// 8 足够吸收一次拖动；更浅会把正常拖动误判成攻击；更深等于把"累积"重新放回来
/// （8 × 5 % 已经是 40 个百分点）。队满即 <see cref="ErrorCode.RateLimited"/>：
/// 告诉 UI"太快了，稍后重试"，而不是让它以为写入成功。
/// </para>
/// <para>
/// <b>为什么"回退时清空"是必须的</b>（SDS §5.1 / 里程碑 M4-A 约束 2）：回退是最高优先级的
/// 安全动作，目标是<b>尽快</b>把控制权交还固件。队列里排队的写不但注定被 <c>SetDefault</c> 覆盖，
/// 还会在回退之后执行——把刚交还的控制权又抢回来一次。因此触发回退时必须清空队列，
/// 被清空的条目以 <see cref="ErrorCode.ControlUnavailable"/> 结束（与"回退期间快速失败"一致）。
/// </para>
/// </remarks>
public sealed class ControlWriteQueue : IAsyncDisposable
{
    /// <summary>默认深度（M4-A 移交项：8）。</summary>
    public const int DefaultCapacity = 8;

    private readonly Channel<WorkItem> _queue;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private int _queued;
    private int _disposed;

    /// <summary>创建队列并启动消费循环。</summary>
    /// <param name="capacity">深度（≥ 1）。</param>
    public ControlWriteQueue(int capacity = DefaultCapacity)
    {
        if (capacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "队列深度必须为正。");
        }

        Capacity = capacity;

        _queue = Channel.CreateBounded<WorkItem>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            // 不用 Wait：队满必须在 TryWrite 上立刻可见（我们靠返回值判 RateLimited）。
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });

        _loop = RunAsync(_cts.Token);
    }

    /// <summary>队列深度。</summary>
    public int Capacity { get; }

    /// <summary>当前排队数（诊断与测试用）。</summary>
    public int QueuedCount => Volatile.Read(ref _queued);

    /// <summary>
    /// 把一次写入排进队列并等待其完成。
    /// </summary>
    /// <param name="work">实际的写入动作。<b>必须自身是幂等/可被 <c>SetDefault</c> 覆盖的</b>。</param>
    /// <param name="ct">取消：排队中被取消则不再执行（返回前会尽量把条目移出队列）。</param>
    /// <typeparam name="T">写入结果类型。</typeparam>
    /// <exception cref="ControlWriteRejectedException">队满（RateLimited）或已停止（ControlUnavailable）。</exception>
    public async Task<T> EnqueueAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(work);

        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ControlWriteRejectedException(RequestRejection.ControlStopped, "写队列已释放。");
        }

        var completion = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new WorkItem(async token => await work(token).ConfigureAwait(false), completion);

        Interlocked.Increment(ref _queued);
        if (!_queue.Writer.TryWrite(item))
        {
            Interlocked.Decrement(ref _queued);

            // 两种"写不进去"必须区分：已释放（ControlUnavailable）与队满（RateLimited）。
            throw new ControlWriteRejectedException(
                Volatile.Read(ref _disposed) != 0 ? RequestRejection.ControlStopped : RequestRejection.WriteQueueFull,
                Volatile.Read(ref _disposed) != 0 ? "写队列已释放。" : $"写队列已满（{Capacity}）。");
        }

        await using var registration = ct.Register(static state =>
        {
            // 排队中就被取消：让等待方立刻退出。真正执行时仍会检查 token（消费循环传的是它自己的 token）。
            ((WorkItem)state!).Completion.TrySetCanceled();
        }, item);

        return (T)(await completion.Task.ConfigureAwait(false))!;
    }

    /// <summary>
    /// 清空队列：所有<b>尚未开始执行</b>的写入以 <see cref="ErrorCode.ControlUnavailable"/> 结束。
    /// </summary>
    /// <param name="reason">原因（进审计）。</param>
    /// <returns>被清空的条目数。</returns>
    /// <remarks>
    /// <para>
    /// 正在执行的<b>一条</b>不会被中断：它已经把值下发到硬件，硬行中断只会让"写没写完"变成未知。
    /// 它的结果由调用方（回退流程）用 <c>SetDefault</c> 覆盖。
    /// </para>
    /// <para>
    /// <b>清空是尽力而为，安全属性不依赖它</b>（M4-B 修订 B11）。当前唯一的调用点是分派器在
    /// 收到新写请求时"顺带"清一次；回退<b>真正开始的那一刻</b>没有钩子调它（那需要跨层接线：
    /// 回退由 <c>ControlWorker</c> 的消费线程发起，而队列属于 IPC 层）。
    /// 因此真正的保证是<b>出队时</b>的复查：<c>ControlWorker.SetManualTargetAsync</c> 的第一句
    /// 就是 <c>if (Volatile.Read(ref _fallingBack)) return Fail(ControlUnavailable, …)</c>。
    /// 也就是说：即使一条写排在队列里、在回退开始后才轮到执行，它也会在下发前被拒。
    /// 清空带来的额外价值只是"让等待方提早失败"，不是安全边界。
    /// </para>
    /// </remarks>
    public int Clear(string reason)
    {
        var cleared = 0;
        while (_queue.Reader.TryRead(out var item))
        {
            Interlocked.Decrement(ref _queued);
            cleared++;
            item.Completion.TrySetException(
                new ControlWriteRejectedException(RequestRejection.ControlStopped, $"写入已取消：{reason}"));
        }

        return cleared;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _queue.Writer.TryComplete();
        Clear("队列释放");

        await _cts.CancelAsync().ConfigureAwait(false);

        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 收敛理由：本类自己发起的取消，是 Dispose 的正常出口。
        }

        _cts.Dispose();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        // 不用 Task.Run 包同步 IO（禁止项）：本循环的每一步都是真正的异步等待，
        // 写入动作本身（设备门）由适配器保证异步/受超时约束。
        while (!ct.IsCancellationRequested)
        {
            WorkItem item;
            try
            {
                item = await _queue.Reader.ReadAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ChannelClosedException)
            {
                return;
            }

            Interlocked.Decrement(ref _queued);

            if (item.Completion.Task.IsCompleted)
            {
                // 排队期间被取消或被 Clear：不再执行（取消语义优先于"排到了就执行"，
                // 否则用户已经松手的写入会在几秒后生效）。
                continue;
            }

            try
            {
                item.Completion.TrySetResult(await item.Work(ct).ConfigureAwait(false));
            }
            catch (OperationCanceledException ex)
            {
                item.Completion.TrySetCanceled(ex.CancellationToken);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // 收敛理由：单条写入失败（含 ControlWriteRejectedException）只影响它自己，
                // 消费循环必须继续——否则一条失败会让之后的所有写入永久排队。
                item.Completion.TrySetException(ex);
            }
        }
    }

    private sealed record WorkItem(Func<CancellationToken, Task<object?>> Work, TaskCompletionSource<object?> Completion);
}
