using AOOSTAR.Infrastructure.Devices;

namespace AOOSTAR.Infrastructure.Display;

/// <summary>
/// 一次看门狗存活探测的完整结论（SDS §5.7 #80.2 的三合取 + 逐项证据）。
/// </summary>
/// <param name="Alive">最终结论（已含"连续 2 次读不到新心跳才判死"的退避）。</param>
/// <param name="MutexPresent">互斥体 <c>Local\AOOSTARController.DisplayWatchdog.Alive</c> 是否存在。</param>
/// <param name="HeartbeatFresh">心跳 <c>Age</c> 是否在阈值内（含"未来时间戳"判陈旧）。</param>
/// <param name="SequenceAdvanced">本次读到的 <c>seq</c> 是否<b>比上次大</b>（相等不算推进；首次观测按"推进"处理）。</param>
/// <param name="Sequence">本次读到的 <c>seq</c>（读不到为 0）。</param>
/// <param name="Age">心跳年龄（读不到为 <see cref="TimeSpan.MaxValue"/>）。</param>
/// <param name="ConsecutiveMisses">连续"读不到新心跳"的次数（成功即归零）。</param>
/// <param name="Diagnostic">可复制的判定依据。</param>
public readonly record struct WatchdogLiveness(
    bool Alive,
    bool MutexPresent,
    bool HeartbeatFresh,
    bool SequenceAdvanced,
    uint Sequence,
    TimeSpan Age,
    int ConsecutiveMisses,
    string Diagnostic);

/// <summary>
/// DisplayWatchdog 存活客户端（SDS §5.7 #80.1 / #80.2）：<b>三合取</b>判定，另加"连续两次"退避。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是合取而不是"心跳够新就算活"</b>：心跳文件是磁盘上的一具尸体也能留下的东西
/// （进程被 kill 之后文件还在，时间戳停在死前那一刻；如果机器时钟被回拨，陈旧的文件还会"变新"）。
/// 互斥体由内核维护、进程消失即销毁，是唯一不能被文件残留伪造的证据。
/// 三条一起看，才同时排除"文件残留"与"时钟回拨"。
/// </para>
/// <para>
/// <b>为什么还要看 <c>seq</c></b>：只看 <c>Age</c> 时，一个挂死但仍被别的进程刷新时间戳的场景
/// （或一份被复制的旧文件）能骗过年龄检查。<c>seq</c> 的判据是「<b>不得倒退</b>」：变小只可能是
/// 文件被替换/编号重置，直接判死；<b>相等不判死</b>——两次探测之间看门狗本就没打算更新时，
/// 要求严格递增会把活着的进程判死（详见 <see cref="Probe"/> 的注释）。
/// </para>
/// <para>
/// <b>为什么"连续两次"才判死</b>（#80.2）：UI 启动瞬间看门狗可能正在写心跳，
/// 单次读不到就判死会让 F3 在启动后第一秒里恒定返回 <c>WatchdogNotAlive</c>，
/// 用户以为功能坏了。两次（2 s）是"错过一拍"与"真的死了"的分界。
/// <b>互斥体缺席不享受这个退避</b>：内核对象消失只有一种解释——进程不在了，没有"还没写好"这种中间态。
/// </para>
/// </remarks>
public sealed class DisplayWatchdogClient
{
    /// <summary>看门狗单实例互斥体（SDS #80.2，<b>Local 命名空间</b>：会话私有，不跨会话）。</summary>
    public const string MutexName = @"Local\AOOSTARController.DisplayWatchdog.Alive";

    /// <summary>心跳最大年龄（#80.2：<c>Age &lt;= 3 s</c>，等号归新鲜）。</summary>
    public static readonly TimeSpan MaxHeartbeatAge = TimeSpan.FromSeconds(3);

    /// <summary>
    /// 负偏移上限（#80.2：时间戳落在未来超过 6 s 判陈旧）。
    /// </summary>
    /// <remarks>
    /// 不做这条检查的话，"时钟被回拨 + 一份未来时间戳的伪造文件"会让存活判定永久为真——
    /// 那正好是需要在拓扑切换前拦住的状态。
    /// </remarks>
    public static readonly TimeSpan MaxFutureSkew = TimeSpan.FromSeconds(6);

    /// <summary>判死前允许的连续"读不到新心跳"次数（#80.2 的"连续 2 次"）。</summary>
    public const int MissThreshold = 2;

    private readonly DisplayStateFiles _files;
    private readonly TimeProvider _time;
    private readonly Func<string, bool> _probeMutex;

    private uint _lastSequence;
    private bool _hasSequence;
    private int _consecutiveMisses;

    private readonly string _mutexName;

    /// <summary>构造。</summary>
    /// <param name="files">状态文件（心跳文件在它下面）。</param>
    /// <param name="time">时钟（测试注入；生产为系统时钟）。</param>
    /// <param name="mutexProbe">
    /// 互斥体探测（测试注入假件）；默认走 <see cref="GuardianAliveMutex.Exists(string)"/>
    /// 的三分支语义——"存在但无权打开"必须按<b>在场</b>处理，否则低权限 UI 会把自己同会话的看门狗误判成死。
    /// </param>
    /// <param name="mutexName">探测的互斥体名；生产恒为 <see cref="MutexName"/>，测试用唯一名避免互相干扰。</param>
    public DisplayWatchdogClient(
        DisplayStateFiles files,
        TimeProvider? time = null,
        Func<string, bool>? mutexProbe = null,
        string? mutexName = null)
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _time = time ?? TimeProvider.System;
        _probeMutex = mutexProbe ?? (static name => GuardianAliveMutex.Exists(name));
        _mutexName = string.IsNullOrWhiteSpace(mutexName) ? MutexName : mutexName;
    }

    /// <summary>
    /// 探测一次。**全部判据来自同一份心跳快照**（同一帧），不允许各自重新读盘。
    /// </summary>
    public WatchdogLiveness Probe()
    {
        var now = _time.GetUtcNow();
        var mutexPresent = _probeMutex(_mutexName);
        var snapshot = _files.ReadWatchdogHeartbeat();

        if (snapshot is null)
        {
            _consecutiveMisses++;
            return new WatchdogLiveness(
                Alive: mutexPresent && _consecutiveMisses < MissThreshold,
                MutexPresent: mutexPresent,
                HeartbeatFresh: false,
                SequenceAdvanced: false,
                Sequence: 0,
                Age: TimeSpan.MaxValue,
                ConsecutiveMisses: _consecutiveMisses,
                Diagnostic: mutexPresent
                    ? $"heartbeat=missing misses={_consecutiveMisses}"
                    : "mutex=absent heartbeat=missing");
        }

        var age = now - snapshot.Timestamp;
        var fresh = age <= MaxHeartbeatAge && age >= -MaxFutureSkew;
        var regression = _hasSequence && snapshot.Sequence < _lastSequence;

        // seq 回归（变小）只可能是文件被替换/进程重启后编号重置：立即判死，不享受退避。
        if (regression)
        {
            var previous = _lastSequence;
            _lastSequence = snapshot.Sequence;
            _consecutiveMisses = MissThreshold;
            return new WatchdogLiveness(
                Alive: false,
                MutexPresent: mutexPresent,
                HeartbeatFresh: fresh,
                SequenceAdvanced: false,
                Sequence: snapshot.Sequence,
                Age: age,
                ConsecutiveMisses: _consecutiveMisses,
                Diagnostic: $"seq=regressed last={previous} now={snapshot.Sequence}");
        }

        var advanced = !_hasSequence || snapshot.Sequence > _lastSequence;
        if (advanced)
        {
            _lastSequence = snapshot.Sequence;
            _hasSequence = true;
        }

        if (!mutexPresent)
        {
            // 互斥体缺席：进程不在，心跳再新也只是尸体。直接判死（不退避）。
            return new WatchdogLiveness(
                Alive: false,
                MutexPresent: false,
                HeartbeatFresh: fresh,
                SequenceAdvanced: advanced,
                Sequence: snapshot.Sequence,
                Age: age,
                ConsecutiveMisses: _consecutiveMisses,
                Diagnostic: $"mutex=absent seq={snapshot.Sequence} ageMs={(long)age.TotalMilliseconds}");
        }

        if (fresh)
        {
            // <b>seq 相等不再算 miss</b>（语义："seq 不得倒退"，而不是"必须每拍都前进"）。
            // 旧实现要求严格递增：看门狗两次采样之间心跳没来得及更新时，UI 侧连读两次相同 seq
            // 就会把一只活着的看门狗判死（两次 2 s 的退避被"同一份心跳"吃满）。真正该判死的只有
            // 两种：seq 变小（文件被替换/编号重置）与心跳不新鲜（见上面的 regression 分支与本分支的 else）。
            _consecutiveMisses = 0;
            return new WatchdogLiveness(
                Alive: true,
                MutexPresent: true,
                HeartbeatFresh: true,
                SequenceAdvanced: advanced,
                Sequence: snapshot.Sequence,
                Age: age,
                ConsecutiveMisses: 0,
                Diagnostic: advanced
                    ? $"ok seq={snapshot.Sequence} ageMs={(long)age.TotalMilliseconds}"
                    : $"ok seq={snapshot.Sequence}（未前进但心跳新鲜）ageMs={(long)age.TotalMilliseconds}");
        }

        _consecutiveMisses++;
        return new WatchdogLiveness(
            Alive: _consecutiveMisses < MissThreshold,
            MutexPresent: true,
            HeartbeatFresh: false,
            SequenceAdvanced: advanced,
            Sequence: snapshot.Sequence,
            Age: age,
            ConsecutiveMisses: _consecutiveMisses,
            Diagnostic: $"stale fresh=false advanced={advanced} seq={snapshot.Sequence} ageMs={(long)age.TotalMilliseconds} misses={_consecutiveMisses}");
    }
}
