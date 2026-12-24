using System.Security.Cryptography;
using AOOSTAR.Application.State;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Lease;

/// <summary>
/// 租约服务（SDS §4.6、M4-A 约束 4）：进程内唯一的控制权登记处。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是"进程内唯一"而不是分布式锁</b>：控制权只由 <c>AOOSTAR.AgentService</c> 一个进程裁决，
/// 唯一性靠这里的单实例 + 单锁保证；跨进程只发生在"服务被杀、Guardian 接管"路径上，
/// 那条路径由 <c>Global\AOOSTAR.DeviceAccess</c> 互斥体串行（SDS §5.1 / §5.5），与本类无关。
/// 两套机制各管一段，混用会让"到底谁在裁决"变得不可判定。
/// </para>
/// <para>
/// <b>规则速查</b>：
/// <list type="bullet">
/// <item>无人持有 → 授予。</item>
/// <item>自己已持有 → <b>幂等</b>返回同一 token 并续期（不产生新 token：UI 断线重连时不该丢失已经拿到的凭证，
/// 也不该让另一次申请把它顶掉）。IPC 路径的"自己"按<b>服务端生成的连接 ID</b>判定，不再只按会话号；
/// 同一会话的另一条连接必须等旧连接释放或租约失效，不能复制写凭据。</item>
/// <item>他人持有且未过期 → 只有 <c>force ∧ userConfirmed</c> 才抢占，否则
/// <see cref="ErrorCode.LeaseHeldByOther"/>。<c>force</c> 缺 <c>userConfirmed</c> <b>必须拒绝并留审计</b>
/// （SDS §4.6）——强抢别人的手动控制是"改变另一个用户在屏幕前看到的现场"，
/// 一次误触就等于把别人的风扇曲线顶掉。</item>
/// <item>他人持有但<b>已过期</b> → 直接授予，不必 force：过期意味着上一个持有者已经放弃
/// （管道断开/进程被杀），此时再要求用户点"强制接管"是在为一个不存在的人设障碍。</item>
/// <item>续租：<b>只有当前登记的 token 才算持有者本人的续租</b>。token 不匹配 →
/// <see cref="ErrorCode.LeaseNotHeld"/> 且<b>不动任何状态</b>；token 匹配但已过期 → 计一次失败，
/// <b>连续 2 次</b>失败 → <see cref="IsLost"/> = true，租约作废。</item>
/// <item>硬件事务：<see cref="TryBeginHardwareTransaction"/> 原子校验连接/凭证并豁免过期；事务结束前
/// 其它连接不能接管，owner 释放后也不能立即接管在途功耗写入。</item>
/// <item>静默到期（持有者不再续租、但进程还活着）不算"续租失败"——见 <see cref="EvaluateExpiry"/>。</item>
/// <item>释放：幂等；释放原因记入 <see cref="LastReleaseReason"/> 供诊断。</item>
/// </list>
/// </para>
/// <para>
/// <b>为什么"续租失败计数"必须绑定租约实例（M4 修订 A1）</b>：如果把计数做成全局的、且
/// token 不匹配也递增，就会出现这样一条事故链：A 持租 → B <c>force</c> 抢占 → A 的 UI 仍在自动续租、
/// 拿着旧 token 连打两次 → 计数达阈值 → <b>B 的租约被清空</b>。此时 B 的界面显示"手动"、
/// <c>Current</c> 却是 <c>null</c>，所有 <c>fan.set</c> 返回 <see cref="ErrorCode.LeaseNotHeld"/>，
/// 状态机既不会迁移也不会回退 —— 屏幕写"手动"、风扇再也不动。
/// 结论：**只有持有者自己失败的续租才算一次失败**，别人的 token 只是"过期凭证"，不是"失败信号"。
/// </para>
/// <para>
/// <b>为什么全部方法都是同步实现、用 <c>lock</c> 而非 <c>SemaphoreSlim</c></b>：
/// 租约登记是纯内存状态机，没有任何 IO。用 <see cref="System.Threading.SemaphoreSlim"/> 会引入
/// "释放前另一个线程已经进去了"的窗口（忘记 release / release 两次），而 <c>lock</c> 的
/// 作用域由编译器保证。"两 UI 同一时刻申请、恰好一个成功"这条验收判据（SDS §11.1）
/// 正是靠"判定与授予在同一临界区"实现的——若先判定、await、再授予，中间那一拍就能被插进来。
/// </para>
/// <para>
/// <b>租约视图的同步义务（M4 修订 A3）</b>：<c>state.get</c> 的 <c>lease</c> 字段必须在
/// <b>每一次</b>租约变化后立刻可见，而 <c>lease.acquire/renew/release</c> 由 IPC 线程直调、
/// <b>不产生控制事件</b>；若只在 <c>ControlWorker</c> 处理控制事件时顺手同步，
/// "刚 acquire 完就查状态"会看到 <c>lease:null</c>，<see cref="StateStore"/> 的
/// 版本号第 4 条规则（租约持有者身份变化 +1）实际上不生效。
/// 因此本类自己持有通知钩子 <c>onLeaseChanged</c>，在授予/续期/释放/丢租四条路径上统一发布。
/// </para>
/// <para>
/// <b>审计</b>：构造时注入 <c>audit</c> 回调（M4-C 接审计写入器）。审计文案只含固定串、
/// 会话号与结果码，<b>不含用户输入</b>（SDS §8 脱敏）。审计回调<b>不得</b>抛异常：
/// 它在临界区内被调用，抛出会把租约状态留在半途；因此实现里对回调做了收敛。
/// 视图通知 <c>onLeaseChanged</c> 同理。
/// </para>
/// </remarks>
public sealed class LeaseService : ILeaseService
{
    private const string AuditAcquire = "lease-acquire";
    private const string AuditForceRejected = "lease-force-rejected-missing-confirm";
    private const string AuditTakeover = "lease-force-takeover";
    private const string AuditConnectionRejected = "lease-connection-owner-conflict";
    private const string AuditTransactionTakeoverRejected = "lease-transaction-takeover-rejected";
    private const string AuditLost = "lease-lost";
    private const string AuditExpired = "lease-expired";
    private const string AuditReleased = "lease-released";
    private const string AuditExtendTransaction = "lease-extend-transaction";

    private readonly object _gate = new();
    private readonly LeaseOptions _options;
    private readonly TimeProvider _time;
    private readonly Action<string>? _audit;
    private readonly Action<LeaseView?>? _onLeaseChanged;

    private string? _token;
    private string? _connectionId;
    private int _sessionId;
    private DateTimeOffset _expiresAt;
    private int _consecutiveRenewFailures;
    private bool _lost;
    private bool _lostConsumed;
    private ReleaseReason? _lastReleaseReason;

    // 硬件事务不是“把 TTL 改大”就结束：在 _power.ApplyAsync 返回前，所有权必须继续锁定。
    // token 单独保存，owner 在事务中释放/断连后 _token 会清空，但其它连接仍不能接管尚未完成的写入。
    private string? _hardwareTransactionConnectionId;
    private string? _hardwareTransactionToken;
    private int _hardwareTransactionSessionId;
    private DateTimeOffset _hardwareTransactionExpiresAt;

    /// <summary>创建租约服务。</summary>
    /// <param name="options">协议参数；<c>null</c> = <see cref="LeaseOptions.Default"/>（15 / 5 / 2）。</param>
    /// <param name="time">时钟，必须与其它组件同源。</param>
    /// <param name="audit">审计钩子；M4-C 接 <c>AuditWriter</c>，测试可接收集器。</param>
    /// <param name="onLeaseChanged">
    /// 租约视图变化通知。<b>宿主必须接到 <see cref="StateStore.UpdateLease"/></b>，
    /// 否则 <c>state.get</c> 在"只做 acquire、不发控制事件"时会返回过期的 <c>lease:null</c>
    /// （见类型注释里的 A3 理由）。回调在临界区内被调用，故必须极短且不得抛异常——
    /// 实现已对异常做收敛，但阻塞会让所有租约操作一起等它。
    /// </param>
    public LeaseService(
        LeaseOptions? options,
        TimeProvider time,
        Action<string>? audit = null,
        Action<LeaseView?>? onLeaseChanged = null)
    {
        ArgumentNullException.ThrowIfNull(time);

        _options = options ?? LeaseOptions.Default;
        _time = time;
        _audit = audit;
        _onLeaseChanged = onLeaseChanged;
    }

    /// <summary>租约是否已丢失（连续续租失败达阈值，或已判定静默到期）。</summary>
    public bool IsLost
    {
        get
        {
            lock (_gate)
            {
                return _lost;
            }
        }
    }

    /// <summary>
    /// 构造时是否注入了视图通知（<c>onLeaseChanged</c>）。
    /// </summary>
    /// <remarks>
    /// 供 <see cref="Control.ControlWorker"/> 在构造期做接线自检：A3 的缺陷形态是"漏接线"
    /// —— 租约换了人，<c>state.get</c> 却仍报旧值，而这是<b>静默</b>的。
    /// 与其等到现场发现"UI 显示的状态过期"，不如在装配期就让漏接线变成一个明确的异常。
    /// </remarks>
    public bool HasLeaseObserver => _onLeaseChanged is not null;

    /// <summary>
    /// 服务端内部的当前凭证（供 M4-B 的连接状态保存后在 renew / release 时回传）。
    /// </summary>
    /// <remarks>
    /// <b>不得外发给客户端</b>：SDS §4.4.4 的 <c>lease.renew</c> / <c>lease.release</c> 都不带参数，
    /// 客户端用 <c>hello</c> 拿到的 <c>sessionToken</c> 做 <c>auth</c>，租约凭证只活在服务端。
    /// 之所以需要它：SDS §4.6 的 <see cref="LeaseResult"/> 里没有 token 字段（那是给 UI 的视图），
    /// 而 <see cref="RenewAsync"/> / <see cref="ReleaseAsync"/> 的入参是 <see cref="LeaseToken"/>，
    /// 两者之间缺一个服务端侧的持有者。
    /// </remarks>
    public LeaseToken? CurrentToken
    {
        get
        {
            lock (_gate)
            {
                return _token is null ? null : new LeaseToken(_token, _sessionId, _expiresAt);
            }
        }
    }

    /// <summary>最后一次真实释放的原因（诊断用；从未释放过为 <c>null</c>）。</summary>
    public ReleaseReason? LastReleaseReason
    {
        get
        {
            lock (_gate)
            {
                return _lastReleaseReason;
            }
        }
    }

    /// <summary>
    /// 当前租约视图（供 <c>StateStore</c> 与 <c>ControlContext.LeaseHeld</c> 用）。
    /// </summary>
    /// <remarks>
    /// <b>已过期即视为无人持有</b>：<c>ControlContext.LeaseHeld</c> 的语义是"本进程此刻持有控制租约"，
    /// 一个过了 TTL 的登记不代表还在持有——它只代表"上一个持有者没续租"。
    /// 若这里仍返回非 null，写命令会在"其实已经没人有权写"的情况下被放行，
    /// 而真正的持有者可能已经在另一个会话里接管。
    /// </remarks>
    public LeaseView? Current
    {
        get
        {
            lock (_gate)
            {
                return CurrentLocked(_time.GetUtcNow());
            }
        }
    }

    /// <summary>
    /// 按调用方会话投影租约视图（<c>state.get</c> 的 <c>holder:"self"|"other"</c>）。
    /// </summary>
    /// <remarks>
    /// <see cref="Current"/> 的 <c>Holder</c> 恒为 <see cref="LeaseHolders.Self"/>（本进程持有的登记），
    /// 但同一个租约对<b>另一个</b> UI 来说应当是 <c>"other"</c>。协议层在回 <c>state.get</c> 时
    /// 必须用本方法（或 <see cref="StateStore.ProjectFor"/>）按实际 <c>hello</c> 里的会话号投影，
    /// 否则第二个 UI 会看到"self"并以为自己能写。
    /// </remarks>
    public LeaseView? ProjectFor(int callerSessionId)
    {
        lock (_gate)
        {
            var view = CurrentLocked(_time.GetUtcNow());
            if (view is null)
            {
                return null;
            }

            return view.HolderSessionId == callerSessionId
                ? view
                : view with { Holder = LeaseHolders.Other };
        }
    }

    /// <inheritdoc />
    public Task<LeaseResult> AcquireAsync(int sessionId, bool force, bool userConfirmed, CancellationToken ct) =>
        AcquireCoreAsync(connectionId: null, sessionId, force, userConfirmed, ct);

    /// <summary>
    /// 按 IPC 连接申请租约。同一连接重复申请保持 token 不变并续期；同一会话的另一条连接
    /// 在旧连接显式释放或租约失效前不能取得凭据，<c>force</c> 也不能把同会话连接隔离绕过。
    /// </summary>
    /// <param name="connectionId">服务端生成、不可由客户端选择的连接标识。</param>
    /// <param name="sessionId">调用方会话号。</param>
    /// <param name="force">是否强制抢占其它会话的租约。</param>
    /// <param name="userConfirmed">用户是否已在 UI 上二次确认。</param>
    /// <param name="ct">取消。</param>
    public Task<LeaseResult> AcquireAsync(
        string connectionId,
        int sessionId,
        bool force,
        bool userConfirmed,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        return AcquireCoreAsync(connectionId, sessionId, force, userConfirmed, ct);
    }

    private Task<LeaseResult> AcquireCoreAsync(
        string? connectionId,
        int sessionId,
        bool force,
        bool userConfirmed,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = _time.GetUtcNow();

            // 严格硬件事务优先于过期/force 判定：即使时钟越过豁免上界，另一条连接也不能
            // 在底层功耗门仍在写入时接管。owner 的重复 acquire 仍走下面的幂等路径。
            if (_hardwareTransactionConnectionId is { } transactionConnection &&
                !string.Equals(transactionConnection, connectionId, StringComparison.Ordinal))
            {
                Raise(AuditTransactionTakeoverRejected, sessionId);
                return Task.FromResult(Denied(TransactionLeaseLocked()));
            }

            var held = CurrentLocked(now);

            if (held is not null)
            {
                if (held.HolderSessionId == sessionId)
                {
                    if (string.Equals(_connectionId, connectionId, StringComparison.Ordinal))
                    {
                        // 幂等：同一会话的旧接口，或同一连接的 IPC 路径，重复申请 = 续期，token 不变。
                        // 事务中不得把已豁免的过期点缩回 now+Ttl；实际写入仍可能比 TTL 长。
                        var renewedExpiry = now + _options.Ttl;
                        _expiresAt = _hardwareTransactionConnectionId is not null
                            ? (_expiresAt > renewedExpiry ? _expiresAt : renewedExpiry)
                            : renewedExpiry;
                        _consecutiveRenewFailures = 0;
                        PublishLeaseLocked(now);
                        return Task.FromResult(GrantedLocked());
                    }

                    // 同会话 ≠ 同一条连接。即使 force，也不能让第二个窗口复制/接管当前连接的控制权。
                    if (force)
                    {
                        Raise(AuditConnectionRejected, sessionId);
                    }

                    return Task.FromResult(Denied(held));
                }

                if (!force || !userConfirmed)
                {
                    if (force)
                    {
                        // force 但缺二次确认：拒绝 + 审计（SDS §4.6 的强制要求）。
                        Raise(AuditForceRejected, sessionId);
                    }

                    return Task.FromResult(Denied(held));
                }

                Raise(AuditTakeover, sessionId);
            }

            _token = NewToken();
            _connectionId = connectionId;
            _sessionId = sessionId;
            _expiresAt = now + _options.Ttl;
            _consecutiveRenewFailures = 0;
            _lost = false;
            _lostConsumed = false;
            Raise(AuditAcquire, sessionId);
            PublishLeaseLocked(now);

            return Task.FromResult(GrantedLocked());
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// <b>别人的 token 是"过期凭证"，不是"续租失败"</b>：token 与当前登记不匹配时直接返回
    /// <see cref="ErrorCode.LeaseNotHeld"/>，<b>不递增任何计数</b>、不改变任何状态。
    /// 若在这里计数，被 <c>force</c> 抢占的旧持有者继续自动续租两次就能把新持有者的租约清空
    /// （见类型注释的 A1 事故链）。
    /// </para>
    /// <para>
    /// <b>连续 2 次失败才丢租</b>针对的是另一种情形：token 正确、但租约已经过期
    /// （持有者自己的续租来晚了）。1 次可能只是调度抖动，此时只计数不动登记；
    /// 第 2 次才作废登记并置 <see cref="IsLost"/>。
    /// </para>
    /// </remarks>
    public Task<LeaseResult> RenewAsync(LeaseToken token, CancellationToken ct) =>
        RenewCoreAsync(connectionId: null, token, ct);

    /// <summary>按持有连接续租；其它连接即使拿到 token 副本也不能续期。</summary>
    public Task<LeaseResult> RenewAsync(string connectionId, LeaseToken token, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        return RenewCoreAsync(connectionId, token, ct);
    }

    private Task<LeaseResult> RenewCoreAsync(string? connectionId, LeaseToken token, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = _time.GetUtcNow();

            // A1：只有"当前登记的那一个 token"才算持有者本人的续租请求。
            if (token is null || _token is null || !string.Equals(_token, token.Value, StringComparison.Ordinal))
            {
                return Task.FromResult(NotHeld(now));
            }

            if (connectionId is not null &&
                !string.Equals(_connectionId, connectionId, StringComparison.Ordinal))
            {
                return Task.FromResult(NotHeld(now));
            }

            if (_lost)
            {
                // 已作废的租约不再累加：同一个 token 反复续命只会把审计链刷满。
                return Task.FromResult(NotHeld(now));
            }

            if (!IsExpired(now) || IsHardwareTransactionOwner(connectionId, token))
            {
                _consecutiveRenewFailures = 0;
                var renewedExpiry = now + _options.Ttl;
                _expiresAt = _hardwareTransactionConnectionId is not null
                    ? (_expiresAt > renewedExpiry ? _expiresAt : renewedExpiry)
                    : renewedExpiry;
                PublishLeaseLocked(now);

                return Task.FromResult(new LeaseResult(
                    ErrorCode.Ok,
                    LeaseHolders.Self,
                    (int)_options.Ttl.TotalMilliseconds,
                    _expiresAt,
                    _sessionId,
                    new LeaseToken(_token, _sessionId, _expiresAt)));
            }

            // 持有者自己的续租来晚了（> TTL）：这是一次真实的续租失败，计数。
            _consecutiveRenewFailures++;
            if (_consecutiveRenewFailures >= _options.MaxConsecutiveRenewFailures)
            {
                _lost = true;
                _token = null;
                _connectionId = null;
                _consecutiveRenewFailures = 0;
                Raise(AuditLost, _sessionId);
            }

            // 也发布一次：此刻 CurrentLocked 一定是 null（已过期），让 state.get 立刻停止宣告"有人持有"，
            // 而不是等下一个控制事件/下一次 tick。身份从"有"变"无"只 +1 一次，重复发布无副作用。
            PublishLeaseLocked(now);

            return Task.FromResult(NotHeld(now));
        }
    }

    /// <summary>
    /// 指定连接是否仍持有当前凭证。即使已过 TTL，owner 仍可显式释放自己的登记；
    /// 非 owner 的陈旧凭证不能借此清除当前租约。
    /// </summary>
    public bool IsCurrentOwner(string connectionId, LeaseToken? token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);

        lock (_gate)
        {
            return !_lost &&
                token is not null &&
                _token is not null &&
                string.Equals(_token, token.Value, StringComparison.Ordinal) &&
                string.Equals(_connectionId, connectionId, StringComparison.Ordinal);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// 重复释放、释放别人的 token、释放一个已经不存在的租约，全部<b>返回成功且不改变状态</b>。
    /// 注意第二种：拿着过期 token 去释放，不能把<b>现在</b>持有者的租约清掉 ——
    /// 幂等不等于"谁调都算数"，否则一个旧 UI 的退出就能把新用户的控制权踢掉。
    /// 硬件事务中 owner 可以释放当前租约，但事务所有权继续保留到写入结束；其它连接在
    /// <see cref="CompleteHardwareTransaction"/> 之前仍不能接管，避免“释放后立即接管”与在途写入交错。
    /// </remarks>
    public Task ReleaseAsync(LeaseToken token, ReleaseReason reason, CancellationToken ct) =>
        ReleaseCoreAsync(connectionId: null, token, reason, ct);

    /// <summary>按持有连接释放；其它连接的释放请求是 no-op，不能清掉当前所有者的租约。</summary>
    public Task ReleaseAsync(string connectionId, LeaseToken token, ReleaseReason reason, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        return ReleaseCoreAsync(connectionId, token, reason, ct);
    }

    private Task ReleaseCoreAsync(string? connectionId, LeaseToken token, ReleaseReason reason, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (token is not null && _token is not null &&
                string.Equals(_token, token.Value, StringComparison.Ordinal) &&
                (connectionId is null || string.Equals(_connectionId, connectionId, StringComparison.Ordinal)))
            {
                _token = null;
                _connectionId = null;
                _sessionId = 0;
                _expiresAt = default;
                _consecutiveRenewFailures = 0;
                _lost = false;
                _lostConsumed = false;
                _lastReleaseReason = reason;
                Raise(AuditReleased, token.SessionId);
                PublishLeaseLocked(_time.GetUtcNow());
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// 原子地验证连接/凭证所有权、豁免过期并开始严格硬件事务。
    /// </summary>
    /// <remarks>
    /// 写闸与硬件入口之间不能只靠“刚检查过租约”：另一连接可能已经 force 接管，或时钟已越过 TTL。
    /// 因此扩展与所有权登记必须在同一个 <c>_gate</c> 临界区内完成。已有硬件事务时拒绝嵌套并发，
    /// 调用方必须零硬件写入并返回 <see cref="ErrorCode.LeaseNotHeld"/>。
    /// </remarks>
    public bool TryBeginHardwareTransaction(string connectionId, LeaseToken? token, TimeSpan ceiling)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);

        lock (_gate)
        {
            var now = _time.GetUtcNow();

            if (_hardwareTransactionConnectionId is not null ||
                _token is null ||
                _lost ||
                IsExpired(now) ||
                token is null ||
                !string.Equals(_token, token.Value, StringComparison.Ordinal) ||
                !string.Equals(_connectionId, connectionId, StringComparison.Ordinal))
            {
                return false;
            }

            var extended = now + ceiling;
            _expiresAt = _expiresAt > extended ? _expiresAt : extended;
            _hardwareTransactionConnectionId = connectionId;
            _hardwareTransactionToken = token.Value;
            _hardwareTransactionExpiresAt = _expiresAt;
            _hardwareTransactionSessionId = _sessionId;
            Raise(AuditExtendTransaction, _sessionId);
            PublishLeaseLocked(now);
            return true;
        }
    }

    /// <summary>
    /// 结束由指定连接/凭证开始的硬件事务；陈旧或非 owner 的结束请求不能解锁当前写入。
    /// </summary>
    public bool CompleteHardwareTransaction(string connectionId, LeaseToken? token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);

        lock (_gate)
        {
            if (!IsHardwareTransactionOwner(connectionId, token))
            {
                return false;
            }

            _hardwareTransactionConnectionId = null;
            _hardwareTransactionToken = null;
            _hardwareTransactionSessionId = 0;
            _hardwareTransactionExpiresAt = default;
            PublishLeaseLocked(_time.GetUtcNow());
            return true;
        }
    }

    /// <summary>
    /// 硬件事务期间的租约豁免：把当前租约的过期点推到 <c>max(当前值, now + <paramref name="ceiling"/>)</c>。
    /// </summary>
    /// <param name="ceiling">豁免上界（自调用时刻起算）。取值与客户端对功耗写 op 的单帧读超时同源
    /// （UI 侧 <c>AgentIpcClient.PowerWriteTimeout</c> = 90 s）。</param>
    /// <returns>是否真的推后了过期点。无租约、已丢租或已过期时返回 <c>false</c> 且为 no-op。</returns>
    /// <remarks>
    /// <para>
    /// <b>为什么需要这个豁免（结构性冲突）</b>：<c>power.apply</c> / <c>power.preset</c> 的服务端事务
    /// 可长达约 61 s（厂商锁 + SMU 事务 + 三次读回，见 <c>PowerLimitService</c> 的设计注释），
    /// 而租约 TTL 只有 15 s。UI 又只有一条 IPC 连接，所有请求共用客户端的串行闸
    /// （<c>AgentIpcClient._gate</c>，SemaphoreSlim(1,1)）——apply 占线期间，同一连接上的
    /// <c>lease.renew</c> 一次也发不出去。等 apply 返回，排队的续租才迟到：token 对但已过期 →
    /// <see cref="ErrorCode.LeaseNotHeld"/> → 客户端丢租 → <c>ExitManual</c>，
    /// 用户看到的是"风扇控制状态自己丢了"。到期判定（<see cref="EvaluateExpiry"/>）与 TTL
    /// 因此都不能动，能动的只有这一次登记的过期点。
    /// </para>
    /// <para>
    /// <b>为什么豁免只针对这一种情形</b>：能走进这里的前提是调用方刚通过写闸——
    /// 即"持有人自己发起了长事务"。自己申请的写、自己的续租被自己的请求堵住，
    /// 这不是掉线也不是遗弃，把"静默到期"算到持有者头上是误判。
    /// 其他丢租形态（UI 崩溃、进程冻结）没有任何调用进来，豁免不会生效。
    /// </para>
    /// <para>
    /// <b>为什么事务结束后不人为恢复</b>：续租每 5 s 一次，会把过期点收敛回
    /// <c>now + Ttl</c> 的正常节奏；豁免只是把这一次的期限拉长，不改变任何协议参数
    /// （TTL / <see cref="LeaseOptions.MaxConsecutiveRenewFailures"/> 原样）。
    /// 连接断开的立即释放（<c>SessionEndedAsync</c>）也不受影响——豁免推后的是
    /// "静默到期"的判定时刻，而断连释放根本不看过期点。
    /// </para>
    /// <para>
    /// <b>为什么同时发布视图</b>：过期点是 <c>state.get</c> 租约视图的一部分；
    /// 推后后不发布，快照里的 <c>expiresAt</c> 会落后于权威值。发布沿用
    /// <see cref="PublishLeaseLocked"/>（身份未变时 StateStore 不推进版本号，无副作用）。
    /// </para>
    /// </remarks>
    public bool ExtendForHardwareTransaction(TimeSpan ceiling) =>
        ExtendForHardwareTransactionCore(connectionId: null, ceiling);

    /// <summary>
    /// 只豁免指定连接持有的租约。写闸与豁免之间若发生抢占，旧连接不能把新持有者的过期点推后。
    /// </summary>
    public bool ExtendForHardwareTransaction(string connectionId, TimeSpan ceiling)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        return ExtendForHardwareTransactionCore(connectionId, ceiling);
    }

    private bool ExtendForHardwareTransactionCore(string? connectionId, TimeSpan ceiling)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();

            // 已过期/已丢租 = 不再持有：豁免一个不存在的租约等于凭空续命，比误判掉线更糟。
            // 事务中只有 owner 可继续延长；其它连接（包括没有连接身份的旧调用）一律拒绝。
            if (_token is null || _lost || (IsExpired(now) && _hardwareTransactionConnectionId is null))
            {
                return false;
            }

            if (_hardwareTransactionConnectionId is { } transactionConnection &&
                !string.Equals(transactionConnection, connectionId, StringComparison.Ordinal))
            {
                return false;
            }

            if (connectionId is not null &&
                !string.Equals(_connectionId, connectionId, StringComparison.Ordinal))
            {
                return false;
            }

            var extended = now + ceiling;
            _expiresAt = _expiresAt > extended ? _expiresAt : extended;
            if (_hardwareTransactionConnectionId is not null)
            {
                _hardwareTransactionExpiresAt = _expiresAt;
            }
            Raise(AuditExtendTransaction, _sessionId);
            PublishLeaseLocked(now);
            return true;
        }
    }

    /// <summary>
    /// 由宿主的 1 s tick 调用：把"静默到期"折算成一次可消费的丢租信号（M4 修订 A2）。
    /// </summary>
    /// <returns>本次调用是否<b>新</b>置位了丢租（重复调用一律返回 <see langword="false"/>）。</returns>
    /// <remarks>
    /// <para>
    /// <b>为什么必须单独有这个方法</b>：<see cref="IsLost"/> 原先只在
    /// <see cref="RenewAsync"/> 连续失败时置位。而 UI <b>冻结</b>（进程活着、管道不断、
    /// 只是不再发 renew）根本不会产生任何 <c>RenewAsync</c> 调用 —— 15 s 后
    /// <see cref="Current"/> 变成 <c>null</c>，<see cref="IsLost"/> 却恒为 <see langword="false"/>，
    /// 于是<b>没有任何组件会投 <see cref="LeaseLostEvent"/></b>：状态机永远停在 Manual，
    /// 硬件停在最后一次软件占空比上。SDS §3.6 I2 把"丢租必须投事件"写成强制义务，
    /// 而应用层原先没有提供可观测事实，M4-C 无从履行。
    /// </para>
    /// <para>
    /// <b>幂等性</b>：到期后登记已被清空（<c>_token == null</c>），之后每次调用都在第一个分支返回
    /// <see langword="false"/>；既不会重复置位，也不会把 <see cref="TryConsumeLost"/> 的
    /// "只消费一次"语义破坏掉。
    /// </para>
    /// <para>
    /// <b>谁调用</b>：M4-C 宿主的 1 s 心跳（与 <c>TelemetryPump</c> 同频即可）。
    /// 调用频率低于 1 Hz 会让丢租事件的延迟变大，但不会丢失——只要到期后被调过一次就够。
    /// </para>
    /// </remarks>
    public bool EvaluateExpiry()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();

            if (_token is null || _lost || _hardwareTransactionConnectionId is not null || !IsExpired(now))
            {
                return false;
            }

            // 丢租即作废登记：与续租失败路径保持同一种终态，避免"已丢租但 CurrentToken 还能给"。
            _lost = true;
            _token = null;
            _connectionId = null;
            _consecutiveRenewFailures = 0;
            Raise(AuditExpired, _sessionId);
            PublishLeaseLocked(now);
            return true;
        }
    }

    /// <summary>
    /// 消费式读取"丢租"事实：<b>同一轮丢租只返回一次 true</b>。
    /// </summary>
    /// <remarks>
    /// 宿主（M4-C）检测到 true 时投一次 <see cref="LeaseLostEvent"/>。做成消费式是必须的：
    /// 轮询型接口若每次都返回 true，状态机会每隔 5 s 收到一次 <c>LeaseLost</c>，
    /// 于是 <c>LastTrigger</c> 与审计链被同一件事反复刷写，真正的诱因（温度？看门狗？）就被淹没了。
    /// </remarks>
    public bool TryConsumeLost()
    {
        lock (_gate)
        {
            if (!_lost || _lostConsumed)
            {
                return false;
            }

            _lostConsumed = true;
            return true;
        }
    }

    /// <summary>在已持有 <c>_gate</c> 时给出当前视图；过期视为无。</summary>
    private LeaseView? CurrentLocked(DateTimeOffset now)
    {
        if (_token is null || (IsExpired(now) && _hardwareTransactionConnectionId is null))
        {
            return null;
        }

        return new LeaseView(
            LeaseHolders.Self,
            (int)_options.Ttl.TotalMilliseconds,
            _expiresAt,
            _sessionId);
    }

    private LeaseView TransactionLeaseLocked() =>
        new(
            LeaseHolders.Self,
            (int)_options.Ttl.TotalMilliseconds,
            _hardwareTransactionExpiresAt,
            _hardwareTransactionSessionId);

    private bool IsHardwareTransactionOwner(string? connectionId, LeaseToken? token) =>
        _hardwareTransactionConnectionId is not null &&
        token is not null &&
        _hardwareTransactionToken is not null &&
        string.Equals(_hardwareTransactionConnectionId, connectionId, StringComparison.Ordinal) &&
        string.Equals(_hardwareTransactionToken, token.Value, StringComparison.Ordinal);

    private LeaseResult GrantedLocked() =>
        new(
            ErrorCode.Ok,
            LeaseHolders.Self,
            (int)_options.Ttl.TotalMilliseconds,
            _expiresAt,
            _sessionId,
            new LeaseToken(_token!, _sessionId, _expiresAt));

    private LeaseResult NotHeld(DateTimeOffset now) =>
        new(
            ErrorCode.LeaseNotHeld,
            LeaseHolders.Other,
            (int)_options.Ttl.TotalMilliseconds,
            now,
            0);

    private LeaseResult Denied(LeaseView held) =>
        new(
            ErrorCode.LeaseHeldByOther,
            LeaseHolders.Other,
            (int)_options.Ttl.TotalMilliseconds,
            held.ExpiresAt,
            held.HolderSessionId);

    /// <summary>
    /// 到期判定用<b>闭区间</b>：<c>now &gt;= ExpiresAt</c> 即过期。
    /// TTL 是"最多还能用多久"，到点即失效；与读数陈旧（等号算新鲜）方向不同是有意的：
    /// 读数保守会让系统更早回退，租约保守会让系统更早拒绝写入 —— 两者都是安全方向。
    /// </summary>
    private bool IsExpired(DateTimeOffset now) => now >= _expiresAt;

    private static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));

    /// <summary>
    /// 在临界区内把当前视图推给宿主（A3）。放在锁内是为了<b>保证顺序</b>：
    /// 若先在锁内取视图、出锁再发布，两个线程的"取视图"与"发布"可以交错，
    /// <c>StateStore</c> 有可能先收到新视图、再收到旧视图，最终留下一份已经不存在（或已被抢占）的租约。
    /// 因此发布必须在同一临界区内完成；代价是回调必须极短（<see cref="StateStore.UpdateLease"/> 就是）。
    /// </summary>
    private void PublishLeaseLocked(DateTimeOffset now)
    {
        if (_onLeaseChanged is null)
        {
            return;
        }

        try
        {
            _onLeaseChanged(CurrentLocked(now));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由同上（审计回调）：处在临界区内，宿主缺陷不得把租约状态留在半途。
            // 视图通知失败只会让 state.get 短暂落后，而租约裁决的正确性优先。
        }
    }

    /// <summary>
    /// 调用审计钩子。审计失败<b>不得</b>影响租约裁决：这里处在临界区内，
    /// 若让异常穿透，租约状态可能停在"已改了一半"；而租约状态机的一致性比一条审计更重要
    /// （审计本身有 fail-closed 策略约束写类 op，见 SDS §7，那在 M4-C 的写入器里做）。
    /// </summary>
    private void Raise(string op, int sessionId)
    {
        if (_audit is null)
        {
            return;
        }

        try
        {
            _audit($"{op}:session={sessionId}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：审计钩子是宿主代码，抛异常会破坏临界区内的租约一致性（见上）。
            // 只吞掉宿主缺陷，不吞 OOM（进程已无意义继续）。
        }
    }
}
