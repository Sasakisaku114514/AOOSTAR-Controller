using AOOSTAR.Application.Control;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Protocol;

/// <summary>
/// 20 个 op 的契约表（SDS §4.4.4「per-op 契约（必须逐条实现）」；<c>power.read</c> 为 v1.2.9 #108 新增，
/// <c>power.probe</c> 为 B3a-1 新增，
/// <c>fan.takeover</c> / <c>fan.preset</c> 为 m9 批次（SDS #109）新增，<c>fan.curve</c> 为
/// M9.1 批次（SDS #111）新增，<c>power.preset</c> 为 M10-2（SDS v1.2 §8.9）新增，
/// <c>gpu.rescan</c> 为 GPU 主动刷新批次新增，<c>smart.detail</c> 为内置 CrystalDiskInfo 批次（SDS §3.1）新增）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么把这张表写成数据而不是散在 <c>switch</c> 里</b>：三个判定（是否需要会话、
/// 是否需要租约、是否写硬件）决定了几乎全部安全行为，而它们此前只存在于规格的表格里。
/// 写成表之后，"漏判一次租约"这种错误会变成"表里写错了"，可以被一条断言守住
/// （例如"<c>fan.set</c> 必须 <c>RequiresLease=true</c>，且与 SDS 表格逐条一致"）。
/// </para>
/// <para>
/// <b><see cref="OpContract.Unknown"/></b> 是未知 op 的去处：<c>NotSupported</c>。
/// <b>不是</b> <see cref="ErrorCode.Internal"/>——未知 op 是"客户端问了一件我们不支持的事"，
/// 属正常业务结果；报 Internal 会让现场去查服务端日志找一条根本不存在的崩溃。
/// </para>
/// </remarks>
public sealed record OpContract(string Op, bool RequiresSession, bool RequiresLease, bool WritesHardware)
{
    /// <summary>未知 op 的占位契约：不缺任何记录，但一律拒绝。</summary>
    public static OpContract Unknown { get; } = new("<unknown>", RequiresSession: true, RequiresLease: false, WritesHardware: false);
}

/// <summary>
/// op 名与契约表（SDS §4.4.4）。
/// </summary>
public static class ProtocolOps
{
    /// <summary>
    /// 功耗硬件事务的租约豁免上限（90 s）。
    /// </summary>
    /// <remarks>
    /// 单一真相：UI 侧 <c>AgentIpcClient.PowerWriteTimeout</c>（等响应 90 s）与服务端
    /// <c>RequestDispatcher.HardwareTransactionLeaseCeiling</c>（事务期间把租约过期点推到 90 s）
    /// 引用同一个值——改其一而忘其二时，两边的语义对照会先暴露。
    /// </remarks>
    public static readonly System.TimeSpan PowerWriteLeaseCeiling = System.TimeSpan.FromSeconds(90);

    /// <summary>
    /// 服务端执行一次内置 CrystalDiskInfo 的<b>进程</b>上界（8 s，SDS §3.2）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 单一真相：服务端 <c>CrystalDiskInfoRunner</c> 的 <c>WaitForExit</c> 上限与
    /// 排队等待 single-flight 锁的上限都引用本值。8 s 的来历是 370 真机实测（<c>/CopyExit</c>
    /// 约 1–3 s，留出冷启动与磁盘繁忙的余量），同时保证"4 个并发请求 × 8 s"不会把
    /// 管道实例占满到 UI 判客户端超时。
    /// </para>
    /// <para>
    /// <b>必须严格小于 <see cref="SmartDetailClientTimeout"/></b>：客户端先判超时会拿到一个
    /// "请求超时"的本地结论，而服务端其实还在跑——于是 UI 看到的失败码与服务端审计里的
    /// 结果对不上，排障时会误以为是管道问题。
    /// </para>
    /// </remarks>
    public static readonly System.TimeSpan SmartDetailServerTimeout = System.TimeSpan.FromSeconds(8);

    /// <summary>
    /// 客户端等一次 <c>smart.detail</c> 响应的上界（15 s，SDS §3.1）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 客户端默认读写超时是 5 s（<c>AgentIpcClient.ReadTimeout</c>），而本 op 允许服务端最多
    /// 用 8 s 跑完 CDI 再回包——不共享这个常量，客户端必然先判超时并把连接判死。
    /// 15 s = 服务端 8 s + 帧往返与 GC 抖动余量；它也是 UI 侧 uicap 显式等待（16 s）的输入。
    /// </para>
    /// <para>
    /// 值放在应用层而不是 UI：两侧（服务端 8 s / 客户端 15 s）必须能被同一条断言比较，
    /// 否则"客户端超时 < 服务端超时"这条不变式只能靠人记住。
    /// </para>
    /// </remarks>
    public static readonly System.TimeSpan SmartDetailClientTimeout = System.TimeSpan.FromSeconds(15);

    /// <summary>握手（唯一做签名校验的一步）。</summary>
    public const string Hello = "hello";

    /// <summary>取一帧读数。</summary>
    public const string SenseRead = "sense.read";

    /// <summary>
    /// 重开驱动枚举并重建 GPU 适配器列表（<c>gpu.rescan</c>）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么需要它</b>：适配器列表是<b>按 LHM 硬件树逐帧读数</b>推导的，而硬件树只在服务启动时
    /// <c>Computer.Open()</c> 一次。热插一张卡后系统 <c>Win32_VideoController</c> 立刻能看到它，
    /// 但 LHM 的树里没有这个对象，于是 GPU 页永远少一张卡——重启服务才认到（370 真机实测）。
    /// 本 op 让 UI 能主动重开一次驱动枚举，而不是靠"重启服务"这种用户不可接受的处置。
    /// </para>
    /// <para>
    /// <b>它不写硬件寄存器，但会重开驱动枚举</b>：<c>Close()</c> + <c>Open()</c> 期间所有读数
    /// 短暂不可用（下一次采样前 <c>IsOpen=false</c>），这是<b>可观察的副作用</b>——因此必须在审计里
    /// 留痕（attempt + 结果两条），不能因为它不碰寄存器就当成纯读。
    /// </para>
    /// <para>
    /// <b>为什么不加租约</b>：租约保护的是"写冲突"（两个窗口同时改同一路风扇）。"看这台机器有几张卡"
    /// 没有独占语义，给它加租约只会让只读页面为了刷新列表先抢控制权——那正是 <c>power.read</c>
    /// 在本仓被明确排除在写闸门之外的同一条理由。
    /// </para>
    /// </remarks>
    public const string GpuRescan = "gpu.rescan";

    /// <summary>取能力清单。</summary>
    public const string CapGet = "cap.get";

    /// <summary>取状态快照。</summary>
    public const string StateGet = "state.get";

    /// <summary>取机器级设置。</summary>
    public const string SettingsGet = "settings.get";

    /// <summary>探测风扇通道。</summary>
    public const string FanProbe = "fan.probe";

    /// <summary>下发手动占空比。</summary>
    public const string FanSet = "fan.set";

    /// <summary>交还固件默认（单通道或全部）。</summary>
    public const string FanDefault = "fan.default";

    /// <summary>
    /// 请求进入手动控制（<b>只改控制状态，不写硬件</b>）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么它与 <see cref="FanSet"/> 分成两个 op</b>：Manual 态的准入由状态机判定
    /// （温度有效 / 用户确认 / 持租约 / 能力支持，SDS §3.6），而 <c>fan.set</c> 只接受
    /// "服务端此刻受手动控制的那一路"。把"进手动"与"下发占空比"合成一个 op，
    /// 就会让"接管失败"与"写入失败"共用同一个错误码，UI 无法区分
    /// "先点一下接管"和"风扇真的写不进去"。
    /// </para>
    /// <para>
    /// <b>为什么它不要求租约</b>：租约保护的是<b>写冲突</b>（两个窗口同时写同一路风扇）。
    /// 本 op 自身不产生任何设备写入，它的准入判定（含租约是否持有）在状态机里，
    /// 由 <c>EnterManualRequest</c> 的准入矩阵统一裁决——协议层再判一次租约，
    /// 只会让"状态机拒绝"与"闸门拒绝"给出两个不同的码，而用户看到的是同一件事。
    /// 但它<b>必须审计</b>：改控制状态是一次会改变现场行为的动作，只是它改的是状态而不是寄存器。
    /// </para>
    /// </remarks>
    public const string FanTakeover = "fan.takeover";

    /// <summary>
    /// 应用出厂风扇曲线预设（SDS #109：<c>level</c> = silent/balanced/performance）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>契约与 <see cref="FanSet"/> 同为写硬件</b>（RequiresLease=true ∧ WritesHardware=true）：
    /// 首拍占空比经既有写队列真实下发，且装入曲线后 1 Hz 路径会持续重写——它必须过
    /// 写闸门（租约 + 凭证 + 安全模式），否则未持租约的窗口能把风扇切到任意档位。
    /// 前置条件比 <see cref="FanSet"/> 多一条"已 Manual"（预设的持续重写复用手动写路径），
    /// 未接管时回 <c>ControlUnavailable + reason:"not-manual"</c>，UI 据此引导用户先接管。
    /// </para>
    /// </remarks>
    public const string FanPreset = "fan.preset";

    /// <summary>
    /// 应用<b>用户自定义</b>风扇曲线（SDS #111：<c>points[]{tempC,percent}</c>）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>契约与 <see cref="FanPreset"/> 完全同口径</b>（RequiresLease=true ∧ WritesHardware=true）：
    /// 首拍经既有写队列真实下发，随后曲线装入 1 Hz 泵持续重写。区别只在"曲线从哪来"——
    /// 三档预设是出厂常量，本 op 的点集来自客户端，因此<b>每一条限值都必须当场校验</b>
    /// （点数 3–8、finite、首点 ≤30 ℃、末点 100 ℃=100 %、占空比 ≥15 %、单调不减、点间斜率 ≤2 %/℃）。
    /// 校验失败回 <see cref="RequestRejection.Malformed"/> + 固定词表 <c>data.reason</c>，
    /// 绝不"先夹到合法域再写"——那会让用户在界面上看到的曲线与实际下发的不一致。
    /// </para>
    /// </remarks>
    public const string FanCurve = "fan.curve";

    /// <summary>下发功耗上限。</summary>
    public const string PowerApply = "power.apply";

    /// <summary>
    /// 应用功耗档位 / 改开机自动恢复偏好（SDS v1.2 §8.9）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>契约与 <see cref="PowerApply"/> 同为写硬件</b>（RequiresLease=true ∧ WritesHardware=true）：
    /// 即使某次请求只改偏好（<c>preset</c> 省略），op 的安全属性也按整类判定——
    /// 契约表是"按 op"而不是"按请求参数"生效的，给偏好改动开免租约通道等于
    /// 让未持控制权的窗口能改写开机行为。
    /// </para>
    /// <para>
    /// <b>参数组合</b>：<c>preset</c> 与 <c>autoApplyOnBoot</c> 至少给一个（否则 Malformed）；
    /// <c>preset</c> 省略 = 只写偏好不碰硬件（P1-4）；<c>userConfirmed</c> 仅本次有效。
    /// capability 复用 <see cref="PowerApply"/> 的判定（同一硬件能力）。
    /// </para>
    /// </remarks>
    public const string PowerPreset = "power.preset";

    /// <summary>
    /// 读当前功耗限制（<b>只读</b>，SDS v1.2.9 #108）。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="PowerApply"/> 同在功耗域，但<b>不要求租约、不写硬件</b>：
    /// 它是"把 BIOS 档位指纹呈现出来"的采样通道，每 1 s 一次，因此也不能进写闸门
    /// （否则 UI 为了看一眼读数就得先抢控制权，等于把只读页面变成控制入口）。
    /// </remarks>
    public const string PowerRead = "power.read";

    /// <summary>
    /// 探测本机真实可写功率区间（<b>只读</b>，B3a-1）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不复用 <see cref="PowerRead"/> 顺带返回区间</b>：<c>power.read</c> 是 1 Hz 采样通道，
    /// 而 <c>IPowerLimitProvider.ProbeAsync</c> 的契约是<b>不得缓存</b>（通道可用性随 BIOS / 驱动 /
    /// 安全启动状态变化），且探测本身要过一次写门评估 + 快照读。每秒探一次既违背端口契约，
    /// 也会把写门判定拖进采样节拍。
    /// </para>
    /// <para>
    /// <b>为什么 UI 需要它</b>：功率页的滑块必须按"本机真实可写区间"画（不再写死 30–70），
    /// 而区间只在服务端探针里——UI 侧此前完全不可达。UI 只在进页 / 连接建立 / 应用后各探一次，
    /// 不与 1 Hz 节拍挂钩。
    /// </para>
    /// <para>
    /// <b>契约与 <see cref="PowerRead"/> 同口径</b>：需要会话、<b>不要求租约、不写硬件</b>。
    /// 探针只回答"能不能写、区间多大"，不改变任何现场状态，给它加租约只会让只读页面先抢控制权。
    /// </para>
    /// </remarks>
    public const string PowerProbe = "power.probe";

    /// <summary>
    /// 读一块盘的内置 CrystalDiskInfo 完整 SMART 明细（<b>只读</b>，SDS §3.1 / §3.2）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>盘身份用 SN（首选）+ Model，不用 diskNumber</b>：<c>storage.N</c> 是 LHM 硬件名排序，
    /// 不是 <c>PhysicalDrive</c> 号；靠序号匹配会把"错盘的 SMART"当成本盘的结论展示出来，
    /// 而且这种错配在界面上完全看不出来（一块健康度 100% 的盘盖住了另一块的告警）。
    /// 桥接盘（USB-SATA）常无 SN，此时 args 只带 <c>model</c>，响应里 <c>serialMatched=false</c>。
    /// </para>
    /// <para>
    /// <b>契约与 <see cref="PowerRead"/> 同口径</b>：需要会话、<b>不要求租约、不写硬件</b>。
    /// 它只读一次盘的健康日志，不改任何现场状态；加租约会让"打开详情卡"变成一次控制权抢占。
    /// 但它<b>逐条审计</b>（attempt + 结果）：起一个外部进程是"有可观察副作用"的动作
    /// （进程列表、临时文件、CPU 占用），且失败时现场需要知道是 CDI 还是权限问题。
    /// </para>
    /// <para>
    /// <b>不做 TTL 缓存</b>（用户裁决"仅详情卡打开时刷新"）：每次调用真跑一次 CDI。
    /// 因此并发必须被服务端收敛成 single-flight（见 <see cref="SmartDetailServerTimeout"/>），
    /// 排队超时回 <see cref="ErrorCode.DeviceBusy"/>。
    /// </para>
    /// </remarks>
    public const string SmartDetail = "smart.detail";

    /// <summary>申请控制权。</summary>
    public const string LeaseAcquire = "lease.acquire";

    /// <summary>续租。</summary>
    public const string LeaseRenew = "lease.renew";

    /// <summary>释放控制权。</summary>
    public const string LeaseRelease = "lease.release";

    /// <summary>
    /// 契约表（<b>顺序与 SDS §4.4.4 表格一致</b>；<c>power.preset</c> 为 M10-2（SDS v1.2 §8.9）新增，
    /// 紧随 <see cref="PowerApply"/> 之后，功耗域写类相邻；<c>gpu.rescan</c> 紧随 <see cref="SenseRead"/>
    /// 之后——它与 <c>sense.read</c> 同属"适配器/读数事实"域，且后者正是被它刷新的那条通道）。
    /// </summary>
    /// <remarks>
    /// <see cref="OpContract.RequiresSession"/>：<c>hello</c> 之外全部需要（<c>auth</c> + <c>seq</c>）；
    /// <see cref="OpContract.RequiresLease"/>：只有 <c>fan.set</c> / <c>fan.default</c> / <c>fan.preset</c> /
    /// <c>fan.curve</c> / <c>power.apply</c> / <c>power.preset</c>；
    /// <see cref="OpContract.WritesHardware"/>：与上一条同集合——这六个 op 是唯一"改动现场"的动作，
    /// 因此也是唯一需要审计 fail-closed 的 op。<b><c>power.read</c> 刻意不在这两个集合里</b>：
    /// 读不产生写入，把它塞进写闸门只会让只读页面必须先申请控制权（SDS #108）。
    /// <b><c>power.probe</c> 同理两个集合都不进</b>：它只回答"能不能写、区间多大"，不改变现场，
    /// 加租约会让功率页为了画一次滑块范围先抢走控制权。
    /// <b><c>fan.takeover</c> 也不在这两个集合里</b>，但它仍逐条审计：它改的是<b>控制状态</b>
    /// （此后风扇由软件控制），不是寄存器；状态机的准入矩阵才是它的闸门。
    /// <b><c>gpu.rescan</c> 同样两个集合都不进，但同样逐条审计</b>：它不写寄存器，却会重开驱动枚举
    /// （读数短暂中断），属于"有可观察副作用"的动作；不加租约是因为"看有几张卡"没有独占语义。
    /// <b><c>smart.detail</c> 同样两个集合都不进，但同样逐条审计</b>：它起一个外部进程读盘的健康日志，
    /// 不写任何硬件；不加租约是因为"看一块盘的 SMART"没有独占语义（并发由 single-flight 收敛）。
    /// </remarks>
    public static IReadOnlyList<OpContract> All { get; } =
    [
        new(Hello, RequiresSession: false, RequiresLease: false, WritesHardware: false),
        new(SenseRead, RequiresSession: true, RequiresLease: false, WritesHardware: false),
        new(GpuRescan, RequiresSession: true, RequiresLease: false, WritesHardware: false),
        new(CapGet, RequiresSession: true, RequiresLease: false, WritesHardware: false),
        new(StateGet, RequiresSession: true, RequiresLease: false, WritesHardware: false),
        new(SettingsGet, RequiresSession: true, RequiresLease: false, WritesHardware: false),
        new(FanProbe, RequiresSession: true, RequiresLease: false, WritesHardware: false),
        new(FanSet, RequiresSession: true, RequiresLease: true, WritesHardware: true),
        new(FanDefault, RequiresSession: true, RequiresLease: true, WritesHardware: true),
        new(FanTakeover, RequiresSession: true, RequiresLease: false, WritesHardware: false),
        new(FanPreset, RequiresSession: true, RequiresLease: true, WritesHardware: true),
        new(FanCurve, RequiresSession: true, RequiresLease: true, WritesHardware: true),
        new(PowerApply, RequiresSession: true, RequiresLease: true, WritesHardware: true),
        new(PowerPreset, RequiresSession: true, RequiresLease: true, WritesHardware: true),
        new(PowerRead, RequiresSession: true, RequiresLease: false, WritesHardware: false),
        new(PowerProbe, RequiresSession: true, RequiresLease: false, WritesHardware: false),
        new(SmartDetail, RequiresSession: true, RequiresLease: false, WritesHardware: false),
        new(LeaseAcquire, RequiresSession: true, RequiresLease: false, WritesHardware: false),
        new(LeaseRenew, RequiresSession: true, RequiresLease: true, WritesHardware: false),
        new(LeaseRelease, RequiresSession: true, RequiresLease: false, WritesHardware: false),
    ];

    /// <summary>查表。</summary>
    /// <param name="op">op 名（区分大小写：线路上只允许这一种写法）。</param>
    /// <param name="contract">命中的契约；未命中为 <see cref="OpContract.Unknown"/>。</param>
    public static bool TryGet(string? op, out OpContract contract)
    {
        contract = OpContract.Unknown;

        if (string.IsNullOrEmpty(op))
        {
            return false;
        }

        foreach (var candidate in All)
        {
            if (string.Equals(candidate.Op, op, StringComparison.Ordinal))
            {
                contract = candidate;
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// 请求被拒绝的<b>类别</b>（不是错误码本身）。
/// </summary>
/// <remarks>
/// 分两步（类别 → 错误码）而不是各处直接写 <see cref="ErrorCode"/>：
/// 现场排查时第一个问题是"为什么被拒"，类别给出的是原因，错误码给出的是客户端处置方式。
/// 两者混在一起时，同一个原因在不同调用点容易被映射成不同的码。
/// </remarks>
public enum RequestRejection
{
    /// <summary>信封无法解析 / 必填字段缺失 / 字段类型不符。</summary>
    Malformed = 0,

    /// <summary><c>v</c> 与 <see cref="ProtocolConstants.Version"/> 不符（升级空窗期）。</summary>
    VersionMismatch = 1,

    /// <summary>未知 op。</summary>
    UnknownOp = 2,

    /// <summary>没有 <c>auth</c>、<c>auth</c> 不匹配，或未握手就发业务 op。</summary>
    NotAuthenticated = 3,

    /// <summary>同一连接第二次 <c>hello</c>。</summary>
    DuplicateHello = 4,

    /// <summary><c>seq</c> 回退或重复。</summary>
    SequenceViolation = 5,

    /// <summary>op 需要租约，但调用方不是持有者。</summary>
    LeaseRequired = 6,

    /// <summary><c>expectedStateVersion</c> 与当前版本不符。</summary>
    StaleVersion = 7,

    /// <summary>服务处于崩溃熔断的只读安全模式。</summary>
    SafeMode = 8,

    /// <summary>审计不可用（写类 op 必须 fail-closed）。</summary>
    AuditUnavailable = 9,

    /// <summary>写队列已满（太快了）。</summary>
    WriteQueueFull = 10,

    /// <summary>控制循环已停止。</summary>
    ControlStopped = 11,

    /// <summary>消息超长 / 读超时 / 写超时（连接级违规，断连处理）。</summary>
    TransportViolation = 12,

    /// <summary>
    /// 写类 op 的调用方进程未提权（2026-12-04，S1）。
    /// </summary>
    /// <remarks>
    /// 管道 ACL 允许 Authenticated Users 连接；镜像身份校验只证明"这是我们的 UI"，
    /// 不证明"跑它的用户有权改硬件"。写硬件前必须确认调用方令牌已提权，
    /// 否则任意标准用户都能让 SYSTEM 服务代写功耗墙。
    /// </remarks>
    ElevationRequired = 13,
}

/// <summary>
/// 拒绝类别 → <see cref="ErrorCode"/> 的映射表，以及 <c>ok</c>/<c>code</c> 的一致性规则。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么这张表必须有且只有一处</b>：错误码是 UI 的<b>唯一</b>处置依据
/// （<c>RateLimited</c> → 稍后重试；<c>ControlUnavailable</c> → 弹"服务未运行"；
/// <c>Stale</c> → 重取状态）。同一个失败原因在两个调用点映射成不同的码，
/// 就会出现"有时弹重试、有时弹不可用"的随机行为，而这种 bug 只在特定时序下出现。
/// </para>
/// <para>
/// 注意 <see cref="RequestRejection.TransportViolation"/> 没有对应的业务码用于回包
/// （违规时直接断连），它映射到 <see cref="ErrorCode.ProtocolMismatch"/> 仅用于审计记录。
/// </para>
/// </remarks>
public static class ProtocolErrors
{
    /// <summary>
    /// 拒绝类别 → 错误码。
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><see cref="RequestRejection.UnknownOp"/> → <see cref="ErrorCode.NotSupported"/>：
    /// <b>不是</b> <c>Internal</c>（见 <see cref="ProtocolOps"/>）。</item>
    /// <item><see cref="RequestRejection.VersionMismatch"/> → <see cref="ErrorCode.ProtocolMismatch"/>：
    /// 升级空窗期必须显式告知，不静默丢失。</item>
    /// <item>两个序号/认证类拒绝都用 <see cref="ErrorCode.Unauthorized"/>（SDS §4.4.3 明写回退或重复即 Unauthorized）。</item>
    /// <item><see cref="RequestRejection.WriteQueueFull"/> → <see cref="ErrorCode.RateLimited"/>、
    /// <see cref="RequestRejection.ControlStopped"/> → <see cref="ErrorCode.ControlUnavailable"/>
    /// （M4-A 移交项：两者都当 false 处理会让 UI 无法区分"太频繁"与"服务挂了"）。</item>
    /// </list>
    /// </remarks>
    public static ErrorCode Map(RequestRejection rejection) => rejection switch
    {
        RequestRejection.Malformed => ErrorCode.ProtocolMismatch,
        RequestRejection.VersionMismatch => ErrorCode.ProtocolMismatch,
        RequestRejection.UnknownOp => ErrorCode.NotSupported,
        RequestRejection.NotAuthenticated => ErrorCode.Unauthorized,
        RequestRejection.DuplicateHello => ErrorCode.Unauthorized,
        RequestRejection.SequenceViolation => ErrorCode.Unauthorized,
        RequestRejection.LeaseRequired => ErrorCode.LeaseNotHeld,
        RequestRejection.StaleVersion => ErrorCode.Stale,
        RequestRejection.SafeMode => ErrorCode.SafeMode,
        RequestRejection.AuditUnavailable => ErrorCode.AuditUnavailable,
        RequestRejection.WriteQueueFull => ErrorCode.RateLimited,
        RequestRejection.ControlStopped => ErrorCode.ControlUnavailable,
        RequestRejection.TransportViolation => ErrorCode.ProtocolMismatch,
        // 2026-12-04（S1）：未提权 → Unauthorized（UI 可据此提示"请以管理员身份运行"）。
        RequestRejection.ElevationRequired => ErrorCode.Unauthorized,
        _ => ErrorCode.Internal,
    };

    /// <summary>
    /// 枚举是否是"成功"。
    /// </summary>
    /// <remarks>
    /// 只有一个成功值。用 <c>code &lt; 1000</c> 之类的范围判断会把新增的错误码
    /// （例如将来 <c>Ok = 0</c> 之外的"部分成功"）静默算成成功——安全方向的默认必须是失败。
    /// </remarks>
    public static bool IsSuccessful(ErrorCode code) => code == ErrorCode.Ok;

    /// <summary>
    /// <c>ok</c> 位与 <c>code</c> 是否一致（<c>ok=true</c> ⇔ <c>code=Ok</c>）。
    /// </summary>
    /// <remarks>
    /// 用来守住"不许出现 <c>ok=true, code=1006</c>"这条规则。它只在测试与断言里用：
    /// 生产代码通过 <see cref="ProtocolResponse.Success"/> / <see cref="ProtocolResponse.Failure"/>
    /// 构造响应，结构上就不可能不一致。
    /// </remarks>
    public static bool IsConsistent(bool ok, ErrorCode code) => ok == IsSuccessful(code);

    /// <summary>
    /// <see cref="ControlPostResult"/> → 错误码（M4-A 移交项）。
    /// </summary>
    /// <remarks>
    /// <c>QueueFull</c> 与 <c>Stopped</c> 在布尔世界里都是 <c>false</c>，但 UI 的处置完全相反：
    /// 前者"稍后重试"，后者"停止重试、等重连"。把两者混成一个码，
    /// 服务正在停止时 UI 会疯狂重试，队满时 UI 会弹"服务未运行"并放弃。
    /// </remarks>
    public static ErrorCode FromControlPost(ControlPostResult result) => result switch
    {
        ControlPostResult.Accepted => ErrorCode.Ok,
        ControlPostResult.QueueFull => ErrorCode.RateLimited,
        ControlPostResult.Stopped => ErrorCode.ControlUnavailable,
        _ => ErrorCode.Internal,
    };
}
