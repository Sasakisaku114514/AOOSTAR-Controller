using System.Text.Json;
using System.Text.Json.Serialization;
using AOOSTAR.Application.Control;
using AOOSTAR.Application.Lease;
using AOOSTAR.Application.State;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Application.Protocol;

/// <summary>
/// 单条读数（SDS §4.4.4 <c>sense.read</c>：<c>readings[]{id,kind,value,unit,state,code,ts}</c>）。
/// </summary>
/// <param name="Id">规范传感器 ID（例如 <c>cpu.temperature.package</c>）。</param>
/// <param name="Kind">类别。</param>
/// <param name="Value">
/// 数值。<b><c>null</c> 表示"无值"，必须出现在线路上</b>（见下方 remarks）。
/// </param>
/// <param name="Unit">单位串（<c>°C</c> / <c>RPM</c> / <c>%</c> / <c>W</c>）。</param>
/// <param name="State">读数四态（SDS §3.5）。</param>
/// <param name="Code">该条读数的错误码（有值时通常是 <see cref="ErrorCode.Ok"/>）。</param>
/// <param name="Ts">采样时刻（UTC）。</param>
/// <param name="Hardware">
/// 产出这条读数的硬件显示名（LHM <c>IHardware.Name</c>，如 <c>AMD Radeon(TM) 890M Graphics</c>）。
/// <c>null</c> = 无归因（内建/模拟读数），由协议的 <c>WhenWritingNull</c> 省略（SDS §2.2：旧端无感）。
/// </param>
/// <remarks>
/// <para>
/// <b>为什么 <see cref="Value"/> 必须显式标注 <see cref="JsonIgnoreCondition.Never"/></b>：
/// 协议层的默认策略是 <see cref="JsonIgnoreCondition.WhenWritingNull"/>（省略 null 字段以瘦身），
/// 而它会把 <c>"value":null</c> 整个省掉。于是客户端拿到 <c>{id,kind,unit,state,code,ts}</c>，
/// "没有 value 字段"与"这个 DTO 版本还没有 value 字段"无法区分——
/// 两者对 UI 的意义完全不同：前者要显示 <c>--</c> 并打角标（SDS §6.8），后者是协议不兼容。
/// 更糟的是它会让"值缺失"在弱类型客户端上被读成 0（SDS §3.5 明令禁止的那种折叠）。
/// 这一条不是风格问题，所以有专门的用例钉死它。
/// </para>
/// <para>
/// <b>顺序</b>与 SDS 的 <c>readings[]{id,kind,value,unit,state,code,ts}</c> 一致：
/// 报文是给人看的（工单里贴一段 JSON 时，字段顺序决定了它读起来像不像规格）。
/// <see cref="Hardware"/> 追加在末位且<b>可选</b>——它是纯增益字段，加在中间会改变既有构造点的位置参数。
/// </para>
/// </remarks>
public sealed record ReadingDto(
    string Id,
    SensorKind Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? Value,
    string Unit,
    CapabilityState State,
    ErrorCode Code,
    DateTimeOffset Ts,
    string? Hardware = null)
{
    /// <summary>把领域读数投影成线上形态。</summary>
    public static ReadingDto ToDto(SensorReading reading)
    {
        ArgumentNullException.ThrowIfNull(reading);

        return new ReadingDto(
            reading.Id.Canonical,
            reading.Kind,
            reading.Value,
            reading.Unit,
            reading.State,
            reading.Error,
            reading.Timestamp,
            reading.Hardware);
    }
}

/// <summary>一帧读数（SDS §4.4.4 <c>sense.read</c> 的 <c>readings[]</c>）。</summary>
/// <param name="Readings">读数列表；采样从未成功时为空数组（<b>不是 null</b>：空数组表示"这一拍没有读数"，
/// null 会让客户端要为空响应写特例）。</param>
/// <param name="GpuAdapters">
/// GPU 适配器枚举（SDS #110，<c>gpuAdapters[]</c>）。<c>null</c>（线路上省略）= 枚举不可用；
/// 空数组不作为"不可用"的表达。它是<b>平级字段而不是一条 reading</b>：
/// <see cref="ReadingDto.Value"/> 是 <c>double?</c>，适配器名/驱动版本是字符串，
/// 硬塞进数值读数必然走向伪造数值；单独一个 op 又违背"复用 UI 的 1 s 节拍、少一个 op"的取向。
/// </param>
public sealed record ReadingsDto(IReadOnlyList<ReadingDto> Readings, IReadOnlyList<GpuAdapterInfo>? GpuAdapters = null)
{
    /// <summary>投影一整帧。</summary>
    public static ReadingsDto ToDto(IReadOnlyList<SensorReading> readings, IReadOnlyList<GpuAdapterInfo>? gpuAdapters = null)
    {
        ArgumentNullException.ThrowIfNull(readings);

        var projected = new List<ReadingDto>(readings.Count);
        foreach (var reading in readings)
        {
            projected.Add(ReadingDto.ToDto(reading));
        }

        return new ReadingsDto(projected, gpuAdapters is { Count: > 0 } ? gpuAdapters : null);
    }
}

/// <summary>
/// 一块 GPU 适配器的枚举事实（SDS #110，<c>sense.read.gpuAdapters[]</c>）。
/// </summary>
/// <param name="Name">适配器名（来自 D3DKMT <c>KMTQAITYPE_ADAPTERREGISTRYINFO</c>，如
/// <c>AMD Radeon(TM) 890M Graphics</c>；原样显示，不翻译）。</param>
/// <param name="DriverVersion">
/// 驱动模型版本号（D3DKMT <c>KMTQAITYPE_DRIVERVERSION</c>，如 3002 = WDDM 3.2 DDI）。
/// <b>口径是 WDDM/驱动模型版本，不是厂商驱动串</b>（后者要经注册表按 PNP 匹配，且虚拟适配器
/// 没有 PCI PNP ID）——本字段的用途是诊断区分适配器代次，不是版本展示。
/// </param>
/// <param name="IsPrimary">是否拥有主显示器输出的适配器（主显口径：主监视器所在的适配器，非"第一个"）。</param>
/// <param name="IsVirtual">
/// 是否虚拟/软件适配器。判据（SDS #110）：①<c>DXGI_ADAPTER_DESC1.Flags</c> 含
/// <c>DXGI_ADAPTER_FLAG_SOFTWARE</c>（WARP 等软件渲染器的权威判据）；②适配器名含
/// <c>virtual</c>（OrdinalIgnoreCase）——间接显示驱动（IDD）的虚拟适配器不带 Software 标志，
/// 真机证据 <c>GameViewer Virtual Display Adapter</c> 即靠此判出。
/// </param>
/// <param name="IsIntegrated">
/// 是否核显（SDS §3.4 白名单：<c>780M</c>/<c>890M</c>）。命中才贴「核显」标签；
/// 未命中不等于独显——只是「不知道」，UI 不贴类型标签。
/// </param>
/// <param name="MemoryTotalMb">
/// 显存总量（MB，来自 LHM <c>D3D Dedicated Memory Total</c>）；读不到为 <c>null</c>（省略）。
/// </param>
/// <remarks>
/// <para>
/// <b>虚拟适配器的下游约定</b>：UI 把它标注为"虚拟设备"，不渲染占用卡片；
/// 服务端侧 <c>gpu.load.d3d</c> 维持主适配器口径（LHM 的 <c>PreferredGpu</c> 只映射目标机
/// GPU 的传感器，虚拟适配器本来就不产出 load，无需新增过滤）。
/// </para>
/// <para>
/// <b>只放静态事实，不放逐秒指标</b>（SDS §2.3）：这个列表由 <c>LiveFacts</c> 维护，
/// 而占用/显存已用/温度/功率是 1 Hz 读数；把它们塞进来会让 1 Hz 数据跟着列表的刷新节拍滞后。
/// <see cref="DriverVersion"/> 在新路径（LHM 硬件名）下没有来源，固定为 <c>0</c>（= 未知）；
/// 保留字段只为旧消费方兼容。
/// </para>
/// </remarks>
public sealed record GpuAdapterInfo(
    string Name,
    int DriverVersion,
    bool IsPrimary,
    bool IsVirtual,
    bool IsIntegrated = false,
    double? MemoryTotalMb = null,
    // 归因键（读数 id 里的 {key}）：UI 用它把 gpu.{key}.* 挂到这张卡上。
    // 旧服务端不产出该字段 → null，UI 退回按 Name 匹配（同名双卡会合并，属可接受降级）。
    string? Id = null,
    // 2026-12-02：PCIe 链路（GPU-Z 口径「PCIe 4.0 x16 @ x16 4.0」）。
    // 虚拟显示器/读不到时为 null —— UI 显示「—」，不编造。
    string? PcieLinkText = null);

/// <summary>能力清单中的一项（SDS §4.4.4 <c>cap.get</c>：<c>entries[]{featureId,state,level,reason}</c>）。</summary>
/// <param name="FeatureId">能力 ID（例如 <c>FR-06.fan.manual</c>）。</param>
/// <param name="State">能力状态。</param>
/// <param name="Level">能力等级（L0–L3）。</param>
/// <param name="Reason">原因串；正常为固定短语，缺失原因时为空串（<b>不是 null</b>：
/// UI 直接显示它，null 会渲染成 "null"）。</param>
public sealed record CapabilityEntryDto(string FeatureId, CapabilityState State, CapabilityLevel Level, string Reason)
{
    /// <summary>投影一条能力记录。</summary>
    public static CapabilityEntryDto ToDto(CapabilityEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        return new CapabilityEntryDto(entry.FeatureId, entry.State, entry.Level, entry.Reason ?? string.Empty);
    }
}

/// <summary>能力清单（SDS §4.4.4 <c>cap.get</c>：<c>schemaVersion, entries[]</c>）。</summary>
/// <param name="SchemaVersion">配置文档的 schema 版本（<b>不是</b>协议版本）。</param>
/// <param name="Entries">全部能力项。</param>
public sealed record CapabilityDto(int SchemaVersion, IReadOnlyList<CapabilityEntryDto> Entries)
{
    /// <summary>投影整份能力清单。</summary>
    public static CapabilityDto ToDto(int schemaVersion, IEnumerable<CapabilityEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var projected = new List<CapabilityEntryDto>();
        foreach (var entry in entries)
        {
            projected.Add(CapabilityEntryDto.ToDto(entry));
        }

        return new CapabilityDto(schemaVersion, projected);
    }
}

/// <summary>租约视图（SDS §4.4.4 <c>state.get</c>：<c>lease{holder,ttlMs,holderSessionId}</c>）。</summary>
/// <param name="Holder"><c>"self"</c> / <c>"other"</c>，<b>相对调用方</b>的投影（SDS §4.6）。</param>
/// <param name="TtlMs">租约总时长（15000），不是剩余时长——倒计时必须用 <paramref name="ExpiresAt"/>。</param>
/// <param name="ExpiresAt">到期时刻（UTC）。</param>
/// <param name="HolderSessionId">持有者会话号；写命令靠它做会话校验。</param>
public sealed record LeaseDto(string Holder, int TtlMs, DateTimeOffset ExpiresAt, int HolderSessionId)
{
    /// <summary>投影租约视图；<c>null</c> 入参返回 <c>null</c>（无人持有）。</summary>
    public static LeaseDto? ToDto(LeaseView? lease) =>
        lease is null ? null : new LeaseDto(lease.Holder, lease.TtlMs, lease.ExpiresAt, lease.HolderSessionId);
}

/// <summary>状态快照（SDS §4.4.4 <c>state.get</c>）。</summary>
/// <param name="ControlState">当前控制状态。</param>
/// <param name="StateVersion">可观测状态版本（<see cref="StateStore"/> 的计数，不是状态机的 <c>Version</c>）。</param>
/// <param name="ManualEntryBlocked">手工入口是否被关闭（回退失败后的锁存位）。</param>
/// <param name="LastTrigger">最近一次回退诱因；从未回退过为 <c>null</c>（省略字段）。</param>
/// <param name="SafeMode">是否处于崩溃熔断的只读安全模式。</param>
/// <param name="Lease">
/// 租约视图。<b><c>null</c> 必须出现在线路上</b>（<c>"lease":null</c>）：
/// "没人持有租约"是 UI 必须立刻看到的事实（否则它会一直画着倒计时），
/// 省略字段会让它退化成"这个版本的响应还没带 lease"。
/// </param>
/// <param name="DegradedReason">降级原因（UI 横幅用）；正常时为 <c>null</c>（省略）。</param>
/// <param name="GuardianPresent">
/// Guardian 是否在场（M5，SDS §5.5 #69）。<b>恒出现在线路上</b>（bool 不经 null 省略）：
/// 「看门狗缺席」是 UI 必须主动渲染的状态，不能靠字段缺失暗示——
/// 旧客户端读不到该字段与「确认在场」必须可区分。
/// </param>
public sealed record StateDto(
    ControlState ControlState,
    long StateVersion,
    bool ManualEntryBlocked,
    FallbackTrigger? LastTrigger,
    bool SafeMode,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] LeaseDto? Lease,
    string? DegradedReason,
    bool GuardianPresent = false)
{
    /// <summary>投影一份快照。<b>必须传 <see cref="StateStore.ProjectFor"/> 的结果</b>（见 <see cref="StateStore"/> 的注释）。</summary>
    public static StateDto ToDto(ControlSnapshot snapshot) => ToDto(snapshot, guardianPresent: false);

    /// <summary>
    /// 投影一份快照并携带 Guardian 在场信号（<c>state.get</c> 用；信号来自
    /// <see cref="IProtocolFacts.GuardianPresent"/>，不属于 <see cref="ControlSnapshot"/>——它是环境事实，不是状态机状态）。
    /// </summary>
    public static StateDto ToDto(ControlSnapshot snapshot, bool guardianPresent)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        return new StateDto(
            snapshot.ControlState,
            snapshot.StateVersion,
            snapshot.ManualEntryBlocked,
            snapshot.LastTrigger,
            snapshot.SafeMode,
            LeaseDto.ToDto(snapshot.Lease),
            snapshot.DegradedReason,
            guardianPresent);
    }
}

/// <summary>一个风扇通道（SDS §4.2 的 <see cref="FanChannel"/> 投影）。</summary>
/// <param name="ControlIndex">LHM 的 ControlIndex（全系统唯一的通道键）。</param>
/// <param name="ControlName">硬件侧名称，仅供显示。</param>
/// <param name="TachIndex">
/// 对应转速通道；<c>null</c> 表示该通道没有转速反馈、<b>不可写</b>。
/// 与 <see cref="ReadingDto.Value"/> 同理必须显式输出 <c>null</c>：省略会让 UI 无法区分
/// "这一路没有 tach"与"这个版本的响应还没带 tach 字段"，而前者正是 UI 要标灰的依据。
/// </param>
/// <param name="TachName">转速通道名；<paramref name="TachIndex"/> 为 <c>null</c> 时为空串。</param>
/// <param name="RawMin">该通道窗口下界（百分比）。</param>
/// <param name="RawMax">该通道窗口上界（百分比）。</param>
public sealed record FanChannelDto(
    int ControlIndex,
    string ControlName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? TachIndex,
    string TachName,
    int RawMin,
    int RawMax)
{
    /// <summary>投影一个通道。</summary>
    public static FanChannelDto ToDto(FanChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);

        return new FanChannelDto(
            channel.ControlIndex,
            channel.ControlName,
            channel.TachIndex,
            channel.TachName ?? string.Empty,
            channel.RawMin,
            channel.RawMax);
    }
}

/// <summary>风扇探测结果（SDS §4.4.4 <c>fan.probe</c> 的 <c>fanControlInfo</c>）。</summary>
/// <param name="IsWritable">是否允许进入手动（当且仅当至少一个通道带 tach）。</param>
/// <param name="ControlMode">三态汇总：<c>Software</c> / <c>Default</c> / <c>Unknown</c>。</param>
/// <param name="MinPercent">允许下发的下界（≥ 1）。</param>
/// <param name="MaxPercent">允许下发的上界。</param>
/// <param name="Channels">全部通道（含不可写通道）。</param>
public sealed record FanControlInfoDto(
    bool IsWritable,
    string ControlMode,
    double MinPercent,
    double MaxPercent,
    IReadOnlyList<FanChannelDto> Channels)
{
    /// <summary>投影探测结果。</summary>
    public static FanControlInfoDto ToDto(FanControlInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);

        var channels = new List<FanChannelDto>(info.Channels.Count);
        foreach (var channel in info.Channels)
        {
            channels.Add(FanChannelDto.ToDto(channel));
        }

        return new FanControlInfoDto(info.IsWritable, info.ControlMode, info.MinPercent, info.MaxPercent, channels);
    }
}

/// <summary>
/// 风扇接管结果（<c>fan.takeover</c> 的 <c>data</c>：<c>channel, controlMode, isWritable, minPercent, maxPercent</c>）。
/// </summary>
/// <param name="Channel">服务端此刻<b>实际</b>受手动控制的通道（LHM <c>ControlIndex</c>）。</param>
/// <param name="ControlMode">
/// 接管完成时刻的通道模式汇总（<c>Software</c> / <c>Default</c> / <c>Unknown</c>）。
/// <b>不是</b>"我们准备用哪种模式"——它是探测读数，接管后模式可能仍是 <c>Unknown</c>
/// （370 实测 manual 期间恒 Unknown），UI 不应据此判断"接管失败"。
/// </param>
/// <param name="IsWritable">该帧探测是否报告可写（当且仅当至少一路带转速反馈）。</param>
/// <param name="MinPercent">允许下发的下界（来自本次探测，不是 UI 自己猜的 0/100）。</param>
/// <param name="MaxPercent">允许下发的上界。</param>
/// <remarks>
/// <b>为什么这五个字段要一次性返回、且都来自探测</b>：<c>fan.set</c> 只接受服务端当前受控的通道，
/// UI 拿到通道号才能发第一条占空比；而 min/max 决定滑块的物理范围。少任何一个，
/// UI 都得再发一次 <c>fan.probe</c>，两次探测之间通道还可能被状态机换掉
/// （例如进入 Manual 时选了另一路），于是滑块范围与受控通道不是同一时刻的事实。
/// </remarks>
public sealed record FanTakeoverDto(
    int Channel,
    string ControlMode,
    bool IsWritable,
    double MinPercent,
    double MaxPercent)
{
    /// <summary>用"进入手动的结果" + "同一拍探测"组装响应。</summary>
    /// <param name="channel">实际受控通道。</param>
    /// <param name="info">接管成功后立刻取得的探测结果（<b>不得</b>用默认值顶替失败）。</param>
    public static FanTakeoverDto ToDto(int channel, FanControlInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);

        return new FanTakeoverDto(channel, info.ControlMode, info.IsWritable, info.MinPercent, info.MaxPercent);
    }
}

/// <summary>
/// 控制类失败原因（<c>fan.takeover</c> 失败 / <c>fan.preset</c> 前置不满足的 <c>data.reason</c>，SDS #109）。
/// </summary>
/// <param name="Reason">
/// 固定词表串（<see cref="AOOSTAR.Infrastructure.Ipc.ControlReasons"/> 的判定集合：
/// <c>missing:*</c> / <c>timeout</c> / <c>queue-full</c> / <c>stopped</c> / <c>not-manual</c>）。
/// 分派器只回传通过词表谓词且经 SanitizerContext 脱敏的串——<b>绝不</b>携带异常消息、
/// 路径或客户端输入；词表之外的失败原因不回显（宁可少说，不可编造）。
/// </param>
/// <remarks>
/// <b>为什么是一个字段的小类型</b>：失败响应带 data 是少数 op 的例外（信封注释），用一个
/// 专门的类型守住"这个 data 只有 reason 一个字段"的形状，比复用别的 DTO（将来加字段时
/// 顺手改变 takeover 的契约）更便宜。
/// </remarks>
public sealed record TakeoverFailureDto(string Reason);

/// <summary>
/// 手动写入结果（SDS §4.4.4 <c>fan.set</c>：<c>applied, readback, stateVersion</c>）。
/// </summary>
/// <param name="Applied">实际下发的占空比（可能已被限斜率/量化夹过）；失败时是"尝试下发值"。</param>
/// <param name="Readback">
/// 写后读回；硬件不报值为 <c>null</c>（必须显式输出 <c>null</c>：UI 要显示 <c>--</c> 而不是 0）。
/// </param>
/// <param name="StateVersion">本次调用完成时刻的状态版本，供 UI 判新鲜度。</param>
/// <param name="Effective">
/// 服务端<b>能否断言这次写入已经生效</b>（M4-B 修订 A8）。
/// <c>ok=true</c> ⇒ 恒为 <c>true</c>；<c>ok=false, code=AuditUnavailable, effective=true</c>
/// 的唯一含义是<b>「已生效但未入审计」</b>（见下方 remarks）；其余失败组合下为 <c>false</c>。
/// </param>
/// <remarks>
/// <para>
/// <b>为什么需要这个字段</b>：写硬件的两段审计中，第一段（<c>attempt</c>，入队之前）失败是
/// 真 fail-closed——硬件一个字节都没动；第二段（结果审计，硬件已改）失败时若只回
/// <c>ok=false, code=AuditUnavailable</c>，UI 会显示"写入未生效"，而 <c>data.applied</c>
/// 又在说生效了。<b>同一个响应里两条互相矛盾的事实</b>，用户只能靠猜。
/// </para>
/// <para>
/// <b>语义（唯一权威）</b>：
/// <list type="bullet">
/// <item><c>ok=true</c> → <c>effective</c> 恒为 <c>true</c>；</item>
/// <item><c>ok=false, code=AuditUnavailable, effective=true</c> → 已生效但未入审计，
/// UI 应显示"已生效（未记录）"并提示审计链异常，<b>不得</b>回滚或重发；</item>
/// <item><c>ok=false, effective=false</c> → 服务端<b>无法断言</b>已生效，按 <c>code</c> 处置即可
/// （<c>WriteVerifyFailed</c> / <c>ReadbackMismatch</c> 也落在这里：值可能已经下发，
/// 但写后校验没过，UI 该显示的是"校验失败"而不是"已生效"）。</item>
/// </list>
/// 增加字段而不新增 <see cref="ErrorCode"/> 是有意的：错误码是 UI 的处置依据，新增一个码会让
/// "每个码都必须被显式归类"那条闸门（M4-A）变红，也会让旧版 UI 落到 <c>default</c> 分支。
/// </para>
/// </remarks>
public sealed record DutyWriteResultDto(
    double Applied,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? Readback,
    long StateVersion,
    bool Effective)
{
    /// <summary>投影 <see cref="ManualTargetResult"/>。</summary>
    /// <remarks><c>Effective</c> 只在写入本身成功时为 <c>true</c>；后置审计失败时由调用方保留它。</remarks>
    public static DutyWriteResultDto ToDto(ManualTargetResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return new DutyWriteResultDto(
            result.AppliedPercent,
            result.ReadbackPercent,
            result.StateVersion,
            Effective: result.Code == ErrorCode.Ok);
    }
}

/// <summary>
/// <c>power.preset</c> 门禁拒绝的线上原因（SDS v1.2 §8.8.3 / §8.9；M10-3 计划审核 P0-1）。
/// </summary>
/// <param name="Reason">
/// 固定词表（<see cref="AOOSTAR.Application.Power.PowerLimitService.ReasonConfirmationRequired"/> /
/// <see cref="AOOSTAR.Application.Power.PowerLimitService.ReasonTemperatureGate"/> 等）：
/// 客户端据此区分"该弹确认框"与"温度提示"。
/// </param>
/// <remarks>
/// <para>
/// <b>为什么 reason 必须上线而不是只进审计</b>：两闸的拒绝此前是裸 <see cref="ErrorCode.OutOfRange"/>，
/// UI 拿不到区分依据——把"温度过高，稍后再试"弹成确认框，或把该弹确认框的升档显示成一句
/// 含糊的"参数超出范围"，都会让用户重复一个注定失败的请求。
/// </para>
/// <para>
/// 复用 <see cref="FanCurveRejectionDto"/> 的形状但<b>不</b>复用类型：词表不同
/// （这里是 §8.8 双闸词表，那里是 <c>curve:*</c>），混用会让任一方的词表收紧
/// 变成另一方的静默行为改变。注意 data 只带<b>词表原因本身</b>，不带 <c>denied:</c> 审计前缀——
/// 审计串是留痕格式，不是客户端契约。
/// </para>
/// </remarks>
public sealed record PowerPresetRejectionDto(string Reason);

/// <summary>功耗写入结果（SDS §4.4.4 <c>power.apply</c>）。</summary>
/// <param name="Readback1s">写入后约 1 s 的读回；没写或读不到为 <c>null</c>。</param>
/// <param name="Readback10s">写入后约 10 s 的读回。</param>
/// <param name="Readback60s">写入后约 60 s 的读回（固件回写检测）。</param>
/// <param name="SteadyPackagePowerW">稳态整包功耗。</param>
/// <param name="Effective">
/// 是否真的写进了硬件；语义与 <see cref="DutyWriteResultDto.Effective"/> 完全一致
/// （<c>ok=false, code=AuditUnavailable, effective=true</c> = 已生效但未入审计）。
/// </param>
/// <remarks>
/// 四个读回字段全部显式输出 <c>null</c>：<see cref="ErrorCode.NotSupported"/>（未写）时必须让
/// "没有任何读回"这件事在报文里可见。省略字段会让 UI 把"未写入"显示成"写入成功但无数据"。
/// </remarks>
public sealed record PowerApplyDto(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? Readback1s,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? Readback10s,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? Readback60s,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? SteadyPackagePowerW,
    bool Effective)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? VerificationId { get; init; }

    /// <summary>投影 <see cref="PowerApplyResult"/>。</summary>
    public static PowerApplyDto ToDto(PowerApplyResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return new PowerApplyDto(
            result.Readback1s,
            result.Readback10s,
            result.Readback60s,
            result.SteadyPackagePowerW,
            Effective: result.Code == ErrorCode.Ok) { VerificationId = result.VerificationId };
    }
}

/// <summary>
/// 功耗现值快照（SDS v1.2.9 #108，只读 op <c>power.read</c>）。
/// </summary>
/// <param name="StapmW">当前 STAPM 上限（W）；<b>读不到为 <c>null</c></b>。</param>
/// <param name="PptSlowW">当前 PPT-Slow 上限（W）；读不到为 <c>null</c>。</param>
/// <param name="PptFastW">当前 PPT-Fast 上限（W）；读不到为 <c>null</c>。</param>
/// <param name="ChannelKind">读通道标识（诊断用，例如 <c>smu-pawnio</c>）；<b>不是</b>可写性结论。</param>
/// <param name="IsSealed">本轮是否已封印写（P-5）；封印态 UI 必须显示「写入未确认」。</param>
/// <param name="At">采样时刻（UTC）。</param>
/// <param name="AutoApplyOnBoot">
/// 开机自动恢复档位偏好（§8.6）：<c>true</c>/<c>false</c> = 偏好文件里的现值；
/// <c>null</c> = 无偏好记录（或该客户端版本不知道这个字段背后的概念）。
/// </param>
/// <remarks>
/// <para>
/// <b>三个分量一律显式输出 <c>null</c></b>（与 <see cref="ReadingDto.Value"/> 同理）：协议默认
/// 省略 null 字段，而"这个分量读不到"恰恰是要让 UI 显示 <c>--</c> 的事实。省略字段会让客户端
/// 分不清"没有读数"与"协议版本还没有这个字段"，弱类型客户端还会把它折叠成 0——
/// <b>把读不到的功耗上限显示成 0 W 比显示 <c>--</c> 危险得多</b>：前者会被当成真实的 0 瓦上限。
/// </para>
/// <para>
/// <see cref="AutoApplyOnBoot"/> 同理显式输出 <c>null</c>：它是自动恢复开关的<b>初值</b>，
/// null（无记录）与 false（明确关闭）在 UI 上必须是两个状态——"未知"不许被渲染成"已关闭"，
/// 否则用户以为关着的功能实际会在下次开机改写硬件。
/// </para>
/// <para>
/// <see cref="ChannelKind"/> 表达的是"读数来自哪条通道"，与 <c>ProbeAsync</c> 的可写结论正交：
/// G5 判 No-Go 之后通道依旧可以读（PM table），只是不能写。把两者混在一个字段里，
/// UI 就不得不根据可写性去猜读数是否可信。
/// </para>
/// </remarks>
public sealed record PowerReadDto(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? StapmW,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? PptSlowW,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? PptFastW,
    string ChannelKind,
    bool IsSealed,
    DateTimeOffset At,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool? AutoApplyOnBoot = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PowerVerification? Verification { get; init; }

    /// <summary>把领域快照投影成线上形态。</summary>
    /// <param name="snapshot">适配器读到的快照（三个分量允许为 <c>null</c>）。</param>
    /// <param name="channelKind">读通道标识（由装配点给出，非空）。</param>
    /// <param name="isSealed">本轮写是否已封印（P-5）。</param>
    /// <param name="autoApplyOnBoot">开机自动恢复偏好；<c>null</c> = 无记录（装配点读偏好文件）。</param>
    public static PowerReadDto ToDto(PowerLimitSnapshot snapshot, string channelKind, bool isSealed, bool? autoApplyOnBoot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(channelKind);

        return new PowerReadDto(
            snapshot.StapmW,
            snapshot.PptSlowW,
            snapshot.PptFastW,
            channelKind,
            isSealed,
            snapshot.At,
            autoApplyOnBoot) { Verification = snapshot.Verification };
    }
}

/// <summary>
/// 功耗通道探测结果（只读 op <c>power.probe</c>，B3a-1）。
/// </summary>
/// <param name="IsWritable">本机此刻是否允许写功耗上限（<see cref="IPowerLimitProvider.ProbeAsync"/> 的结论）。</param>
/// <param name="MinW">可写窗口下界（W）；<b><see cref="IsWritable"/> 为 <c>false</c> 时必须为 <c>null</c></b>。</param>
/// <param name="MaxW">可写窗口上界（W）；<see cref="IsWritable"/> 为 <c>false</c> 时必须为 <c>null</c>。</param>
/// <param name="ChannelKind">被探测的写入通道标识（例如 <c>smu-unverified</c>），用于诊断。</param>
/// <remarks>
/// <para>
/// <b>为什么不并进 <c>power.read</c></b>：<c>power.read</c> 是 1 Hz 采样通道，而端口契约明确
/// <see cref="IPowerLimitProvider.ProbeAsync"/> <b>不得缓存</b>（通道可用性随 BIOS / 驱动 / 安全启动
/// 状态变化），它还要过写门评估并读一次快照。每秒探一次既违背"不得缓存"，也把写门评估拖进采样节拍；
/// 而 UI 只在进页 / 连接建立 / 应用后各需要一次——独立 op 才是两者的正确节奏。
/// </para>
/// <para>
/// <b>为什么不可写时两个区间字段必须为 <c>null</c></b>：UI 靠 <see cref="IsWritable"/> 决定画不画滑块、
/// 靠 MinW/MaxW 决定滑块范围。不可写却报一个范围时，弱类型客户端会把范围画出来，用户拖到底才发现
/// 写不进去。这条不变式在 <see cref="ToDto"/> 里<b>强制</b>执行，不依赖实现方自律。
/// </para>
/// </remarks>
public sealed record PowerProbeDto(
    bool IsWritable,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? MinW,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? MaxW,
    string ChannelKind)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? SustainedMaxW { get; init; }

    /// <summary>投影一次探测结果，并把"不可写 ⇒ 无区间"钉成结构事实。</summary>
    /// <param name="info">适配器的探测结论。</param>
    /// <exception cref="ArgumentNullException"><paramref name="info"/> 为 null。</exception>
    public static PowerProbeDto ToDto(PowerLimitInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);

        // 强制置 null 而不是信任实现方：某个探针适配器在只读分支里填了默认 30/70，
        // 在 UI 上表现为"滑块能拖但写不动"，比"没有滑块"难查得多。
        return info.IsWritable
            ? new PowerProbeDto(true, info.MinW, info.MaxW, info.ChannelKind) { SustainedMaxW = info.SustainedMaxW }
            : new PowerProbeDto(false, null, null, info.ChannelKind);
    }
}

/// <summary>
/// 租约申请结果（SDS §4.4.4 <c>lease.acquire</c>：<c>holder:"self"|"other", ttlMs, expiresAt, holderSessionId</c>）。
/// </summary>
/// <param name="Holder">相对调用方的持有者标识。</param>
/// <param name="TtlMs">租约总时长（15000）。</param>
/// <param name="ExpiresAt">到期时刻（UTC）。</param>
/// <param name="HolderSessionId">持有者会话号。</param>
/// <remarks>
/// <para>
/// <b>本类型的存在意义就是"没有 Token"</b>（M4-A 移交项）。
/// <see cref="LeaseResult"/> 带一个内部使用的 <c>Token</c> 字段，
/// 而 <c>System.Text.Json</c> 会把 record 的<b>全部</b>公共属性写进报文——
/// 直接把 <see cref="LeaseResult"/> 丢进 <c>data</c> 等于把服务端凭证发给客户端：
/// 任何截获响应的人都能替持有者续租或释放租约。
/// </para>
/// <para>
/// 因此<b>禁止</b>在协议层出现 <c>data: leaseResult</c> 这种写法；一切租约响应都必须经
/// <see cref="ToDto(LeaseResult)"/>。测试用一个反射遍历断言"这个类型里没有任何名字含 token 的属性"，
/// 以及"整个 Protocol 命名空间下（除 hello 的会话令牌外）没有 token 字段"。
/// </para>
/// </remarks>
public sealed record LeaseAcquireDto(string Holder, int TtlMs, DateTimeOffset ExpiresAt, int HolderSessionId)
{
    /// <summary>投影租约结果，<b>丢弃 <see cref="LeaseResult.Token"/></b>。</summary>
    public static LeaseAcquireDto ToDto(LeaseResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return new LeaseAcquireDto(result.Holder, result.TtlMs, result.ExpiresAt, result.HolderSessionId);
    }
}

/// <summary>续租结果（SDS §4.4.4 <c>lease.renew</c>：<c>ttlMs, expiresAt</c>）。</summary>
/// <param name="TtlMs">租约总时长（15000）。</param>
/// <param name="ExpiresAt">新的到期时刻（UTC）。</param>
public sealed record LeaseRenewDto(int TtlMs, DateTimeOffset ExpiresAt)
{
    /// <summary>投影续租结果。</summary>
    public static LeaseRenewDto ToDto(LeaseResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return new LeaseRenewDto(result.TtlMs, result.ExpiresAt);
    }
}

/// <summary>
/// <c>hello</c> 的成功响应（SDS §4.4.2：
/// <c>sessionToken, serverPid, serverStartTime, protocolVersion, stateVersion</c>）。
/// </summary>
/// <param name="SessionToken">
/// 会话令牌（base64 16 B），后续请求的 <c>auth</c>。<b>这是唯一允许出现在报文里的令牌</b>：
/// 它的用途就是让客户端证明"我是刚才验过签的那个连接"，且只在服务端内存里与连接绑定。
/// 注意它与租约 token 是<b>两种不同东西</b>，见 <see cref="LeaseAcquireDto"/>。
/// </param>
/// <param name="ServerPid">服务端进程号（客户端用它做 <c>GetNamedPipeServerProcessId</c> 交叉校验，SDS §4.4.5）。</param>
/// <param name="ServerStartTime">服务端启动时刻：客户端用它识别"同 PID 的新进程"（防 PID 复用）。</param>
/// <param name="ProtocolVersion">协议版本。</param>
/// <param name="StateVersion">握手时刻的状态版本，客户端据此判断要不要立刻 <c>state.get</c>。</param>
public sealed record HelloDto(
    string SessionToken,
    int ServerPid,
    DateTimeOffset ServerStartTime,
    int ProtocolVersion,
    long StateVersion);

/// <summary>机器级设置（SDS §4.4.4 <c>settings.get</c>：<c>settings{}</c>）。</summary>
/// <param name="Settings">
/// 设置内容（原样透传的 JSON 对象，服务端不解释字段语义——那是 UI 与 M4-C 的约定）。
/// 用 <see cref="JsonElement"/> 而不是强类型：设置项会随版本增加，
/// 而"服务端不认识新字段就丢"会让"旧服务 + 新 UI"组合静默丢失用户设置。
/// </param>
public sealed record SettingsDto(JsonElement Settings);

/// <summary>只有 <c>ok</c> 位的响应数据（SDS §4.4.4 的 <c>fan.default</c> 与 <c>lease.release</c>）。</summary>
/// <param name="Ok">是否成功。</param>
/// <remarks>
/// 这两个 op 的 <c>data</c> 里只有一个 <c>ok</c>，与信封的 <c>ok</c> 重复——但 SDS 是这么写的，
/// 且它承载不同的语义：信封的 <c>ok</c> 回答"请求被处理了吗"，
/// 数据的 <c>ok</c> 回答"动作生效了吗"（例如 <c>fan.default</c> 交还固件失败时前者真、后者假）。
/// </remarks>
public sealed record OkDto(bool Ok);

/// <summary>
/// 写类 op（<c>fan.default</c>）的响应数据：<c>ok</c> + <c>effective</c>（M4-B 修订 A8）。
/// </summary>
/// <param name="Ok">动作是否成功。</param>
/// <param name="Effective">
/// 是否真的改变了硬件。语义与 <see cref="DutyWriteResultDto.Effective"/> 一致：
/// <c>ok=false, code=AuditUnavailable, effective=true</c> = 已生效但未入审计。
/// </param>
/// <remarks>
/// 单独一个类型而不是往 <see cref="OkDto"/> 加字段：<see cref="OkDto"/> 还被
/// <c>lease.release</c> 用着，而租约释放没有"是否生效"这回事——加一个恒为 <c>true</c> 的字段
/// 只会让 UI 多一个永远不会为假的分支。
/// </remarks>
public sealed record WriteAckDto(bool Ok, bool Effective);

/// <summary>
/// <c>fan.preset</c> 的响应数据（SDS #109：<c>level, applied, effective</c>）。
/// </summary>
/// <param name="Level">回显请求的协议词（<c>silent</c>/<c>balanced</c>/<c>performance</c>）；
/// 领域稳定键（<c>quiet</c>/<c>standard</c>/<c>aggressive</c>，SDS #106）只在服务端内部与审计使用，
/// 不上线——UI 的三档词表是协议词，回显另一套词表会逼 UI 再维护一张映射表。</param>
/// <param name="Applied">
/// 首拍实际下发的占空比（%），口径与 <c>fan.set.applied</c> 一致（可能被限斜率/量化夹过）；
/// 温度无效（求不出首拍档位）时为 <c>null</c>——"没写"不是一个占空比数值，不得编造。
/// </param>
/// <param name="Effective">首拍写后读回（%），口径与 <c>fan.set.readback</c> 一致；
/// 读不到或未写时为 <c>null</c>。此时预设已装入 1 Hz 路径，温度恢复后自动应用。</param>
public sealed record FanPresetDto(string Level, double? Applied, double? Effective);

/// <summary>
/// <c>fan.curve</c> 的响应数据（SDS #111：<c>applied, effective</c>）。
/// </summary>
/// <param name="Applied">
/// 首拍实际下发的占空比（%），口径与 <c>fan.preset.applied</c> 完全一致（首拍 = 当前关键温度代入
/// 用户曲线后的求值结果，再经适配器限斜率/量化）；无有效温度（求不出首拍档位）时为 <c>null</c>——
/// "没写"不是数值。
/// </param>
/// <param name="Effective">首拍写后读回（%）；未写或读不到时为 <c>null</c>。
/// 此时曲线已装入 1 Hz 路径，温度恢复后自动应用。</param>
/// <remarks>
/// <b>为什么不复用 <see cref="FanPresetDto"/></b>：那个 DTO 的第一个字段是 <c>level</c>
/// （协议词回显），自定义曲线没有"档位"这个概念；往里塞一个恒为 <c>null</c> 的 level
/// 会给 UI 造一个永远不进的分支，也让 <c>fan.preset</c> 的三字段契约随本 op 一起变形。
/// </remarks>
public sealed record FanCurveDto(double? Applied, double? Effective);

/// <summary>
/// <c>fan.curve</c> 参数不合法的 <c>data.reason</c>（固定词表，SDS #111）。
/// </summary>
/// <param name="Reason">
/// 固定词表串（服务端 <c>CurveReasons</c> 的全集）：
/// <c>curve:point-count</c> / <c>curve:not-finite</c> / <c>curve:temp-order</c> /
/// <c>curve:duty-range</c> / <c>curve:duty-floor</c> / <c>curve:duty-decreasing</c> /
/// <c>curve:slope</c> / <c>curve:first-temp</c> / <c>curve:last-point</c> / <c>curve:args</c>。
/// 词表之外的串不出现：客户端据此显示可行动的人话，服务端不把内部错误文本（例如
/// <see cref="AOOSTAR.Domain.FanCurve"/> 抛出的中文长句）带上线。
/// </param>
/// <remarks>
/// 复用 <see cref="TakeoverFailureDto"/> 的形状但<b>不</b>复用类型：那个类型的 reason 词表是
/// 控制准入词（<c>missing:*</c> 等），两者的"允许出现的串"不同，混用会让任一方的词表收紧
/// 变成另一方的静默行为改变。
/// </remarks>
public sealed record FanCurveRejectionDto(string Reason);

/// <summary>
/// <c>gpu.rescan</c> 的响应数据：重扫后的两个计数。
/// </summary>
/// <param name="Adapters">
/// 重扫后事实汇集里的 GPU 适配器数。<b>它是"刷新后有几张卡"的唯一答案</b>——客户端不必
/// （也不该）用一次 <c>sense.read</c> 的条数去反推：那份列表属于采样节拍，可能比这次重扫更旧。
/// </param>
/// <param name="Hardware">
/// 重开后 LHM 顶层硬件对象数（本机实测约 55 个）。它只用于诊断："适配器 0 张"到底是
/// "树里没有 GPU"还是"树根本没建起来"，靠这个数字能一眼分开。
/// </param>
/// <remarks>
/// 只放两个整数、不放适配器明细：明细已经在 <c>sense.read.gpuAdapters</c> 里，复制一份必然会出现
/// "刷新响应说 3 张、列表只有 2 张"的两套真相；客户端拿到计数后再取一帧即可。
/// </remarks>
public sealed record GpuRescanDto(int Adapters, int Hardware);

/// <summary>
/// <c>smart.detail</c> 的请求参数（SDS §3.1）。
/// </summary>
/// <param name="Serial">
/// 盘的序列号（<b>首选</b>匹配键）。解析出 SN 时按它精确匹配，置信度最高。
/// 桥接盘 / 部分 SATA 盘无 SN，此时客户端只带 <paramref name="model"/>。
/// </param>
/// <param name="Model">盘的型号（次选匹配键，规范化后相等或前缀匹配，命中的响应 <c>serialMatched=false</c>）。</param>
/// <remarks>
/// <para>
/// <b>为什么没有 <c>diskNumber</c></b>：<c>storage.N</c> 是 LHM 硬件名排序的结果，
/// 与 <c>\\.\PhysicalDriveN</c> 不是同一套编号。让客户端传序号，服务端就只能"按序号取第 N 块"，
/// 一旦两套编号错位就会把<b>另一块盘</b>的 SMART 当成本盘展示——而界面上完全看不出来。
/// 用 SN/Model 匹配时"没匹配上"会变成一个明确的失败（<see cref="ErrorCode.CdiNoMatch"/>），
/// 错配没有藏身之处。
/// </para>
/// <para>
/// 两个字段都可为 <c>null</c>，但<b>不得同时为 null</b>：那是"不指定盘"的请求，
/// 服务端无法回答"你想看哪一块"，因此按 <see cref="RequestRejection.Malformed"/> 拒绝
/// （不猜"第 1 块"——SDS §3.2 只允许"单盘且 Model 匹配"时取第 1 块）。
/// </para>
/// </remarks>
public sealed record SmartDetailArgs(string? Serial, string? Model);

/// <summary>
/// SMART 属性表的一行（SDS 2026-11-24-smart-attr-table §2，<c>smart.detail</c> 的 <c>attributes[]</c>）。
/// </summary>
/// <param name="Id">属性 ID（两位十六进制大写，如 <c>0D</c>；原样显示）。</param>
/// <param name="Name">属性名（CDI 原文，不翻译）。</param>
/// <param name="Value">原始值（<b>十进制</b>；换算已在解析层完成，UI 只做显示）。</param>
public sealed record SmartAttributeDto(string Id, string Name, long Value);

/// <summary>
/// <c>smart.detail</c> 的成功响应（SDS §3.1 的 <c>detail</c>，全部字段可 <c>null</c>）。
/// </summary>
/// <param name="SerialMatched">
/// 本次结论是否由 <b>SN 精确匹配</b>得出（<c>true</c>）还是退化为 Model 匹配（<c>false</c>）。
/// <b>恒出现在线路上</b>（bool 不经 null 省略）：UI 用它决定要不要给"可能不是这块盘"的提示。
/// </param>
/// <param name="Model">型号（CDI 原样输出，已 Trim）。</param>
/// <param name="Firmware">固件版本。</param>
/// <param name="Serial">
/// 序列号。<b>回显值的用途是让 UI/取证脚本与 CDI 文本逐字段比对</b>，不是新增的匹配依据——
/// 它已经落了审计（只记"是否命中"布尔，不记 SN 本身）。
/// </param>
/// <param name="Interface">接口类型（CDI 原样输出，例如 <c>NVM Express</c> / <c>Serial ATA</c>）。</param>
/// <param name="PowerOnHours">通电时间（小时）。</param>
/// <param name="PowerCycles">通电次数。</param>
/// <param name="HostReadBytes">主机读取总量（<b>字节</b>，已按 KB/MB/GB/TB 换算归一；不是"GB 数值"）。</param>
/// <param name="HostWrittenBytes">主机写入总量（字节，同上）。</param>
/// <param name="TemperatureCelsius">当前温度（℃，多温度行取主温度行）。</param>
/// <param name="HealthLabel">健康状态文本（CDI 原文，例如 <c>Good</c> / <c>良好</c>；不翻译）。</param>
/// <param name="HealthPercent">健康状态百分比（CDI 的 <c>Good (100 %)</c> 里的 100）。</param>
/// <param name="LifeRemainingPercent">
/// 寿命<b>剩余</b>百分比（SDS v0.3 N3）。当前与 <paramref name="HealthPercent"/> 同源，
/// 但<b>语义不同</b>：UI 写 <c>PercentageUsed = 100 − lifeRemainingPercent</c>，
/// 而"健康状态"是给用户看的标签。只有解析出百分比时才填（纯文本健康态如 SATA「良好」→ <c>null</c>）。
/// </param>
/// <param name="UnsafeShutdowns">不安全关机次数（SMART 属性表 0D）。</param>
/// <param name="MediaErrors">介质与数据完整性错误（SMART 属性表 0E）。</param>
/// <param name="Attributes">
/// 完整 SMART 属性表（SDS 2026-11-24-smart-attr-table §2）。追加在末位且<b>可选</b>——
/// 与 <see cref="GpuAdapterInfo.Id"/> 同理：纯增益字段加在中间会改变既有构造点的位置参数。
/// 报告里没有 S.M.A.R.T. 段时为 <c>null</c>（线路上省略，与其他可空字段同约定）。
/// </param>
/// <remarks>
/// <para>
/// <b>为什么可空字段不强制输出 <c>null</c></b>：与 <see cref="ReadingDto.Value"/> 不同，
/// 本 DTO 的字段集合是固定契约，客户端反序列化后"字段缺失"与"字段为 null"得到同一个值，
/// 不存在"这个版本还没有这个字段"的歧义；省略只是让报文更短。UI 的口径是
/// <c>null → 显示「—」</c>，不得折叠成 0（把读不到的通电时间显示成 0 小时是谎报）。
/// </para>
/// <para>
/// <b>字节而不是 GB</b>：单位换算只在服务端做一次（KB/MB/GB/TB 的进制与四舍五入规则在解析器里），
/// 线上传原始字节数，UI 按显示习惯自行格式化——否则"服务端按 1000 换算、UI 按 1024 显示"
/// 会出现 7% 的静默偏差。
/// </para>
/// </remarks>
public sealed record SmartDetailData(
    bool SerialMatched,
    string? Model,
    string? Firmware,
    string? Serial,
    string? Interface,
    long? PowerOnHours,
    long? PowerCycles,
    long? HostReadBytes,
    long? HostWrittenBytes,
    double? TemperatureCelsius,
    string? HealthLabel,
    int? HealthPercent,
    int? LifeRemainingPercent,
    long? UnsafeShutdowns = null,
    long? MediaErrors = null,
    SmartAttributeDto[]? Attributes = null,
    // 2026-12-01：当前链路速率（CDI「传输模式」原样，如 "PCIe 4.0 x4 | PCIe 4.0 x4"）。
    // 追加在末尾：既有位置参数与老服务端都不受影响（缺席即 null）。
    string? TransferMode = null);
