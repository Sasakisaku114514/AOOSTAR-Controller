using AOOSTAR.Domain;

namespace AOOSTAR.Application.Lease;

/// <summary>
/// 控制权凭证（SDS §4.6）。持有者拿到它才能下发写命令；续租与释放都凭它做双重校验
/// （<c>sessionId</c> + <c>token</c>，M4-A 约束 4）。
/// </summary>
/// <param name="Value">不可猜测的随机串（16 B base64）。<b>不得</b>用会话号或时间戳派生。</param>
/// <param name="SessionId">持有者所在会话号；写命令校验 <c>caller.sessionId == SessionId</c>。</param>
/// <param name="ExpiresAt">该 token 签发时的到期时刻（诊断用；权威到期时刻由服务端维护）。</param>
public sealed record LeaseToken(string Value, int SessionId, DateTimeOffset ExpiresAt);

/// <summary>
/// 租约操作结果（SDS §4.6）。<see cref="Code"/> 为 <see cref="ErrorCode.Ok"/> 之外的任何值时，
/// 其余字段只作诊断，<b>不得</b>据此认为已持有租约。
/// </summary>
/// <param name="Code">结果码。</param>
/// <param name="Holder">
/// <c>"self"</c> = 调用方自己持有；<c>"other"</c> = 别的会话持有；无持有时为
/// <see cref="LeaseHolders.Other"/>（从调用方视角"不是我"）。
/// </param>
/// <param name="TtlMs">租约时长（毫秒）。</param>
/// <param name="ExpiresAt">到期时刻（UTC）。</param>
/// <param name="HolderSessionId">持有者会话号；无持有时为 0。</param>
/// <param name="Token">
/// 本次授予/续期后的服务端凭证（M4 修订 B8）。<b>仅供服务端内部消费</b>：
/// M4-B 的连接状态可以直接保存它，避免"先读结果、再读 <see cref="LeaseService.CurrentToken"/>"
/// 之间被抢占的窗口里拿到<b>别人</b>的 token。
/// <b>不得序列化进 IPC 响应</b> —— SDS §4.4.4 的 <c>lease.acquire</c> 响应里没有 token 字段，
/// 客户端凭 <c>hello</c> 拿到的 <c>sessionToken</c> 做 <c>auth</c>，租约凭证只活在服务端；
/// 一旦它出现在线路上，任何能截获响应的一方都能替持有者续租/释放。
/// 失败或拒绝时为 <see langword="null"/>。
/// </param>
public sealed record LeaseResult(
    ErrorCode Code,
    string Holder,
    int TtlMs,
    DateTimeOffset ExpiresAt,
    int HolderSessionId,
    LeaseToken? Token = null)
{
    /// <summary>
    /// 契约的文本形式：<b>把凭证打码</b>。
    /// </summary>
    /// <remarks>
    /// 生成的 record <c>ToString()</c> 会原样打印 <see cref="Token"/>，而这个类型会出现在
    /// 结构化日志、异常消息、调试器与"把结果贴进工单"里 —— 一条日志就等于一次凭证外泄
    /// （拿到它就能替持有者续租/释放）。既然 token 的定位是"只活在服务端内存里"，
    /// 它在文本形式里就必须是不可读的。其他字段照常输出，诊断价值不受影响。
    /// </remarks>
    public override string ToString() =>
        $"LeaseResult {{ Code = {Code}, Holder = {Holder}, TtlMs = {TtlMs}, ExpiresAt = {ExpiresAt}, " +
        $"HolderSessionId = {HolderSessionId}, Token = {(Token is null ? "null" : "<redacted>")} }}";
}

/// <summary>释放原因（SDS §4.6）。写进审计，用于回答"控制权为什么掉了"。</summary>
public enum ReleaseReason
{
    /// <summary>用户显式退出 / 关窗（SDS §6.7）。</summary>
    UserExplicit = 0,

    /// <summary>管道异常断开——<b>立即释放，不等 TTL</b>（SDS §4.6 / §6.7）。</summary>
    PipeBroken = 1,

    /// <summary>会话注销（<c>WTS_SESSION_LOGOFF</c>）。</summary>
    SessionLogoff = 2,

    /// <summary>会话锁定（<c>WTS_SESSION_LOCK</c>）。</summary>
    SessionLock = 3,

    /// <summary>服务停止。</summary>
    ServiceStop = 4,

    /// <summary>系统关机（<c>SERVICE_CONTROL_PRESHUTDOWN</c>，SDS §6.4）。</summary>
    Shutdown = 5,
}

/// <summary>
/// 租约服务契约（SDS §4.6 的接口形状）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么定义在应用层而不是领域层</b>：SDS §3 的领域模型里没有租约的实体与不变量
/// （M1 也没有落地这组类型），因为租约不是领域规则，而是<b>服务端的资源分配协议</b>——
/// 它的参数（TTL 15 s / 续租 5 s / 连续 2 次失败丢租）全部来自 §4.6 的协议约定，
/// 它的状态（谁持有、何时到期）依赖注入的时钟与 IPC 会话生命周期。
/// 领域层只该表达"什么状态下允许做什么"，不该知道"哪个会话拿到了锁"。
/// 放在应用层的另一个好处：M4-B（IPC）与 M4-C（宿主）都只依赖 Application，
/// 不被迫依赖一个更底层的层来拿租约。
/// </para>
/// <para>
/// 所有实现都必须走注入的 <see cref="TimeProvider"/>：直接读 <c>DateTimeOffset.UtcNow</c>
/// 会让 15 s TTL 与"连续 2 次失败"无法在测试里确定性地验证（M4-A 约束 6）。
/// </para>
/// </remarks>
public interface ILeaseService
{
    /// <summary>
    /// 申请租约。
    /// </summary>
    /// <param name="sessionId">调用方会话号。</param>
    /// <param name="force">是否强制抢占（面板"强制接管"）。</param>
    /// <param name="userConfirmed">
    /// 用户是否已在 UI 上二次确认。<c>force = true</c> 而它为 <c>false</c> 时<b>必须拒绝</b>
    /// 并留审计（SDS §4.6）。
    /// </param>
    /// <param name="ct">取消。</param>
    Task<LeaseResult> AcquireAsync(int sessionId, bool force, bool userConfirmed, CancellationToken ct);

    /// <summary>续租（幂等）。</summary>
    Task<LeaseResult> RenewAsync(LeaseToken token, CancellationToken ct);

    /// <summary>释放（幂等：重复释放返回成功）。</summary>
    Task ReleaseAsync(LeaseToken token, ReleaseReason reason, CancellationToken ct);
}

/// <summary>
/// 租约协议参数（SDS §4.6）。
/// </summary>
/// <param name="Ttl">租约存活时长，默认 15 s。</param>
/// <param name="RenewInterval">UI 侧续租间隔，默认 5 s（= TTL 的 1/3，容忍两次丢包）。</param>
/// <param name="MaxConsecutiveRenewFailures">
/// 连续续租失败多少次即视为丢租，默认 2。
/// </param>
/// <remarks>
/// <para>
/// <b>为什么不放进 <see cref="SafetyPolicy"/></b>：<c>SafetyPolicy</c>（SDS §3.3）装的是
/// <b>安全阈值</b>——关键温度窗口、写失败阈值、读回容差，它们的取值直接决定"什么时候必须回退"。
/// 租约的 TTL 与续租间隔是<b>协议参数</b>：它决定"多长时间没心跳算掉线"，
/// 与热安全无关（丢租的后果由 <c>LeaseLostEvent</c> → 回退这条安全链路承担，而不是由这个数值承担）。
/// 混进 <c>SafetyPolicy</c> 会让"改协议参数"看起来像"改安全策略"，需要走安全评审——
/// 那是把流程成本加在错误的地方。
/// </para>
/// <para>
/// <b>为什么是连续 2 次而不是 1 次</b>：1 次失败就交还控制权，一次网络/调度抖动
/// （GC 停顿、线程池饥饿、RDP 切换）就会让用户觉得"它自己莫名其妙变回自动了"；
/// 而 3 次以上会让"丢租 → 回退"的延迟吃掉 SDS §5.5 的 30 s 预算的一大块
/// （2 次 × 5 s = 10 s，已占三分之一）。2 次是这两个约束的交点。
/// </para>
/// </remarks>
public sealed record LeaseOptions(TimeSpan Ttl, TimeSpan RenewInterval, int MaxConsecutiveRenewFailures)
{
    /// <summary>SDS §4.6 的数值：TTL 15 s、续租 5 s、连续 2 次失败丢租。</summary>
    public static LeaseOptions Default { get; } = new(
        Ttl: TimeSpan.FromSeconds(15),
        RenewInterval: TimeSpan.FromSeconds(5),
        MaxConsecutiveRenewFailures: 2);
}
