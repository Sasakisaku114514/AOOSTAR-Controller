using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Heartbeat;

namespace AOOSTAR.Guardian;

/// <summary>
/// 一拍存活判定的三个信号（SDS §5.5 决议 5：<b>严格合取</b>）。
/// </summary>
/// <param name="AliveMutexPresent">服务的 Alive 互斥体（<c>Global\AOOSTAR.AgentService.Alive</c>）当前是否存在。</param>
/// <param name="HeartbeatFresh">心跳快照是否新鲜（<c>IsFresh(now, GuardianPolicy.StaleTimeout)</c>）。</param>
/// <param name="SeqMonotonic">心跳 seq 相对上一拍是否严格递增。</param>
/// <remarks>
/// <b>三布尔字段而不是一个 bool 返回值</b>：合取的每一项都必须<b>先求值再合并</b>（无短路，SDS §5.5
/// 决议 5）——把三项折成一个 bool 会诱导调用方写「互斥体不在就不用看心跳」的短路判定，
/// 而审计与排障恰恰需要知道「这次 miss 是哪个信号缺失」（互斥体缺 = 进程没了；
/// 心跳旧 = 挂起；seq 停 = 挂死）。构造完成后三值即定，<see cref="IsAlive"/> 是纯合取。
/// </remarks>
public sealed record LivenessResult(bool AliveMutexPresent, bool HeartbeatFresh, bool SeqMonotonic)
{
    /// <summary>严格合取：任一 false 即不存活。三值已全部求值，这里不可能引入短路。</summary>
    public bool IsAlive => AliveMutexPresent && HeartbeatFresh && SeqMonotonic;
}

/// <summary>
/// 存活判定器（M5 计划 §2.2 交付物 5）：每拍读一次心跳快照 + 探测一次 Alive 互斥体，产出 <see cref="LivenessResult"/>。
/// </summary>
/// <remarks>
/// <para>
/// <b>同一份快照</b>（SDS §5.5）：新鲜度与 seq 单调都基于 <b>一次</b> <c>Read()</c> 的结果——
/// 若两次读盘，两次读之间插进来的写入会得出「新鲜但 seq 不递增」的自相矛盾结论。
/// 本类把「读一次、判两件事」固化成结构：调用方没有分别取数的入口。
/// </para>
/// <para>
/// <b>为什么心跳与互斥体都以委托注入</b>：判定器保持纯判定（不碰 IO 类型），测试用假读数
/// 钉死「同一快照」「读失败判 miss」等分支；生产由组合处接 <see cref="HeartbeatReader"/> 与
/// <see cref="ServiceAliveMutex"/> 的探测。
/// </para>
/// <para>
/// <b>seq 基线的生命周期</b>：首次观察无基线 → 按「无证据违规」处理（记基线、单调 = true）——
/// 此刻心跳最多再陈旧 <see cref="GuardianPolicy.StaleTimeout"/> 就会被新鲜度信号接住，不损失安全性。
/// 服务被拉起重启后 seq 归 1，继续拿旧基线比较会把「重启」永远误判成「seq 倒退」，
/// 因此拉起成功后必须 <see cref="ResetSeqBaseline"/>。
/// </para>
/// </remarks>
public sealed class LivenessProbe
{
    private readonly Func<HeartbeatSnapshot?> _readHeartbeat;
    private readonly Func<bool> _serviceAlivePresent;
    private readonly TimeSpan _staleTimeout;

    private uint? _lastSeq;
    private int _readCount;

    /// <summary>创建判定器。</summary>
    /// <param name="readHeartbeat">读一次心跳快照（生产 = <see cref="HeartbeatReader.Read"/>；失败返回 null）。</param>
    /// <param name="serviceAlivePresent">探测服务 Alive 互斥体（生产 = <c>GuardianAliveMutex.Exists(ServiceAliveMutex.GlobalMutexName)</c>）。</param>
    /// <param name="staleTimeout">陈旧阈值；缺省 = <see cref="GuardianPolicy.StaleTimeout"/>。</param>
    public LivenessProbe(
        Func<HeartbeatSnapshot?> readHeartbeat,
        Func<bool> serviceAlivePresent,
        TimeSpan? staleTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(readHeartbeat);
        ArgumentNullException.ThrowIfNull(serviceAlivePresent);

        _readHeartbeat = readHeartbeat;
        _serviceAlivePresent = serviceAlivePresent;
        _staleTimeout = staleTimeout ?? GuardianPolicy.StaleTimeout;
    }

    /// <summary>累计心跳读取次数（测试同步点：钉死「一次判定只读一次」）。</summary>
    public int ReadCount => Volatile.Read(ref _readCount);

    /// <summary>
    /// 执行一拍判定。<b>不读系统时钟</b>：<c>now</c> 由调用方给出（与状态机、审计同源），
    /// 假时钟测试因此可行（M5 计划 §4 决策 8）。
    /// </summary>
    public LivenessResult Evaluate(DateTimeOffset now)
    {
        // 同一份快照：只读一次，fresh 与 monotonic 都用它。
        var snapshot = _readHeartbeat();
        Interlocked.Increment(ref _readCount);

        var mutexPresent = _serviceAlivePresent();
        var fresh = snapshot is { } s && s.IsFresh(now, _staleTimeout);

        bool monotonic;
        if (snapshot is null)
        {
            // 读失败 / 无文件：seq 无从谈起，按违规处理（fail-safe：拿不到可信心跳就当服务已死）。
            monotonic = false;
        }
        else if (_lastSeq is not { } previous)
        {
            // 首次观察：无基线，按「无证据违规」处理并记录基线（见类型注释）。
            monotonic = true;
        }
        else
        {
            // uint 回绕按非递增处理（IsSeqMonotonic 的契约）：判死方向安全。
            monotonic = snapshot.IsSeqMonotonic(previous);
        }

        if (snapshot is not null)
        {
            _lastSeq = snapshot.Sequence;
        }

        return new LivenessResult(mutexPresent, fresh, monotonic);
    }

    /// <summary>
    /// 清空 seq 基线（服务被拉起重启后调用）：下一拍重新建立基线，容忍服务端 seq 归 1。
    /// </summary>
    public void ResetSeqBaseline() => _lastSeq = null;
}
