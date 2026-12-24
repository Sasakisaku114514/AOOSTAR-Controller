namespace AOOSTAR.Infrastructure.Devices;

/// <summary>
/// 设备操作优先级（SDS §5.1）。<b>数值小者先执行</b>。
/// </summary>
/// <remarks>
/// 顺序不是审美偏好：回退（0）必须能插到所有采样/写入之前，否则最高优先级的
/// 温度失效回退会排在 8 条用户写命令之后，§10「30 s 内达成安全状态」必然失效。
/// </remarks>
public enum DeviceOpPriority
{
    /// <summary>安全回退。进入时清空队列中所有 <see cref="Write"/> / <see cref="Sample"/>。</summary>
    Fallback = 0,

    /// <summary>控制写入（改变设备状态）。</summary>
    Write = 1,

    /// <summary>1 s 采样读取（只读、可被丢弃）。</summary>
    Sample = 2,
}

/// <summary>
/// 设备访问门（SDS §5.1）：把「采样 / 写入 / 回退」串行化到<b>同一个专用线程</b>上，
/// 保证任何时刻只有一个 op 触碰 LHM / PawnIO 对象。
/// </summary>
/// <remarks>
/// <para>
/// 契约要点：
/// <list type="bullet">
/// <item>op 一律在门自己的线程上执行，调用方线程只等待结果。</item>
/// <item>硬超时的计时起点按优先级不同（SDS §5.1）：
/// <see cref="DeviceOpPriority.Sample"/> / <see cref="DeviceOpPriority.Write"/> 从<b>提交</b>起算 200 ms（排队计入）；
/// <see cref="DeviceOpPriority.Fallback"/> 的 500 ms 从<b>开始执行</b>起算，另设 5 s 排队总上限。
/// 两者都保证调用方拿到的等待时间有上界。</item>
/// <item>op 内部<b>不得</b>再调用 <see cref="RunAsync{T}"/>——单线程执行器会等待自己，必然死锁；
/// 实现里做运行期检测并抛 <see cref="InvalidOperationException"/>。</item>
/// <item>跨进程互斥不在这里做，见 <see cref="DeviceAccessMutex"/>。</item>
/// </list>
/// </para>
/// <para>
/// <b>软抢占（协作式取消）——调用方必须遵守的义务：</b>
/// <paramref name="op"/> 收到的不是调用方自己的令牌，而是门内的「链接令牌」。
/// 当 <see cref="DeviceOpPriority.Fallback"/> 提交时，正在执行的
/// <see cref="DeviceOpPriority.Write"/> / <see cref="DeviceOpPriority.Sample"/> 会被取消这个令牌，
/// 以便回退能在 500 ms 预算内拿到设备。
/// </para>
/// <list type="bullet">
/// <item><b>op 必须定期检查这个令牌</b>（或把它传给底层调用：<c>WaitOne(ct)</c>、
/// 适配器的超时参数等）。不检查的 op 收不到通知，软抢占对它无效：回退只能按自己的预算
/// 以 <see cref="Domain.ErrorCode.DeviceBusy"/> 失败，设备门退化为「排队无抢占」，
/// 由 M5 的 Guardian 抢跨进程锁兜底。</item>
/// <item>无论 op 是否响应取消，其 <see cref="Task"/> 都会以
/// <see cref="DeviceAccessPreemptedException"/> 结束（调用方没取消，是被抢占）；
/// 取消后 op 即使正常返回，返回值也会被丢弃。</item>
/// </list>
/// </remarks>
public interface IDeviceAccessGate : IDisposable
{
    /// <summary>
    /// 排队执行 <paramref name="op"/>。
    /// </summary>
    /// <typeparam name="T">op 的返回值类型。</typeparam>
    /// <param name="priority">优先级；数值小者先执行，同优先级按提交顺序（FIFO）。</param>
    /// <param name="op">
    /// 设备操作。在门的专用线程上执行，形参是<b>门内链接令牌</b>（调用方令牌 + 软抢占取消）。
    /// <b>必须定期检查它</b>，否则回退无法抢占正在执行的 op。
    /// </param>
    /// <param name="ct">调用方取消令牌。</param>
    /// <returns>
    /// 成功 → op 的返回值；超时 → <see cref="DeviceAccessException"/>（<see cref="Domain.ErrorCode.DeviceBusy"/>）；
    /// 被回退抢占 → <see cref="DeviceAccessPreemptedException"/>；
    /// 门已释放 → <see cref="ObjectDisposedException"/>；调用方取消 → <see cref="OperationCanceledException"/>。
    /// </returns>
    /// <exception cref="InvalidOperationException">在 op 内部重入调用。</exception>
    Task<T> RunAsync<T>(DeviceOpPriority priority, Func<CancellationToken, T> op, CancellationToken ct);

    /// <summary>
    /// 排到<b>同一条串行队列</b>上执行，但<b>不挂任何硬超时</b>（SDS §5.1「无预算通道」）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么需要它</b>：<c>Computer.Open()</c>（加载 PawnIO 驱动、枚举 55 个硬件对象）本来就可能跑
    /// 1–2 s，远超 <see cref="DeviceOpPriority.Fallback"/> 的 500 ms 执行预算。而门的硬超时只放弃
    /// <b>调用方的等待</b>、不中断 op——结果是「句柄其实开好了，调用方却收到
    /// <see cref="Domain.ErrorCode.DeviceBusy"/>」，初始化被误判为驱动不可用。
    /// 用"事后观察在飞 op 是否收尾"绕过去只会制造隐式状态（M4 里 Open/Close 交错必错），
    /// 所以把这个语义显式化成独立入口。
    /// </para>
    /// <para>
    /// <b>规则（每条都是刻意的）</b>：
    /// </para>
    /// <list type="bullet">
    /// <item><b>优先级固定 <see cref="DeviceOpPriority.Fallback"/></b>，不暴露参数——否则它就成了
    /// 「绕过 200 ms 预算」的后门，采样路径只要有人贪方便就会去用它。</item>
    /// <item><b>排队不受 5 s 上限约束</b>：初始化时队列通常是空的；若真有排队，说明队列里还有别的
    /// Fallback 在跑，<b>等它是对的</b>（关掉一个坏句柄之前先让前一个回退跑完）。</item>
    /// <item><b>不挂执行期定时器</b>：唯一的上界是 <paramref name="ct"/>。调用方必须自己给预算
    /// （例如初始化给 10 s），否则一个卡死的驱动调用会把调用方永久挂住。</item>
    /// <item><b>不参与软抢占</b>：它是 Fallback 优先级，没有任何路径会取消它；
    /// 它<b>也不抢占</b>正在跑或排队中的 Write/Sample——初始化/关闭不是安全事件，
    /// 没有理由因此取消一条正在下的写命令（清队列与软抢占仍然只由
    /// <see cref="RunAsync{T}"/> 的 Fallback 触发）。</item>
    /// </list>
    /// <para>
    /// 其余语义与 <see cref="RunAsync{T}"/> 一致：同一条专用线程（并发恒为 1）、同队列同优先级 FIFO、
    /// 与其它 Fallback 互不抢占、<see cref="IDisposable.Dispose"/> 后排队的 op 以
    /// <see cref="ObjectDisposedException"/> 完成（不会悬挂）、op 内部重入抛
    /// <see cref="InvalidOperationException"/>。
    /// </para>
    /// </remarks>
    /// <param name="op">设备操作；形参是门内链接令牌（调用方令牌 + 软抢占取消），须定期检查。</param>
    /// <param name="ct">
    /// 唯一的超时来源。取消 → <see cref="OperationCanceledException"/>；
    /// 若 op 已开始执行，它仍会在专用线程上跑完（与 <see cref="RunAsync{T}"/> 的"不中断 op"一致），
    /// 但返回值被丢弃。
    /// </param>
    /// <exception cref="ObjectDisposedException">门已释放。</exception>
    /// <exception cref="InvalidOperationException">在 op 内部重入调用。</exception>
    Task<T> RunUnbudgetedAsync<T>(Func<CancellationToken, T> op, CancellationToken ct);
}
