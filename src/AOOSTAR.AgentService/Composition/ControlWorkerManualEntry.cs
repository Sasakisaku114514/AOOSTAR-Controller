using System.Diagnostics;
using AOOSTAR.Application.Control;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Ipc;

namespace AOOSTAR.AgentService.Composition;

/// <summary>
/// 控制循环的"进入手动"侧（<see cref="ControlWorker"/> 的最小投影）。
/// </summary>
/// <remarks>
/// <b>为什么需要这层窄接口</b>：<see cref="ControlWorker"/> 是冻结核心（sealed，不得改），
/// 而"投递事件 → 轮询状态 → 超时放弃"这段逻辑必须能在没有真实硬件、没有真实控制循环的
/// 用例里被逐条断言（尤其是超时分支：它只能在"状态永远不转"的端口上复现）。
/// 因此把用到的三件事（读状态 / 读通道 / 投递）抽成端口，生产实现只有下面那个转发类。
/// </remarks>
internal interface IManualEntryControl
{
    /// <summary>当前控制状态。</summary>
    ControlState State { get; }
    bool CanUnlock { get; }
    bool CanResumeLease => false;

    /// <summary>当前受手动控制的通道；不在 Manual 时为 <c>null</c>。</summary>
    int? ManualChannel { get; }

    /// <summary>最近一次状态机准入拒绝串（<c>missing:*</c>）；从未拒绝为 <c>null</c>（只读投影）。</summary>
    string? LastAdmissionRejection { get; }

    /// <summary>投递一个用户事件（不阻塞）。</summary>
    ValueTask<ControlPostResult> PostAsync(ControlEvent e, CancellationToken ct);
}

/// <summary>
/// <see cref="IManualEntryControl"/> 的生产实现：把调用原样转给 <see cref="ControlWorker"/>。
/// </summary>
internal sealed class ControlWorkerEntryControl : IManualEntryControl
{
    private readonly ControlWorker _worker;

    public ControlWorkerEntryControl(ControlWorker worker)
    {
        ArgumentNullException.ThrowIfNull(worker);
        _worker = worker;
    }

    public ControlState State => _worker.State;
    public bool CanUnlock => _worker.CanRequestUnlock;
    public bool CanResumeLease => _worker.CanResumeLease;

    public int? ManualChannel => _worker.ManualChannel;

    public string? LastAdmissionRejection => _worker.LastAdmissionRejection;

    public ValueTask<ControlPostResult> PostAsync(ControlEvent e, CancellationToken ct) => _worker.PostAsync(e, ct);
}

/// <summary>
/// <see cref="IManualEntryRequestor"/> 的生产实现：投递 <see cref="EnterManualRequest"/>，
/// 然后等状态机真的转到 Manual（上限 2 s）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么要"等"而不是"投完就算"</b>：事件是异步消费的（单线程控制循环）。
/// 投递成功只说明"排进了队列"，而 <see cref="EnterManualRequest"/> 还要过准入矩阵
/// （温度有效 / 用户确认 / 持租约 / 能力支持，SDS §3.6）。立刻回成功会让 UI 紧接着发
/// <c>fan.set</c>，而那时状态可能还是 Auto——用户看到的是"接管成功，但设置无效"。
/// </para>
/// <para>
/// <b>为什么是 2 s</b>：控制循环一拍之内就会消费这条事件（它不等待任何设备 IO，
/// 进 Manual 的那一步探测在事件被消费之后才发生）。2 s 覆盖了"事件排在几条安全事件之后"，
/// 又短到 UI 可以把它当成一次同步操作。超过它还没转，说明准入没过或循环停摆，两者都该报失败。
/// </para>
/// <para>
/// <b>为什么超时用 <see cref="Stopwatch"/> 而不是注入的时钟</b>：判超时必须单调。
/// 注入的 <see cref="TimeProvider"/> 是墙上时钟，用户改系统时间（或 NTP 回拨）会让
/// "已经过了多久"倒退，阈值就再也到不了——表现为"点了接管一直转圈"。
/// 而事件时间戳仍取注入的时钟：它要与状态机/审计用同一个时间源，否则同一次接管在
/// 审计链与状态快照里会是两个时刻。
/// </para>
/// </remarks>
internal sealed class ControlWorkerManualEntry : IManualEntryRequestor
{
    /// <summary>状态迁移的最长等待（见类型注释"为什么是 2 s"）。</summary>
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(2);

    /// <summary>轮询间隔：控制循环一拍的处理量在微秒级，20 ms 足够快且不会空转烧核。</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(20);

    private readonly IManualEntryControl _control;
    private readonly TimeProvider _time;
    private readonly TimeSpan _timeout;

    /// <summary>生产装配：直接包一个控制编排者，超时取 <see cref="DefaultTimeout"/>。</summary>
    public ControlWorkerManualEntry(ControlWorker worker, TimeProvider time)
        : this(new ControlWorkerEntryControl(worker), time, DefaultTimeout)
    {
    }

    /// <summary>可注入超时的装配（用例用它把 2 s 压到毫秒级，避免让 CI 真的等两秒）。</summary>
    internal ControlWorkerManualEntry(IManualEntryControl control, TimeProvider time, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(time);

        if (timeout <= TimeSpan.Zero)
        {
            // 非正超时会让循环第一条就判超时，等于"永远接管不了"；这是装配错误，不该静默接受。
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "超时必须为正。");
        }

        _control = control;
        _time = time;
        _timeout = timeout;
    }

    /// <inheritdoc />
    public bool CanUnlock => _control.CanUnlock;
    public bool CanResumeLease => _control.CanResumeLease;

    public async ValueTask<ManualEntryResult> EnterAsync(int? channel, bool unlock, CancellationToken ct)
    {
        if (unlock ? !CanUnlock : _control.State == ControlState.Locked)
            return ManualEntryResult.Rejected(ErrorCode.ControlUnavailable, "locked");
        // 已在该通道上：不投事件（状态机也只会回 already-manual），直接确认。
        if (_control.State == ControlState.Manual &&
            _control.ManualChannel is { } already &&
            (channel is null || channel == already))
        {
            return ManualEntryResult.Entered(already);
        }

        // 记住投递前的拒绝串：超时路径只回传"本次投递之后发生的拒绝"。
        // DescribeMissingAdmission 每次拒绝都产出新串实例，引用相同即说明此后没有新拒绝
        // ——此时把上一次接管的遗留原因当成这一次的原因，是编造事实（宁可只回 timeout）。
        var rejectionBeforePost = _control.LastAdmissionRejection;

        var now = _time.GetUtcNow();
        ControlEvent request = unlock
            ? new UnlockRequest(UserConfirmed: true, now) { Channel = channel }
            : new EnterManualRequest(UserConfirmed: true, now) { Channel = channel };
        var posted = await _control.PostAsync(request, ct).ConfigureAwait(false);

        if (posted != ControlPostResult.Accepted)
        {
            // 队满 = "稍后重试"；已停止 = "别重试了，等服务重连"。两者不能用同一个原因。
            return ManualEntryResult.Rejected(
                posted == ControlPostResult.QueueFull ? ErrorCode.RateLimited : ErrorCode.ControlUnavailable,
                posted == ControlPostResult.QueueFull ? "queue-full" : "stopped");
        }

        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (_control.State == ControlState.Manual && _control.ManualChannel is { } current)
            {
                // 并发接管也要核对请求的通道。NEX 395 仅提供一个联动通道。
                return channel is null || channel == current
                    ? ManualEntryResult.Entered(current)
                    : ManualEntryResult.Rejected(ErrorCode.ControlUnavailable, "channel-mismatch");
            }

            if (Stopwatch.GetElapsedTime(started) >= _timeout)
            {
                // S2：超时不再只回 timeout——把窗口内最后一次准入拒绝串带给分派器，
                // 由它经固定词表过滤后放进失败响应的 data.reason。
                var rejectionAfter = _control.LastAdmissionRejection;
                return ManualEntryResult.Timeout(
                    ReferenceEquals(rejectionBeforePost, rejectionAfter) ? null : rejectionAfter);
            }

            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }
    }
}
