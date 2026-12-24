namespace AOOSTAR.Domain;

/// <summary>
/// Guardian（M5 看门狗，SDS §5.5）的全部跨进程安全参数。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么放 Domain 层（M5 计划 §4 决策 1）</b>：这些值是服务与 Guardian 两个进程<b>共享</b>的安全契约
/// ——心跳写入节奏（服务侧）必须与判定阈值（Guardian 侧）同源，一边改了另一边不知道，
/// 就会出现「服务按 2 s 写心跳、Guardian 按 1 s 判陈旧」这类静默错配。放组合根只对单边可见，
/// 放本层与 <see cref="SafetyPolicy"/> 同层（两者都是「跨进程安全参数」这一性质）。
/// </para>
/// <para>
/// <b>全部参数只读、静态</b>：它们是安全判据而不是可调配置——「多保守一点」的诱惑
/// （比如把判决窗口调大「更稳」）会直接侵蚀 §10 的回退门槛（**M7 A-1 起为 37 s**，算术最坏 36 s），改值必须走计划评审，不给运行时口子。
/// </para>
/// </remarks>
public static class GuardianPolicy
{
    /// <summary>
    /// 存活判定 tick 周期：2 s（SDS §5.5）。
    /// </summary>
    /// <remarks>
    /// 与服务心跳写入间隔（<c>HostTick.HeartbeatInterval</c>，同为 2 s）同源：
    /// 判定节拍粗于写入节拍会漏判，细于写入节拍只是在重复看同一份心跳。
    /// </remarks>
    public static readonly TimeSpan LivenessTick = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 心跳陈旧阈值：6 s（= 3 次心跳周期，SDS §5.5 #1）。
    /// </summary>
    /// <remarks>
    /// <b>不复用 <see cref="SafetyPolicy.StaleTimeout"/>（5 s）</b>：那是读数语义（采样 1 s 一次），
    /// 这是心跳语义（写入 2 s 一次）——3 个写入周期才判陈旧，容忍 2 次丢写（文件被并发读时
    /// 的瞬时 IO 失败）而不误判。等号归新鲜（边界宽容方向），由 <c>HeartbeatSnapshot.IsFresh</c> 执行。
    /// </remarks>
    public static readonly TimeSpan StaleTimeout = TimeSpan.FromSeconds(6);

    /// <summary>
    /// 进入判决窗口所需的连续 miss 次数：3（= 6 s，SDS §5.5）。
    /// </summary>
    /// <remarks>
    /// 一次 miss 可能是瞬时抖动（读文件撞上原子替换、互斥体探测的毫秒级竞态）；
    /// 3 次 = 连续 6 s 全部信号缺失，抖动无法解释。判定语义（计划 §4 决策 10）：
    /// 互斥体缺失 / 心跳不新鲜 / seq 非递增<b>都计为一次 miss</b>，不区分来源。
    /// </remarks>
    public const int MissThreshold = 3;

    /// <summary>
    /// 判决窗口：10 s（SDS §5.5 / ADR-11 裁决）。
    /// </summary>
    /// <remarks>
    /// 进入 Judgment 后继续观察：窗口内任一拍恢复 → 回 Monitoring；窗口期满仍 miss → 判死。
    /// 这 10 s 是给「服务慢但活着」（例如 GC 停顿、驱动卡顿后自愈）的最后机会，
    /// 代价是回退最坏延迟多 10 s——预算链（6 + 10 + 2 + **15** + 2 + 1 = 36 s）已按它核算（SDS #68；初始化取 `ProviderInitBudget` 上限 15 s，不是实测 9.8 s）。
    /// </remarks>
    public static readonly TimeSpan JudgmentWindow = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 抢跨进程设备锁（<c>Global\AOOSTAR.DeviceAccess</c>）的超时：2 s（SDS §5.5）。
    /// </summary>
    /// <remarks>
    /// 判死时服务进程已死，锁通常已被内核释放（<c>AbandonedMutexException</c> → 视为成功获取）；
    /// 2 s 是给「服务其实还卡着但心跳恰好连续 miss」的误判场景留的让路窗口——
    /// 抢不到就跳过写回退（<c>SkippedLockTimeout</c>）但仍拉起服务（计划 §7 裁决 C3），
    /// 绝不无限等：等锁把回退拖出 37 s 门槛（M7 A-1）比「少写一次回退」危险。
    /// </remarks>
    public static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// provider 全开初始化预算：15 s（SDS §5.5 #68 修正）。
    /// </summary>
    /// <remarks>
    /// 目标机全开 <c>Computer.Open()</c> 实测 <b>9805 ms</b>（M3 证据，含 PawnIO 首次加载 +
    /// ADL/存储/内存枚举）；原 SDS「初始化 ≤1 s」与实测矛盾，M5 裁决修正（#68）。
    /// 15 s = 实测 + ~50% 余量，覆盖「PawnIO 驱动冷加载比上次慢」的波动；
    /// 超时按 <c>Failed</c> 收敛（回退失败仍拉起服务，服务自身会 fail-closed）。
    /// </remarks>
    public static readonly TimeSpan ProviderInitBudget = TimeSpan.FromSeconds(15);

    /// <summary>
    /// <c>SetDefaultAsync</c>（全通道交还固件）预算：2 s（SDS §5.5）。
    /// </summary>
    /// <remarks>
    /// 单路 <c>SetDefault</c> 实测接近 1 s（目标机），多通道顺序执行 2 s 是经验上界；
    /// 超时意味着「无法证明已交还固件」，按失败处理——宁可让审计记一条 <c>fallback-failed</c>
    /// 并由拉起后的服务再做一次安全收敛，也不无限等一个卡死的寄存器写。
    /// </remarks>
    public static readonly TimeSpan SetDefaultBudget = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 回退读回预算：1 s（SDS §5.5）。
    /// </summary>
    /// <remarks>
    /// 读回 = 全通道 <c>ProbeAsync</c>（一次 <c>Update()</c> 刷新 + 模式汇总），
    /// 预算与 SetDefault 同量级但更短——读不回就判失败（SDS §3.3 规则 2 的 Guardian 版），
    /// 不给「写进去了但读不到」留第二次机会：交还固件失败的方向本来就有拉起后的服务兜底。
    /// </remarks>
    public static readonly TimeSpan ReadbackBudget = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 拉起后的启动宽限期：15 s。
    /// </summary>
    /// <remarks>
    /// 服务刚被拉起时互斥体要等进程创建、心跳要等宿主就绪（全开 <c>Open()</c> 实测 9.8 s +
    /// 管道/采样启动），这段时间内 Guardian 看到的是「合法的缺席」——按 miss 计数会把刚拉起的服务
    /// 立刻再判死，形成回退风暴。15 s = 全开初始化实测（9.8 s）+ 启动余量；
    /// 宽限期内 miss 不计数（服务自己在 M4 熔断也有 3 次未就绪的收敛，两层互不冲突，计划 §4 决策 11）。
    /// </remarks>
    public static readonly TimeSpan StartupGrace = TimeSpan.FromSeconds(15);
}
