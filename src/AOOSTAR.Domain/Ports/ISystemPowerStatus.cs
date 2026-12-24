namespace AOOSTAR.Domain.Ports;

/// <summary>
/// 系统供电状态端口（SDS §8.4）：只为回答「现在是 AC 还是电池」。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么单独成端口，而不是塞进 <see cref="IPowerLimitProvider"/></b>：供电状态与功耗通道是两件事——
/// 前者来自操作系统（<c>GetSystemPowerStatus</c>），后者来自 SMU。合进一个端口会让 Mock/适配器
/// 为了"AC 还是电池"被迫实现一套与硬件无关的状态机，也让 <b>P0-R3 未过的机器</b>无法独立测试 DC 门禁。
/// </para>
/// <para>
/// <b>为什么取值就用 Win32 的原始语义</b>：<c>ACLINE_STATUS</c> 是 0/1/255 三值，
/// 255 表示<b>未知</b>（某些虚拟机、部分 USB-C 供电拓扑读不出来）。若这里先折叠成 bool，
/// "未知"会被迫选边——而选成 "AC" 就等于在电池上写功耗。因此端口保留原始三值，
/// 由调用方按 fail-closed 解释：<b>只有明确等于 1 才算 AC</b>。
/// </para>
/// </remarks>
public interface ISystemPowerStatus
{
    /// <summary>
    /// <c>GetSystemPowerStatus().ACLineStatus</c>：<c>1</c>=AC 在线，<c>0</c>=电池，<c>255</c>=未知或读取失败。
    /// </summary>
    /// <remarks>
    /// 同步属性而非 <c>Task</c>：底层是一次无阻塞的内核查询（微秒级），
    /// 包成异步只会让门禁顺序多一层 await，收益为零。
    /// </remarks>
    int AcLineStatus { get; }
}
