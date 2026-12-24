using AOOSTAR.Application.Lease;
using AOOSTAR.Application.Protocol;

namespace AOOSTAR.Infrastructure.Ipc;

/// <summary>
/// <see cref="ILeaseCredentialSource"/> 的生产实现：把 <see cref="LeaseService.CurrentToken"/>
/// 折成摘要交给写闸门（M4-B 修订 A5）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是一个独立的适配类而不是给 <c>ILeaseService</c> 加一个成员</b>：
/// <see cref="LeaseService"/> 属于 M4-A 的成品（已审核、有 196 个用例），往它的接口上加
/// "把凭证摘要交出去"的能力，等于让"凭证可以离开租约服务"变成所有实现者的义务——
/// 包括将来可能出现的测试替代品。放在 IPC 层做适配，"谁能看见摘要"的边界就留在这一层。
/// </para>
/// <para>
/// <b>为什么只暴露摘要</b>：见 <see cref="ILeaseCredentialSource"/> 的注释。摘要不可逆，
/// 且只够做"这条连接是不是持有者"的相等比较——即使它被顺手打进日志，
/// 也换不回"替持有者续租/释放"的能力。
/// </para>
/// <para>
/// <b>到期语义</b>：这里用 <see cref="LeaseService.CurrentToken"/>（只回答"登记里有没有"），
/// 不看 TTL。到期后登记由 <c>LeaseService.EvaluateExpiry</c>（宿主 1 Hz tick）或续租失败路径清空，
/// 届时本属性返回 <c>null</c>，写闸门随之关闭。即使在那个宽限窗口里，写路径还有
/// <c>SetManualTargetAsync</c> 的 <c>Manual</c> 状态与回退复查两道判定。
/// </para>
/// </remarks>
public sealed class LeaseServiceCredentialSource : ILeaseCredentialSource
{
    private readonly LeaseService _leases;

    /// <summary>包装一个租约服务。</summary>
    public LeaseServiceCredentialSource(LeaseService leases)
    {
        ArgumentNullException.ThrowIfNull(leases);
        _leases = leases;
    }

    /// <inheritdoc />
    public string? LeaseCredentialDigest => LeaseCredentials.Digest(_leases.CurrentToken?.Value);
}
