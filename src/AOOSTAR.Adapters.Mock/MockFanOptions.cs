using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Adapters.Mock;

/// <summary>
/// Mock 风扇通道的物理描述：原始值域、固件当前占空比、是否有转速反馈、是否物理可写。
/// </summary>
/// <remarks>
/// <see cref="FirmwareDutyPercent"/> 是「固件此刻的占空比」也是「<c>SetDefault</c> 之后读回的值」：
/// 目标机上 Control #1 出厂就是 50 %，交还固件后读回仍是 50 %——
/// 如果 Mock 把默认值写成 0，就掩盖了「回退后读回校验」最容易踩的错（读到 0 被当成写失败）。
/// </remarks>
public sealed class MockFanChannel
{
    /// <summary>LHM ControlIndex（不是 tach 序号）。</summary>
    public required int ControlIndex { get; init; }

    /// <summary>硬件侧名称，例如 <c>Fan Control #1</c>。</summary>
    public required string ControlName { get; init; }

    /// <summary>与之对应的转速通道序号；<c>null</c> = 无任何转速通道可对应。</summary>
    public int? TachIndex { get; init; }

    /// <summary>转速通道名称；无对应时为 <see cref="string.Empty"/>。</summary>
    public string TachName { get; init; } = string.Empty;

    /// <summary>软件占空比窗口下界（百分比）。</summary>
    public int RawMin { get; init; }

    /// <summary>
    /// 软件占空比窗口上界（<b>百分比</b>，默认 100）。
    /// </summary>
    /// <remarks>
    /// 曾经默认 255（8 位寄存器的原始上限），但 <see cref="AOOSTAR.Domain.Ports.FanChannel.RawMin"/>/
    /// <c>RawMax</c> 的语义是「百分比窗口」：SuperIO 路径上 LHM 用 <c>new Control(sensor, settings, 0, 100)</c>
    /// 构造，真机恒报 0/100。Mock 报 0..255 会让 UI 在 Mock 与真机上看到两套口径
    /// （同一个占空比显示成两个数），而这正是「Mock 与真机不一致」最容易被忽视的一种。
    /// </remarks>
    public int RawMax { get; init; } = 100;

    /// <summary>固件当前占空比（百分比）；<c>null</c> = 硬件不报值（LHM 读控返回 null 的通道）。</summary>
    public double? FirmwareDutyPercent { get; init; }

    /// <summary>该通道物理上是否可写。用于复现「只有部分通道可写」。</summary>
    public bool Writable { get; set; } = true;

    internal FanChannel ToFanChannel() =>
        new(ControlIndex, ControlName, TachIndex, TachName, RawMin, RawMax);
}

/// <summary>
/// Mock 风扇控制的可注入形态。
/// </summary>
/// <remarks>
/// 默认实例是 <see cref="MeasuredShape"/>（G-FLIP 实测形态）；<see cref="WritableShape"/> 才是
/// 「验过门、可以开放手动控制」的形态。<b>两个都要保留</b>：前者证明「有通道但不可写」能被如实报出，
/// 后者才是契约里可写断言的适用对象。
/// </remarks>
public sealed class MockFanOptions
{
    /// <summary>通道列表（至少一个，ControlIndex 不得重复，RawMin &lt; RawMax）。</summary>
    public List<MockFanChannel> Channels { get; init; } = [];

    /// <summary>允许下发的占空比下界（百分比）。</summary>
    public double MinPercent { get; init; }

    /// <summary>允许下发的占空比上界（百分比）。</summary>
    public double MaxPercent { get; init; } = 100;

    /// <summary>写入直接失败（不下发），返回 <see cref="WriteFailureCode"/>。</summary>
    public bool WriteFails { get; set; }

    /// <summary>写入失败时返回的码：设备层失败用 <see cref="ErrorCode.DriverUnavailable"/>，
    /// 写后校验失败用 <see cref="ErrorCode.WriteVerifyFailed"/>。</summary>
    public ErrorCode WriteFailureCode { get; set; } = ErrorCode.WriteVerifyFailed;

    /// <summary>写「成功」但硬件不生效（读回仍是旧值）——复现被抢占/固件接管留下的残留值。</summary>
    public bool WritesIgnored { get; set; }

    /// <summary>
    /// 读回偏差注入（百分点）。读回值 = 量化(实际值 + 偏差)，两个方向都会被 1/255 的步长量化，
    /// 因此「偏差 2.5 判失败、偏差 0.3 判成功」这种边界可以稳定复现。
    /// </summary>
    public double ReadbackDriftPercent { get; set; }

    /// <summary>强制 <see cref="FanControlInfo.ControlMode"/> 为该值（复现「ControlMode 非 Software」）。
    /// 置位后写入不再改变 ControlMode。</summary>
    public string? ControlModeOverride { get; set; }

    /// <summary>
    /// G-FLIP 实测形态：4 个 control 通道、<b>只有 #1 有值（50 %）</b>、2 路 tach（Fan#2 / Fan#3）
    /// 与 control 编号不对称，<b>没有任何 control 能映射到 tach</b> → 不可写（SDS §3.3 规则 4）。
    /// </summary>
    public static MockFanOptions MeasuredShape() => new()
    {
        Channels =
        [
            new() { ControlIndex = 0, ControlName = "Fan Control #1", FirmwareDutyPercent = 50 },
            new() { ControlIndex = 1, ControlName = "Fan Control #2" },
            new() { ControlIndex = 2, ControlName = "Fan Control #3" },
            new() { ControlIndex = 3, ControlName = "Fan Control #4" },
        ],
    };

    /// <summary>
    /// 可写形态：2 个通道，各自有对应的转速通道（<c>TachIndex</c> 非 null）→ <c>IsWritable = true</c>。
    /// 契约测试基类用这个形态，因为它才满足「有转速反馈才允许手动」这条前提。
    /// </summary>
    public static MockFanOptions WritableShape() => new()
    {
        Channels =
        [
            new() { ControlIndex = 0, ControlName = "Fan Control #1", TachIndex = 0, TachName = "Fan #1", FirmwareDutyPercent = 50 },
            new() { ControlIndex = 1, ControlName = "Fan Control #2", TachIndex = 1, TachName = "Fan #2", FirmwareDutyPercent = 60 },
        ],
    };
}
