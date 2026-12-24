namespace AOOSTAR.Infrastructure.Heartbeat;

/// <summary>
/// 一次心跳写入的结果（诊断用，不抛异常）。
/// </summary>
/// <param name="Success">是否真的替换成功。<c>false</c> 表示旧文件仍在（ts 变旧，方向 fail-safe）。</param>
/// <param name="Sequence">本次分配的 seq（即便写入失败也已自增，避免重复号）。</param>
/// <param name="RetriedFailures">原子替换前失败的次数（0 表示一次成功）。</param>
/// <param name="FailureReason">最终失败原因（成功时为 <c>null</c>）。</param>
/// <remarks>
/// <b>为什么返回诊断而不是抛异常</b>：写心跳失败本身不危险（旧文件保留 → ts 变旧 → 判死方向安全），
/// 危险的是把异常抛给 2 s 循环。循环若没逐次捕获，一次分享冲突就能让服务<b>永久停止写心跳</b>，
/// Guardian 随即判死并触发回退——比少写一次心跳严重得多。
/// </remarks>
public sealed record HeartbeatWriteResult(bool Success, uint Sequence, int RetriedFailures, string? FailureReason)
{
    /// <summary>成功。</summary>
    public static HeartbeatWriteResult Ok(uint sequence, int retriedFailures) =>
        new(true, sequence, retriedFailures, null);
}
