using AOOSTAR.Domain.Ports;
using AOOSTAR.Application.Control;
using AOOSTAR.Domain;

namespace AOOSTAR.Infrastructure.Ipc;

/// <summary>"请把风扇控制权交还固件"的投递入口（<c>fan.default</c> 写成功后的状态收敛）。</summary>
/// <remarks>
/// <para>
/// <b>为什么需要这个端口</b>：M9 之前的 <c>fan.default</c> 只写固件默认值，状态机仍停在 Manual
/// ——"硬件已交还、状态宣称我在控制"是语义缺口（m9 计划 §1 S3）。修法是写成功后投递
/// <b>既有的</b> <see cref="FirmwareTakeoverEvent"/>（<see cref="ControlCoordinator"/> 的
/// Manual → Auto、<c>requiresFallback:false</c> 分支，固件默认值已由 op 本身写入并读回，
/// 无需再回退）——<b>不新增事件类型、不改冻结核心</b>，与 <c>fan.takeover</c> 投
/// <see cref="EnterManualRequest"/>（<see cref="IManualEntryRequestor"/>）同模式。
/// </para>
/// <para>
/// <b>为什么不让分派器直接持有 <see cref="ControlWorker"/></b>：与 <see cref="IManualEntryRequestor"/>
/// 同一条理由——冻结核心不允许协议层直接驱动控制循环，投递细节（事件带哪个时间戳）留在组合根。
/// </para>
/// </remarks>
public interface IFirmwareTakeoverRequestor
{
    Task<ErrorCode> ReturnByUserAsync(IFanControlProvider fan, int? channel, CancellationToken ct) =>
        fan.SetDefaultAsync(channel, ct);

    ValueTask<ControlPostResult> PostFirmwareTakeoverAsync(CancellationToken ct);

    ValueTask<ControlPostResult> PostHandoffFailureAsync(CancellationToken ct);
}
