namespace AOOSTAR.Infrastructure.Capability;

/// <summary>
/// 能力 id 常量的唯一定义点（M5 批次 1 审核修订 6）。
/// </summary>
/// <remarks>
/// 常量原先散落在组合根（AgentService），而 Guardian（批次 2）同样需要按这些 id 查能力目录，
/// 却不引用组合根——不下沉就会出现两处字面量，字符串漂移（改一处漏一处）只会让能力门控
/// 静默失配。id 是 SDS 契约的一部分，全仓只能出现这一份字面量。
/// </remarks>
public static class CapabilityFeatureIds
{
    /// <summary>手动控制（SDS §3.3 规则 1 / §4.5）：客户端 acquire 租约后写风扇转速。</summary>
    public const string ManualFeatureId = "FR-06.fan.manual";

    /// <summary>
    /// 功耗上限写入（SDS #96 / #105）：IPC <c>power.apply</c> 的唯一能力闸。
    /// 只有 G4/G5 实测后重签为 <c>Supported</c> 才允许写 SMU。
    /// </summary>
    public const string PowerFeatureId = "FR-05.power.limit";

    /// <summary>
    /// 看门狗回退（M5 计划 §2.1 交付物 3）：Guardian 能力门控用它查
    /// <c>capability[FR-07.fan.fallback] == Supported</c>，只在 Supported 时才写硬件回退（§5.5 #70）。
    /// </summary>
    public const string FallbackFeatureId = "FR-07.fan.fallback";
}
