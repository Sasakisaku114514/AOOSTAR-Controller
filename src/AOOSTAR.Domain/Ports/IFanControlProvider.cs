namespace AOOSTAR.Domain.Ports;

/// <summary>
/// 一个可控风扇通道（SDS §4.2）。
/// </summary>
/// <param name="ControlIndex">
/// <b>恒为 LHM 的 ControlIndex</b>，不是 tach 序号。全系统只用这一个编号当键，
/// 映射关系由 P0-R1 的映射表给出（SDS §4.2 约定）。
/// </param>
/// <param name="ControlName">硬件侧名称，仅供日志与诊断；不得参与任何逻辑判断（会随驱动版本变）。</param>
/// <param name="TachIndex">
/// 与之对应的转速通道序号；<c>null</c> = <b>没有任何转速通道与之对应</b>。
/// 这条决定了 <see cref="FanControlInfo.IsWritable"/>：无转速反馈就无法验证写入是否生效，
/// 也就不能开放手动控制（SDS §3.3 规则 4）。
/// </param>
/// <param name="TachName">转速通道名称；<c>TachIndex == null</c> 时无意义。</param>
/// <param name="RawMin">
/// 该通道软件占空比窗口的下界（LHM <c>MinSoftwareValue</c>），<b>单位是百分比，不是寄存器原始量程</b>。
/// SuperIO 路径构造 LHM 的 <c>Control</c> 时就是 <c>0..100</c>，因此这里恒为百分比；
/// 实现如需寄存器原始值必须另开字段，不得把两种口径塞进同一个字段。
/// </param>
/// <param name="RawMax">该通道软件占空比窗口的上界（LHM <c>MaxSoftwareValue</c>，同为百分比）。必须大于 <paramref name="RawMin"/>。</param>
public sealed record FanChannel(
    int ControlIndex,
    string ControlName,
    int? TachIndex,
    string TachName,
    int RawMin,
    int RawMax);

/// <summary>
/// 探测结果（SDS §4.2）。
/// </summary>
/// <param name="IsWritable">
/// 是否允许进入手动控制。<b>当且仅当至少一个通道的 <see cref="FanChannel.TachIndex"/> 非 null</b>。
/// 这条不是「大概意思」，而是 SDS §3.3 规则 4 的可执行形式：没有转速反馈的通道集合等于空集合。
/// </param>
/// <param name="ControlMode">
/// 通道模式的汇总串，取值见 <see cref="FanControlModes"/>。
/// <b>三态聚合规则</b>：任一通道处于软件控制 → <see cref="FanControlModes.Software"/>；
/// 否则任一通道处于固件控制 → <see cref="FanControlModes.Default"/>；
/// 否则（全部通道模式未知，或根本没有通道）→ <see cref="FanControlModes.Unknown"/>。
/// <b>不得</b>把「一个都没判定出来」汇总成 <see cref="FanControlModes.Default"/>：
/// 回退读回校验用 <c>ControlMode != Software</c> 判成功，把「不知道」报成「已交还固件」
/// 等于让安全校验永远通过。
/// </param>
/// <param name="MinPercent">
/// 允许下发的占空比下界（百分比）。<b>实现必须把它夹到 ≥ 1</b>：0 % 是停转，即散热系统失效态，
/// 不是「一个合法的占空比」——这是绝对安全下界，不是可配置策略，即便硬件自己说能接受 0。
/// 多通道窗口不一致时取<b>交集</b>：报一个「某些通道会拒绝」的窗口，会让上层把合法写入当成随机失败。
/// </param>
/// <param name="MaxPercent">允许下发的占空比上界（百分比）。必须大于 <paramref name="MinPercent"/>。</param>
/// <param name="Channels">
/// <b>全部</b>探测到的通道——包括不可写的、无转速的。<b>不得</b>因为 <paramref name="IsWritable"/> 为
/// false 就少报通道：能力清单与诊断页需要如实呈现「有 4 个控制但一路都验不了」这一事实，
/// 否则用户看到的是「没有风扇」而不是「风扇不可控」。
/// </param>
public sealed record FanControlInfo(
    bool IsWritable,
    string ControlMode,
    double MinPercent,
    double MaxPercent,
    IReadOnlyList<FanChannel> Channels);

/// <summary>
/// 一次占空比写入的结果（SDS §4.2）。
/// </summary>
/// <param name="Code">
/// 结果码。成功 ⇔ <see cref="ErrorCode.Ok"/>。写后读回偏差超出
/// <see cref="SafetyPolicy.ReadbackTolerancePercent"/> → <see cref="ErrorCode.ReadbackMismatch"/>；
/// 读回为 <c>null</c> → <see cref="ErrorCode.WriteVerifyFailed"/>（SDS §3.3 规则 2：读不到就是失败）。
/// </param>
/// <param name="AppliedPercent">
/// <b>实际下发</b>的占空比：经范围校验、限斜率与硬件量化（IT8613E 为 8 位，步长 ≈ 0.392 %）之后的值。
/// 请求 37 % 时这里是 36.86 %，不是 37 %——调用方的限斜率基线必须用这个值，否则每拍都会
/// 把量化误差当成「斜率越界」再修一次。<c>Code != Ok</c> 时该值表示「尝试下发的值」，不代表已生效。
/// </param>
/// <param name="ReadbackPercent">写后读回值；硬件不报值时 <c>null</c>（此时 <paramref name="Code"/> 必非 Ok）。</param>
public sealed record DutyWriteResult(ErrorCode Code, double AppliedPercent, double? ReadbackPercent);

/// <summary>
/// <see cref="FanControlInfo.ControlMode"/> 的取值定义。
/// </summary>
/// <remarks>
/// 只定义「能不能区分固件控制与软件控制」这一件事，不试图枚举驱动内部的全部模式串：
/// 上层只关心两件事——现在写进去的值会不会被固件覆盖，以及回退后有没有真的交还固件。
/// </remarks>
public static class FanControlModes
{
    /// <summary>至少一个通道处于软件（本产品）控制模式。</summary>
    public const string Software = "Software";

    /// <summary>全部通道处于固件控制模式（回退后的目标态）。</summary>
    public const string Default = "Default";

    /// <summary>无法判定。</summary>
    public const string Unknown = "Unknown";
}

/// <summary>
/// 风扇控制端口（SDS §4.2）。
/// </summary>
/// <remarks>
/// <para>
/// <b>错误传播约定</b>：运行期失败不抛异常，用 <see cref="ErrorCode"/> 返回；
/// 只有配置期错误（构造参数非法）才抛。写路径的任何异常穿透都会让 <c>ControlWorker</c>
/// 的写失败滑窗失去计数机会（SDS §3.3 规则 5），因此异常在适配器边界必须收敛。
/// </para>
/// <para>
/// <b>可覆盖语义（SDS §5.1 强制义务）</b>：设备访问门会软抢占正在执行的写，被抢占的写
/// 「可能已经把值写进硬件」。因此本端口的所有写必须满足：
/// ①副作用可被 <see cref="SetDefaultAsync"/> 覆盖，不存在「写到一半无法回退」的中间态；
/// ②读回判定只认硬件读回值，不依赖「本次写是否被抢占」。
/// </para>
/// <para>
/// 本端口<b>不做</b>租约、能力判定与限斜率：那些属于应用层/领域层。适配器只负责
/// 「校验范围 → 写 → 读回 → 按容差判定」，越界由这里返回 <see cref="ErrorCode.OutOfRange"/>。
/// </para>
/// </remarks>
public interface IFanControlProvider
{
    /// <summary>
    /// 探测通道与可写性。每次调用都必须重新读硬件状态（不得缓存），
    /// 因为固件可能在任意时刻接管控制权。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 探测失败（驱动不可用）时<b>返回空通道列表</b>而不是抛异常，由调用方把
    /// <c>FR-06.fan.read</c> 降级；<see cref="FanControlInfo.IsWritable"/> 此时为 false。
    /// </para>
    /// <para>
    /// <b>结果必须稳定</b>：连续调用时 <see cref="FanControlInfo.Channels"/> 的
    /// <c>ControlIndex</c> 集合与 <c>TachIndex</c> 映射必须完全一致。重新枚举导致编号漂移
    /// （例如按枚举顺序当索引）会让「写第 2 个风扇」在下一次探测后指到另一个风扇——
    /// 这类错误只在目标机上复现，而且表现为「风扇偶尔抽风」，极难定位。
    /// </para>
    /// </remarks>
    /// <exception cref="OperationCanceledException">取消。</exception>
    Task<FanControlInfo> ProbeAsync(CancellationToken ct);

    /// <summary>
    /// 写占空比并按容差判定（SDS §4.2 / §3.3 规则 2）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>校验顺序是契约的一部分</b>：①通道是否存在 → ②参数是否合法（范围 / NaN）→
    /// ③是否可写 → ④限斜率 → ⑤写 → 读回。
    /// 范围校验必须先于可写性：把「参数写错了」报成「硬件不可写」，会让调用方的 bug
    /// 在目标机上伪装成硬件限制，诊断方向直接跑偏。
    /// </para>
    /// <list type="number">
    /// <item><paramref name="percent"/> 超出 [<see cref="FanControlInfo.MinPercent"/>,
    /// <see cref="FanControlInfo.MaxPercent"/>] → <see cref="ErrorCode.OutOfRange"/>，<b>不下发</b>。</item>
    /// <item><c>NaN</c>/<c>Infinity</c> → <see cref="ErrorCode.OutOfRange"/>：NaN 参与比较恒为 false，
    /// 若放行会经 <c>Math.Clamp</c> 原样直达硬件（SDS §3.3 规则 4）。</item>
    /// <item>通道不存在 → <see cref="ErrorCode.ControlUnavailable"/>。</item>
    /// <item><b>不可写形态必须明确拒绝</b>：<see cref="FanControlInfo.IsWritable"/> 为 false，或该通道
    /// 物理不可写 → <see cref="ErrorCode.ControlUnavailable"/>（或 <see cref="ErrorCode.NotSupported"/>）。
    /// <b>不得静默成功</b>——没有转速反馈的写入无法验证，放行等于把「没验证」伪装成「已验证」。</item>
    /// <item>
    /// <b>限斜率（SDS §3.4）由适配器兜底</b>：控制环 1 Hz 固定节拍，故一次调用等价 1 s，
    /// 下发值不得超过「当前实际值 ± <c>FanLimits.MaxStepPerSecond</c>」，不做时间累积
    /// （累积由应用层按真实间隔负责，这里再算一遍就是双重限速）。
    /// 被夹住<b>不是失败</b>：返回 <see cref="ErrorCode.Ok"/> 并把夹后的值放进
    /// <see cref="DutyWriteResult.AppliedPercent"/>，调用方以它为下一拍基线。
    /// </item>
    /// <item>写后必须读回：<c>|readback - 实际下发值| &lt;= SafetyPolicy.ReadbackTolerancePercent</c>
    /// 判 <see cref="ErrorCode.Ok"/>；读回 <c>null</c> 或偏差超容差 → 非 Ok。
    /// <b>不得</b>「写完就报 Ok」——那会让写失败滑窗永远不触发。
    /// 比对对象是<b>实际下发值</b>而非原始请求：请求被限斜率夹过时，拿原始请求去比会每拍都报读回不一致。</item>
    /// <item>通道存在但硬件不报值（读回 <c>null</c>）→ <see cref="ErrorCode.WriteVerifyFailed"/>。</item>
    /// </list>
    /// </remarks>
    /// <exception cref="OperationCanceledException">取消。</exception>
    Task<DutyWriteResult> SetDutyAsync(int controlIndex, double percent, CancellationToken ct);

    /// <summary>
    /// 读当前实际占空比（百分比，已量化）。
    /// </summary>
    /// <returns>
    /// 通道存在 → 返回硬件当前值；硬件此刻报不出值 → <c>null</c>（<b>不得</b>用 0 兜底）。
    /// 通道不存在 → <c>null</c>。
    /// <para>
    /// 「未写过」不是返回 <c>null</c> 的理由：先 <see cref="ReadDutyAsync"/> 建立基线是 SDS §3.3
    /// 规则 3 的强制步骤，若未写过就读不到，限斜率将没有起点。
    /// </para>
    /// </returns>
    /// <exception cref="OperationCanceledException">取消。</exception>
    Task<double?> ReadDutyAsync(int controlIndex, CancellationToken ct);

    /// <summary>
    /// 交还固件控制（安全回退的执行原语，SDS §6.3）。
    /// </summary>
    /// <param name="controlIndex"><c>null</c> = 全部通道。</param>
    /// <remarks>
    /// <list type="bullet">
    /// <item><b>必须幂等</b>：回退动作会被重复执行（<c>Locked → Auto</c> 且锁存位为真时会补写一次），
    /// 重复调用不得报错、不得改变结果。</item>
    /// <item>成功后这些通道的 <see cref="FanControlInfo.ControlMode"/> 不得再是
    /// <see cref="FanControlModes.Software"/>。</item>
    /// <item>这是「被抢占的写」的兜底：任何残留值都必须能被它盖掉（SDS §5.1 义务 1/2）。</item>
    /// </list>
    /// </remarks>
    /// <exception cref="OperationCanceledException">取消。</exception>
    Task<ErrorCode> SetDefaultAsync(int? controlIndex, CancellationToken ct);

    /// <summary>
    /// 全部通道交还固件并释放资源（卸载 / 关机路径，SDS §5.4 / §6.4）。
    /// </summary>
    /// <remarks>
    /// 必须幂等：关机路径与卸载路径可能先后各调一次。重复调用返回 <see cref="ErrorCode.Ok"/>。
    /// </remarks>
    /// <exception cref="OperationCanceledException">取消。</exception>
    Task<ErrorCode> RestoreAllAsync(CancellationToken ct);
}
