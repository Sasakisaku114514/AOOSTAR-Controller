namespace AOOSTAR.Application.Display;

/// <summary>
/// 看门狗对一份<b>已过期且未提交</b>的 pending 的处置计划（B3b-1）。
/// </summary>
/// <param name="Kind">pending 的种类（决定用哪份回滚依据）。</param>
/// <param name="Action">写进操作日志的动作名（沿用既有键，见 <see cref="DisplaySessionService"/>）。</param>
/// <param name="RestoreMode">
/// <c>true</c> = 走 <see cref="IDisplayPlatform.RestorePendingMode"/>；<c>false</c> = 走
/// <see cref="IDisplayPlatform.ResolvePending"/>。
/// </param>
/// <param name="RebindTouchAfterSuccess">
/// 恢复成功后是否要重绑触控。<b>只有拓扑回滚要</b>：拓扑变了 Windows 会把映射重置，
/// 而改分辨率不碰映射——多写一次裸 syscall 只会给"手指是否被重绑过"的统计添噪声。
/// </param>
public readonly record struct PendingSupervisionPlan(
    PendingKind Kind,
    string Action,
    bool RestoreMode,
    bool RebindTouchAfterSuccess);

/// <summary>
/// "过期 pending 该怎么处理"的<b>唯一判据</b>（B3b-1；SDS #80.12）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么抽成纯函数</b>：这条分支决定的是"拿哪份回滚依据去动屏幕"。它的两种错误形态
/// （拓扑 pending 被当成模式 pending 回滚 / 模式 pending 被当成拓扑 pending 回滚）在真机上都会
/// <b>成功返回</b>，只是屏幕变成了用户没要求的样子——所以它必须能在无显示器、无权限的单测里被钉死。
/// 看门狗进程本身跑的是 1 s 一拍的循环 + Win32，395 上无法构造。
/// </para>
/// <para>
/// <b>为什么动作名不在这里新造</b>：日志键是外部契约（诊断包按 <c>action</c> 做统计），
/// 新增键必须与既有键并列定义在 <see cref="DisplaySessionService"/> 的常量区。
/// </para>
/// </remarks>
public static class PendingSupervision
{
    /// <summary>按 pending 的种类给出处置计划。</summary>
    /// <param name="pending">已判定为"过期且未提交"的 pending。</param>
    /// <remarks>
    /// <b>只按 <see cref="PendingTopology.Kind"/> 一个字段判断</b>：不使用"paths 是否为空"
    /// 之类的间接特征——模式 pending 刻意留空 paths/modes，但空数组同样可能来自一份损坏的
    /// 拓扑快照，靠它判断会让"损坏"与"模式"混成一条路径。
    /// </remarks>
    public static PendingSupervisionPlan Plan(PendingTopology pending)
    {
        ArgumentNullException.ThrowIfNull(pending);

        return pending.Kind == PendingKind.Mode
            ? new PendingSupervisionPlan(
                PendingKind.Mode,
                DisplaySessionService.ActionRestorePendingMode,
                RestoreMode: true,
                RebindTouchAfterSuccess: false)
            : new PendingSupervisionPlan(
                PendingKind.Topology,
                DisplaySessionService.ActionResolvePending,
                RestoreMode: false,
                RebindTouchAfterSuccess: true);
    }
}
