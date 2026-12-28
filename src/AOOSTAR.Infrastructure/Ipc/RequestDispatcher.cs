using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AOOSTAR.Application.Control;
using AOOSTAR.Application.Lease;
using AOOSTAR.Application.Power;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Application.State;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Domain.Power;
using AOOSTAR.Infrastructure.Audit;
using AOOSTAR.Infrastructure.Capability;
using AOOSTAR.Infrastructure.Logging;
using Microsoft.Win32.SafeHandles;

namespace AOOSTAR.Infrastructure.Ipc;

/// <summary>开发通道闸门（SDS §4.4.6，<b>只在 Debug 构建有实现</b>）。</summary>
/// <remarks>
/// <para>
/// 声明成接口是为了让"生产构建里根本没有这个实现类"成为结构事实：
/// Release 下 <c>DevConnectGate</c> 整块被条件编译剔除，分派器拿到的永远是 <c>null</c>，
/// 于是开发通道不只是"不可达"，而是<b>不存在</b>。
/// </para>
/// <para>
/// 接口本身不含任何秘密：它是"给令牌就放行"的<b>代理</b>，真正的判定（一次性、定长比较、
/// ACL、镜像要求）在实现里。
/// </para>
/// </remarks>
public interface IDevConnectGate
{
    /// <summary>尝试用开发令牌完成握手。</summary>
    /// <param name="pipe">服务端管道句柄。</param>
    /// <param name="submittedToken">客户端提交的 base64 令牌。</param>
    /// <param name="expectedSessionId">客户端声明的会话号。</param>
    /// <param name="identity">通过时的身份。</param>
    /// <param name="reason">失败原因（进审计，<b>不回显</b>）。</param>
    bool TryRedeem(
        SafePipeHandle pipe,
        string? submittedToken,
        int expectedSessionId,
        out ClientIdentity? identity,
        out string? reason);
}

/// <summary>
/// 分派结果：响应 + 是否必须断连。
/// </summary>
/// <remarks>
/// <b>为什么把"断连"做成显式返回值而不是让分派器直接关流</b>：分派器不持有流，
/// 关流是管道层的职责。返回值让"这条响应写完之后要断"成为管道层可以断言的事实，
/// 而不是散在分派器里的副作用（那种写法在测试里表现为"响应收到了但连接还在"）。
/// </remarks>
/// <param name="Response">要写回去的响应。</param>
/// <param name="Disconnect">写完这条响应就断连。</param>
/// <param name="AuditNote">进审计的简短说明（分派器已写过审计时为空）。</param>
public sealed record DispatchOutcome(ProtocolResponse Response, bool Disconnect, string? AuditNote = null);

/// <summary>
/// 分派器配置。
/// </summary>
public sealed record RequestDispatcherOptions
{
    /// <summary>服务端进程号（<c>hello</c> 响应里回给客户端，供其做 <c>GetNamedPipeServerProcessId</c> 校验）。</summary>
    public int ServerProcessId { get; init; } = Environment.ProcessId;

    /// <summary>服务端启动时刻的兼容配置项；hello 实际使用当前进程创建时间，避免组合根时刻与内核事实不一致。</summary>
    public DateTimeOffset? ServerStartTime { get; init; }

    /// <summary>本服务端实现的协议版本。</summary>
    public int ProtocolVersion { get; init; } = ProtocolConstants.Version;

    /// <summary>审计里的行为主体。</summary>
    public string AuditActor { get; init; } = "service";

    /// <summary>日志脱敏上下文（原因串进审计前先脱敏，SDS §8）。</summary>
    public SanitizerContext Sanitizer { get; init; } = SanitizerContext.Empty;
}

/// <summary>
/// 20 个 op 的分派器（SDS §4.4.4；<c>power.read</c> 为 v1.2.9 #108 新增，<c>power.probe</c> 为 B3a-1 新增，
/// <c>fan.takeover</c> 为本批新增，
/// <c>power.preset</c> 为 M10-2新增，<c>gpu.rescan</c> 为 GPU 主动刷新批次新增，
/// <c>smart.detail</c> 为内置 CrystalDiskInfo 批次新增）。
/// </summary>
/// <remarks>
/// <para>
/// <b>判定顺序是安全设计的一部分</b>（改动顺序等于改动安全属性）：
/// </para>
/// <list type="number">
/// <item>信封（<c>id</c> 存在、<c>v</c> 匹配）—— 不消耗 <c>seq</c>，因为版本不匹配的报文
/// 来自另一种协议，不该影响本连接的序号窗口。</item>
/// <item><c>seq</c>（严格递增）—— <b>早于</b> op 识别：否则攻击者可以用任意未知 op 探测序号、
/// 或者用无效 op 把序号推高后重放真实请求。</item>
/// <item>op 是否已知 → <see cref="ErrorCode.NotSupported"/>；<b>未握手</b>时同时断连（A3）。</item>
/// <item>会话（<c>auth</c>）—— <b>早于</b>任何业务判定：未握手的连接不该能观察任何业务事实
/// （包括"这个 op 存在吗"之外的任何东西）。</item>
/// <item>写闸门（租约 + 凭证 + 安全模式，<b>由契约表驱动</b>）—— <b>必须晚于</b> <c>v</c>（A9）：
/// 把租约判定提到版本校验之前，未握手的连接发 <c>fan.set</c> 会拿到 <c>LeaseNotHeld</c>
/// 而不是 <c>Unauthorized</c>，等于把"有人在控制风扇"泄漏给未认证方。</item>
/// <item>状态版本 / 回退中 / 参数 —— 见各 op。</item>
/// </list>
/// <para>
/// <b>审计义务</b>：所有<b>写硬件</b>的 op（<c>fan.set</c> / <c>fan.default</c> /
/// <c>power.apply</c>）在执行<b>前</b>写一条 <c>attempt</c> 审计，执行后再写一条结果审计。
/// 前置那条是"fail-closed"的实际落点：<c>AuditWriter</c> 抛
/// <see cref="AuditUnavailableException"/> 时，写还没发生，于是"审计不可用 → 拒绝写"
/// 可以真的做到（SDS §7 规则 5）。只在执行后写审计的话，那条规则就退化成
/// "写已经发生了，我们只是报告它没被记录"。
/// </para>
/// <para>
/// <c>fan.takeover</c> 不属于上面那三个"写硬件"的 op（它不碰寄存器），但同样写 attempt + 结果
/// 两条审计：它改的是<b>控制状态</b>，"谁在什么时候把风扇从固件手里接管过来"必须可追溯。
/// 同理，前置审计失败时它也不去改状态（fail-closed 不依赖"是否写硬件"这个属性）。
/// </para>
/// <para>
/// <c>gpu.rescan</c> 是第三个"不写硬件但仍逐条审计"的 op：它重开驱动枚举，期间所有读数短暂不可用。
/// 没有这条审计，"刚才那几秒为什么全是 <c>--</c>"在事后无法归因。
/// </para>
/// </remarks>
public sealed partial class RequestDispatcher : IAsyncDisposable
{
    /// <summary>
    /// 写队列被触发回退时的清理原因（进审计）。
    /// </summary>
    private const string FallbackClearReason = "fallback-in-progress";

    /// <summary><c>fan.curve</c> 参数数组的<b>分配</b>上限（语义上限 3–8 由 <see cref="FanCurve.TryCreate"/> 判）。</summary>
    private const int MaxCurvePointsAccepted = 64;

    /// <summary>用户曲线首点的温度上限（℃）：低负载段必须有一个可落的最低档。</summary>
    private const double MaxFirstPointTempC = 30.0;

    /// <summary>用户曲线末点的温度（℃）：必须存在且为 100 %（SDS §7.4 散热保护条款）。</summary>
    private const double FanCurveLimitTempC = 100.0;

    /// <summary>断连释放租约的上界（B9）。</summary>
    private static readonly TimeSpan ReleaseTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 硬件事务的租约豁免上界：90 s，与 UI 侧 <c>AgentIpcClient.PowerWriteTimeout</c> 同源
    /// （客户端对 power op 的单帧读超时，也是 90 s）。
    /// </summary>
    /// <remarks>
    /// 值与 UI 的 <c>AgentIpcClient.PowerWriteTimeout</c> 同源——单一真相是
    /// <see cref="ProtocolOps.PowerWriteLeaseCeiling"/>（Application 层，两侧都可达）。
    /// </remarks>
    private static readonly TimeSpan HardwareTransactionLeaseCeiling = ProtocolOps.PowerWriteLeaseCeiling;

    private readonly RequestDispatcherOptions _options;
    private readonly TimeProvider _time;
    private readonly ILeaseService _leases;
    private readonly ILeaseCredentialSource _leaseCredentials;

    /// <summary>
    /// 具体租约服务（连接级 acquire/renew/release 与硬件事务豁免挂点）。旧接口替身没有这些重载，
    /// 因此测试替身仍走原契约；生产装配始终使用 <see cref="LeaseService"/>。
    /// </summary>
    private readonly LeaseService? _extendableLeases;
    private readonly StateStore _state;
    private readonly IManualTargetSink _manual;

    /// <summary>曲线首拍写的入口：优先用「未被曲线守卫装饰」的那一个（见 <see cref="ICurveManualBypass"/>）。</summary>
    private readonly IManualTargetSink _curveManual;
    private readonly IManualEntryRequestor _manualEntry;
    private readonly IFanPresetApplier _presetApplier;
    private readonly IFanCurveApplier _curveApplier;
    private readonly IFirmwareTakeoverRequestor _firmwareTakeover;
    private readonly IFanControlProvider _fan;
    private readonly IPowerApplyGate _power;
    private readonly PowerReadBinding _powerRead;
    private readonly IGpuRescanPort _gpuRescan;
    private readonly ISmartDetailPort _smartDetail;
    private readonly IProtocolFacts _facts;
    private readonly AuditWriter _audit;
    private readonly IClientIdentityResolver _identities;
    private readonly IDevConnectGate? _devConnect;
    private readonly ControlWriteQueue _writeQueue;
    private readonly DateTimeOffset _serverStartTime;

    /// <summary><c>gpu.rescan</c> 的最小间隔（同一服务进程内，见 handler 的 remarks）。</summary>
    private static readonly TimeSpan GpuRescanMinInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 客户端可控 op 的合法形态：小写字母/数字开头，其余允许 <c>.:_-</c>，总长 ≤ 64。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 审计记录是防篡改哈希链，<c>op</c> 字段来自对端<b>未经验证</b>的文本：不设上界等于让
    /// 一条请求把几百 KB 的任意内容（含换行）固化成一条永久记录，把真正的现场事件淹掉。
    /// 白名单而不是黑名单，是因为"哪些 op 合法"本来就由 <see cref="ProtocolOps"/> 定义，
    /// 非法形态没有留痕价值，只需留一个可统计的占位值。
    /// </para>
    /// <para>
    /// <b>这里只做形态过滤，不校验是否在契约表内</b>：未知 op 由分派阶段拒绝并单独计数。
    /// 若在这里一并判"认不认识"，未知 op 落盘时会和"非法形态"共用同一个 <c>op-invalid</c>，
    /// 现场就分不清"对端发了个畸形字符串"与"对端发了个合法但没实现的名字"。
    /// </para>
    /// </remarks>
    /// <returns>整串匹配用的正则实例（源生成，不在运行期编译）。</returns>
    [GeneratedRegex("^[a-z0-9][a-z0-9.:_-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ClientOpPattern();

    /// <summary>节流状态的门：判定与占位必须在同一临界区内，否则并发请求会一起通过。</summary>
    private readonly object _gpuRescanThrottleLock = new();

    /// <summary>上一次 <c>gpu.rescan</c> <b>开始</b>的时刻（<see cref="DateTimeOffset.MinValue"/> = 从未重扫）。</summary>
    private DateTimeOffset _gpuRescanLastStart = DateTimeOffset.MinValue;

    /// <summary>是否有一次重扫正在跑（关开驱动是排他的，不能两条并发）。</summary>
    private bool _gpuRescanInFlight;

    /// <summary>建立分派器。</summary>
    /// <param name="options">配置。</param>
    /// <param name="time">时钟（与其余组件同源；测试用可控时钟）。</param>
    /// <param name="leases">租约服务。</param>
    /// <param name="state">状态快照（<c>state.get</c> 必须走它的 <see cref="StateStore.ProjectFor"/>）。</param>
    /// <param name="manual">手动写入入口。</param>
    /// <param name="manualEntry">
    /// 进入手动的入口（<c>fan.takeover</c>）。<b>非可空</b>，理由与 <paramref name="audit"/> 相同：
    /// 允许 <c>null</c> 等于允许"某个装配点忘了接线，于是 UI 永远无法接管风扇"，
    /// 而那种故障在 UI 上表现为"接管按钮没反应"，最难归因。</param>
    /// <param name="presetApplier">
    /// 风扇预设应用入口（<c>fan.preset</c>）。<b>非可空</b>，理由同上：
    /// 允许 <c>null</c> 等于允许"预设 op 存在但永远不可用"，而那在 UI 上表现为
    /// "选了三档之一却毫无反应且无一行日志指向原因"。</param>
    /// <param name="curveApplier">
    /// 用户自定义曲线的应用入口（<c>fan.curve</c>）。<b>非可空</b>，理由同上：
    /// 自定义曲线是本批唯一的用户曲线入口，缺席时 op 会静默不可用。</param>
    /// <param name="firmwareTakeover">
    /// 固件接管事件投递入口（<c>fan.default</c> 写成功后的状态收敛）。<b>非可空</b>：
    /// 允许 <c>null</c> 会把 M9 之前的语义缺口（默认已写、状态仍 Manual）重新装回去，
    /// 而这种装配遗漏在任何单测里都表现为"旧语义"，看起来像功能还在。</param>
    /// <param name="fan">风扇端口（<c>fan.probe</c> / <c>fan.default</c>）。</param>
    /// <param name="power">功耗写入门（<b>必须是</b> <see cref="IPowerApplyGate"/>，不得直连 provider）。</param>
    /// <param name="powerRead">
    /// 功耗只读绑定（<c>power.read</c>，SDS #108）。<b>与 <paramref name="power"/> 刻意分开</b>：
    /// 读不经过四道门/写锁，否则 UI 为了看一眼读数就得先抢控制权，且每次都要走约 61 s 量级的门禁链。
    /// </param>
    /// <param name="gpuRescan">
    /// 适配器重扫入口（<c>gpu.rescan</c>）。<b>非可空</b>，理由与 <paramref name="audit"/> 相同：
    /// 允许 <c>null</c> 等于允许"某个装配点忘了接线，于是 GPU 页的刷新按钮永远只回一句未实现"——
    /// 而用户看到的只是"点了没反应"，排障要从协议层一路查到设备栈。
    /// </param>
    /// <param name="smartDetail">
    /// 内置 CDI 明细入口（<c>smart.detail</c>）。<b>非可空</b>，理由同上：
    /// 允许 <c>null</c> 会让详情卡的扩展字段永远显示"不可用"，而现场看不出是没接线还是真读不到。
    /// </param>
    /// <param name="facts">只读事实（读数 / 能力 / 设置）。</param>
    /// <param name="audit">
    /// 审计写入器。<b>非可空</b>：允许 <c>null</c> 等于允许"某个装配点忘了接线，
    /// 于是所有写都不留痕"，而那是 SDS §8 明令禁止的。
    /// </param>
    /// <param name="identities">身份校验链。</param>
    /// <param name="leaseCredentials">
    /// 当前租约凭证的摘要（写闸门的第二道判据，M4-B 修订 A5）。
    /// <b>非可空</b>，理由与 <paramref name="audit"/> 相同：允许 <c>null</c> 等于允许
    /// "某个装配点忘了接线，于是同会话的第二个连接可以直接写硬件"。
    /// </param>
    /// <param name="devConnect">开发通道（Release 构建传 <c>null</c>）。</param>
    /// <param name="writeQueue">写队列；<c>null</c> = 自建（深度 8）。</param>
    public RequestDispatcher(
        RequestDispatcherOptions options,
        TimeProvider time,
        ILeaseService leases,
        StateStore state,
        IManualTargetSink manual,
        IManualEntryRequestor manualEntry,
        IFanPresetApplier presetApplier,
        IFanCurveApplier curveApplier,
        IFirmwareTakeoverRequestor firmwareTakeover,
        IFanControlProvider fan,
        IPowerApplyGate power,
        PowerReadBinding powerRead,
        IGpuRescanPort gpuRescan,
        ISmartDetailPort smartDetail,
        IProtocolFacts facts,
        AuditWriter audit,
        IClientIdentityResolver identities,
        ILeaseCredentialSource leaseCredentials,
        IDevConnectGate? devConnect = null,
        ControlWriteQueue? writeQueue = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(leases);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(manual);
        ArgumentNullException.ThrowIfNull(manualEntry);
        ArgumentNullException.ThrowIfNull(presetApplier);
        ArgumentNullException.ThrowIfNull(curveApplier);
        ArgumentNullException.ThrowIfNull(firmwareTakeover);
        ArgumentNullException.ThrowIfNull(fan);
        ArgumentNullException.ThrowIfNull(power);
        ArgumentNullException.ThrowIfNull(powerRead);
        ArgumentNullException.ThrowIfNull(gpuRescan);
        ArgumentNullException.ThrowIfNull(smartDetail);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(identities);
        ArgumentNullException.ThrowIfNull(leaseCredentials);

        _options = options;
        _time = time;
        _leases = leases;
        _extendableLeases = leases as LeaseService;
        _leaseCredentials = leaseCredentials;
        _state = state;
        _manual = manual;
        // fan.curve 的首拍是"曲线自己的写"，用守卫会变成"第二次应用曲线必失败"
        // （370 审计 seq 40/46/52）。拿不到旁路就退回原入口，行为与改动前一致。
        _curveManual = (manual as ICurveManualBypass)?.CurveOwned ?? manual;
        _manualEntry = manualEntry;
        _presetApplier = presetApplier;
        _curveApplier = curveApplier;
        _firmwareTakeover = firmwareTakeover;
        _fan = fan;
        _power = power;
        _powerRead = powerRead;
        _gpuRescan = gpuRescan;
        _smartDetail = smartDetail;
        _facts = facts;
        _audit = audit;
        _identities = identities;
        _devConnect = devConnect;
        _writeQueue = writeQueue ?? new ControlWriteQueue();

        // hello.ServerStartTime 是防 PID 复用的内核身份判据，必须取进程创建时间，
        // 不能取组合根/监听器装配时刻（后者通常比进程启动晚，严格校验会误拒真服务）。
        _serverStartTime = Process.GetCurrentProcess().StartTime.ToUniversalTime();
    }

    /// <summary>写队列（测试观察"回退时清空"用）。</summary>
    public ControlWriteQueue WriteQueue => _writeQueue;

    /// <summary>
    /// 分派一条请求。
    /// </summary>
    /// <param name="connection">连接上下文（<c>seq</c> / 会话令牌 / 租约凭证的宿主）。</param>
    /// <param name="request">已解析的请求。</param>
    /// <param name="ct">取消（服务停止或连接断开）。</param>
    public async Task<DispatchOutcome> DispatchAsync(IpcConnection connection, ProtocolRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(request);

        // ① 信封：id 必须存在，否则响应无法配对（仍要回一条，客户端才知道被拒了）。
        if (string.IsNullOrEmpty(request.Id))
        {
            return Reject(connection, string.Empty, request.Op, RequestRejection.Malformed, disconnect: false, "envelope-id-missing");
        }

        // ② 版本：升级空窗期的语义是"明确告知"，不是"静默丢弃"（SDS M4 退出判据）。
        if (request.V != _options.ProtocolVersion)
        {
            return Reject(connection, request.Id, request.Op, RequestRejection.VersionMismatch, disconnect: false, $"version:{request.V}");
        }

        // ③ seq：严格递增，失败立即断连（能重放一次就能重放一万次）。
        if (!connection.Sequence.TryAccept(request.Seq))
        {
            return Reject(connection, request.Id, request.Op, RequestRejection.SequenceViolation, disconnect: true, $"seq:{request.Seq}");
        }

        // ④ op 必须已知。
        if (!ProtocolOps.TryGet(request.Op, out var contract))
        {
            // A3：未完成 hello 的连接**没有第二次机会**。原先这里一律回 NotSupported 且不断连，
            // 于是任何本地用户用 {"id":"x","op":"nope.1","seq":1,"v":1} 每 4.9 s 一条，
            // 就能让连接永不超时地被占住——4 条这样的连接即让第 5 个合法 UI 拿到 ERROR_PIPE_BUSY。
            // 顺序不变（仍在 auth 之前，不泄漏"这个 op 存在吗"以外的东西），只把"未握手"
            // 这一种情形升级为断连：它没有任何后续用途，断掉是唯一正确的处置。
            return Reject(
                connection,
                request.Id,
                request.Op,
                RequestRejection.UnknownOp,
                disconnect: !connection.HelloCompleted,
                connection.HelloCompleted ? "op-unknown" : "op-unknown-not-helloed");
        }

        // ⑤ 会话：hello 之外一律要求 auth 且与本连接令牌一致。
        if (contract.Op != ProtocolOps.Hello)
        {
            if (!connection.HelloCompleted)
            {
                // 未握手就发业务 op：这既能探测服务端行为，也是"绕过验签直接用管道"的第一步。
                return Reject(connection, request.Id, request.Op, RequestRejection.NotAuthenticated, disconnect: true, "not-helloed");
            }

            if (!connection.MatchesToken(request.Auth))
            {
                return Reject(connection, request.Id, request.Op, RequestRejection.NotAuthenticated, disconnect: true, "bad-auth");
            }
        }

        // ⑥ 写闸门（租约 + 凭证 + 安全模式）**由契约表驱动**（B3）。
        // 三个 handler 里各写一遍 CheckWriteGate 的形态，让"漏判一次租约"变成一个
        // 只能靠读三处代码才能发现的问题；现在它由 RequiresLease ∧ WritesHardware 决定，
        // 表写错会被"契约表与 SDS 逐条一致"的用例挡住。
        //
        // 位置在 args 解析之前、在 v/seq/auth 之后（A9：绝不能提到 v 之前——
        // 那会让未握手的请求拿到 LeaseNotHeld，等于把"有人在控制风扇"泄漏给未认证方）。
        // 放在 args 之前是为了不让"没权限"与"参数错"的差别成为业务事实的探针。
        if (contract.RequiresLease && contract.WritesHardware &&
            !TryCheckWriteGate(connection, out var gateRejection))
        {
            return Reject(connection, request.Id, request.Op, gateRejection, disconnect: false, "write-gate:" + gateRejection);
        }

        // ⑥.5 调用方必须是已提权进程（2026-12-04，S1）。
        // 管道 ACL 允许 Authenticated Users 连接，而镜像身份校验只能证明"这是我们的 UI"、
        // 证明不了"跑它的用户有权改硬件"。不加这条，任意标准用户启动 UI 后即可让 SYSTEM
        // 服务代写功耗墙 / 风扇曲线。
        // 只对 WritesHardware 生效：只读 op 不要求提权，否则标准用户连总览都看不了。
        // fail-closed：Identity 为 null（理论上不该发生，生产 hello 必带 identity）也按未提权处理。
        if ((contract.WritesHardware || request.Op == ProtocolOps.FanTakeover) && (connection.Identity is null || !connection.Identity.IsElevated))
        {
            return Reject(
                connection, request.Id, request.Op, RequestRejection.ElevationRequired, disconnect: false, "elevation-required");
        }

        if ((contract.WritesHardware || request.Op == ProtocolOps.FanTakeover) && request.Op != ProtocolOps.FanDefault)
        {
            var state = _state.Snapshot;
            var preferenceOnly = ArgsReader.IsPowerPreferenceOnly(request.Op, request.Args);
            var reduction = request.Op is ProtocolOps.PowerApply or ProtocolOps.PowerPreset &&
                ArgsReader.TryGetOptionalBoolean(request.Args, "reductionOnly", out var reduce) && reduce == true &&
                ArgsReader.TryGetOptionalBoolean(request.Args, "userConfirmed", out var confirmed) && confirmed == true &&
                ArgsReader.TryGetOptionalBoolean(request.Args, "autoApplyOnBoot", out var pref) && pref is null &&
                (request.Op == ProtocolOps.PowerApply ||
                 ArgsReader.TryGetOptionalString(request.Args, "preset", out var tier) && tier is not null) &&
                _power is PowerLimitService;
            bool denied;
            if (request.Op is ProtocolOps.PowerApply or ProtocolOps.PowerPreset)
            {
                var condition = state.PowerCondition(_manual.IsFallingBack, _manualEntry.CanUnlock);
                denied = state.SafeMode || (!preferenceOnly &&
                    (condition == PowerWriteCondition.Blocked || (condition == PowerWriteCondition.ReductionOnly && !reduction)));
            }
            else
            {
                denied = state.SafeMode || _manual.IsFallingBack || state.ManualEntryBlocked ||
                    (state.ControlState == ControlState.Locked && request.Op != ProtocolOps.FanTakeover);
            }
            if (denied)
                return Reject(connection, request.Id, request.Op, RequestRejection.ControlStopped, disconnect: false, "fan-protection");
        }

        return contract.Op switch
        {
            ProtocolOps.Hello => await HandleHelloAsync(connection, request, ct).ConfigureAwait(false),
            ProtocolOps.SenseRead => HandleSenseRead(connection, request),
            ProtocolOps.GpuRescan => await HandleGpuRescanAsync(connection, request, ct).ConfigureAwait(false),
            ProtocolOps.CapGet => HandleCapGet(connection, request),
            ProtocolOps.StateGet => HandleStateGet(connection, request),
            ProtocolOps.SettingsGet => HandleSettingsGet(connection, request),
            ProtocolOps.FanProbe => await HandleFanProbeAsync(connection, request, ct).ConfigureAwait(false),
            ProtocolOps.FanSet => await HandleFanSetAsync(connection, request, ct).ConfigureAwait(false),
            ProtocolOps.FanDefault => await HandleFanDefaultAsync(connection, request, ct).ConfigureAwait(false),
            ProtocolOps.FanTakeover => await HandleFanTakeoverAsync(connection, request, ct).ConfigureAwait(false),
            ProtocolOps.FanPreset => await HandleFanPresetAsync(connection, request, ct).ConfigureAwait(false),
            ProtocolOps.FanCurve => await HandleFanCurveAsync(connection, request, ct).ConfigureAwait(false),
            ProtocolOps.PowerApply => await HandlePowerApplyAsync(connection, request, ct).ConfigureAwait(false),
            ProtocolOps.PowerPreset => await HandlePowerPresetAsync(connection, request, ct).ConfigureAwait(false),
            ProtocolOps.PowerRead => await HandlePowerReadAsync(connection, request, ct).ConfigureAwait(false),
            ProtocolOps.PowerProbe => await HandlePowerProbeAsync(connection, request, ct).ConfigureAwait(false),
            ProtocolOps.SmartDetail => await HandleSmartDetailAsync(connection, request, ct).ConfigureAwait(false),
            ProtocolOps.LeaseAcquire => await HandleLeaseAcquireAsync(connection, request, ct).ConfigureAwait(false),
            ProtocolOps.LeaseRenew => await HandleLeaseRenewAsync(connection, request, ct).ConfigureAwait(false),
            ProtocolOps.LeaseRelease => await HandleLeaseReleaseAsync(connection, request, ct).ConfigureAwait(false),

            // 表里有的 op 必须有分支：遗漏会静默变成 NotSupported，而"支持却说"用不了"" 是最难查的形态。
            _ => Reject(connection, request.Id, request.Op, RequestRejection.UnknownOp, disconnect: false, "op-unimplemented"),
        };
    }

    /// <summary>连接结束（断开 / 超时 / 违规）时的清理：<b>立即释放租约</b>（SDS §4.6，不等 TTL）。</summary>
    /// <param name="connection">结束的连接。</param>
    /// <param name="ct">取消（<b>不用于</b>释放本身，见 remarks）。</param>
    /// <remarks>
    /// <para>
    /// <b>为什么释放不看 <paramref name="ct"/></b>：连接结束时令牌往往已经因为"服务正在停止"而取消，
    /// 若让释放响应取消，就会出现"服务停了但租约还登记着"——下一次启动的第一个 UI
    /// 会看到一个不明持有者的租约。因此释放用的是本方法自建的 2 s 上限（B9），
    /// 既不随连接的取消一起死，也不会无限期挂住（挂住会让这个实例永远回不到池子里）。
    /// </para>
    /// <para>
    /// <b>为什么必须在这里而不是等 TTL 到期</b>：TTL 是 15 s。用户关掉 UI 后如果没人立刻释放，
    /// 第二个 UI 会看到"别人在控制"并被迫走"强制接管"流程——一个单纯的重开窗口变成一次接管。
    /// </para>
    /// </remarks>
    public async Task SessionEndedAsync(IpcConnection connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);

        // A3：预认证阶段只记首条 + 末条计数。这里补上"末条"——
        // 否则现场只能看到"有一条被拒"，看不出"这个连接被拒了几百次"。
        if (!connection.HelloCompleted && connection.PreAuthRejections > 1)
        {
            TryAudit(
                "ipc-session-ended",
                $"pre-auth-rejections-suppressed:count={connection.PreAuthRejections}",
                ErrorCode.Unauthorized,
                null);
        }

        var token = connection.LeaseToken;
        connection.LeaseToken = null;

        if (token is null)
        {
            return;
        }

        // B9：释放必须有上界。租约服务今天是纯内存实现（不会挂），但"归还实例"排在它后面——
        // 一旦将来有人把它接到 IO 上，一次挂住的 Release 会连带把实例永久扣在这里。
        // 超时按"已释放失败"处理：审计 + 继续清理，剩余风险由 TTL 兜底（15 s）。
        using var deadline = new CancellationTokenSource(ReleaseTimeout);
        try
        {
            await (_extendableLeases is { } connectionLeases
                ? connectionLeases.ReleaseAsync(connection.Id, token, ReleaseReason.PipeBroken, deadline.Token)
                : _leases.ReleaseAsync(token, ReleaseReason.PipeBroken, deadline.Token))
                .ConfigureAwait(false);
            TryAudit("ipc-session-ended", "lease-released:pipe-broken", ErrorCode.Ok, null);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            TryAudit("ipc-session-ended", "lease-release-timeout", ErrorCode.ControlUnavailable, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：连接已经在关闭路径上，此处抛异常会让管道循环的清理半途而废
            // （实例不归还 → 4 个实例很快耗尽 → 整个服务不可连）。租约没被释放的后果
            // 由 TTL 兜底（15 s），比"管道泄漏"轻。
            TryAudit("ipc-session-ended", "lease-release-fault:" + ex.GetType().Name, ErrorCode.Internal, null);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await _writeQueue.DisposeAsync().ConfigureAwait(false);

    // ---------------------------------------------------------------- hello

    private async Task<DispatchOutcome> HandleHelloAsync(IpcConnection connection, ProtocolRequest request, CancellationToken ct)
    {
        var now = _time.GetUtcNow();

        // 二次 hello：握手之上不能再叠一次握手（验签必须一次且仅一次）。
        if (connection.HelloCompleted)
        {
            return Reject(connection, request.Id, request.Op, RequestRejection.DuplicateHello, disconnect: true, "hello-repeat");
        }

        // clientNonce 是协议的一部分（SDS §4.4.2）。校验它的形态而不是忽略它：
        // 一个连基本形态都不对的客户端不该得到"验签通过"。
        if (!ArgsReader.TryGetBase64(request.Args, "clientNonce", ProtocolConstants.ClientNonceBytes, out _))
        {
            return Reject(connection, request.Id, request.Op, RequestRejection.Malformed, disconnect: true, "clientNonce-missing");
        }

        if (!ArgsReader.TryGetInt32(request.Args, "sessionId", out var claimedSessionId) || claimedSessionId < 0)
        {
            return Reject(connection, request.Id, request.Op, RequestRejection.Malformed, disconnect: true, "sessionId-missing");
        }

        var resolution = await ResolveIdentityAsync(connection, claimedSessionId, ct).ConfigureAwait(false);

        ClientIdentity? identity = null;
        if (resolution.Succeeded)
        {
            identity = resolution.Identity;
        }
        else
        {
            // 开发通道（SDS §4.4.6）：严格链失败后才尝试，且<b>必须</b>有令牌。
            // 顺序很重要：先严格链意味着"生产路径永远不会因为开发通道而放宽"。
            if (!TryRedeemDevToken(connection, request, claimedSessionId, out identity, out var devReason))
            {
                TryAudit(
                    ProtocolOps.Hello,
                    "denied:" + (resolution.FailureReason ?? "unknown") +
                    (devReason is null ? string.Empty : ";dev:" + devReason),
                    ErrorCode.Unauthorized,
                    Args(("sessionId", claimedSessionId), ("win32", resolution.Win32Error)));

                // 不回显原因（等于给攻击者一个"我差哪一步"的探针）。
                return Reject(connection, request.Id, request.Op, RequestRejection.NotAuthenticated, disconnect: true, "hello-denied");
            }
        }

        // B4：两条成功路径都必然带 identity。这里的判空不是防某个已知情况，
        // 而是把"不可达"变成<b>结构上</b>不可达：一旦将来某条通路（例如 dev gate 返回
        // (true, null)）漏掉了身份，这里会拒绝，而不是静默落到"用请求体自报的会话号"。
        // 那等于把会话号的来源从内核换成了攻击者可控的字符串。
        if (identity is null)
        {
            TryAudit(ProtocolOps.Hello, "denied:identity-null", ErrorCode.Unauthorized, null);
            return Reject(connection, request.Id, request.Op, RequestRejection.NotAuthenticated, disconnect: true, "hello-no-identity");
        }

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(ProtocolConstants.SessionTokenBytes));

        // 会话号只取内核答案（严格链与开发通道都从管道句柄取），不取请求体自报值。
        var sessionId = identity.SessionId;
        connection.CompleteHello(token, sessionId, identity);

        TryAudit(
            ProtocolOps.Hello,
            // 开发通道的身份没有镜像哈希（dotnet.exe 不在安装根、不算哈希），用它区分两条通路。
            identity.ImageSha256 is null ? "ok:dev-connect" : "ok",
            ErrorCode.Ok,
            Args(("sessionId", sessionId), ("pid", identity.ProcessId)));

        var dto = new HelloDto(
            token,
            _options.ServerProcessId,
            _serverStartTime,
            _options.ProtocolVersion,
            _state.StateVersion);

        return new DispatchOutcome(ProtocolResponse.Success(request.Id, dto, now), Disconnect: false);
    }

    /// <summary>
    /// 跑身份校验链。<b>异常一律折成拒绝</b>：校验链里的任何 bug 都不能变成"放行"或"进程崩溃"。
    /// </summary>
    private async Task<ClientIdentityResolution> ResolveIdentityAsync(
        IpcConnection connection,
        int claimedSessionId,
        CancellationToken ct)
    {
        if (connection.PipeHandle is null)
        {
            // 没有真实管道句柄（测试构造的连接）→ 无法取内核事实 → 拒绝。
            // 放行会让"忘传句柄"变成一个静默的认证绕过。
            return ClientIdentityResolution.Fail("no-pipe-handle");
        }

        try
        {
            return await _identities.ResolveAsync(connection.PipeHandle, claimedSessionId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 取消必须穿透（服务停止/连接断开）。
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：校验链的实现缺陷（例如某个 P/Invoke 抛了没被收敛的异常）
            // 必须等价于"拒绝"，而不是 500 或者断开整个服务。
            return ClientIdentityResolution.Fail("identity-resolver-fault:" + ex.GetType().Name);
        }
    }

    private bool TryRedeemDevToken(
        IpcConnection connection,
        ProtocolRequest request,
        int claimedSessionId,
        out ClientIdentity? identity,
        out string? reason)
    {
        identity = null;
        reason = null;

        if (_devConnect is null)
        {
            return false;
        }

        if (connection.PipeHandle is null)
        {
            reason = "no-pipe-handle";
            return false;
        }

        ArgsReader.TryGetBase64(request.Args, "devToken", 32, out var submitted);

        try
        {
            return _devConnect.TryRedeem(
                connection.PipeHandle,
                submitted is null ? null : Convert.ToBase64String(submitted),
                claimedSessionId,
                out identity,
                out reason);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：开发通道只是便利功能，它的任何故障都不该影响生产判定路径。
            reason = "dev-gate-fault:" + ex.GetType().Name;
            return false;
        }
    }

    // ---------------------------------------------------------------- 只读 op

    private DispatchOutcome HandleSenseRead(IpcConnection connection, ProtocolRequest request) =>
        new(
            ProtocolResponse.Success(
                request.Id,
                ReadingsDto.ToDto(_facts.LatestReadings, _facts.GpuAdapters),
                _time.GetUtcNow()),
            Disconnect: false);

    /// <summary><c>gpu.rescan</c>：重开一次驱动枚举，并回"重扫后有几张卡 / 树里有多少硬件"。</summary>
    /// <remarks>
    /// <para>
    /// <b>审计口径：attempt + 结果两条</b>，形状与写类 op 相同，但契约表里 <c>WritesHardware=false</c>
    /// ——它不过写闸门、不要租约。仍然逐条留痕的理由：重扫期间所有读数短暂不可用，
    /// 事后必须能对上一次"用户点了刷新"，否则"那几秒为什么全是 <c>--</c>"无从解释。
    /// </para>
    /// <para>
    /// <b>为什么 attempt 审计失败要拒绝</b>：与写类 op 同一条（SDS §7 规则 5）。代价只是
    /// "审计目录坏了的时候刷不了卡列表"，方向安全；反过来（先重扫、再报审计不可用）会让一次
    /// 无痕迹的读数中断成为可能。
    /// </para>
    /// <para>
    /// <b>失败回 <see cref="ErrorCode.DriverUnavailable"/></b>：重扫失败只可能是驱动层打不开
    /// （未装 PawnIO / 被 HVCI 拒绝 / 超 60 s 预算），不是参数错、也不是"服务不支持"。
    /// UI 据此显示"重新枚举失败：&lt;原因&gt;"，而不是把用户引向"这个版本没这功能"。
    /// </para>
    /// <para>
    /// <b>服务端有 5 s 最小间隔</b>（同一服务进程内）：每次重扫都要真的关一次、开一次驱动，
    /// 期间所有读数中断、单次最长 60 s。连接层的 <c>auth</c>+严格递增 <c>seq</c> 只挡未认证方，
    /// 已认证客户端（或脚本）连点仍能让读数一直断着——UI 按钮的 <c>CanExecute=false</c> 只是
    /// 客户端自觉。因此这里在<b>服务端</b>兜一道：上一次重扫开始后 5 s 内的请求直接回
    /// <see cref="ErrorCode.RateLimited"/>（UI 的 <c>IpcErrorText</c> 已把它译成"操作太频繁，请稍后再试"），
    /// 不碰驱动、只记一条 <c>throttled</c> 审计；正在重扫时的并发请求同样被拒（<c>inFlight</c>）。
    /// 5 s 是"读数中断的容忍度"与"热插卡后用户重试点两次"之间的折中：真热插拔一次就够，
    /// 连点两次最坏也只是多等 5 s，而少了这条限制时最坏是读数被连点一直打断。
    /// </para>
    /// </remarks>
    private async Task<DispatchOutcome> HandleGpuRescanAsync(IpcConnection connection, ProtocolRequest request, CancellationToken ct)
    {
        if (ThrottleGpuRescan(request) is { } throttled)
        {
            return throttled;
        }

        try
        {
            if (!TryAudit(ProtocolOps.GpuRescan, "attempt", ErrorCode.Ok, null))
            {
                return new DispatchOutcome(
                    ProtocolResponse.Failure(
                        request.Id,
                        ProtocolErrors.Map(RequestRejection.AuditUnavailable),
                        _time.GetUtcNow()),
                    Disconnect: false);
            }

            return await RunGpuRescanAsync(request, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_gpuRescanThrottleLock)
            {
                _gpuRescanInFlight = false;
            }
        }
    }

    /// <summary>
    /// 5 s 最小间隔 / 并发重扫的判定：被拒时写一条 <c>throttled</c> 审计并给出失败帧。
    /// </summary>
    /// <param name="request">本次请求（失败帧要带它的 id）。</param>
    /// <returns>被拒时的失败帧；放行时为 <c>null</c>（此时已占位，调用方必须在 finally 里复位）。</returns>
    /// <remarks>
    /// 判定与"占位"在同一个 <c>lock</c> 里完成：否则两条并发请求会同时通过检查、同时去关开驱动，
    /// 而那正是这条限流要防的事。
    /// </remarks>
    private DispatchOutcome? ThrottleGpuRescan(ProtocolRequest request)
    {
        var now = _time.GetUtcNow();
        string reason;
        lock (_gpuRescanThrottleLock)
        {
            var sinceLastStart = now - _gpuRescanLastStart;
            if (_gpuRescanInFlight)
            {
                reason = "in-flight";
            }
            else if (sinceLastStart >= TimeSpan.Zero && sinceLastStart < GpuRescanMinInterval)
            {
                // 向上取整到整秒：审计里写 3.8 s 没有意义，排障只需知道"还差不到 5 s"。
                reason = "since-last=" + (int)Math.Ceiling((GpuRescanMinInterval - sinceLastStart).TotalSeconds)
                    + "s-left";
            }
            else
            {
                _gpuRescanInFlight = true;
                _gpuRescanLastStart = now;
                return null;
            }
        }

        TryAudit(ProtocolOps.GpuRescan, "throttled:" + reason, ErrorCode.RateLimited, null);
        return new DispatchOutcome(
            ProtocolResponse.Failure(request.Id, ErrorCode.RateLimited, now),
            Disconnect: false);
    }

    /// <summary>真正去重扫并把结论翻成响应帧（不含节流与 attempt 审计）。</summary>
    private async Task<DispatchOutcome> RunGpuRescanAsync(ProtocolRequest request, CancellationToken ct)
    {
        GpuRescanResult result;
        try
        {
            result = await _gpuRescan.RescanAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：端口契约是"失败用结论表达、不抛"。真抛了（门被释放 / 假件违约）对客户端
            // 而言就只是"这次重扫失败"，必须留痕并回 Internal——绝不能回一个"成功但 0 张卡"。
            TryAudit(ProtocolOps.GpuRescan, "failed:" + ex.GetType().Name, ErrorCode.Internal, null);
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.Internal, _time.GetUtcNow()),
                Disconnect: false);
        }

        if (!result.Succeeded)
        {
            TryAudit(
                ProtocolOps.GpuRescan,
                "failed:" + (result.Reason ?? "rescan-failed"),
                ErrorCode.DriverUnavailable,
                null);
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.DriverUnavailable, _time.GetUtcNow()),
                Disconnect: false);
        }

        TryAudit(
            ProtocolOps.GpuRescan,
            "ok",
            ErrorCode.Ok,
            Args(("adapters", result.AdapterCount), ("hardware", result.HardwareCount)));

        return new DispatchOutcome(
            ProtocolResponse.Success(
                request.Id,
                new GpuRescanDto(result.AdapterCount, result.HardwareCount),
                _time.GetUtcNow()),
            Disconnect: false);
    }

    private DispatchOutcome HandleCapGet(IpcConnection connection, ProtocolRequest request) =>
        new(
            ProtocolResponse.Success(
                request.Id,
                CapabilityDto.ToDto(_facts.CapabilitySchemaVersion, _facts.Capabilities),
                _time.GetUtcNow()),
            Disconnect: false);

    /// <summary><c>state.get</c>。<b>必须</b>用 <see cref="StateStore.ProjectFor"/>（M4-A 移交项）。</summary>
    /// <remarks>
    /// 用 <see cref="StateStore.Snapshot"/> 时 <c>lease.holder</c> 恒为 <c>"self"</c>，
    /// 于是<b>第二个</b> UI 会读到自己持有租约、试图写、然后被 <c>LeaseNotHeld</c> 拒绝——
    /// 界面显示"我在控制"，风扇不动，且没有任何证据指向"是投影错了"。
    /// </remarks>
    private DispatchOutcome HandleStateGet(IpcConnection connection, ProtocolRequest request) =>
        new(
            ProtocolResponse.Success(
                request.Id,
                StateDto.ToDto(_state.ProjectFor(connection.SessionId), _facts.GuardianPresent)
                    with { CanUnlockFan = _manualEntry.CanUnlock, CanResumeLease = _manualEntry.CanResumeLease },
                _time.GetUtcNow()),
            Disconnect: false);

    private DispatchOutcome HandleSettingsGet(IpcConnection connection, ProtocolRequest request)
    {
        // SDS §4.4.4 的 args 是 scope:"machine"。仅支持这一个作用域：
        // 悄悄忽略 scope 会把"用户级设置"的请求当"机器级"回，客户端拿到的是别人的配置。
        //
        // B1：非法 scope 归 Malformed（→ ProtocolMismatch），不是 NotSupported。
        // 前者是"这次参数不对"，后者是"我们永远做不了这件事"——UI 对两者的处置不同
        // （前者当场报参数错，后者会隐藏整块设置界面）。
        if (!ArgsReader.TryGetString(request.Args, "scope", out var scope) ||
            !string.Equals(scope, "machine", StringComparison.Ordinal))
        {
            return Reject(connection, request.Id, request.Op, RequestRejection.Malformed, disconnect: false, "settings-scope");
        }

        return new DispatchOutcome(
            new ProtocolResponse(
                request.Id,
                true,
                ErrorCode.Ok,
                ProtocolJson.ToElement(new SettingsDto(_facts.MachineSettings)),
                _time.GetUtcNow()),
            Disconnect: false);
    }

    private async Task<DispatchOutcome> HandleFanProbeAsync(IpcConnection connection, ProtocolRequest request, CancellationToken ct)
    {
        try
        {
            var info = await _fan.ProbeAsync(ct).ConfigureAwait(false);
            return new DispatchOutcome(
                ProtocolResponse.Success(request.Id, FanControlInfoDto.ToDto(info), _time.GetUtcNow()),
                Disconnect: false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：探测应当由适配器收敛为空通道列表（SDS §4.2），
            // 但穿透到协议层时不能变成 500：映射成 DriverUnavailable，UI 据此显示"驱动不可用"。
            TryAudit(ProtocolOps.FanProbe, "fault:" + ex.GetType().Name, ErrorCode.DriverUnavailable, null);
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.DriverUnavailable, _time.GetUtcNow()),
                Disconnect: false);
        }
    }

    // ---------------------------------------------------------------- 写 op

    /// <summary><c>fan.set</c>。</summary>
    /// <remarks>
    /// 租约 / 凭证 / 安全模式由入口的契约表驱动闸门判过（<see cref="TryCheckWriteGate"/>）；
    /// 这里只剩"状态版本 → 通道 → 审计 → 回退中 → 队列"五步，顺序即 SDS §4.2 的约定。
    /// </remarks>
    private async Task<DispatchOutcome> HandleFanSetAsync(IpcConnection connection, ProtocolRequest request, CancellationToken ct)
    {
        if (!ArgsReader.TryGetInt32(request.Args, "channel", out var channel) ||
            !ArgsReader.TryGetDouble(request.Args, "percent", out var percent) ||
            !ArgsReader.TryGetInt64(request.Args, "expectedStateVersion", out var expectedVersion))
        {
            return Reject(connection, request.Id, request.Op, RequestRejection.Malformed, disconnect: false, "fan.set-args");
        }

        if (!CheckExpectedVersion(expectedVersion, out var versionRejection))
        {
            // expectedStateVersion 是"我看到的是不是当前状态"的唯一判据（SDS §4.4.4）。
            // 不匹配 → Stale，UI 必须重取 state.get，而不是拿旧假设硬写。
            return Reject(connection, request.Id, request.Op, versionRejection, disconnect: false, "fan.set-version");
        }

        // 通道必须与服务端当前受手动控制的通道一致（否则是一次静默的错位写入）。
        if (_manual.ManualChannel is not { } manualChannel || manualChannel != channel)
        {
            TryAudit(ProtocolOps.FanSet, "denied:channel-mismatch", ErrorCode.ControlUnavailable, Args(("channel", channel)));
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.ControlUnavailable, _time.GetUtcNow()),
                Disconnect: false);
        }

        // fail-closed 的第一段：审计不可用 → 这次写根本不许发生。
        if (!TryAudit(ProtocolOps.FanSet, "attempt", ErrorCode.Ok, Args(("channel", channel), ("percent", percent))))
        {
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ProtocolErrors.Map(RequestRejection.AuditUnavailable), _time.GetUtcNow()),
                Disconnect: false);
        }

        // 回退中：队列里的写注定被 SetDefault 覆盖，先清空再拒绝（M4-A 移交项）。
        if (_manual.IsFallingBack)
        {
            var cleared = _writeQueue.Clear(FallbackClearReason);
            TryAudit(ProtocolOps.FanSet, $"denied:falling-back:cleared={cleared}", ErrorCode.ControlUnavailable, null);
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.ControlUnavailable, _time.GetUtcNow()),
                Disconnect: false);
        }

        ManualTargetResult result;
        try
        {
            result = await _writeQueue
                .EnqueueAsync(token => _manual.SetManualTargetAsync(connection.SessionId, percent, token), ct)
                .ConfigureAwait(false);
        }
        catch (ControlWriteRejectedException ex)
        {
            var code = ProtocolErrors.Map(ex.Rejection);
            TryAudit(ProtocolOps.FanSet, "denied:" + ex.Rejection, code, Args(("channel", channel)));
            return new DispatchOutcome(ProtocolResponse.Failure(request.Id, code, _time.GetUtcNow()), Disconnect: false);
        }

        var dto = DutyWriteResultDto.ToDto(result);

        // 第二段审计：结果。这里失败时<b>写已经发生</b>——因此响应必须是
        // "ok=false + effective=true"（已生效但未入审计），不能只说"失败"（A8）。
        if (!TryAudit(
                ProtocolOps.FanSet,
                result.Code == ErrorCode.Ok ? "ok" : "failed:" + result.Code,
                result.Code,
                Args(("channel", channel), ("applied", result.AppliedPercent), ("readback", result.ReadbackPercent))))
        {
            return new DispatchOutcome(
                ProtocolResponse.Failure(
                    request.Id,
                    ProtocolErrors.Map(RequestRejection.AuditUnavailable),
                    dto,
                    _time.GetUtcNow()),
                Disconnect: false);
        }

        var response = result.Code == ErrorCode.Ok
            ? ProtocolResponse.Success(request.Id, dto, _time.GetUtcNow())
            : ProtocolResponse.Failure(request.Id, result.Code, dto, _time.GetUtcNow());

        return new DispatchOutcome(response, Disconnect: false);
    }

    private async Task<DispatchOutcome> HandleFanDefaultAsync(IpcConnection connection, ProtocolRequest request, CancellationToken ct)
    {
        if (!ArgsReader.TryGetOptionalInt32(request.Args, "channel", out var channel))
        {
            return Reject(connection, request.Id, request.Op, RequestRejection.Malformed, disconnect: false, "fan.default-args");
        }

        // Releasing a different fan must not drop the active manual lease.
        if (channel is int target && _manual.ManualChannel is int active && target != active)
        {
            TryAudit(ProtocolOps.FanDefault, "denied:channel-mismatch", ErrorCode.ControlUnavailable, Args(("channel", target)));
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.ControlUnavailable, _time.GetUtcNow()),
                Disconnect: false);
        }

        // fan.default 没有 expectedStateVersion（SDS 表格里只有 channel），故版本校验显式跳过：
        // 交还固件是"往安全方向"的动作，让它依赖 UI 手里的版本号只会让回退更难做成。
        if (!TryAudit(ProtocolOps.FanDefault, "attempt", ErrorCode.Ok, Args(("channel", channel))))
        {
            return new DispatchOutcome(
                ProtocolResponse.Failure(
                    request.Id,
                    ProtocolErrors.Map(RequestRejection.AuditUnavailable),
                    _time.GetUtcNow()),
                Disconnect: false);
        }

        if (_manual.IsFallingBack)
        {
            _writeQueue.Clear(FallbackClearReason);
            TryAudit(ProtocolOps.FanDefault, "denied:falling-back", ErrorCode.ControlUnavailable, null);
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.ControlUnavailable, _time.GetUtcNow()),
                Disconnect: false);
        }

        ErrorCode result;
        try
        {
            result = await _writeQueue
                .EnqueueAsync(token => _firmwareTakeover.ReturnByUserAsync(_fan, channel, token), ct)
                .ConfigureAwait(false);
        }
        catch (ControlWriteRejectedException ex)
        {
            var code = ProtocolErrors.Map(ex.Rejection);
            TryAudit(ProtocolOps.FanDefault, "denied:" + ex.Rejection, code, Args(("channel", channel)));
            return new DispatchOutcome(ProtocolResponse.Failure(request.Id, code, _time.GetUtcNow()), Disconnect: false);
        }

        var ok = result == ErrorCode.Ok;

        // S3（m9 计划 §1）：写固件默认成功后必须投递既有 FirmwareTakeoverEvent，让状态机
        // Manual → Auto（requiresFallback:false——默认值已由 op 本身写入并读回，无需再回退）。
        // 此前状态仍停在 Manual："硬件已交还、状态宣称我在控制"，state.get 对用户撒谎，
        // 且 A-9 曲线闸与 UI 的手动指示全部跟着错。不新增事件类型、不改冻结核心。
        var postNote = string.Empty;
        if (ok)
        {
            var posted = await _firmwareTakeover.PostFirmwareTakeoverAsync(CancellationToken.None).ConfigureAwait(false);
            postNote = posted == ControlPostResult.Accepted
                ? ":firmware-takeover-posted"
                : ":takeover-post-denied:" + posted;
        }
        else if (result is ErrorCode.WriteVerifyFailed or ErrorCode.ReadbackMismatch)
        {
            var posted = await _firmwareTakeover.PostHandoffFailureAsync(CancellationToken.None).ConfigureAwait(false);
            postNote = ":handoff-failure:" + posted;
        }

        // A8：后置审计失败时 hardware 已经交还固件了，所以 effective=true、ok=false。
        if (!TryAudit(ProtocolOps.FanDefault, ok ? "ok" + postNote : "failed:" + result, result, Args(("channel", channel))))
        {
            return new DispatchOutcome(
                ProtocolResponse.Failure(
                    request.Id,
                    ProtocolErrors.Map(RequestRejection.AuditUnavailable),
                    new WriteAckDto(Ok: false, Effective: ok),
                    _time.GetUtcNow()),
                Disconnect: false);
        }

        var ack = new WriteAckDto(Ok: ok, Effective: ok);
        var response = ok
            ? ProtocolResponse.Success(request.Id, ack, _time.GetUtcNow())
            : ProtocolResponse.Failure(request.Id, result, ack, _time.GetUtcNow());

        return new DispatchOutcome(response, Disconnect: false);
    }

    /// <summary><c>fan.takeover</c>：请服务端进入手动控制（<b>只改控制状态，不写硬件</b>）。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么需要它</b>：<see cref="HandleFanSetAsync"/> 要求
    /// <see cref="IManualTargetSink.ManualChannel"/> 非空且与请求通道一致，而 Manual 只能由
    /// <c>EnterManualRequest</c> 驱动状态机达成。在此之前生产代码零处投递该事件，
    /// 于是 <c>fan.set</c> 在任何装配下都恒回 <see cref="ErrorCode.ControlUnavailable"/>。
    /// </para>
    /// <para>
    /// <b>为什么不走写闸 / 租约</b>：写闸保护的是<b>写冲突</b>（两个窗口同时写同一路风扇）。
    /// 本 op 一个寄存器都不碰，它的准入（温度有效 / 用户确认 / 持租约 / 能力支持）由状态机
    /// 的准入矩阵裁决——协议层再判一次租约，只会把"状态机拒绝"变成两套码。
    /// 但<b>审计不能省</b>：它改变的是"此后风扇由谁控制"，这是现场行为的转折点，
    /// 出事时唯一能回答"谁在什么时候接管了风扇"的就是这条链。
    /// </para>
    /// <para>
    /// <b>幂等</b>：已在 Manual 且通道匹配时直接返回当前通道，<b>不再投递事件</b>。
    /// 状态机对重复事件也只会回 <c>already-manual</c>，但那次投递会白占深度 64 的用户队列，
    /// 而 UI 的"重试接管"本来就是一个可以点很多次的动作。
    /// </para>
    /// <para>
    /// <b>为什么成功后还要探测一次</b>：通道号、模式、min/max 只有探测能给。探测失败时
    /// <b>不回填 0/100</b>：0 % 是一个会被 UI 当成"可以下发"的真实取值，而"读不到"不是。
    /// 此时如实回 <see cref="ErrorCode.DriverUnavailable"/>（状态已经进入 Manual，重试本 op 幂等）。
    /// </para>
    /// </remarks>
    private async Task<DispatchOutcome> HandleFanTakeoverAsync(IpcConnection connection, ProtocolRequest request, CancellationToken ct)
    {
        // 缺省使用第一个可写通道，显式编号必须匹配。联动风扇只暴露一个通道。
        if (!ArgsReader.TryGetOptionalInt32(request.Args, "channel", out var requested) ||
            !ArgsReader.TryGetOptionalBoolean(request.Args, "unlock", out var unlock) ||
            !ArgsReader.TryGetOptionalBoolean(request.Args, "resumeTemperature", out var resumeTemperature))
        {
            return Reject(connection, request.Id, request.Op, RequestRejection.Malformed, disconnect: false, "fan.takeover-args");
        }

        if (resumeTemperature == true &&
            (unlock != true || !ArgsReader.TryGetInt64(request.Args, "expectedStateVersion", out var version) ||
             _state.Snapshot is not { LastTrigger: FallbackTrigger.TemperatureInvalid, StateVersion: var currentVersion } ||
             version != currentVersion))
            return Reject(connection, request.Id, request.Op, RequestRejection.ControlStopped, disconnect: false, "recovery-changed");

        if (unlock == true ? !_manualEntry.CanUnlock : _state.Snapshot.ControlState == ControlState.Locked)
            return Reject(connection, request.Id, request.Op, RequestRejection.ControlStopped, disconnect: false, "fan-locked");

        if (!TryAudit(ProtocolOps.FanTakeover, resumeTemperature == true ? "temperature-resume" : unlock == true ? "unlock-attempt" : "attempt", ErrorCode.Ok, Args(("channel", requested))))
        {
            // fail-closed：连"谁请求接管"都记不下来，就不去改控制状态。
            return new DispatchOutcome(
                ProtocolResponse.Failure(
                    request.Id,
                    ProtocolErrors.Map(RequestRejection.AuditUnavailable),
                    _time.GetUtcNow()),
                Disconnect: false);
        }

        ManualEntryResult entry;
        if (_manual.ManualChannel is { } current)
        {
            entry = requested is null || requested == current
                ? ManualEntryResult.Entered(current)
                : ManualEntryResult.Rejected(ErrorCode.ControlUnavailable, "channel-mismatch");
        }
        else
        {
            entry = await _manualEntry.EnterAsync(requested, unlock == true, ct).ConfigureAwait(false);
        }

        if (!entry.Succeeded || entry.Channel is not { } channel)
        {
            TryAudit(
                ProtocolOps.FanTakeover,
                "failed:" + entry.Reason,
                entry.Code,
                Args(("channel", requested)));

            // S2：失败响应带 data.reason（固定词表）。真机 10 次接管 3 次 timeout 的现场
            // 只能回 "ControlUnavailable/timeout"，用户无从知道"还差哪一项"——把
            // DescribeMissingAdmission 的产出经词表过滤后回传，"温度无效/缺确认/未持租约"
            // 才能被 UI 逐项提示。词表谓词（ControlReasons.IsReportable）保证越界串
            // （异常消息、路径、channel-mismatch 之类非准入原因）永远不会出现在线路上；
            // Sanitize 再过一层 SanitizerContext（SDS §8），与审计同源。
            var reason = ControlReasons.IsReportable(entry.AdmissionReason ?? entry.Reason)
                ? Sanitize(entry.AdmissionReason ?? entry.Reason)
                : null;

            return reason is null
                ? new DispatchOutcome(
                    ProtocolResponse.Failure(request.Id, entry.Code, _time.GetUtcNow()),
                    Disconnect: false)
                : new DispatchOutcome(
                    ProtocolResponse.Failure(
                        request.Id,
                        entry.Code,
                        new TakeoverFailureDto(reason),
                        _time.GetUtcNow()),
                    Disconnect: false);
        }

        FanControlInfo info;
        try
        {
            // 只读探测：不持写锁、不改硬件，与 fan.probe 同一条路径。
            info = await _fan.ProbeAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            TryAudit(
                ProtocolOps.FanTakeover,
                "failed:probe:" + ex.GetType().Name,
                ErrorCode.DriverUnavailable,
                Args(("channel", channel)));

            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.DriverUnavailable, _time.GetUtcNow()),
                Disconnect: false);
        }

        var dto = FanTakeoverDto.ToDto(channel, info);

        // 后置审计失败时控制状态<b>已经</b>改了：响应必须同时表达"没记上"与"改到哪了"
        // （与 fan.set 的 A8 语义一致），因此带 data 回 ok=false。
        if (!TryAudit(
                ProtocolOps.FanTakeover,
                "ok",
                ErrorCode.Ok,
                Args(("channel", channel), ("mode", info.ControlMode), ("writable", info.IsWritable))))
        {
            return new DispatchOutcome(
                ProtocolResponse.Failure(
                    request.Id,
                    ProtocolErrors.Map(RequestRejection.AuditUnavailable),
                    dto,
                    _time.GetUtcNow()),
                Disconnect: false);
        }

        return new DispatchOutcome(
            ProtocolResponse.Success(request.Id, dto, _time.GetUtcNow()),
            Disconnect: false);
    }

    /// <summary>协议词表（<c>fan.preset.args.level</c>）→ 领域稳定键（<see cref="FanCurvePresets.Key"/>）。</summary>
    /// <remarks>
    /// 映射固定且 Ordinal：<c>silent→quiet</c>、<c>balanced→standard</c>、<c>performance→aggressive</c>。
    /// 两侧词表都不接受变体（大小写/空白），与 <see cref="ProtocolOps.TryGet"/> 的严格性一致。
    /// </remarks>
    private static readonly Dictionary<string, string> PresetLevelKeys = new(StringComparer.Ordinal)
    {
        ["silent"] = "quiet",
        ["balanced"] = "standard",
        ["performance"] = "aggressive",
    };

    /// <summary><c>fan.preset</c>：应用出厂风扇曲线预设（安静/平衡/性能），经既有 1 Hz 路径持续重写。</summary>
    /// <remarks>
    /// <para>
    /// <b>落地分两半</b>：首拍把当前关键温度代入预设曲线、经既有写队列立即下发一次
    /// （拿真实的 applied/readback，UI 当场有反馈）；随后把曲线装入
    /// <see cref="AOOSTAR.Application.Control.FanCurvePump"/> 的既有 1 Hz 节拍——实测固件会在
    /// 数秒内夺回单次写入，1 Hz 持续重写才是锁存稳定的来源，这不是重复劳动而是产品语义。
    /// </para>
    /// <para>
    /// <b>为什么需要租约 + 已 Manual</b>：预设的持续重写复用
    /// <see cref="IManualTargetSink.SetManualTargetAsync"/> 的全部门（状态/租约/会话/回退中），
    /// 而那条路径只在 Manual 且持租约时可用。前置条件在 op 入口显式检查（未 Manual 直接回
    /// <see cref="ControlReasons.NotManual"/>），否则 UI 会看到一条来自曲线泵内部闸门的
    /// 无法归因的静默失败。
    /// </para>
    /// <para>
    /// <b>首拍失败为什么不装入曲线</b>：写不进去还把 1 Hz 路径打开，等于宣称"已按预设控制"
    /// 而硬件上没人写字。此时如实回失败；温度无效（求不出首拍值）是例外——温度恢复后
    /// 1 Hz 路径会自动应用，响应里 <c>applied=null</c> 如实表达"没写"，不编造数值。
    /// </para>
    /// <para>
    /// <b>副作用与 A-9 闸</b>：装入曲线后 <c>CurveManualTargetGuard</c> 会拒绝手动 <c>fan.set</c>
    /// （DeviceBusy，"曲线已启用"）——预设与手动滑块互斥是既有裁决，UI 据此切换交互。
    /// 交还固件（<c>fan.default</c> / 回退）不换曲线：下次接管后预设继续生效。
    /// </para>
    /// </remarks>
    private async Task<DispatchOutcome> HandleFanPresetAsync(IpcConnection connection, ProtocolRequest request, CancellationToken ct)
    {
        // level 是协议词表，不是自由文本：未知词直接 Malformed，不让"PERFORMANCE"这类笔误
        // 变成静默的参数注入（与 op 名大小写敏感同一理由）。
        if (!ArgsReader.TryGetString(request.Args, "level", out var level) ||
            level is null ||
            !PresetLevelKeys.TryGetValue(level, out var presetKey))
        {
            return Reject(connection, request.Id, request.Op, RequestRejection.Malformed, disconnect: false, "fan.preset-args");
        }

        // 前置条件：已 Manual（UI 先 takeover）。写队列里的写与曲线泵的重写都过
        // SetManualTargetAsync 的状态门，这里提前拒绝只是把失败原因提前到用户能读懂的位置。
        if (_manual.ManualChannel is null)
        {
            TryAudit(ProtocolOps.FanPreset, "denied:not-manual", ErrorCode.ControlUnavailable, Args(("level", level)));
            return new DispatchOutcome(
                ProtocolResponse.Failure(
                    request.Id,
                    ErrorCode.ControlUnavailable,
                    new TakeoverFailureDto(Sanitize(ControlReasons.NotManual)),
                    _time.GetUtcNow()),
                Disconnect: false);
        }

        // fail-closed 第一段：审计不可用 → 什么都不发生。
        if (!TryAudit(ProtocolOps.FanPreset, "attempt", ErrorCode.Ok, Args(("level", level))))
        {
            return new DispatchOutcome(
                ProtocolResponse.Failure(
                    request.Id,
                    ProtocolErrors.Map(RequestRejection.AuditUnavailable),
                    _time.GetUtcNow()),
                Disconnect: false);
        }

        if (_manual.IsFallingBack)
        {
            var cleared = _writeQueue.Clear(FallbackClearReason);
            TryAudit(ProtocolOps.FanPreset, $"denied:falling-back:cleared={cleared}", ErrorCode.ControlUnavailable, null);
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.ControlUnavailable, _time.GetUtcNow()),
                Disconnect: false);
        }

        // 首拍：当前关键温度代入预设曲线；没有可信温度就不写（绝不编默认值，SDS §3.5）。
        var firstDuty = _presetApplier.EvaluateFirstDuty(presetKey);

        if (firstDuty is not { } duty)
        {
            TryAudit(ProtocolOps.FanPreset, "deferred:temperature-unavailable", ErrorCode.ControlUnavailable, null);
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.ControlUnavailable, _time.GetUtcNow()), Disconnect: false);
        }

        ManualTargetResult write;
        try
        {
            write = await _writeQueue
                .EnqueueAsync(token => _curveManual.SetManualTargetAsync(connection.SessionId, duty, token), ct)
                .ConfigureAwait(false);
        }
        catch (ControlWriteRejectedException ex)
        {
            var code = ProtocolErrors.Map(ex.Rejection);
            TryAudit(ProtocolOps.FanPreset, "denied:" + ex.Rejection, code, Args(("level", level)));
            return new DispatchOutcome(ProtocolResponse.Failure(request.Id, code, _time.GetUtcNow()), Disconnect: false);
        }

        var applied = write.AppliedPercent;
        var readback = write.ReadbackPercent;

        if (write.Code != ErrorCode.Ok)
        {
            TryAudit(
                ProtocolOps.FanPreset,
                "failed:first-write:" + write.Code,
                write.Code,
                Args(("level", level), ("applied", write.AppliedPercent)));
            return new DispatchOutcome(
                ProtocolResponse.Failure(
                    request.Id,
                    write.Code,
                    new FanPresetDto(level, write.AppliedPercent, write.ReadbackPercent),
                    _time.GetUtcNow()),
                Disconnect: false);
        }

        try
        {
            _presetApplier.Arm(presetKey);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：装配层缺陷（曲线构造失败等）不得穿透到协议层变成 500；
            // 曲线未装入 → 什么都没改变，回 Internal 让 UI 显示"应用失败"。
            TryAudit(ProtocolOps.FanPreset, "fault:arm:" + ex.GetType().Name, ErrorCode.Internal, Args(("level", level)));
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.Internal, _time.GetUtcNow()),
                Disconnect: false);
        }

        var dto = new FanPresetDto(level, applied, readback);

        // 后置审计失败时预设已经装入（first-write 也可能已经写进硬件）：A8 同款语义——
        // ok=false + data 表达"已生效"。
        if (!TryAudit(
                ProtocolOps.FanPreset,
                "ok",
                ErrorCode.Ok,
                Args(("level", level), ("applied", applied), ("readback", readback))))
        {
            return new DispatchOutcome(
                ProtocolResponse.Failure(
                    request.Id,
                    ProtocolErrors.Map(RequestRejection.AuditUnavailable),
                    dto,
                    _time.GetUtcNow()),
                Disconnect: false);
        }

        return new DispatchOutcome(
            ProtocolResponse.Success(request.Id, dto, _time.GetUtcNow()),
            Disconnect: false);
    }

    /// <summary><c>fan.curve</c>：应用<b>用户自定义</b>曲线，经既有 1 Hz 路径持续重写。</summary>
    /// <remarks>
    /// <para>
    /// <b>落地方式与 <c>fan.preset</c> 逐字一致</b>（首拍立即写 + 装入 1 Hz 泵）：实测固件会在数秒内
    /// 夺回单次写入，1 Hz 持续重写才是锁存稳定的来源。区别只有一处——曲线来自客户端，
    /// 因此校验必须在<b>任何写入之前</b>完成。
    /// </para>
    /// <para>
    /// <b>为什么校验失败回 <see cref="RequestRejection.Malformed"/> 而不是"夹到合法域再写"</b>：
    /// 用户曲线是<b>配置输入</b>，不是硬件写值。替用户悄悄改点集，会让界面上的曲线与硬件实际执行的
    /// 曲线不同（差异只体现在日志里），而这类差异恰恰是"风扇行为与设置不符"最难查的形态。
    /// 拒绝 + 固定词表原因让 UI 能把点拖回合法域（拖拽时的吸附是客户端的事，服务端只做终局裁决）。
    /// </para>
    /// <para>
    /// <b>为什么失败原因用词表而不是 <see cref="FanCurve.TryCreate"/> 的错误文本</b>：那套文本是
    /// 面向开发者的中文长句（含具体数值），改文案就变词，客户端无法稳定分支。词表见
    /// <see cref="CurveReasons"/>。
    /// </para>
    /// <para>
    /// <b>副作用与 A-9 闸</b>：装入曲线后 <c>CurveManualTargetGuard</c> 会拒绝手动 <c>fan.set</c>；
    /// 本 op 与三档预设互斥（后写者生效），这是既有裁决。
    /// </para>
    /// </remarks>
    private async Task<DispatchOutcome> HandleFanCurveAsync(IpcConnection connection, ProtocolRequest request, CancellationToken ct)
    {
        // ① 形状：points 必须是数组，元素必须是 {tempC,percent} 数字对象。
        // 这里只做"能不能读出来"，语义合法性（点数/finite/斜率…）一律交给 ② 的单一入口。
        if (!TryReadCurvePoints(request.Args, out var candidatePoints))
        {
            TryAudit(
                ProtocolOps.FanCurve,
                "rejected:malformed",
                ProtocolErrors.Map(RequestRejection.Malformed),
                null);

            return CurveMalformed(request, CurveReasons.Args);
        }

        // ② fail-closed 唯一入口：FanCurve.TryCreate（结构 + 机器限值 + 斜率）再叠加产品约束。
        // 用返回的 curve.Points 而不是原始点：往后每一步操作的都是"已被校验过的那一份"。
        if (!TryValidateCurve(candidatePoints, out var curve, out var invalidReason))
        {
            TryAudit(
                ProtocolOps.FanCurve,
                "denied:invalid-curve:" + invalidReason,
                ProtocolErrors.Map(RequestRejection.Malformed),
                Args(("count", candidatePoints.Count)));

            return CurveMalformed(request, invalidReason);
        }

        // ③ 前置：已 Manual（与 fan.preset 同一条理由——1 Hz 重写复用手动写路径）。
        if (_manual.ManualChannel is null)
        {
            TryAudit(ProtocolOps.FanCurve, "denied:not-manual", ErrorCode.ControlUnavailable, null);
            return new DispatchOutcome(
                ProtocolResponse.Failure(
                    request.Id,
                    ErrorCode.ControlUnavailable,
                    new TakeoverFailureDto(Sanitize(ControlReasons.NotManual)),
                    _time.GetUtcNow()),
                Disconnect: false);
        }

        // ④ fail-closed 第一段：审计不可用 → 什么都不发生（写还没开始）。
        if (!TryAudit(ProtocolOps.FanCurve, "attempt", ErrorCode.Ok, Args(("count", curve.Points.Count))))
        {
            return new DispatchOutcome(
                ProtocolResponse.Failure(
                    request.Id,
                    ProtocolErrors.Map(RequestRejection.AuditUnavailable),
                    _time.GetUtcNow()),
                Disconnect: false);
        }

        if (_manual.IsFallingBack)
        {
            var cleared = _writeQueue.Clear(FallbackClearReason);
            TryAudit(ProtocolOps.FanCurve, $"denied:falling-back:cleared={cleared}", ErrorCode.ControlUnavailable, null);
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.ControlUnavailable, _time.GetUtcNow()),
                Disconnect: false);
        }

        // ⑤ 首拍：当前关键温度代入用户曲线；没有可信温度就不写（绝不编默认值，SDS §3.5）。
        var firstDuty = _curveApplier.EvaluateFirstDuty(curve.Points);

        if (firstDuty is not { } duty)
        {
            TryAudit(ProtocolOps.FanCurve, "deferred:temperature-unavailable", ErrorCode.ControlUnavailable, null);
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.ControlUnavailable, _time.GetUtcNow()), Disconnect: false);
        }

        ManualTargetResult write;
        try
        {
            write = await _writeQueue
                .EnqueueAsync(token => _curveManual.SetManualTargetAsync(connection.SessionId, duty, token), ct)
                .ConfigureAwait(false);
        }
        catch (ControlWriteRejectedException ex)
        {
            var code = ProtocolErrors.Map(ex.Rejection);
            TryAudit(ProtocolOps.FanCurve, "denied:" + ex.Rejection, code, null);
            return new DispatchOutcome(ProtocolResponse.Failure(request.Id, code, _time.GetUtcNow()), Disconnect: false);
        }

        var applied = write.AppliedPercent;
        var readback = write.ReadbackPercent;

        if (write.Code != ErrorCode.Ok)
        {
            // 首拍写失败：不装入 1 Hz 路径，如实回失败——否则 UI 会显示"曲线已应用"而硬件无人在写。
            TryAudit(
                ProtocolOps.FanCurve,
                "failed:first-write:" + write.Code,
                write.Code,
                Args(("count", curve.Points.Count), ("applied", write.AppliedPercent)));

            return new DispatchOutcome(
                ProtocolResponse.Failure(
                    request.Id,
                    write.Code,
                    new FanCurveDto(write.AppliedPercent, write.ReadbackPercent),
                    _time.GetUtcNow()),
                Disconnect: false);
        }

        try
        {
            _curveApplier.Arm(curve.Points);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：装配层缺陷（曲线构造失败等）不得穿透成协议层 500；曲线未装入 →
            // 什么都没改变，回 Internal 让 UI 显示"应用失败"。
            TryAudit(ProtocolOps.FanCurve, "fault:arm:" + ex.GetType().Name, ErrorCode.Internal, null);
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.Internal, _time.GetUtcNow()),
                Disconnect: false);
        }

        var dto = new FanCurveDto(applied, readback);

        // ⑥ 后置审计失败时曲线已经装入（首拍也可能已写进硬件）：A8 同款语义——ok=false + data。
        if (!TryAudit(
                ProtocolOps.FanCurve,
                "ok",
                ErrorCode.Ok,
                Args(("count", curve.Points.Count), ("applied", applied), ("readback", readback))))
        {
            return new DispatchOutcome(
                ProtocolResponse.Failure(
                    request.Id,
                    ProtocolErrors.Map(RequestRejection.AuditUnavailable),
                    dto,
                    _time.GetUtcNow()),
                Disconnect: false);
        }

        return new DispatchOutcome(
            ProtocolResponse.Success(request.Id, dto, _time.GetUtcNow()),
            Disconnect: false);
    }

    /// <summary>
    /// 解析 <c>fan.curve.args.points</c>：只判"能不能读成点集"，不判语义合法性。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么数字读不出时塞 ±∞ 而不是直接判参数错</b>：JSON 里超出 double 表示范围的数字
    /// （如 <c>1e400</c>）在解析层与语法错误不可区分，但它要表达的事实是"非有限温度/占空比"，
    /// 属于语义校验（<see cref="FanCurve"/> 的 finite 规则）而不是形状错误。折成无穷大让
    /// <b>全部</b>语义拒绝只有一个出口，错误归因不会出现"同一类输入在两个地方报不同原因"。
    /// </para>
    /// <para>
    /// <b>为什么先按 64 个封顶</b>：这是分配守卫（防止一个百万元素的数组让服务端先分配再拒绝），
    /// 不是语义边界——语义边界 3–8 由 <see cref="FanCurve.TryCreate"/> 判，两处目的不同。
    /// </para>
    /// </remarks>
    private static bool TryReadCurvePoints(JsonElement? args, out IReadOnlyList<FanCurvePoint> points)
    {
        points = Array.Empty<FanCurvePoint>();

        if (args is not { ValueKind: JsonValueKind.Object } envelope ||
            !envelope.TryGetProperty("points", out var array) ||
            array.ValueKind != JsonValueKind.Array ||
            array.GetArrayLength() > MaxCurvePointsAccepted)
        {
            return false;
        }

        var parsed = new List<FanCurvePoint>(array.GetArrayLength());
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("tempC", out var tempElement) ||
                tempElement.ValueKind != JsonValueKind.Number ||
                !item.TryGetProperty("percent", out var percentElement) ||
                percentElement.ValueKind != JsonValueKind.Number)
            {
                return false;
            }

            parsed.Add(new FanCurvePoint(ReadNumberOrInfinity(tempElement), ReadNumberOrInfinity(percentElement)));
        }

        points = parsed;
        return true;
    }

    /// <summary>读一个数字；超出 double 范围时返回 +∞（交给 finite 校验，见 <see cref="TryReadCurvePoints"/>）。</summary>
    private static double ReadNumberOrInfinity(JsonElement element) =>
        element.TryGetDouble(out var value) && double.IsFinite(value) ? value : double.PositiveInfinity;

    /// <summary>
    /// 用户曲线的 fail-closed 校验：<see cref="FanCurve.TryCreate"/>（结构 + 机器限值 + 斜率）
    /// 再叠加三条<b>产品</b>约束（首点 ≤30 ℃、末点 100 ℃=100 %、占空比单调不减 + 15 % 地板）。
    /// </summary>
    /// <param name="points">原始点集（可能非法）。</param>
    /// <param name="curve">通过校验的曲线；失败时为 <c>null</c>。</param>
    /// <param name="reason">失败原因（<see cref="CurveReasons"/> 词表；成功时为空串）。</param>
    private static bool TryValidateCurve(
        IReadOnlyList<FanCurvePoint> points,
        [NotNullWhen(true)] out FanCurve? curve,
        out string reason)
    {
        reason = string.Empty;

        // 唯一可信入口：点数/finite/温度严格递增/占空比 0–100/机器限值/斜率全在这里判。
        // 失败时<b>不</b>在这里决定原因串的合法性——NameCurveFailure 只负责命名，不负责裁决。
        var created = FanCurve.TryCreate(
            FanCurvePresets.ProductionLimits,
            FanCurvePresets.MaxSlopePerDegree,
            points,
            out var candidate,
            out _)
            ? candidate
            : null;

        if (created is null)
        {
            reason = NameCurveFailure(points);
            curve = null;
            return false;
        }

        curve = created;

        // 以下三条 TryCreate 不含：它们不是设备事实，而是本产品的曲线口径。
        // ① 首点 ≤30 ℃：低负载段必须有可用的最低档（否则 30–X ℃ 之间无档可落）。
        if (curve.Points[0].TempC > MaxFirstPointTempC)
        {
            reason = CurveReasons.FirstTemp;
        }
        // ② 末点 100 ℃ = 100 %：SDS §7.4 散热保护条款（≥100 ℃ 必须满速）。
        else if (curve.Points[^1].TempC != FanCurveLimitTempC || curve.Points[^1].DutyPercent != 100.0)
        {
            reason = CurveReasons.LastPoint;
        }
        // ③ 15 % 地板 + 单调不减：地板是实测转速地板上沿（SDS #106）；单调不减保证
        // "更热 ≥ 更冷"这一定性事实，否则曲线会出现局部倒挂。
        else
        {
            for (var i = 1; i < curve.Points.Count; i++)
            {
                if (curve.Points[i].DutyPercent < FanCurvePresets.MinStartupPercent)
                {
                    reason = CurveReasons.DutyFloor;
                    break;
                }

                if (curve.Points[i].DutyPercent < curve.Points[i - 1].DutyPercent)
                {
                    reason = CurveReasons.DutyDecreasing;
                    break;
                }
            }

            if (reason.Length == 0 && curve.Points[0].DutyPercent < FanCurvePresets.MinStartupPercent)
            {
                reason = CurveReasons.DutyFloor;
            }
        }

        if (reason.Length != 0)
        {
            curve = null;
            return false;
        }

        return true;
    }

    /// <summary>
    /// 给一次失败的校验<b>命名</b>（不含裁决：调用它之前已经判定失败）。
    /// </summary>
    /// <remarks>
    /// 顺序即优先级，与 <see cref="TryValidateCurve"/> 的判据顺序一一对应：客户端拿到的一定是
    /// "最先被否决的那条规则"，同一份点集重复提交得到同一个词（可复现，便于测试与排障）。
    /// 识别不出具体规则时回 <see cref="CurveReasons.PointCount"/> 之外的兜底值——
    /// 这里必须回一个<b>词表内</b>的串，否则客户端会拿到无法映射的空白原因。
    /// </remarks>
    private static string NameCurveFailure(IReadOnlyList<FanCurvePoint> points)
    {
        if (points.Count < FanCurve.MinPoints || points.Count > FanCurve.MaxPoints)
        {
            return CurveReasons.PointCount;
        }

        foreach (var point in points)
        {
            if (!double.IsFinite(point.TempC) || !double.IsFinite(point.DutyPercent))
            {
                return CurveReasons.NotFinite;
            }
        }

        for (var i = 1; i < points.Count; i++)
        {
            if (!(points[i].TempC > points[i - 1].TempC))
            {
                return CurveReasons.TempOrder;
            }
        }

        for (var i = 0; i < points.Count; i++)
        {
            if (points[i].DutyPercent < FanCurvePresets.ProductionLimits.MinPercent ||
                points[i].DutyPercent > FanCurvePresets.ProductionLimits.MaxPercent)
            {
                return CurveReasons.DutyRange;
            }

            if (points[i].DutyPercent < FanCurvePresets.MinStartupPercent)
            {
                return CurveReasons.DutyFloor;
            }

            if (i > 0 && points[i].DutyPercent < points[i - 1].DutyPercent)
            {
                return CurveReasons.DutyDecreasing;
            }

            if (i > 0)
            {
                var slope = Math.Abs(points[i].DutyPercent - points[i - 1].DutyPercent) /
                            (points[i].TempC - points[i - 1].TempC);
                if (slope > FanCurvePresets.MaxSlopePerDegree)
                {
                    return CurveReasons.Slope;
                }
            }
        }

        if (points[0].TempC > MaxFirstPointTempC)
        {
            return CurveReasons.FirstTemp;
        }

        if (points[^1].TempC != FanCurveLimitTempC || points[^1].DutyPercent != 100.0)
        {
            return CurveReasons.LastPoint;
        }

        // 所有已知规则都过了却仍被 TryCreate 否决：说明判据集合有缺口。回参数形状词而不是
        // 编一个新词——客户端的处置（提示"曲线无效，请重试"）与形状错误相同。
        return CurveReasons.Args;
    }

    /// <summary>曲线校验失败的统一出口：Malformed + 固定词表 <c>data.reason</c>（永不携带异常文本）。</summary>
    private DispatchOutcome CurveMalformed(ProtocolRequest request, string reason) =>
        new(
            ProtocolResponse.Failure(
                request.Id,
                ProtocolErrors.Map(RequestRejection.Malformed),
                new FanCurveRejectionDto(reason),
                _time.GetUtcNow()),
            Disconnect: false);

    /// <summary><c>power.read</c>：读当前功耗限制（<b>只读</b>，SDS v1.2.9 #108）。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么读不经四道门 / 写锁 / <see cref="AOOSTAR.Application.Power.PowerLimitService"/></b>：
    /// 四道门与 <c>Access_PCI</c> 约束的是<b>写冲突</b>（厂商工具正在写时连读基线都不可信）。
    /// 只读采样不改变硬件状态，也不会与写事务交错出"写了一半"的窗口；把它塞进写闸门只会得到
    /// 两个坏结果：UI 必须先申请租约才能看一眼档位，且每次轮询都要走一遍锁 + AC + 基线。
    /// </para>
    /// <para>
    /// <b>为什么不写审计</b>：<c>power.read</c> 是 1 Hz 采样，写审计会让审计链变成采样日志，
    /// 而 SDS §8 的审计是"改动现场"的证据（事务性），不是遥测。读不是事务，也就没有 attempt。
    /// 读失败也不审计：UI 已经按"读不到"显示 <c>--</c> 并保留上一拍，留痕价值低于噪声。
    /// </para>
    /// <para>
    /// <b>为什么读失败不回 0</b>：适配器的空值语义是"这个分量读不到"，折成 0 会让 UI 显示
    /// <c>0.0 W</c>——一个不存在的功耗上限，比"--"更容易被当真。因此异常直接回失败响应，
    /// 数据一个字段都不带。
    /// </para>
    /// <para>
    /// <b>本 op 当前没有读侧限流</b>（返工 P1-4）：生产消费者（UI 的签名客户端）尚未交付，
    /// 限流规则无法在真实节奏下验证，做了也只能靠单测自说自话。本轮只登记不做，随
    /// <c>UI-CLIENT</c> 批次实现。当前暴露面由连接层兜底：每条请求都要过
    /// <c>seq</c> 严格递增与已认证会话，1 Hz 也是 UI 自己的节拍，不是客户端可任意放大的速率。
    /// </para>
    /// </remarks>
    private async Task<DispatchOutcome> HandlePowerReadAsync(IpcConnection connection, ProtocolRequest request, CancellationToken ct)
    {
        PowerLimitSnapshot snapshot;
        try
        {
            // 直连只读端口：这一步是整条链上唯一接触设备的地方，且它不持写锁、不改硬件。
            snapshot = await _powerRead.Provider.ReadAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：适配器契约是"运行期失败用 ErrorCode 表达、不抛异常"，走到这里说明
            // 装配或适配器有缺陷；对客户端只能说"这次读失败"，绝不能用 0 或空快照假装成功。
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.Internal, _time.GetUtcNow()),
                Disconnect: false);
        }

        var dto = PowerReadDto.ToDto(
            snapshot,
            _powerRead.ChannelKind,
            _powerRead.IsSealed(),
            _powerRead.AutoApplyOnBoot?.Invoke());
        if (_power is PowerLimitService current)
            dto = dto with { PresetTable = current.Defaults.PresetTable };
        var state = _state.Snapshot;
        if (!dto.IsSealed && state.PowerCondition(_manual.IsFallingBack, _manualEntry.CanUnlock) == PowerWriteCondition.ReductionOnly &&
            _power is PowerLimitService limits)
            dto = dto with { Reduction = PowerReduction.Options(limits.Defaults, snapshot) };
        return new DispatchOutcome(
            ProtocolResponse.Success(request.Id, dto, _time.GetUtcNow()),
            Disconnect: false);
    }

    /// <summary><c>power.probe</c>：探测本机真实可写功率区间（<b>只读</b>，B3a-1）。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么单独一个 op 而不是并进 <c>power.read</c></b>：<c>power.read</c> 是 1 Hz 采样通道，
    /// 而端口契约明确 <see cref="IPowerLimitProvider.ProbeAsync"/> <b>不得缓存</b>——通道可用性会随
    /// BIOS / 驱动 / 安全启动变化，必须每次真探。每秒探一次既违背契约，也会把写门评估 + 快照读
    /// 拖进采样节拍；UI 只需要在进页 / 连接建立 / 应用后各一次。
    /// </para>
    /// <para>
    /// <b>为什么直调 <see cref="PowerReadBinding.Provider"/> 而不经写入口</b>：与 <c>power.read</c>
    /// 同一条理由——写入口是四道门 + 约 61 s 量级的事务链；探针只读，把它塞进写链会让
    /// "看一眼区间"变成一次写事务。契约表里本 op 也刻意 <c>RequiresLease=false</c>。
    /// </para>
    /// <para>
    /// <b>为什么不写审计</b>：同 <c>power.read</c>——探针不改变现场，不进审计链（SDS §8 的审计是
    /// "改动现场"的证据）。探测失败也不审计：适配器自身的失败已留痕，这里再记只会变成采样日志。
    /// </para>
    /// <para>
    /// <b>失败为什么是 <see cref="ErrorCode.Internal"/> 而不是"不可写"</b>：探针抛异常是运行期故障
    /// （装配或适配器缺陷），与"本机就是不支持写"是两件事。把异常折成 <c>IsWritable=false</c> 会让 UI
    /// 显示"本机暂不支持功率区间"，于是没人会去查那条真实故障。
    /// </para>
    /// </remarks>
    private async Task<DispatchOutcome> HandlePowerProbeAsync(IpcConnection connection, ProtocolRequest request, CancellationToken ct)
    {
        PowerLimitInfo info;
        try
        {
            // 与 power.read 走同一个只读绑定：探针同样不持写锁、不改硬件。
            info = await _powerRead.Provider.ProbeAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 适配器契约是"运行期失败用 ErrorCode 表达、不抛异常"，走到这里说明装配或适配器有缺陷；
            // 对客户端只能说"这次探测失败"，绝不能回一个 IsWritable=false 假装探过。
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.Internal, _time.GetUtcNow()),
                Disconnect: false);
        }

        // "不可写 ⇒ 区间为 null"的裁定在 DTO 的唯一构造点做（ToDto），分派器不再重复一遍。
        return new DispatchOutcome(
            ProtocolResponse.Success(request.Id, PowerProbeDto.ToDto(info), _time.GetUtcNow()),
            Disconnect: false);
    }

    /// <summary><c>smart.detail</c>：读一块盘的内置 CrystalDiskInfo 明细（<b>只读</b>，SDS §3.1 / §3.2）。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么审计在端口里而不是这里</b>：本 op 的审计要带"耗时 / exe 版本 / SN 是否命中"，
    /// 这三个值只有执行体自己知道。分派器再写一遍 attempt/结果只会得到两条粒度不同的记录，
    /// 而"哪条才是这次请求"在事后无法判定。因此这里<b>刻意不写审计</b>——
    /// 这是本仓唯一一条"不在此处留痕"的 op，理由写在端口实现（<c>CrystalDiskInfoRunner</c>）里。
    /// </para>
    /// <para>
    /// <b>参数形态</b>：<c>serial</c>（首选）/ <c>model</c>（次选），至少给一个。两个都不给按
    /// <see cref="RequestRejection.Malformed"/> 拒绝，<b>不猜"第 1 块盘"</b>——SDS §3.2 只允许
    /// "单盘且 Model 匹配"时取第 1 块，客户端什么都不说时没有任何依据可以选盘。
    /// </para>
    /// <para>
    /// <b>长度上限</b>：SN 实际 ≤ 32 字符、Model ≤ 80 字符。放宽到 128/256 是为了容忍
    /// 厂商在 SN 里塞批次号/校验位；不设上限则一条 256 KB 的 args 会被原样带进审计与诊断链。
    /// </para>
    /// </remarks>
    private async Task<DispatchOutcome> HandleSmartDetailAsync(IpcConnection connection, ProtocolRequest request, CancellationToken ct)
    {
        if (!ArgsReader.TryGetOptionalString(request.Args, "serial", out var serial) ||
            !ArgsReader.TryGetOptionalString(request.Args, "model", out var model))
        {
            return Reject(connection, request.Id, request.Op, RequestRejection.Malformed, disconnect: false, "smart-args");
        }

        if (string.IsNullOrWhiteSpace(serial) && string.IsNullOrWhiteSpace(model))
        {
            return Reject(connection, request.Id, request.Op, RequestRejection.Malformed, disconnect: false, "smart-args-identity-missing");
        }

        if (serial is { Length: > 128 } || model is { Length: > 256 })
        {
            return Reject(connection, request.Id, request.Op, RequestRejection.Malformed, disconnect: false, "smart-args-too-long");
        }

        SmartDetailResult result;
        try
        {
            result = await _smartDetail.ReadAsync(serial, model, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 端口契约是"失败用结论表达、不抛"。真抛了说明装配或实现缺陷：
            // 对客户端只能说"这次读取失败"，绝不能用一份空明细假装成功（那会让 UI 把
            // 通电时间/健康度显示成 0，比"不可用"危险得多）。
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.Internal, _time.GetUtcNow()),
                Disconnect: false);
        }

        if (result.Code != ErrorCode.Ok || result.Data is null)
        {
            // 失败码原样上抛（CdiMissing / CdiTimeout / CdiParseEmpty / CdiNoMatch / DeviceBusy）：
            // UI 对它们的处置各不相同（重试 / 等下次 / 重装），折成 Internal 会让五种情况共用一句话。
            var code = result.Code == ErrorCode.Ok ? ErrorCode.Internal : result.Code;
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, code, _time.GetUtcNow()),
                Disconnect: false);
        }

        return new DispatchOutcome(
            ProtocolResponse.Success(request.Id, result.Data, _time.GetUtcNow()),
            Disconnect: false);
    }

    /// <summary>
    /// 在硬件入口前原子取得功耗事务所有权并豁免租约过期。
    /// </summary>
    /// <param name="op">正在分派的写 op（失败留痕时进审计）。</param>
    /// <remarks>
    /// <para>
    /// 写闸与硬件入口之间可能存在抢占/到期竞态，而底层功耗门不校验租约。因此这里必须重新验证
    /// 连接与服务端凭证；失败时零硬件写入并返回 <see cref="ErrorCode.LeaseNotHeld"/>。
    /// </para>
    /// <para>
    /// <b>为什么需要事务所有权</b>：power 事务可长达约 61 s（厂商锁 + SMU 事务 + 三次读回），
    /// 而租约 TTL 只有 15 s。事务开始后同时豁免过期并锁定 owner，其它连接不能续租、释放、延长或接管。
    /// </para>
    /// <para>
    /// <b>为什么失败必须拒绝</b>：底层功耗门不校验租约，扩展/所有权验证失败时继续调用会造成无主写入。
    /// </para>
    /// <para>
    /// 旧 <see cref="ILeaseService"/> 测试替身没有硬件事务能力，保留原兼容路径；生产 <see cref="LeaseService"/>
    /// 使用严格事务。owner 在事务中断连时释放当前租约，但接管仍被阻塞到硬件调用结束。
    /// </para>
    /// </remarks>
    private bool TryBeginHardwareTransaction(
        IpcConnection connection,
        string op,
        out LeaseToken? transactionToken)
    {
        transactionToken = null;
        if (_extendableLeases is not { } leases)
        {
            return true;
        }

        if (connection.LeaseToken is not { } token ||
            !leases.TryBeginHardwareTransaction(connection.Id, token, HardwareTransactionLeaseCeiling))
        {
            TryAudit(op, "lease-transaction-denied", ErrorCode.LeaseNotHeld, null);
            return false;
        }

        transactionToken = token;
        return true;
    }

    /// <summary>只在成功取得事务所有权后解锁；陈旧凭证不能结束另一连接的事务。</summary>
    private void CompleteHardwareTransaction(IpcConnection connection, LeaseToken transactionToken)
    {
        _extendableLeases?.CompleteHardwareTransaction(connection.Id, transactionToken);
    }

    private DispatchOutcome HardwareTransactionRejected(ProtocolRequest request) =>
        new(
            ProtocolResponse.Failure(request.Id, ErrorCode.LeaseNotHeld, _time.GetUtcNow()),
            Disconnect: false);

    private async Task<DispatchOutcome> HandlePowerApplyAsync(IpcConnection connection, ProtocolRequest request, CancellationToken ct)
    {
        if (!ArgsReader.TryGetOptionalDouble(request.Args, "stapmW", out var stapm) ||
            !ArgsReader.TryGetOptionalDouble(request.Args, "pptFastW", out var pptFast) ||
            !ArgsReader.TryGetOptionalDouble(request.Args, "pptSlowW", out var pptSlow) ||
            !ArgsReader.TryGetOptionalBoolean(request.Args, "reductionOnly", out var reductionOnly) ||
            !ArgsReader.TryGetOptionalBoolean(request.Args, "userConfirmed", out var userConfirmed) ||
            !ArgsReader.TryGetInt64(request.Args, "expectedStateVersion", out var expectedVersion))
        {
            return Reject(connection, request.Id, request.Op, RequestRejection.Malformed, disconnect: false, "power.apply-args");
        }

        if (!CheckExpectedVersion(expectedVersion, out var versionRejection))
        {
            return Reject(connection, request.Id, request.Op, versionRejection, disconnect: false, "power.apply-version");
        }

        // #96 唯一闸：capability 不是 Supported → 零写入、零设备 IO。
        // 必须在 attempt 审计之前判：被能力闸拒绝的请求没有"尝试写硬件"这回事。
        if (!IsPowerCapabilitySupported())
        {
            TryAudit(ProtocolOps.PowerApply, "denied:capability-unsupported", ErrorCode.NotSupported, null);
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.NotSupported, _time.GetUtcNow()),
                Disconnect: false);
        }

        if (!TryAudit(ProtocolOps.PowerApply, reductionOnly == true ? "reduction-attempt" : "attempt", ErrorCode.Ok, Args(("stapmW", stapm), ("pptFastW", pptFast), ("pptSlowW", pptSlow), ("userConfirmed", userConfirmed))))
        {
            return new DispatchOutcome(
                ProtocolResponse.Failure(
                    request.Id,
                    ProtocolErrors.Map(RequestRejection.AuditUnavailable),
                    _time.GetUtcNow()),
                Disconnect: false);
        }

        if (!TryBeginHardwareTransaction(connection, ProtocolOps.PowerApply, out var transactionToken))
        {
            return HardwareTransactionRejected(request);
        }

        ApplyOutcome outcome;
        try
        {
            // #105：必须经 PowerLimitService（四道门 + 双闸 + 审计），不得直连 provider。
            // 不走写队列：这次调用可能持续约 61 s（三次读回），排进深度 8 的队列会把
            // 后续所有 fan.set 一起堵住。不可并发由 service/provider 内部单飞保证（SDS §4.3）。
            outcome = await _power.ApplyAsync(
                new PowerLimitTarget(stapm, pptFast, pptSlow),
                userConfirmed ?? false, persistPreference: reductionOnly != true,
                reductionOnly == true ? PowerVerifyProfile.ReductionOnly : PowerVerifyProfile.Interactive, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            TryAudit(ProtocolOps.PowerApply, "fault:" + ex.GetType().Name, ErrorCode.Internal, null);
            return new DispatchOutcome(ProtocolResponse.Failure(request.Id, ErrorCode.Internal, _time.GetUtcNow()), Disconnect: false);
        }
        finally
        {
            if (transactionToken is { } token)
            {
                CompleteHardwareTransaction(connection, token);
            }
        }

        var dto = outcome.Result is { } applied ? PowerApplyDto.ToDto(applied) : null;
        var auditResult = outcome.Code == ErrorCode.Ok
            ? outcome.Result?.VerificationId is { } verification ? $"submitted;readback=pending;id={verification:N}" : "ok"
            : "failed:" + outcome.Code + ":" + (outcome.Reason ?? "apply-rejected");

        if (!TryAudit(ProtocolOps.PowerApply, auditResult, outcome.Code, null))
        {
            // 后置审计失败时写入可能已经落地：把 dto 一并带回，客户端才能看到 effective=true
            // （与 fan.default 的后置审计语义一致；丢掉了会让 UI 把"写了但没记上"显示成"没写"）。
            return new DispatchOutcome(
                dto is null
                    ? ProtocolResponse.Failure(
                        request.Id,
                        ProtocolErrors.Map(RequestRejection.AuditUnavailable),
                        _time.GetUtcNow())
                    : ProtocolResponse.Failure(
                        request.Id,
                        ProtocolErrors.Map(RequestRejection.AuditUnavailable),
                        dto,
                        _time.GetUtcNow()),
                Disconnect: false);
        }

        ProtocolResponse response;
        if (outcome.Code == ErrorCode.Ok && dto is not null)
        {
            response = ProtocolResponse.Success(request.Id, dto, _time.GetUtcNow());
        }
        else if (outcome.Reason is { } rejectionReason)
        {
            // 门禁拒绝（confirmation-required / temperature-gate* 等）：reason 必须上线，
            // 与 power.preset 同一条 M10-3 P0-1 契约——否则 UI 分不清"该弹确认框"与"温度提示"。
            // dto 为 null（门禁拒绝不产生硬件结果），data 只带词表原因，不新增 ErrorCode。
            response = ProtocolResponse.Failure(
                request.Id,
                outcome.Code,
                new PowerPresetRejectionDto(Sanitize(rejectionReason)),
                _time.GetUtcNow());
        }
        else if (dto is not null)
        {
            response = ProtocolResponse.Failure(request.Id, outcome.Code, dto, _time.GetUtcNow());
        }
        else
        {
            response = ProtocolResponse.Failure(request.Id, outcome.Code, _time.GetUtcNow());
        }

        return new DispatchOutcome(response, Disconnect: false);
    }

    /// <summary><c>power.preset</c>：应用功耗档位 / 改开机自动恢复偏好。</summary>
    /// <remarks>
    /// <para>
    /// <b>处理顺序与 <c>power.apply</c> 逐层对齐</b>（每层拒绝都不产生设备 IO）：
    /// 参数 → <c>expectedStateVersion</c> → capability → attempt 审计 → Service（双闸）→ done 审计。
    /// 参数组合（<c>preset</c> 与 <c>autoApplyOnBoot</c> 至少一个）与档位名的合法性
    /// 分属两层：组合缺失是<b>线路错误</b>（Malformed），名字未知是<b>业务结论</b>（Service 回
    /// <c>unknown-preset</c>），两者不能混成同一个码。
    /// </para>
    /// <para>
    /// <b>op 级写闸不在这里判</b>：租约/凭证/安全模式由契约表在分派入口统一驱动
    /// （<see cref="ProtocolOps.PowerPreset"/> 已登记为写类），handler 只做参数之后的业务判定。
    /// </para>
    /// </remarks>
    private async Task<DispatchOutcome> HandlePowerPresetAsync(IpcConnection connection, ProtocolRequest request, CancellationToken ct)
    {
        if (!ArgsReader.TryGetOptionalString(request.Args, "preset", out var presetName) ||
            !ArgsReader.TryGetOptionalBoolean(request.Args, "userConfirmed", out var userConfirmed) ||
            !ArgsReader.TryGetOptionalBoolean(request.Args, "autoApplyOnBoot", out var autoApplyOnBoot) ||
            !ArgsReader.TryGetOptionalBoolean(request.Args, "reductionOnly", out var reductionOnly) ||
            (reductionOnly == true && (presetName is null || autoApplyOnBoot.HasValue)) ||
            !ArgsReader.TryGetInt64(request.Args, "expectedStateVersion", out var expectedVersion))
        {
            return Reject(connection, request.Id, request.Op, RequestRejection.Malformed, disconnect: false, "power.preset-args");
        }

        // 参数组合规则（§8.9）：两个都不给 = 什么都没请求，按线路错误拒绝。
        if (presetName is null && autoApplyOnBoot is null)
        {
            return Reject(connection, request.Id, request.Op, RequestRejection.Malformed, disconnect: false, "power.preset-empty");
        }

        if (!CheckExpectedVersion(expectedVersion, out var versionRejection))
        {
            return Reject(connection, request.Id, request.Op, versionRejection, disconnect: false, "power.preset-version");
        }

        // 档位合法性先于 capability（SDS §8.9 处理顺序 ③→④）：未知档名是"参数不合法"，
        // 不需要问"平台支不支持"；先查 capability 会让未知档名先落一次 attempt 审计。
        // 这里只做"形"校验（名字是否认识），语义映射仍在 Service（单一真相）。
        var normalizedPreset = presetName?.ToLowerInvariant();
        if (normalizedPreset is { } kindName
            && kindName is not ("quiet" or "balanced" or "performance"))
        {
            return Reject(connection, request.Id, request.Op, RequestRejection.Malformed, disconnect: false, "power.preset-kind");
        }

        // 与 power.apply 同一 capability 闸：被能力闸拒绝的请求没有"尝试写硬件"这回事，
        // 也不留 attempt（否则审计链会记录一次从未发生的尝试）。
        if (!IsPowerCapabilitySupported())
        {
            TryAudit(ProtocolOps.PowerPreset, "denied:capability-unsupported", ErrorCode.NotSupported, null);
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.NotSupported, _time.GetUtcNow()),
                Disconnect: false);
        }

        // 审计只写固定串：attempt 行不得拼客户端原始串（`preset="x;confirmed=true"` 可伪造审计字段）。
        // 规范名在上面已校验并归一化；settings-only 是我们自己生成的固定值。
        var kind = normalizedPreset is null ? "settings-only" : (reductionOnly == true ? "reduction-" : "") + normalizedPreset;
        if (!TryAudit(
                ProtocolOps.PowerPreset,
                "attempt:" + kind + ";confirmed=" + (userConfirmed ?? false),
                ErrorCode.Ok,
                Args(("preset", presetName), ("userConfirmed", userConfirmed), ("autoApplyOnBoot", autoApplyOnBoot))))
        {
            return new DispatchOutcome(
                ProtocolResponse.Failure(
                    request.Id,
                    ProtocolErrors.Map(RequestRejection.AuditUnavailable),
                    _time.GetUtcNow()),
                Disconnect: false);
        }

        LeaseToken? transactionToken = null;
        if (normalizedPreset is not null &&
            !TryBeginHardwareTransaction(connection, ProtocolOps.PowerPreset, out transactionToken))
        {
            return HardwareTransactionRejected(request);
        }

        ApplyOutcome outcome;
        try
        {
            // 档位名 → 三元组的映射在服务端（单一真相）；settings-only 路径在门内只写偏好文件。
            outcome = await _power.ApplyAsync(normalizedPreset, userConfirmed ?? false, autoApplyOnBoot,
                persistPreference: reductionOnly != true,
                reductionOnly == true ? PowerVerifyProfile.ReductionOnly : PowerVerifyProfile.Interactive, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            TryAudit(ProtocolOps.PowerPreset, "fault:" + ex.GetType().Name, ErrorCode.Internal, null);
            return new DispatchOutcome(ProtocolResponse.Failure(request.Id, ErrorCode.Internal, _time.GetUtcNow()), Disconnect: false);
        }
        finally
        {
            if (transactionToken is { } token)
            {
                CompleteHardwareTransaction(connection, token);
            }
        }

        var dto = outcome.Result is { } applied ? PowerApplyDto.ToDto(applied) : null;

        // 结果审计（§8.9）：写入路径带读回；settings-only 成功没有读回可带；
        // 门禁拒绝以 denied:<reason> 表达（reason 是稳定契约，与 ApplyOutcome.Reason 同源）。
        string auditResult;
        if (outcome.Result?.VerificationId is { } verification)
        {
            auditResult = $"submitted;readback=pending;id={verification:N}";
        }
        else if (outcome.Result is { } result)
        {
            auditResult = "done:" + outcome.Code + ";readback=" + (result.Readback1s is { } readback
                ? readback.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)
                : "unavailable");
        }
        else if (outcome.Code == ErrorCode.Ok)
        {
            auditResult = "done:" + outcome.Code;
        }
        else
        {
            auditResult = "denied:" + (outcome.Reason ?? "apply-rejected");
        }

        if (!TryAudit(ProtocolOps.PowerPreset, auditResult, outcome.Code, null))
        {
            // 后置审计失败时写入可能已经落地：把 dto 一并带回（与 power.apply 的语义一致）。
            return new DispatchOutcome(
                dto is null
                    ? ProtocolResponse.Failure(request.Id, ProtocolErrors.Map(RequestRejection.AuditUnavailable), _time.GetUtcNow())
                    : ProtocolResponse.Failure(request.Id, ProtocolErrors.Map(RequestRejection.AuditUnavailable), dto, _time.GetUtcNow()),
                Disconnect: false);
        }

        ProtocolResponse response;
        if (outcome.Code == ErrorCode.Ok)
        {
            // settings-only 成功（dto 为 null）也是 Ok：偏好已更新，只是没有任何硬件读回可带。
            // 成功响应一律不带 data：reason 是失败路径的契约，成功的报文里没有"原因"可言
            // （让成功也带 reason 会让客户端不得不解释一个空原因）。
            response = dto is null
                ? ProtocolResponse.Success(request.Id, null, _time.GetUtcNow())
                : ProtocolResponse.Success(request.Id, dto, _time.GetUtcNow());
        }
        else if (dto is not null)
        {
            response = ProtocolResponse.Failure(request.Id, outcome.Code, dto, _time.GetUtcNow());
        }
        else if (outcome.Reason is { } rejectionReason)
        {
            // §8.8 门禁拒绝（confirmation-required / temperature-gate* 等）：reason 必须上线
            // （M10-3 计划审核 P0-1，仿 fan.takeover 的 data.reason 先例），否则 UI 分不清
            // "该弹确认框"与"温度提示"。data 只带词表原因本身，denied: 审计前缀不进 data。
            response = ProtocolResponse.Failure(
                request.Id,
                outcome.Code,
                new PowerPresetRejectionDto(Sanitize(rejectionReason)),
                _time.GetUtcNow());
        }
        else
        {
            response = ProtocolResponse.Failure(request.Id, outcome.Code, _time.GetUtcNow());
        }

        return new DispatchOutcome(response, Disconnect: false);
    }

    /// <summary>
    /// <c>FR-05.power.limit</c> 是否为 <see cref="CapabilityState.Supported"/>。
    /// 缺失条目 = 未实测 = 不支持（fail-closed）。
    /// </summary>
    private bool IsPowerCapabilitySupported()
    {
        foreach (var entry in _facts.Capabilities)
        {
            if (string.Equals(entry.FeatureId, CapabilityFeatureIds.PowerFeatureId, StringComparison.Ordinal))
            {
                return entry.State == CapabilityState.Supported;
            }
        }

        return false;
    }

    /// <summary>
    /// 写闸门：租约 → <b>凭证</b> → 安全模式。返回 <c>false</c> 时 <paramref name="rejection"/>
    /// 说明原因（由 <see cref="ProtocolErrors.Map"/> 统一映射成错误码，B2：单一来源）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>两道租约判据，缺一不可</b>：
    /// </para>
    /// <list type="number">
    /// <item><c>lease.holderSessionId == connection.sessionId</c> —— 挡住"别的会话"。
    /// 但<b>同一个会话可以有两条连接</b>（用户开了两个窗口），会话号相同，这一条会放行。</item>
    /// <item><b>连接持有的凭证 == 服务端当前登记的凭证</b>（M4-B 修订 A5）—— 挡住"同会话的
    /// 第二条连接"。控制权属于<b>申请到租约的那条连接</b>，不是那个会话里的所有连接：
    /// 否则用户在第二个窗口里随便点一下就能写硬件，而第一个窗口的 UI 仍显示"我在控制"。
    /// 比较的是<b>摘要</b>（见 <see cref="ILeaseCredentialSource"/>），凭证本体不出临界区。</item>
    /// </list>
    /// <para>
    /// <b>为什么安全模式也在这里判</b>：崩溃熔断后的服务是"只读安全模式"。
    /// 那个状态下硬件可能正处于未知状态，任何写都必须拒绝——包括"用户手动想设一个值"。
    /// </para>
    /// <para>
    /// <b>为什么由契约表驱动</b>（B3）：这个闸门对"哪些 op"生效由
    /// <see cref="OpContract.RequiresLease"/> ∧ <see cref="OpContract.WritesHardware"/> 决定，
    /// 而不是三个 handler 里各写一句。表写错会被"契约表与 SDS 逐条一致"的用例挡住；
    /// 散在 handler 里漏写一次则只有安全评审能发现。
    /// </para>
    /// </remarks>
    private bool TryCheckWriteGate(IpcConnection connection, out RequestRejection rejection)
    {
        var snapshot = _state.ProjectFor(connection.SessionId);

        if (snapshot.Lease is not { } lease || lease.HolderSessionId != connection.SessionId)
        {
            rejection = RequestRejection.LeaseRequired;
            return false;
        }

        if (!HoldsCurrentCredential(connection))
        {
            // 会话号对得上、凭证对不上：同会话的另一条连接（或凭证已被续租/抢占换掉）。
            rejection = RequestRejection.LeaseRequired;
            return false;
        }

        if (snapshot.SafeMode)
        {
            rejection = RequestRejection.SafeMode;
            return false;
        }

        rejection = default;
        return true;
    }

    /// <summary>
    /// 这条连接持有的租约凭证是否<b>仍是</b>服务端登记的那一个（A5）。
    /// </summary>
    /// <remarks>
    /// 比较摘要而不是凭证本体：本体在服务端内存里也只应存在于租约服务的临界区与连接对象上，
    /// 多一处"顺手取出来看看"就多一条泄漏路径（<c>ToString</c> / 日志 / 异常消息）。
    /// 用定长时间比较与 <see cref="IpcConnection.MatchesToken"/> 保持一致（信息量虽小，但一致性更便宜）。
    /// </remarks>
    private bool HoldsCurrentCredential(IpcConnection connection)
    {
        var presented = LeaseCredentials.Digest(connection.LeaseToken?.Value);
        var current = _leaseCredentials.LeaseCredentialDigest;

        if (presented is null || current is null)
        {
            return false;
        }

        // 摘要固定 16 个十六进制字符；长度不同说明装配错了（不同算法/不同截断），一律拒绝。
        if (presented.Length != current.Length)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(presented),
            System.Text.Encoding.ASCII.GetBytes(current));
    }

    /// <summary>状态版本校验（<c>fan.default</c> 不校验，其余写 op 校验）。</summary>
    private bool CheckExpectedVersion(long expectedVersion, out RequestRejection rejection)
    {
        if (!_state.MatchesExpectedVersion(expectedVersion))
        {
            rejection = RequestRejection.StaleVersion;
            return false;
        }

        rejection = default;
        return true;
    }

    // ---------------------------------------------------------------- 租约 op

    private async Task<DispatchOutcome> HandleLeaseAcquireAsync(IpcConnection connection, ProtocolRequest request, CancellationToken ct)
    {
        if (!ArgsReader.TryGetBoolean(request.Args, "force", out var force) ||
            !ArgsReader.TryGetBoolean(request.Args, "userConfirmed", out var userConfirmed))
        {
            return Reject(connection, request.Id, request.Op, RequestRejection.Malformed, disconnect: false, "lease.acquire-args");
        }

        var result = await (_extendableLeases is { } connectionLeases
            ? connectionLeases.AcquireAsync(connection.Id, connection.SessionId, force, userConfirmed, ct)
            : _leases.AcquireAsync(connection.SessionId, force, userConfirmed, ct))
            .ConfigureAwait(false);

        if (result.Code == ErrorCode.Ok)
        {
            // 凭证只留在服务端连接上下文里（SDS §4.6 / M4-A 移交项：不得进响应）。
            connection.LeaseToken = result.Token;
        }

        var dto = LeaseAcquireDto.ToDto(result);

        TryAudit(
            ProtocolOps.LeaseAcquire,
            result.Code == ErrorCode.Ok ? "ok" : "denied:" + result.Code,
            result.Code,
            Args(("force", force), ("userConfirmed", userConfirmed), ("holderSessionId", result.HolderSessionId)));

        var response = result.Code == ErrorCode.Ok
            ? ProtocolResponse.Success(request.Id, dto, _time.GetUtcNow())
            : ProtocolResponse.Failure(request.Id, result.Code, dto, _time.GetUtcNow());

        return new DispatchOutcome(response, Disconnect: false);
    }

    private async Task<DispatchOutcome> HandleLeaseRenewAsync(IpcConnection connection, ProtocolRequest request, CancellationToken ct)
    {
        if (connection.LeaseToken is not { } token)
        {
            // 没有凭证 = 不是持有者（别人持有、或已过期释放）。回 LeaseNotHeld 让 UI 走"重新申请"。
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.LeaseNotHeld, _time.GetUtcNow()),
                Disconnect: false);
        }

        var result = await (_extendableLeases is { } connectionLeases
            ? connectionLeases.RenewAsync(connection.Id, token, ct)
            : _leases.RenewAsync(token, ct))
            .ConfigureAwait(false);

        if (result.Code == ErrorCode.Ok)
        {
            connection.LeaseToken = result.Token;
            return new DispatchOutcome(
                ProtocolResponse.Success(request.Id, LeaseRenewDto.ToDto(result), _time.GetUtcNow()),
                Disconnect: false);
        }

        if (result.Code == ErrorCode.LeaseNotHeld)
        {
            // 凭证已作废：立刻丢掉本地副本，后续 renew 不必再问服务端（也防止把旧 token 广播出去）。
            connection.LeaseToken = null;
        }

        TryAudit("lease-renew", "denied:" + result.Code, result.Code, null);
        return new DispatchOutcome(
            ProtocolResponse.Failure(request.Id, result.Code, _time.GetUtcNow()),
            Disconnect: false);
    }

    private async Task<DispatchOutcome> HandleLeaseReleaseAsync(IpcConnection connection, ProtocolRequest request, CancellationToken ct)
    {
        var token = connection.LeaseToken;

        if (token is not null &&
            _extendableLeases is { } ownerLeases &&
            !ownerLeases.IsCurrentOwner(connection.Id, token))
        {
            connection.LeaseToken = null;
            TryAudit(ProtocolOps.LeaseRelease, "denied:not-owner", ErrorCode.LeaseNotHeld, null);
            return new DispatchOutcome(
                ProtocolResponse.Failure(request.Id, ErrorCode.LeaseNotHeld, _time.GetUtcNow()),
                Disconnect: false);
        }

        connection.LeaseToken = null;

        if (token is not null)
        {
            await (_extendableLeases is { } connectionLeases
                ? connectionLeases.ReleaseAsync(connection.Id, token, ReleaseReason.UserExplicit, ct)
                : _leases.ReleaseAsync(token, ReleaseReason.UserExplicit, ct))
                .ConfigureAwait(false);
        }

        TryAudit(ProtocolOps.LeaseRelease, token is null ? "idempotent" : "ok", ErrorCode.Ok, null);
        return new DispatchOutcome(
            ProtocolResponse.Success(request.Id, new OkDto(true), _time.GetUtcNow()),
            Disconnect: false);
    }

    // ---------------------------------------------------------------- 审计与拒绝

    /// <summary>
    /// 写一条审计。<b>返回是否成功</b>——写类 op 用它做 fail-closed 判定。
    /// </summary>
    private bool TryAudit(string op, string result, ErrorCode code, Dictionary<string, object?>? args)
    {
        try
        {
            _audit.Append(_time.GetUtcNow(), _options.AuditActor, op, Sanitize(result), code, args);
            return true;
        }
        catch (AuditUnavailableException)
        {
            // 收敛理由：审计不可用是**预期内的运行状态**（HKLM 不可写 / 磁盘满）。
            // 它的处置不是抛异常，而是让调用方回 AuditUnavailable（写类 op 必须拒绝）。
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：审计写入器的其它缺陷（例如参数里有不支持的类型）同样不得把
            // 管道循环打成 fault。返回 false 走同一条 fail-closed 路径——
            // 对"写类 op"而言，"审计可能没写成"与"审计不可用"是同一件事。
            return false;
        }
    }

    private string Sanitize(string text) => LogSanitizer.Sanitize(text, _options.Sanitizer);

    /// <summary>
    /// 把客户端可控的 op 归一成可安全落盘的窄字符集；不合形态一律记 <c>op-invalid</c>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>只用于客户端入参</b>。内部常量（<c>ipc-session-ended</c>、<c>power.apply</c> 等）
    /// 进来会让"哪条记录是内部事件"变得不可判定，且它们本就受编译期约束，无需在这里再验一遍。
    /// </para>
    /// <para>
    /// 通过这里的 op <b>不代表</b>它是一条已实现的契约：形态合法但未实现的名字照样会被分派阶段拒绝，
    /// 而它的原始文本值得原样留痕（见 <see cref="ClientOpPattern"/> 的 remarks）。
    /// </para>
    /// </remarks>
    private static string NormalizeClientOp(string? op) =>
        !string.IsNullOrEmpty(op) && ClientOpPattern().IsMatch(op) ? op : "op-invalid";

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] pairs)
    {
        var args = new Dictionary<string, object?>(pairs.Length, StringComparer.Ordinal);
        foreach (var (key, value) in pairs)
        {
            args[key] = value;
        }

        return args;
    }

    /// <summary>统一的拒绝出口：类别 → 错误码（<see cref="ProtocolErrors.Map"/>，B2 的单一来源）+ 审计。</summary>
    private DispatchOutcome Reject(IpcConnection connection, string id, string? op, RequestRejection rejection, bool disconnect, string note)
    {
        var code = ProtocolErrors.Map(rejection);
        // 空 op 说明信封本身缺字段（连"对端想做什么"都不知道），与"op 写错"是两类事，
        // 因此单独成 <envelope> 而不进正则。
        var opName = string.IsNullOrEmpty(op) ? "<envelope>" : NormalizeClientOp(op);

        if (connection.HelloCompleted)
        {
            TryAudit(opName, "rejected:" + rejection, code, null);
        }
        else if (connection.RecordPreAuthRejection() == 1)
        {
            TryAudit(opName, "rejected:pre-auth-first:" + rejection, code, null);
        }

        return new DispatchOutcome(
            ProtocolResponse.Failure(id, code, _time.GetUtcNow()),
            disconnect,
            note);
    }
}
