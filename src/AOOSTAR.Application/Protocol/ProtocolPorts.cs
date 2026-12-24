using System.Text.Json;
using AOOSTAR.Application.Control;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Protocol;

/// <summary>
/// 协议层需要、但不由它自己产生的<b>只读事实</b>（M4-C 装配时接真实实现）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是一组只读事实而不是把 <c>TelemetryPump</c> / <c>CapabilityCatalog</c> 直接塞进来的接口</b>：
/// 那两者分属应用层与基础设施层，且各有自己的生命周期与线程模型。
/// 协议层只关心"现在最新的读数是什么""能力清单是什么"——把它压成四个只读成员之后，
/// 分派逻辑可以在没有设备、没有配置文件的测试里跑，而宿主仍只是多写一个适配类。
/// </para>
/// <para>
/// <b>实现必须是非阻塞的</b>：这些成员在 IPC 线程上被同步读取。若实现里去做磁盘 IO / 设备 IO，
/// 一次 <c>sense.read</c> 就会阻塞管道线程，进而让 4 个连接实例一起排队。
/// 采样泵已经保证"最新帧"在内存里，能力清单在启动时加载一次，二者都满足这个要求。
/// </para>
/// </remarks>
public interface IProtocolFacts
{
    /// <summary>最近一帧读数（可能为空集合：从未采样成功）。</summary>
    IReadOnlyList<SensorReading> LatestReadings { get; }

    /// <summary>
    /// GPU 适配器枚举（SDS #110，<c>sense.read.gpuAdapters[]</c> 的来源）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么放只读事实而不是采样读数</b>：<see cref="ReadingDto"/> 没写错——
    /// <c>SensorReading.Value</c> 是 <c>double?</c>，适配器名/驱动版本是字符串，
    /// 塞进读数必然伪造数值；而它又是"环境事实"，与 Guardian 在场信号同类：由周期性探测刷新、
    /// IPC 线程同步读。<c>null</c>（含从未枚举成功）= 不可用，投影层据此省略字段。
    /// </para>
    /// <para>
    /// <b>实现必须非阻塞</b>：枚举是内核查询（D3DKMT 枚举 + DXGI 枚举 + 按需的适配器信息查询），
    /// 微秒到亚毫秒量级，与 Guardian 的 <c>OpenExisting</c> 同类；实现应缓存上次结果并按
    /// 秒级间隔去抖，不得每帧重枚举。
    /// </para>
    /// </remarks>
    IReadOnlyList<GpuAdapterInfo>? GpuAdapters { get; }

    /// <summary><c>capability.json</c> 的 schema 版本。</summary>
    int CapabilitySchemaVersion { get; }

    /// <summary>能力清单（全部条目）。</summary>
    IReadOnlyList<CapabilityEntry> Capabilities { get; }

    /// <summary>
    /// 机器级设置（SDS §7 的 <c>settings.json</c>）。
    /// 未实现/未加载时返回一个空的 JSON 对象（<c>{}</c>），<b>不得</b>返回 <c>null</c>：
    /// <c>settings.get</c> 的成功响应必须带 <c>settings</c>，否则客户端要为空响应写特例。
    /// </summary>
    JsonElement MachineSettings { get; }

    /// <summary>
    /// Guardian 是否在场（M5，SDS §5.5 #69）：<c>Global\AOOSTAR.Guardian.Alive</c> 最近一次探测的结果。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么放只读事实而不是 StateStore</b>：它不是状态机的一部分（不参与状态迁移、
    /// 不进 <c>expectedStateVersion</c>），而是「环境事实」——与「最新一帧读数」同类，
    /// 由 tick 每拍刷新、IPC 线程同步读。实现必须非阻塞（内核 <c>OpenExisting</c> 微秒级，
    /// 探测本身发生在 tick 线程，这里只读上一次的结果）。
    /// </para>
    /// <para>
    /// <b>false 只表达「缺席」，不表达「不健康」</b>：互斥体在但 Guardian 挂起时本值为 true
    /// （弱信号边界，SDS §5.5 #69）；M6 UI 据此渲染「保护降级」横幅。
    /// </para>
    /// </remarks>
    bool GuardianPresent { get; }
}

/// <summary>
/// <c>gpu.rescan</c> 的应用层入口（重开驱动枚举 + 立刻取一帧刷新适配器列表）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么它是协议层的一个端口而不是直接调 <c>LhmDeviceSession</c></b>：协议层不认识 LHM、
/// 也不认识采样泵；它只需要"重扫一次，并回给我两个数"。把三件事（关/开句柄、立刻取帧、
/// 把帧喂给事实汇集）压在协议层会让分派器依赖设备栈，而分派器必须在没有硬件的测试里可跑。
/// </para>
/// <para>
/// <b>为什么"立刻取一帧"属于本端口而不是 UI</b>：重扫后 LHM 的树是新的，但事实汇集里的
/// <c>GpuAdapters</c> 仍来自<b>上一帧</b>；不趁热取一帧的话，UI 要等下一个采样节拍（最长 1 s，
/// 而在采样被回退抢占时更久）才能看到新卡，"点了刷新却什么都没变"就是这么来的。
/// </para>
/// </remarks>
public interface IGpuRescanPort
{
    /// <summary>重扫并刷新适配器事实。<b>不抛业务异常</b>（失败用 <see cref="GpuRescanResult.Succeeded"/> 表达）。</summary>
    /// <param name="ct">取消。</param>
    Task<GpuRescanResult> RescanAsync(CancellationToken ct);
}

/// <summary>
/// 一次 <c>gpu.rescan</c> 的结论。
/// </summary>
/// <param name="Succeeded">驱动枚举是否被成功重开。</param>
/// <param name="AdapterCount">重扫后事实汇集里的适配器数（失败时为 0）。</param>
/// <param name="HardwareCount">重开后 LHM 顶层硬件对象数（失败时为 0；它是"树里到底有多少东西"的旁证）。</param>
/// <param name="Reason">失败原因（成功时为 <c>null</c>）；只进日志/审计与 UI 提示，不回显给客户端。</param>
/// <remarks>
/// <b>为什么失败也要带两个计数（0）</b>：客户端拿到的要么是成功响应带两个数，要么是失败响应带
/// 错误码；这里把 0 写死而不是留给调用方"猜"——猜出来的 0 会被 UI 显示成"共 0 张显卡"，
/// 与"刷新失败"是两句完全不同的话。
/// </remarks>
public sealed record GpuRescanResult(bool Succeeded, int AdapterCount, int HardwareCount, string? Reason = null)
{
    /// <summary>成功。</summary>
    public static GpuRescanResult Ok(int adapterCount, int hardwareCount) =>
        new(true, adapterCount, hardwareCount);

    /// <summary>失败（<paramref name="reason"/> 不得为空：它要进审计与界面提示）。</summary>
    public static GpuRescanResult Failed(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(false, 0, 0, reason);
    }
}

/// <summary>
/// <c>smart.detail</c> 的应用层入口（内置 CrystalDiskInfo 读一块盘的完整 SMART 明细，SDS §3.1）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么它是协议层的端口而不是让分派器直接起进程</b>：分派器必须在没有 <c>DiskInfo64S.exe</c>、
/// 没有 <c>%ProgramData%</c> 写权限的测试里跑；而"复制工具、校验哈希、single-flight、8 s 强杀、
/// 读回 DiskInfo.txt、解析"这一串全部是设备/文件系统语义。压成一个异步方法之后，
/// 分派器只回答"把哪块盘的标识给了端口、把哪个错误码还给了客户端"。
/// </para>
/// <para>
/// <b>不抛业务异常</b>：失败用 <see cref="SmartDetailResult.Code"/> 表达
/// （<see cref="ErrorCode.CdiMissing"/> / <see cref="ErrorCode.CdiTimeout"/> /
/// <see cref="ErrorCode.CdiParseEmpty"/> / <see cref="ErrorCode.CdiNoMatch"/> /
/// <see cref="ErrorCode.DeviceBusy"/>）。只有取消会以 <see cref="OperationCanceledException"/> 形式上抛。
/// </para>
/// </remarks>
public interface ISmartDetailPort
{
    /// <summary>读一块盘的明细。</summary>
    /// <param name="serial">序列号（首选匹配键）；桥接盘无 SN 时为 <c>null</c>。</param>
    /// <param name="model">型号（次选匹配键）。</param>
    /// <param name="ct">取消。</param>
    Task<SmartDetailResult> ReadAsync(string? serial, string? model, CancellationToken ct);
}

/// <summary>
/// 一次 <c>smart.detail</c> 的结论（SDS §3.1 的 <c>detail</c> 或一个失败码）。
/// </summary>
/// <param name="Code">结果码；<see cref="ErrorCode.Ok"/> 时 <paramref name="Data"/> 非空。</param>
/// <param name="Data">成功时的明细；失败时为 <c>null</c>（失败响应不带 data，见信封注释）。</param>
/// <param name="Reason">
/// 失败原因的简短标识（<b>只进审计/诊断，不回显给客户端</b>）：例如 <c>exe-sha256-mismatch</c> /
/// <c>copy-failed</c> / <c>process-launch-failed</c>。它存在的意义是让现场能区分
/// "CDI 被替换"与"目录不可写"——两者都回同一个 <see cref="ErrorCode.CdiMissing"/>。
/// </param>
/// <remarks>
/// <b>失败也必须带 reason</b>：<see cref="ErrorCode.CdiMissing"/> 把"文件缺失、复制失败、哈希不符、
/// 签名不符"四种原因折叠成一个对客户端的结论（它们的处置相同），但折叠之后如果连审计里都只剩
/// 一个码，现场就只能靠猜。reason 只进审计，绝不进响应——校验细节属于攻击者的探测反馈。
/// </remarks>
public sealed record SmartDetailResult(ErrorCode Code, SmartDetailData? Data, string? Reason = null)
{
    /// <summary>成功。</summary>
    public static SmartDetailResult Ok(SmartDetailData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return new SmartDetailResult(ErrorCode.Ok, data);
    }

    /// <summary>失败（<paramref name="code"/> 不得为 <see cref="ErrorCode.Ok"/>，<paramref name="reason"/> 不得为空）。</summary>
    public static SmartDetailResult Failed(ErrorCode code, string reason)
    {
        if (code == ErrorCode.Ok)
        {
            throw new ArgumentException("失败结果不得使用 ErrorCode.Ok。", nameof(code));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new SmartDetailResult(code, null, reason);
    }
}

/// <summary>
/// 服务端当前登记的租约凭证的<b>摘要</b>视图（M4-B 修订 A5：写闸门的第二道判据）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要它</b>：写闸门原先只比 <c>lease.holderSessionId == connection.sessionId</c>。
/// 同一个用户的<b>第二个窗口</b>会话号相同，于是它没有凭证也能写硬件——"同一个会话"不等于
/// "同一条连接"，控制权属于<b>申请到租约的那条连接</b>，不是那个会话里的所有连接。
/// </para>
/// <para>
/// <b>为什么暴露摘要而不是 <c>LeaseToken</c> 本身</b>：凭证一旦以对象形式离开租约服务的临界区，
/// 就会被 <c>ToString()</c>、结构化日志、异常消息、调试器带走一份（<see cref="AOOSTAR.Application.Lease.LeaseResult"/>
/// 花了整段注释才把这件事收住）。摘要不可逆、只够做相等比较，泄漏了也换不回"替持有者续租"的能力。
/// 比较用 8 字节前缀（64 bit）即可：凭证是 16 字节随机数，攻击者无法构造出摘要相同且自己已知原文的值。
/// </para>
/// <para>
/// <b>实现要求</b>：必须是"当前登记的那个凭证"，且租约已过期时应返回 <c>null</c>
/// （过期的登记不代表还有人有权写）。
/// </para>
/// </remarks>
public interface ILeaseCredentialSource
{
    /// <summary>当前登记凭证的摘要（<see cref="LeaseCredentials.Digest"/>）；无人持有或已过期时为 <c>null</c>。</summary>
    string? LeaseCredentialDigest { get; }
}

/// <summary>
/// 租约凭证摘要的唯一算法（<c>SHA-256</c> 前 8 字节，大写十六进制）。
/// </summary>
/// <remarks>
/// 生产代码与测试必须用同一个函数：两处各写一遍，一处少算一个字节就会变成
/// "写闸门永远不通过"（安全方向的故障，但会表现为 UI 完全不能控制风扇，很难查）。
/// </remarks>
public static class LeaseCredentials
{
    /// <summary>摘要字节数（8 → 16 个十六进制字符）。</summary>
    public const int DigestBytes = 8;

    /// <summary>计算凭证摘要；<c>null</c>/空串 → <c>null</c>（= 没有凭证）。</summary>
    public static string? Digest(string? tokenValue)
    {
        if (string.IsNullOrEmpty(tokenValue))
        {
            return null;
        }

        var bytes = System.Text.Encoding.UTF8.GetBytes(tokenValue);
        try
        {
            var hash = System.Security.Cryptography.SHA256.HashData(bytes);
            return Convert.ToHexString(hash.AsSpan(0, DigestBytes));
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
        }
    }
}

/// <summary>
/// <c>fan.set</c> 的应用层入口（<see cref="ControlWorker.SetManualTargetAsync"/> 的窄接口）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不让协议层直接依赖 <see cref="ControlWorker"/></b>：那是一个有九个构造参数、
/// 内部起消费循环的重量级协作者。协议层的测试只需要回答"租约/版本/参数校验通过后有没有把
/// 正确的会话号与占空比交给应用层"，为此构造一整个控制栈属于把测试变成集成测试。
/// </para>
/// <para>
/// 本接口<b>只有一个实现</b>（包装 <see cref="ControlWorker"/> 的适配类），不是"为将来预留"：
/// 它的价值是让"协议层的校验顺序"可以被独立验证，而校验顺序恰恰是安全判据
/// （先判回退中、再判状态、再判租约、最后判参数——SDS §4.2 与 <c>SetManualTargetAsync</c> 的约定）。
/// </para>
/// </remarks>
public interface IManualTargetSink
{
    /// <summary>是否正在执行回退（此期间的写命令注定被 <c>SetDefault</c> 覆盖，必须快速失败）。</summary>
    bool IsFallingBack { get; }

    /// <summary>
    /// 当前受手动控制的通道（LHM <c>ControlIndex</c>）；不在 Manual 时为 <c>null</c>。
    /// </summary>
    /// <remarks>
    /// 协议层用它校验 <c>fan.set.args.channel</c>：应用层的写入口不接受通道号（通道由进入 Manual 时
    /// 自动选定），因此协议层必须自己确认"客户端想写的，正是服务端此刻在写的那个通道"。
    /// 不做这一步时，客户端指定 <c>channel:2</c> 而服务端实际写 1 号，界面上会显示
    /// "已设置风扇 2"，风扇 2 却纹丝未动——一次静默的错位写入。
    /// </remarks>
    int? ManualChannel { get; }

    /// <summary>下发手动占空比。<paramref name="callerSessionId"/> 必须来自连接上下文，不得来自请求体。</summary>
    Task<ManualTargetResult> SetManualTargetAsync(int callerSessionId, double percent, CancellationToken ct);
}

/// <summary>
/// 手动写入口的可选旁路：曲线写路径（<c>fan.curve</c> 的首拍与 1 Hz 泵）本身就是「曲线的写入者」，
/// 不该被「曲线已启用 → 拒绝手动写」那道守卫拦下。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要它</b>（2026-11-05 真机，370 审计 seq 40/46/52）：<c>fan.curve</c> 的首拍经
/// <see cref="IManualTargetSink"/> 下发，而组合根把该入口包了一层「曲线启用中拒绝手动写」的守卫
/// （A-9 裁决，防的是<b>用户手动</b>与曲线泵双写）。结果是<b>第二次应用曲线必然失败</b>：
/// 前一条曲线还启用着 → 守卫拒绝 → 返回 <c>DeviceBusy</c> → 界面显示"设备忙"。
/// </para>
/// <para>
/// <b>为什么用可选接口而不是改 <see cref="IManualTargetSink"/></b>：协议端口是冻结面，
/// 给它加成员会迫使所有实现（含测试替身）跟着改；可选接口让"能旁路"成为一种能力声明，
/// 分派器用 <c>as</c> 探测，拿不到就退回原入口（不改变任何既有行为）。
/// </para>
/// <para>
/// <b>旁路不等于取消保护</b>：<c>fan.set</c>（用户手动）仍走守卫；只有 <c>fan.curve</c> 的首拍写
/// 使用本入口，且它紧接着就会 <c>Arm</c> 新曲线，旧曲线在同一时刻被替换。
/// </para>
/// </remarks>
public interface ICurveManualBypass
{
    /// <summary>未经「曲线启用」守卫装饰的原始手动写入口。</summary>
    IManualTargetSink CurveOwned { get; }
}
