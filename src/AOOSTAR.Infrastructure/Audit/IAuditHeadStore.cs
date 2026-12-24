using AOOSTAR.Domain;

namespace AOOSTAR.Infrastructure.Audit;

/// <summary>
/// 审计头存储抽象（SDS §7 规则 3）：每条写后把 <c>{seq, lastHash}</c> 同步出去，启动时对账。
/// </summary>
/// <remarks>
/// <para>
/// 生产实现 = 注册表 <see cref="RegistryAuditHeadStore"/>；测试实现 = <see cref="InMemoryAuditHeadStore"/>。
/// 抽象存在的唯一理由就是「单元测试不该要求管理员权限」——不是因为将来可能换存储。
/// </para>
/// <para>
/// <b>读失败 / 写失败都必须可见</b>：<see cref="Set"/> 不可写时抛异常（由 <see cref="AuditWriter"/>
/// 转成 fail-closed），<b>不得</b>降级到文件——文件与审计日志同权限级，降级等于撤销防篡改能力。
/// </para>
/// </remarks>
public interface IAuditHeadStore
{
    /// <summary>
    /// 读取链头。<b>三态</b>：只有「链头从未写过（键不存在）」返回 <c>false</c>；
    /// 键在但读不出（值缺失 / 类型不对 / 长度不是 40 / 无权限 / IO 故障）必须抛
    /// <see cref="AuditUnavailableException"/>，由 <see cref="AuditWriter"/> 转成写类 op 的拒绝。
    /// </summary>
    /// <param name="chain">链名（<c>svc</c> / <c>guardian</c>）。</param>
    /// <param name="seq">最后一条的 seq。</param>
    /// <param name="lastHash">最后一条的 hash。</param>
    /// <remarks>
    /// <b>为什么必须是三态</b>（B7）：<c>false</c> 在调用方等价于「这是首写，可以从
    /// seq=1 + genesis 起链」。把头「读不出来」也归进 <c>false</c>，就等于把
    /// 「删掉/改坏注册表头」变成一条合法的重写入口——历史日志还在，新记录却重新编号，
    /// 链永久分叉且无法再自证篡改。宁可拒绝写并报错。
    /// </remarks>
    bool TryGet(string chain, out long seq, out string lastHash);

    /// <summary>写入链头。失败必须抛异常（不可写即失败，不许静默降级）。</summary>
    void Set(string chain, long seq, string lastHash);
}
