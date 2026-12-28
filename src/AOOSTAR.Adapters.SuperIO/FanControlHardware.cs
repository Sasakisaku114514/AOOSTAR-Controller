using AOOSTAR.Infrastructure.Devices;

namespace AOOSTAR.Adapters.SuperIO;

public enum StartupFanState { Automatic, InheritedDuty, Unavailable }

/// <summary>
/// 一个风扇控制通道当前的寄存器模式。
/// </summary>
/// <remarks>
/// <b>存在的理由</b>：上层只关心两件事——现在写进去的值会不会被固件覆盖，以及回退后有没有真的交还固件
/// （见 <see cref="AOOSTAR.Domain.Ports.FanControlModes"/>）。因此这里只区分「固件控制 / 软件控制 / 判不了」，
/// 不去镜像 LHM 内部模式的全部细节。枚举值与 <c>LibreHardwareMonitor.Hardware.ControlMode</c> 一一对应，
/// 由桥接层做一次显式映射——<b>不让 LHM 枚举泄漏到本层</b>，否则 CI 上没有驱动的机器连「通道模式怎么汇总」
/// 这段纯逻辑都跑不了。
/// </remarks>
public enum FanChannelMode
{
    /// <summary>驱动/硬件没有给出模式（例如寄存器不可读）。</summary>
    Undefined = 0,

    /// <summary>软件（本产品）控制：写入的值会被保留，读回可信。</summary>
    Software = 1,

    /// <summary>固件控制：写入会被固件覆盖，这是回退后的目标态。</summary>
    Default = 2,
}

/// <summary>一个可写的风扇控制通道（<b>不含任何 LHM 类型</b>）。</summary>
/// <remarks>
/// <para>
/// 这层抽象的唯一目的是让「校验顺序 → 限斜率 → 写 → 读回 → 容差判定」可以在无驱动、无硬件的 CI 上
/// 逐条断言（SDS §4.2 / §3.3 规则 2）。所有 LHM 语句都收在 <c>LhmFanControlHardwareSession</c> 里。
/// </para>
/// <para>
/// <b>实现者义务</b>：<see cref="CurrentPercent"/> 必须是<b>硬件读回</b>，不是「上次写了多少」的缓存。
/// LHM 的 <c>IControl.SoftwareValue</c> 正是后者，拿它当读回等于「写完就报 Ok」，
/// 会让 M4 的写失败滑窗（3 次 / 5 min）永远不触发。
/// </para>
/// </remarks>
public interface IFanControlChannel
{
    /// <summary>Immediately return to automatic mode on failed feedback.</summary>
    bool RollbackOnFailure => false;

    /// <summary>LHM ControlIndex（全系统唯一的键，SDS §4.2）。<b>不得</b>用枚举顺序当索引。</summary>
    int ControlIndex { get; }

    /// <summary>硬件侧通道名，仅供日志与诊断；不得参与逻辑判断（会随驱动版本变）。</summary>
    string ControlName { get; }

    /// <summary>
    /// 与之对应的转速通道序号；<c>null</c> = 没有转速反馈。
    /// </summary>
    /// <remarks>
    /// 这个值<b>只能</b>来自显式声明的 per-SKU 映射表（<see cref="SuperIoFanChannelMap"/>，
    /// 在桥接层注入并由桥接层解析成名字），不能按「control i ↔ tach i」猜——目标机 control 有 4 路、
    /// tach 只有 #2/#3 两路，编号本来就不对称。<see cref="AOOSTAR.Domain.Ports.IFanControlProvider"/>
    /// 只看这个属性，看不见映射表本身。
    /// </remarks>
    int? TachIndex { get; }

    /// <summary>转速通道名；<see cref="TachIndex"/> 为 <c>null</c> 时为空串。</summary>
    string TachName { get; }

    /// <summary>
    /// 软件占空比窗口下界（百分比）。
    /// </summary>
    /// <remarks>
    /// SuperIO 路径上 LHM 用 <c>new Control(sensor, settings, 0, 100)</c> 构造控制对象，
    /// 因此 <c>MinSoftwareValue</c>/<c>MaxSoftwareValue</c> <b>恒为百分比</b>（典型 0/100）。
    /// <c>_hasExtReg</c> 只影响「百分比 → 寄存器原始值」的映射精度（进而影响读回分辨率），
    /// 不改变这里的量程。
    /// </remarks>
    float MinSoftwareValue { get; }

    /// <summary>软件占空比窗口上界（百分比，典型 100）。量程说明见 <see cref="MinSoftwareValue"/>。</summary>
    float MaxSoftwareValue { get; }

    /// <summary>当前通道模式；用于探测汇总与「回退后是否真的交还固件」。</summary>
    FanChannelMode Mode { get; }

    /// <summary>硬件当前占空比（百分比）；<c>null</c> = 此刻不可读。</summary>
    /// <remarks>
    /// <c>null</c> 在 IT8613E 上是正常路径（PWM 寄存器 bit7=1 表示固件自动模式）；
    /// 写入后 bit7 被清零，同一通道随即变得可读。因此「先 null 后读得到」不是异常，
    /// 而「写完之后仍为 null」必须被判 <c>WriteVerifyFailed</c>（SDS §3.3 规则 2）。
    /// 读取前必须已调用 <see cref="IFanControlHardware.Refresh"/>，否则拿到的是上一帧缓存。
    /// </remarks>
    float? CurrentPercent { get; }

    /// <summary>按百分比（0..100）写软件占空比。<b>只能在设备门内调用</b>。</summary>
    void SetSoftware(float percent);

    /// <summary>交还固件控制（写 PWM 寄存器 bit7=1）。<b>只能</b>在设备门内、且必须幂等。</summary>
    void SetDefault();
}

/// <summary>
/// 承载若干控制通道的硬件对象（实测是 ITE IT8613E 的 SuperIO 子硬件）。
/// </summary>
/// <remarks>
/// <see cref="Refresh"/> 是关键约束的落点：LHM 的 <c>ISensor.Value</c> 是上次 <c>Update()</c> 的快照，
/// 而 SuperIO 是子硬件，<b>必须</b> <c>Update()</c> 承载 <c>IControl</c> 的那个对象本身
/// （刷父硬件不会向下传）。读回前忘记刷新 = 读到上一帧，写后校验会稳定地把正确写入判成不一致。
/// </remarks>
public interface IFanControlHardware
{
    /// <summary>硬件名（例如 <c>ITE IT8613E</c>），用于匹配 per-SKU 映射表与进日志。</summary>
    string HardwareName { get; }

    /// <summary>全部控制通道，按 <see cref="IFanControlChannel.ControlIndex"/> 升序且顺序稳定。</summary>
    /// <remarks>
    /// 顺序稳定是端口级硬约束：按枚举顺序当索引会让「写第 2 个风扇」在下次探测后指到别的通道，
    /// 这类错误只在目标机上复现，表现为「风扇偶尔抽风」。
    /// </remarks>
    IReadOnlyList<IFanControlChannel> Channels { get; }

    /// <summary>刷新硬件读数。<b>每次读回之前必须调用</b>；只在设备门内使用。</summary>
    void Refresh();
}

/// <summary>在设备门内执行「一次完整的硬件交互」的会话（写 + 读回必须在同一次占用内完成）。</summary>
/// <remarks>
/// <para>
/// 为什么不是直接暴露 <see cref="IFanControlHardware"/>：活句柄不能跨门使用。把「取硬件 → op」合成
/// 一个入口，才能保证 <see cref="AOOSTAR.Domain.Ports.IFanControlProvider.SetDutyAsync"/> 的写与读回之间不会插进一次回退
/// （SDS §5.1 义务 2：读回判定只认硬件读回值，不能依赖「本次写是否被抢占」）。
/// </para>
/// <para>
/// <b>异常语义</b>：找不到控制硬件 → 抛 LHM 层的 <c>ControlHardwareUnavailableException</c>；
/// 门忙 / 被抢占 → <see cref="AOOSTAR.Infrastructure.Devices.DeviceAccessException"/> 家族；
/// 其余硬件异常原样穿透。收敛成 <see cref="AOOSTAR.Domain.ErrorCode"/> 是 provider 的职责，
/// 会话层不吞异常——吞掉就没有写失败滑窗可计数了（SDS §3.3 规则 5）。
/// </para>
/// </remarks>
public interface IFanControlHardwareSession
{
    /// <summary>在设备门内对控制硬件执行 <paramref name="op"/>。</summary>
    /// <param name="op">要执行的操作；形参的存活期仅限本次调用。</param>
    /// <param name="priority">门优先级：探测/读回用 <see cref="DeviceOpPriority.Sample"/>，写用 <see cref="DeviceOpPriority.Write"/>，回退用 <see cref="DeviceOpPriority.Fallback"/>。</param>
    /// <param name="ct">调用方取消令牌。</param>
    Task<T> ExecuteAsync<T>(Func<IFanControlHardware, T> op, DeviceOpPriority priority, CancellationToken ct);
}
