using AOOSTAR.Domain;

namespace AOOSTAR.Guardian;

/// <summary>判决状态机的阶段（M5 计划 §2.2 交付物 6）。</summary>
public enum GuardianPhase
{
    /// <summary>常态监控：alive 清零计数；连续 miss 达 <see cref="GuardianPolicy.MissThreshold"/> 进入判决。</summary>
    Monitoring = 0,

    /// <summary>判决窗口：窗口内恢复回 Monitoring；窗口期满仍 miss → 判死。</summary>
    Judgment = 1,

    /// <summary>恢复中：已判死，回退 + 拉起正在执行；期间存活判定不参与计数。</summary>
    Recovering = 2,
}

/// <summary>状态机的对外事件（调用方据此落审计；计划 §2.2 交付物 6）。</summary>
public enum GuardianEvent
{
    /// <summary>无状态翻转。</summary>
    None = 0,

    /// <summary>连续 miss 达阈值，进入判决窗口（审计 op = <c>liveness-miss</c>）。</summary>
    EnteredJudgment = 1,

    /// <summary>判决窗口内恢复，回到监控（正常态，只进诊断）。</summary>
    RecoveredDuringWindow = 2,

    /// <summary>窗口期满判死，进入恢复阶段（审计 op = <c>verdict-dead</c>）。</summary>
    VerdictDead = 3,

    /// <summary>恢复尝试完成（回退 + 拉起已执行），回到监控并开启启动宽限期。</summary>
    RecoveryCompleted = 4,
}

/// <summary>一次状态翻转的描述（<see cref="GuardianEvent.None"/> 时 From == To）。</summary>
/// <param name="From">翻转前阶段。</param>
/// <param name="To">翻转后阶段。</param>
/// <param name="Event">事件。</param>
/// <param name="At">翻转时刻（调用方传入的 now）。</param>
public sealed record GuardianTransition(GuardianPhase From, GuardianPhase To, GuardianEvent Event, DateTimeOffset At);

/// <summary>
/// Guardian 判决状态机（M5 计划 §2.2 交付物 6）：<b>纯逻辑，不碰任何 IO</b>。
/// </summary>
/// <remarks>
/// <para>
/// <b>状态转移总表</b>（SDS §5.5 / 计划 §4 决策 10）：
/// </para>
/// <list type="bullet">
/// <item>Monitoring：alive → miss 计数清零；miss → 计数 +1，达 <see cref="GuardianPolicy.MissThreshold"/> → Judgment（记进入时刻）。</item>
/// <item> Judgment：alive → 回 Monitoring（服务在窗口内自愈）；miss → 期满（<see cref="GuardianPolicy.JudgmentWindow"/>）判死 → Recovering。</item>
/// <item>Recovering：忽略全部存活判定（回退与拉起在物理上占着这条时间线）；<see cref="OnRecoveryAttempted"/> 后回 Monitoring。</item>
/// </list>
/// <para>
/// <b>为什么所有时刻都由调用方的 <c>now</c> 传入而不注入 <see cref="TimeProvider"/></b>：
/// 本机没有自发的时间源——每次转移都发生在某次 <c>OnLivenessResult</c> / <c>OnRecoveryAttempted</c>
/// 调用内，而调用方（tick 循环）本来就要取 now 判心跳、写审计。让调用方把同一个 now 传进来，
/// 时间在整条判定链上<b>天然同源</b>，假时钟测试只需控制 tick 循环的时钟——
/// 状态机自身再持一个 TimeProvider 反而制造「两个时钟」的错配风险。
/// </para>
/// <para>
/// <b>启动宽限期</b>（<see cref="GuardianPolicy.StartupGrace"/>）：拉起后服务要 ~10 s 才有心跳，
/// 宽限期内 miss 不计数，否则「刚拉起 → 立刻再判死 → 再回退」形成回退风暴（计划 §4 决策 11
/// 与熔断的交互同理：服务若真起不来，M4 的 <c>startup-count.json</c> 熔断自会把它收进 SafeMode）。
/// </para>
/// </remarks>
public sealed class GuardianStateMachine
{
    private readonly int _missThreshold;
    private readonly TimeSpan _judgmentWindow;
    private readonly TimeSpan _startupGrace;

    private DateTimeOffset _graceUntil = DateTimeOffset.MinValue;
    private int _missCount;

    /// <summary>创建状态机（阈值与窗口取 <see cref="GuardianPolicy"/>，测试可注入更小值推演）。</summary>
    public GuardianStateMachine(
        int? missThreshold = null,
        TimeSpan? judgmentWindow = null,
        TimeSpan? startupGrace = null)
    {
        var threshold = missThreshold ?? GuardianPolicy.MissThreshold;
        if (threshold < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(missThreshold), threshold, "miss 阈值必须 >= 1。");
        }

        _missThreshold = threshold;
        _judgmentWindow = judgmentWindow ?? GuardianPolicy.JudgmentWindow;
        _startupGrace = startupGrace ?? GuardianPolicy.StartupGrace;
    }

    /// <summary>当前阶段。</summary>
    public GuardianPhase Phase { get; private set; } = GuardianPhase.Monitoring;

    /// <summary>当前连续 miss 计数（Monitoring 态才有意义；诊断与测试用）。</summary>
    public int MissCount => _missCount;

    /// <summary>进入判决窗口的时刻（Judging 态才有意义）。</summary>
    public DateTimeOffset? JudgmentEnteredAt { get; private set; }

    /// <summary>
    /// 喂入一拍存活结果。alive 的语义 = <see cref="LivenessResult.IsAlive"/>（严格合取）。
    /// </summary>
    public GuardianTransition OnLivenessResult(bool alive, DateTimeOffset now)
    {
        var from = Phase;

        if (alive)
        {
            // 任一阶段收到 alive：计数清零（Recovering 态除外——那里的 alive 属于「拉起间隙的旧信号」，
            // 由宽限期语义接管，绝不能在回退/拉起执行途中抢跑回 Monitoring）。
            return from switch
            {
                GuardianPhase.Monitoring => ResetMisses(now),
                GuardianPhase.Judgment => RecoverFromJudgment(now),
                _ => Noop(from, now),
            };
        }

        return from switch
        {
            GuardianPhase.Monitoring => OnMissWhileMonitoring(now),
            GuardianPhase.Judgment => OnMissWhileJudging(now),
            _ => Noop(from, now),
        };
    }

    /// <summary>
    /// 恢复尝试完成（回退 + 拉起已执行；<paramref name="restartAccepted"/> 只是审计信息，
    /// 两个分支都回 Monitoring——拉起被 SCM 拒绝时服务依然缺席，宽限期照开：
    /// 下一轮判死的路径必须保持可达，而且拉起重试需要间隔，不能在这里同步重试）。
    /// </summary>
    public GuardianTransition OnRecoveryAttempted(DateTimeOffset now)
    {
        var from = Phase;
        if (from != GuardianPhase.Recovering)
        {
            return Noop(from, now);
        }

        Phase = GuardianPhase.Monitoring;
        _missCount = 0;
        JudgmentEnteredAt = null;
        _graceUntil = now + _startupGrace;
        return new GuardianTransition(from, Phase, GuardianEvent.RecoveryCompleted, now);
    }

    /// <summary>当前是否处于启动宽限期内（宽限期内 miss 不计数）。</summary>
    public bool IsInStartupGrace(DateTimeOffset now) => now < _graceUntil;

    /// <summary>
    /// 从 <paramref name="now"/> 起开启一个启动宽限期（N8 的采用启动成功后调用一次）。
    /// </summary>
    /// <remarks>
    /// <b>为什么单独开一个入口而不是复用 <see cref="OnRecoveryAttempted"/></b>：后者会同时复位
    /// miss 计数与判决窗口、并发 <see cref="GuardianEvent.RecoveryCompleted"/>——那是"恢复流程结束"
    /// 的语义。adopt 是"从头拉起"，没有回退、也没有判决窗口要收尾；借用它会把"恢复完成"写进审计，
    /// 让现场误以为走过一轮回退。
    /// </remarks>
    public void ArmStartupGrace(DateTimeOffset now) => _graceUntil = now + _startupGrace;

    private GuardianTransition OnMissWhileMonitoring(DateTimeOffset now)
    {
        if (IsInStartupGrace(now))
        {
            // 宽限期内不计数：服务刚被拉起，心跳尚未出现是预期形态（见类型注释）。
            return Noop(Phase, now);
        }

        _missCount++;

        if (_missCount < _missThreshold)
        {
            return Noop(Phase, now);
        }

        var from = Phase;
        Phase = GuardianPhase.Judgment;
        JudgmentEnteredAt = now;
        return new GuardianTransition(from, Phase, GuardianEvent.EnteredJudgment, now);
    }

    private GuardianTransition OnMissWhileJudging(DateTimeOffset now)
    {
        var entered = JudgmentEnteredAt ?? now;

        if (now - entered < _judgmentWindow)
        {
            return Noop(Phase, now);
        }

        var from = Phase;
        Phase = GuardianPhase.Recovering;
        return new GuardianTransition(from, Phase, GuardianEvent.VerdictDead, now);
    }

    private GuardianTransition RecoverFromJudgment(DateTimeOffset now)
    {
        var from = Phase;
        Phase = GuardianPhase.Monitoring;
        _missCount = 0;
        JudgmentEnteredAt = null;
        return new GuardianTransition(from, Phase, GuardianEvent.RecoveredDuringWindow, now);
    }

    private GuardianTransition ResetMisses(DateTimeOffset now)
    {
        _missCount = 0;
        return Noop(Phase, now);
    }

    private static GuardianTransition Noop(GuardianPhase phase, DateTimeOffset now) =>
        new(phase, phase, GuardianEvent.None, now);
}
