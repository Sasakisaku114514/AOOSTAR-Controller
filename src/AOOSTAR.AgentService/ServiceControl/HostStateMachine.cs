namespace AOOSTAR.AgentService.ServiceControl;

/// <summary>
/// 宿主生命周期状态（SDS §5.4 的「服务生命周期」、§6.1 启动、§6.4 关机）。
/// </summary>
/// <remarks>
/// <b>它不是 <c>ServiceControllerStatus</c> 的副本</b>：<see cref="SafeMode"/> 在 SCM 眼里
/// 仍然是 <c>SERVICE_RUNNING</c>（进程活着、能接受停止），但它在本进程里是一个独立的、
/// 只读的状态 —— 崩溃熔断后「服务在跑但不能写硬件」如果被映射成 <c>STOPPED</c>，
/// SCM 会按「启动失败」处理并重试，从而把熔断变成无限重启。
/// </remarks>
public enum HostState
{
    /// <summary>已经报告 <c>SERVICE_START_PENDING</c>，正在启动。</summary>
    StartPending = 0,

    /// <summary>已就绪（<c>SERVICE_RUNNING</c>）。</summary>
    Running = 1,

    /// <summary>已经报告 <c>SERVICE_STOP_PENDING</c>，正在停止。</summary>
    StopPending = 2,

    /// <summary>已停止（<c>SERVICE_STOPPED</c>）。</summary>
    Stopped = 3,

    /// <summary>崩溃熔断后的只读安全模式：进程活着、SCM 视角仍是 running，但不碰硬件。</summary>
    SafeMode = 4,
}

/// <summary>
/// 一次状态迁移尝试的结果。<b>拒绝也是一种结果</b>（不抛异常），理由必须在
/// <see cref="Reason"/> 里说清 —— 现场只看到「点了停止没反应」时，这是唯一的线索。
/// </summary>
/// <param name="From">尝试前的状态。</param>
/// <param name="To">尝试后的状态；被拒绝时等于 <paramref name="From"/>。</param>
/// <param name="Allowed">是否被接受。</param>
/// <param name="Reason">稳定串（审计、日志、测试断言共用），见 <see cref="HostTransitionReasons"/>。</param>
public sealed record HostTransition(HostState From, HostState To, bool Allowed, string Reason)
{
    /// <summary>状态是否真的变了。</summary>
    public bool StateChanged => From != To;
}

/// <summary>
/// 迁移理由的稳定串（白名单）。测试对它做 <c>SetEquals</c> 校验，
/// 目的是让「新加了一个迁移却忘了写理由」变成一条会红的用例，而不是一个空串。
/// </summary>
public static class HostTransitionReasons
{
    /// <summary><c>START_PENDING → RUNNING</c>。</summary>
    public const string Started = "started";

    /// <summary><c>→ STOP_PENDING</c>。</summary>
    public const string Stopping = "stopping";

    /// <summary><c>STOP_PENDING → STOPPED</c>。</summary>
    public const string Stopped = "stopped";

    /// <summary><c>→ SAFE_MODE</c>。</summary>
    public const string SafeMode = "safe-mode";

    /// <summary><c>START_PENDING → STOPPED</c>（启动失败）。</summary>
    public const string StartFailed = "start-failed";

    /// <summary>拒绝：已经在运行。</summary>
    public const string AlreadyRunning = "already-running";

    /// <summary>拒绝：正在停止。</summary>
    public const string StopInProgress = "stop-in-progress";

    /// <summary>拒绝：已经停止（终态）。</summary>
    public const string AlreadyStopped = "already-stopped";

    /// <summary>拒绝：安全模式只读，不接受「启动」。</summary>
    public const string SafeModeReadOnly = "safe-mode-read-only";

    /// <summary>拒绝：已经处于安全模式。</summary>
    public const string AlreadySafeMode = "already-safe-mode";

    /// <summary>拒绝：当前不在启动阶段，谈不上「启动失败」。</summary>
    public const string NotStarting = "not-starting";

    /// <summary>拒绝：当前不在停止阶段，谈不上「停止完成」。</summary>
    public const string NotStopping = "not-stopping";

    /// <summary>拒绝：枚举值不在已知集合内（结构性防御，正常路径不可达）。</summary>
    public const string UnknownState = "unknown-state";

    /// <summary>全部理由（测试用它做白名单）。</summary>
    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        Started,
        Stopping,
        Stopped,
        SafeMode,
        StartFailed,
        AlreadyRunning,
        StopInProgress,
        AlreadyStopped,
        SafeModeReadOnly,
        AlreadySafeMode,
        NotStarting,
        NotStopping,
        UnknownState,
    };
}

/// <summary>
/// 宿主生命周期状态机（纯逻辑，无 Win32、无 IO、无时钟）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么把这段从 SCM 薄壳里拆出来</b>：<c>dwControlsAccepted</c> 与 <c>dwWaitHint</c>
/// 必须<b>由状态算出</b>而不是「在某个地方手填一次」。手填的典型事故是启动阶段报了
/// <c>SERVICE_ACCEPT_STOP</c>（或反过来一直报 0），于是「服务启动中点了停止」要么被
/// SCM 直接拒绝（错误 1051），要么被接受但没有任何代码处理它 —— 两种表现都长得像
/// 「点了没反应」，而现场无法从日志区分。把规则放进纯逻辑类后，它可以被穷举测试钉死。
/// </para>
/// <para>
/// <b>总函数性</b>：任何 <c>(状态 × 动作)</c> 组合都有确定返回，<b>永不抛异常</b>。
/// 宁可拒绝并给理由，也不要让一条意外的事件把服务进程打挂 —— 服务进程挂掉的表现是
/// 「风扇停在最后一次软件占空比上」，那正是本产品要防的事故。
/// </para>
/// <para>
/// <b>合法迁移矩阵</b>（<c>✓</c> = 接受，其余一律拒绝并给出理由）：
/// <list type="table">
/// <item><term>StartPending</term><description>TryStart → Running；TryStop → StopPending（SCM 在启动阶段收不到 STOP，这条是控制台 Ctrl+C / 内部中止路径）；TryEnterSafeMode → SafeMode；TryFailStart → Stopped</description></item>
/// <item><term>Running</term><description>TryStop → StopPending；TryEnterSafeMode → SafeMode；TryStart 拒绝；TryFailStart 拒绝</description></item>
/// <item><term>StopPending</term><description>TryCompleteStop → Stopped；其余拒绝（含 TryEnterSafeMode：停止途中不再改判）</description></item>
/// <item><term>Stopped</term><description>全部拒绝（终态：本进程生命周期结束）</description></item>
/// <item><term>SafeMode</term><description>TryStop → StopPending；其余拒绝（只读模式不能被「启动」拉回正常态，否则熔断失去意义）</description></item>
/// </list>
/// </para>
/// </remarks>
public sealed class HostStateMachine
{
    /// <summary><c>SERVICE_ACCEPT_STOP</c>。</summary>
    public const uint AcceptStop = 0x0000_0001;

    /// <summary><c>SERVICE_ACCEPT_SHUTDOWN</c>。</summary>
    public const uint AcceptShutdown = 0x0000_0004;

    /// <summary><c>SERVICE_ACCEPT_POWEREVENT</c>（挂起/唤醒，SDS §5.4）。</summary>
    public const uint AcceptPowerEvent = 0x0000_0040;

    /// <summary><c>SERVICE_ACCEPT_PRESHUTDOWN</c>（控制码 15）。</summary>
    public const uint AcceptPreShutdown = 0x0000_0100;

    /// <summary>
    /// 启动阶段的 <c>dwWaitHint</c>：30 s。
    /// </summary>
    /// <remarks>
    /// <b>依据是实测，不是估算</b>：目标机 <c>Computer.Open()</c> 全开关 <b>9805 ms</b>
    /// （M3 硬件门禁记录）。30 s ≈ 3 倍余量。取 5 s（SCM 对 SHUTDOWN 的默认窗口那种量级）
    /// 会让 SCM 在驱动还没加载完时就判定启动超时 → 服务被标记失败 → 熔断计数 +1 →
    /// 三次「启动失败」后进安全模式，而这台机器其实完全正常。
    /// </remarks>
    public static readonly TimeSpan StartPendingWaitHint = TimeSpan.FromMilliseconds(30_000);

    /// <summary>
    /// 停止阶段的 <c>dwWaitHint</c>：30 s。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么从 15 s 提到 30 s（B2）</b>：停止路径最坏情形 ≈ 26 s
    /// （排空预算 0.5 s + 回退读回 + 关闭 provider 的 10 s 预算 + 租约/审计/心跳），
    /// 15 s 的窗口会让 SCM 在「一切正常但偏慢」的停机里强杀进程。
    /// 安全关键回退（SetDefault + 读回）在前 0.5 s 已完成，强杀的风险限于
    /// 租约释放与审计尾被跳过 —— 但这两条恰恰是「下次启动谁持有硬件」的证据链。
    /// </para>
    /// <para>
    /// 与启动阶段同理，窗口内还有关键节点重报（排空完成、设备关闭完成，见
    /// <see cref="AdvanceCheckPoint"/> 的调用方），waitHint 表达的是
    /// 「下次报告前预期的时间」，30 s 与节点间隔自洽。
    /// </para>
    /// </remarks>
    public static readonly TimeSpan StopPendingWaitHint = TimeSpan.FromMilliseconds(30_000);

    private long _checkPoint;

    /// <summary>创建状态机。</summary>
    /// <param name="initial">初始状态；默认 <see cref="HostState.StartPending"/>（进程起来就是启动中）。</param>
    public HostStateMachine(HostState initial = HostState.StartPending) => State = initial;

    /// <summary>当前状态。</summary>
    public HostState State { get; private set; }

    /// <summary>
    /// <c>dwCheckPoint</c>：每接受一次迁移 +1。SCM 用它判断「服务还在动」，
    /// 停滞的 checkPoint + 未到的 waitHint 会被当成挂死。
    /// </summary>
    public long CheckPoint => Interlocked.Read(ref _checkPoint);

    /// <summary>
    /// 不迁移状态的 checkPoint 推进（挂起阶段的周期重报 / 关键节点重报）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么它必须存在（A1/B2）</b>：provider 的 <c>OpenBudget</c>（60 s）大于
    /// <see cref="StartPendingWaitHint"/>（30 s）。只在入口报一次的话，Open 用
    /// 31–60 s 的「慢但正常」的机器会被 SCM 在 30 s 强杀 → 熔断 +1 →
    /// 三次重启进只读安全模式 —— 可用机器被锁成只读。
    /// </para>
    /// <para>
    /// SCM 的标准模式是「挂起阶段每 ~10 s 重报一次状态并推进 checkPoint」：
    /// 每次新报告都会重置强杀计时。重报走这里推进计数，迁移本身留给
    /// <see cref="TryStart"/> / <see cref="TryStop"/> 等真正的状态变化。
    /// </para>
    /// </remarks>
    public long AdvanceCheckPoint() => Interlocked.Increment(ref _checkPoint);

    /// <summary>
    /// <c>dwControlsAccepted</c>，<b>由状态算出</b>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>SERVICE_CONTROL_INTERROGATE</c> <b>不在这个位图里</b> —— 它没有对应的
    /// <c>SERVICE_ACCEPT_*</c> 常量，任何时候都会被接受。因此「<c>START_PENDING</c> 只接受
    /// INTERROGATE」的正确表达就是 <c>0</c>。
    /// </para>
    /// <para>
    /// <b>为什么 <c>START_PENDING</c> 必须是 0</b>：此时控制循环、审计、设备都还没就绪，
    /// 接受 STOP 只会得到一个「收到了但没法优雅处理」的事件；SCM 会在 waitHint 内
    /// 等不到 STOPPED 就把进程强杀，而强杀会把「正写到一半」留在硬件上。
    /// 代价是启动阶段用户点停止会拿到错误 1051（服务无法接受控制消息）—— 这是
    /// <b>明确失败</b>，比「接受了却什么也没发生」更容易被现场理解。
    /// </para>
    /// <para>
    /// <b>SafeMode 为什么接受 STOP/SHUTDOWN/POWEREVENT</b>：它仍然是活着的进程，
    /// 必须能被正常停止（否则只能用 <c>taskkill</c>）；但它不接受任何写操作 ——
    /// 这由 <c>StateStore.SafeMode</c> + 协议层写闸门保证，与位图无关。
    /// </para>
    /// </remarks>
    public uint ControlsAccepted =>
        State is HostState.Running or HostState.SafeMode
            ? AcceptStop | AcceptShutdown | AcceptPreShutdown | AcceptPowerEvent
            : 0u;

    /// <summary>
    /// <c>dwWaitHint</c>，由状态算出：启动 30 s / 停止 30 s，其余 0。
    /// </summary>
    /// <remarks>
    /// 挂起阶段的语义是「<b>下次报告前预期的时间</b>」而不是「全程上界」：
    /// 启动期有周期重报（每 10 s）、停止期有关键节点重报（排空完成、设备关闭完成），
    /// 每次重报都会重置 SCM 的强杀计时并推进 checkPoint。
    /// </remarks>
    public TimeSpan WaitHint => State switch
    {
        HostState.StartPending => StartPendingWaitHint,
        HostState.StopPending => StopPendingWaitHint,
        _ => TimeSpan.Zero,
    };

    /// <summary>尝试进入运行态（启动完成）。</summary>
    public HostTransition TryStart()
    {
        switch (State)
        {
            case HostState.StartPending:
                return Move(HostState.Running, HostTransitionReasons.Started);
            case HostState.Running:
                return Deny(HostTransitionReasons.AlreadyRunning);
            case HostState.StopPending:
                return Deny(HostTransitionReasons.StopInProgress);
            case HostState.Stopped:
                return Deny(HostTransitionReasons.AlreadyStopped);
            case HostState.SafeMode:
                return Deny(HostTransitionReasons.SafeModeReadOnly);
            default:
                return Deny(HostTransitionReasons.UnknownState);
        }
    }

    /// <summary>尝试开始停止（<c>→ StopPending</c>）。</summary>
    public HostTransition TryStop()
    {
        switch (State)
        {
            case HostState.StartPending:
                // 控制台 Ctrl+C、或宿主内部因致命错误中止启动。SCM 在 START_PENDING 阶段
                // 不会投 STOP（见 ControlsAccepted），所以这条路径只会被本进程自己触发。
                return Move(HostState.StopPending, HostTransitionReasons.Stopping);
            case HostState.Running:
            case HostState.SafeMode:
                return Move(HostState.StopPending, HostTransitionReasons.Stopping);
            case HostState.StopPending:
                return Deny(HostTransitionReasons.StopInProgress);
            case HostState.Stopped:
                return Deny(HostTransitionReasons.AlreadyStopped);
            default:
                return Deny(HostTransitionReasons.UnknownState);
        }
    }

    /// <summary>
    /// 停止完成（<c>StopPending → Stopped</c>）。
    /// </summary>
    /// <remarks>
    /// 单独一个动作而不是让 <see cref="TryStop"/> 重入：<c>TryStop</c> 的语义是
    /// 「收到停止请求」，而这里是「清理已经做完」。合成一个方法后，重复的 STOP
    /// 会被误当成「停止完成」，于是 SCM 会看到 STOPPED 而实际清理还在跑。
    /// </remarks>
    public HostTransition TryCompleteStop()
    {
        switch (State)
        {
            case HostState.StopPending:
                return Move(HostState.Stopped, HostTransitionReasons.Stopped);
            case HostState.Stopped:
                return Deny(HostTransitionReasons.AlreadyStopped);
            case HostState.StartPending:
            case HostState.Running:
            case HostState.SafeMode:
                return Deny(HostTransitionReasons.NotStopping);
            default:
                return Deny(HostTransitionReasons.UnknownState);
        }
    }

    /// <summary>进入只读安全模式（崩溃熔断，SDS §5.4）。</summary>
    public HostTransition TryEnterSafeMode()
    {
        switch (State)
        {
            case HostState.StartPending:
            case HostState.Running:
                return Move(HostState.SafeMode, HostTransitionReasons.SafeMode);
            case HostState.SafeMode:
                return Deny(HostTransitionReasons.AlreadySafeMode);
            case HostState.StopPending:
                return Deny(HostTransitionReasons.StopInProgress);
            case HostState.Stopped:
                return Deny(HostTransitionReasons.AlreadyStopped);
            default:
                return Deny(HostTransitionReasons.UnknownState);
        }
    }

    /// <summary>启动失败（<c>StartPending → Stopped</c>），<paramref name="reason"/> 会拼进结果理由。</summary>
    /// <remarks>
    /// 只有 <see cref="HostState.StartPending"/> 允许这条迁移：运行中失败属于「崩溃」，
    /// 由进程退出 + 下一次启动的熔断计数处理，不在这里假装「停止」。
    /// </remarks>
    public HostTransition TryFailStart(string reason)
    {
        var text = string.IsNullOrWhiteSpace(reason) ? "unspecified" : reason;

        return State switch
        {
            HostState.StartPending => Move(HostState.Stopped, HostTransitionReasons.StartFailed + ":" + text),
            HostState.Running => Deny(HostTransitionReasons.AlreadyRunning),
            HostState.StopPending => Deny(HostTransitionReasons.StopInProgress),
            HostState.Stopped => Deny(HostTransitionReasons.AlreadyStopped),
            HostState.SafeMode => Deny(HostTransitionReasons.SafeModeReadOnly),
            _ => Deny(HostTransitionReasons.UnknownState),
        };
    }

    private HostTransition Move(HostState to, string reason)
    {
        var from = State;
        State = to;
        Interlocked.Increment(ref _checkPoint);
        return new HostTransition(from, to, Allowed: true, reason);
    }

    private HostTransition Deny(string reason) => new(State, State, Allowed: false, reason);
}
