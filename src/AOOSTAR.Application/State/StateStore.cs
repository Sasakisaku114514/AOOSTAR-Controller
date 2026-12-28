using AOOSTAR.Domain;
using AOOSTAR.Domain.Power;

namespace AOOSTAR.Application.State;

/// <summary>租约的可观测视图（对应 SDS §4.4.4 <c>state.get</c> 响应里的 <c>lease{holder,ttlMs,holderSessionId}</c>）。</summary>
/// <param name="Holder">
/// 持有者标识，取值见 <see cref="LeaseHolders"/>。它是<b>相对调用方</b>的投影：
/// 同一个租约对持有者本人是 <c>"self"</c>、对第二个 UI 是 <c>"other"</c>。
/// <b>注意这条语义只对"投影后的视图"成立</b>：<see cref="StateStore"/> 内部存的永远是
/// <see cref="LeaseService.Current"/> 给出的 self 视角（本进程持有的那一个登记），
/// 因为"相对谁"取决于发起 <c>state.get</c> 的会话号，而那属于请求上下文、不属于状态本身。
/// 协议层必须用 <see cref="StateStore.ProjectFor"/> 按实际会话号取快照，
/// 直接用 <see cref="StateStore.Snapshot"/> 会把 <c>"self"</c> 发给所有 UI。
/// </param>
/// <param name="TtlMs">租约总时长（毫秒），供 UI 画倒计时。</param>
/// <param name="ExpiresAt">到期时刻（UTC）。</param>
/// <param name="HolderSessionId">持有者所在会话号；写命令靠它做 <c>caller.sessionId == lease.holderSessionId</c> 校验。</param>
public sealed record LeaseView(string Holder, int TtlMs, DateTimeOffset ExpiresAt, int HolderSessionId);

/// <summary><see cref="LeaseView.Holder"/> 的取值（SDS §4.4.4：<c>holder:"self"|"other"</c>）。</summary>
public static class LeaseHolders
{
    /// <summary>租约在本进程（即本机唯一持有者就是调用方自己）。</summary>
    public const string Self = "self";

    /// <summary>租约被另一个会话持有。</summary>
    public const string Other = "other";
}

/// <summary>
/// <c>state.get</c> 的响应数据。<b>不可变快照</b>：调用方拿到的是一份自洽的整体，
/// 不会出现「状态已经是 Locked、版本号还是旧的」这种撕裂读。
/// </summary>
/// <param name="ControlState">当前控制状态。</param>
/// <param name="StateVersion">
/// <b>可观测状态版本</b>，与 <see cref="ControlCoordinator.Version"/> <b>不是同一个东西</b>：
/// 见 <see cref="StateStore"/> 的计数规则。
/// </param>
/// <param name="ManualEntryBlocked">手工入口是否被关闭（回退失败后的锁存位）。</param>
/// <param name="LastTrigger">最近一次被记录的回退诱因。</param>
/// <param name="SafeMode">崩溃熔断是否已进入只读安全模式。</param>
/// <param name="Lease">当前租约视图；无人持有时为 <c>null</c>。</param>
/// <param name="DegradedReason">
/// 降级原因串，例如 <c>driver-unavailable</c> / <c>capability-unsupported</c>；
/// 正常运行时为 <c>null</c>。它只用于 UI 横幅，<b>不参与</b>状态机判定。
/// </param>
public sealed record ControlSnapshot(
    ControlState ControlState,
    long StateVersion,
    bool ManualEntryBlocked,
    FallbackTrigger? LastTrigger,
    bool SafeMode,
    LeaseView? Lease,
    string? DegradedReason)
{
    public const string PendingFan = "fan-pending-takeover";
    public const string CoolingOverride = "fan-protective-cooling";

    public PowerWriteCondition PowerCondition(bool fallingBack, bool canUnlockFan)
    {
        if (SafeMode || fallingBack) return PowerWriteCondition.Blocked;
        if (ManualEntryBlocked || DegradedReason is PendingFan or CoolingOverride)
            return PowerWriteCondition.ReductionOnly;
        // A recovered sensor outage does not require taking the fan away from firmware.
        if (ControlState == ControlState.Locked && !(LastTrigger == FallbackTrigger.TemperatureInvalid && canUnlockFan))
            return PowerWriteCondition.ReductionOnly;
        return PowerWriteCondition.Normal;
    }
}

/// <summary>
/// 把「可观测状态」聚成一份快照，供 IPC <c>state.get</c> 与 <c>expectedStateVersion</c> 校验用
/// （SDS §4.4.4、§3.6 I5、里程碑 M4-A 约束 5）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要两个版本号（这是本类存在的唯一理由，也是最容易被"简化"掉的地方）</b>：
/// <see cref="ControlCoordinator.Version"/> 只按 SDS §3.6 I5 计数 —— ①<see cref="ControlState"/> 变化、
/// ②<see cref="ControlCoordinator.ManualEntryBlocked"/> 翻转。而 UI 判"我看到的这份状态是不是新鲜的"
/// 需要覆盖更多事实：租约换人（另一个 UI 抢走了控制权）、安全模式开关、降级原因。
/// 若两处共用一个号，那么「租约被别人抢走」不会让 <c>state.get</c> 的版本变化，
/// UI 会一直以为自己还在手动控制；反之若把租约续期也计入状态机版本，
/// 状态机的 <c>Version</c> 就再也不是"状态变化次数"，M1 的 I5 性质测试失去意义。
/// </para>
/// <para>
/// <b><see cref="ControlSnapshot.StateVersion"/> 的 +1 条件（穷举，缺一不可）</b>：
/// <list type="number">
/// <item><see cref="ControlState"/> 变化；</item>
/// <item><see cref="ControlSnapshot.ManualEntryBlocked"/> 翻转；</item>
/// <item><see cref="ControlSnapshot.SafeMode"/> 翻转；</item>
/// <item>租约<b>持有者身份</b>变化（无 → 有、有 → 无、A 会话 → B 会话）；</item>
/// <item><see cref="ControlSnapshot.DegradedReason"/> 变化。</item>
/// </list>
/// 两者都<b>单调不减</b>：版本只增，从不回绕、从不重置（进程重启才归零，此时 UI 会重新握手）。
/// </para>
/// <para>
/// <b>为什么租约"续期"不算 +1</b>：TTL 15 s、续租间隔 5 s，若每次续租都 +1，
/// UI 手里任何 <c>expectedStateVersion</c> 每 5 s 就会失效一次，<c>fan.set</c> 会持续返回
/// <see cref="ErrorCode.Stale"/> —— 安全机制变成故障源的又一形态。所以计数键是
/// 「是否持有 + 持有者会话号」，<see cref="LeaseView.ExpiresAt"/> 的推进不改变版本。
/// </para>
/// <para>
/// <b>线程安全为什么用 <see langword="lock"/> 而不是 <c>ReaderWriterLockSlim</c></b>：本类每个操作都是
/// 几个字段的比较与赋值，没有 IO、没有可重入需求、临界区是纳秒级；<c>ReaderWriterLockSlim</c>
/// 的读并发收益在这里被它自身的簿记成本吃光，而且它无法让"六个字段的一致性"更好——
/// 快照的一致性本来就要求读与写互斥。<see langword="lock"/> 的语义简单到可以被逐行审计，
/// 这对一个安全相关模块比吞吐更重要。
/// </para>
/// <para>
/// 写入方只有三处、且都是低频有界的：<c>ControlWorker</c>（单线程消费）、
/// <see cref="LeaseService"/>（acquire/renew/release/到期的成功路径，经构造时注入的
/// <c>onLeaseChanged</c> 直接回调本类）、以及宿主（<c>SafeMode</c> / 降级原因）。
/// 读取方是任意 IPC 线程；因此写入侧不需要无锁结构。
/// </para>
/// </remarks>
public sealed class StateStore
{
    private readonly object _gate = new();

    private ControlState _state = ControlState.Auto;
    private long _version;
    private bool _manualEntryBlocked;
    private FallbackTrigger? _lastTrigger;
    private bool _safeMode;
    private LeaseView? _lease;
    private string? _degradedReason;

    /// <summary>当前快照（一致读：六个字段取自同一临界区）。</summary>
    /// <remarks>
    /// <b><see cref="ControlSnapshot.Lease"/> 里是 self 视角</b>（本进程持有的那一个登记）。
    /// 要给某个具体 UI 回 <c>state.get</c>，必须用 <see cref="ProjectFor"/>，
    /// 否则第二个 UI 也会读到 <c>holder:"self"</c> 并以为自己能写。
    /// </remarks>
    public ControlSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                return SnapshotLocked(callerSessionId: null);
            }
        }
    }

    /// <summary>当前 <see cref="ControlSnapshot.StateVersion"/>（与 <see cref="Snapshot"/> 同源）。</summary>
    public long StateVersion
    {
        get
        {
            lock (_gate)
            {
                return _version;
            }
        }
    }

    /// <summary>
    /// 按调用方会话号投影的快照：<c>lease.holder</c> 为 <c>"self"</c>（本人持有）或
    /// <c>"other"</c>（别人持有）。
    /// </summary>
    /// <param name="callerSessionId">发起 <c>state.get</c> 的会话号（<c>hello</c>/<c>auth</c> 建立的那个）。</param>
    public ControlSnapshot ProjectFor(int callerSessionId)
    {
        lock (_gate)
        {
            return SnapshotLocked(callerSessionId);
        }
    }

    /// <summary>
    /// 由 <c>ControlWorker</c> 在每次 <c>Handle</c> 之后调用，同步状态机的决策结果。
    /// </summary>
    /// <returns>本次调用是否让 <see cref="StateVersion"/> +1（供诊断与测试断言）。</returns>
    public bool UpdateControl(ControlState state, bool manualEntryBlocked, FallbackTrigger? lastTrigger)
    {
        lock (_gate)
        {
            var changed = false;

            if (_state != state)
            {
                _state = state;
                changed = true;
            }

            if (_manualEntryBlocked != manualEntryBlocked)
            {
                _manualEntryBlocked = manualEntryBlocked;
                changed = true;
            }

            // LastTrigger 不参与版本计数：它跟着状态迁移走，而状态迁移已经计数；
            // 单独再计一次会让「同一秒内两次同向迁移」看起来像两个不同的可观测事实。
            _lastTrigger = lastTrigger;

            Bump(changed);
            return changed;
        }
    }

    /// <summary>崩溃熔断进入/退出安全模式。翻转才 +1。</summary>
    public bool UpdateSafeMode(bool safeMode)
    {
        lock (_gate)
        {
            if (_safeMode == safeMode)
            {
                return false;
            }

            _safeMode = safeMode;
            Bump(true);
            return true;
        }
    }

    /// <summary>
    /// 同步租约视图。<b>只有持有者身份变化才 +1</b>（无→有、有→无、换会话）；
    /// 续期只推进 <see cref="LeaseView.ExpiresAt"/>，不改变版本（见类型注释里的理由）。
    /// </summary>
    public bool UpdateLease(LeaseView? lease)
    {
        lock (_gate)
        {
            var previousKey = LeaseIdentityOf(_lease);
            var nextKey = LeaseIdentityOf(lease);

            _lease = lease;
            if (previousKey == nextKey)
            {
                return false;
            }

            Bump(true);
            return true;
        }
    }

    /// <summary>
    /// 更新降级原因（<c>driver-unavailable</c> / <c>capability-unsupported</c> 等）。
    /// 值变化才 +1；重复设置同一个串不产生版本抖动。
    /// </summary>
    public bool UpdateDegradedReason(string? reason)
    {
        lock (_gate)
        {
            if (string.Equals(_degradedReason, reason, StringComparison.Ordinal))
            {
                return false;
            }

            _degradedReason = reason;
            Bump(true);
            return true;
        }
    }

    /// <summary>
    /// 校验调用方带来的 <paramref name="expected"/> 是否仍是当前版本（SDS §4.4.4
    /// <c>expectedStateVersion</c>）。不相等 → <see langword="false"/>，由 IPC 层映射
    /// <see cref="ErrorCode.Stale"/>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>这里刻意不返回 <see cref="ErrorCode"/></b>：本类属于应用层，<c>fan.set</c> 的错误码映射
    /// 属于协议层。在应用层就把错误码写死，会让"协议层想区分 Stale 与 SafeMode"这类
    /// 需求无处落脚。
    /// </para>
    /// <para>
    /// <b>它只做比较，不消费、不写状态</b>（方法名从 <c>TryConsumeExpectedVersion</c> 改过来，
    /// 原名暗示了"用掉一次"这种并不存在的语义）。把它理解成"读一次当前版本并比对"即可：
    /// 同一个期望值重复校验不会失效。
    /// </para>
    /// <para>
    /// <b>"比较 + 写入"的原子性不在本类</b>。原先这里写着"由 <c>ControlWorker</c> 的单线程保证"——
    /// <b>那句话是错的</b>：<c>fan.set</c> 走的是 IPC 线程直调
    /// <see cref="ControlWorker.SetManualTargetAsync"/>，<b>不经过</b>控制事件队列，
    /// 所以"校验通过"与"写下去"之间没有任何单线程在替它们兜底。
    /// M4-B 的正确做法是：①在 pipe handler 内按连接串行（同一会话的写命令不并发），
    /// ②写路径自己在下发前复核一次 <see cref="StateVersion"/>（本方法），不一致就回
    /// <see cref="ErrorCode.Stale"/> 而不是硬写。跨会话的并发写由租约 + 会话号校验挡住。
    /// </para>
    /// </remarks>
    public bool MatchesExpectedVersion(long expected)
    {
        lock (_gate)
        {
            return expected == _version;
        }
    }

    /// <summary>
    /// 租约的"身份键"：是否持有 + 持有者会话号。token 轮换与到期时间都<b>不属于</b>身份。
    /// </summary>
    private static (bool Held, int SessionId) LeaseIdentityOf(LeaseView? lease) =>
        lease is null ? (false, 0) : (true, lease.HolderSessionId);

    /// <summary>在已持有 <c>_gate</c> 时组装快照；<paramref name="callerSessionId"/> 为 <c>null</c> 表示不投影。</summary>
    private ControlSnapshot SnapshotLocked(int? callerSessionId) =>
        new(
            _state,
            _version,
            _manualEntryBlocked,
            _lastTrigger,
            _safeMode,
            ProjectLease(_lease, callerSessionId),
            _degradedReason);

    /// <summary>
    /// 把 self 视角的登记投影成"相对调用方"的视图。
    /// </summary>
    /// <remarks>
    /// 只有"不是本人"才改写 <c>Holder</c>；会话号仍原样返回，因为 UI 需要它显示
    /// "另一个人在控制（会话 7）"以及做本地的写前自检。
    /// </remarks>
    private static LeaseView? ProjectLease(LeaseView? lease, int? callerSessionId) =>
        lease is null || callerSessionId is null || lease.HolderSessionId == callerSessionId.Value
            ? lease
            : lease with { Holder = LeaseHolders.Other };

    /// <summary>在已持有 <c>_gate</c> 时推进版本号。</summary>
    private void Bump(bool changed)
    {
        if (changed)
        {
            _version++;
        }
    }
}
