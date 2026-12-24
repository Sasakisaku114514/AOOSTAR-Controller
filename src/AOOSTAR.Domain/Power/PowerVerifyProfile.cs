namespace AOOSTAR.Domain.Power;

/// <summary>
/// 写后延迟读回的校验档：决定 <c>ApplyAsync</c> 等多久才给结论。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要分档</b>（2026-11-25 真机 204 实测）：完整校验是 1 s / 10 s / 60 s 三次读回，
/// 合计 60 s。<b>用户主动写入</b>值得等这个窗口——固件延迟生效、EC 慢半拍都能被抓到并回滚。
/// 但<b>开机自动恢复</b>跑在宿主启动路径上（IPC 监听之前），等 60 s 会让服务
/// <c>startup-ms=64386</c>，超出 Guardian 的判活窗口（6 s + 10 s），触发两次
/// <c>verdict-dead</c> 与 <c>SetDefault</c> 回退，把刚恢复的档位冲掉。
/// </para>
/// <para>
/// <b>为什么是"缩窗"而不是"后台续验"</b>：provider 的写事务是"写前封 pending → 写 → 校验 → 提交"，
/// 返回即代表事务收敛。把校验挪到后台会让 pending 悬空、回滚失去调用方，安全语义反而更差。
/// 缩窗后开机恢复仍是"1 s 与 10 s 两次实证读回"，只是不再等 60 s 那一档；
/// 60 s 才生效的固件在开机路径上会被判为"未生效"（保守方向，不会假装成功）。
/// </para>
/// </remarks>
public enum PowerVerifyProfile
{
    /// <summary>完整校验：1 s / 10 s / 60 s 三次读回（用户主动写入）。</summary>
    Full = 0,

    /// <summary>启动校验：1 s / 10 s 两次读回，不等 60 s 档（开机自动恢复）。</summary>
    Startup = 1,
}
