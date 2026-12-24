using AOOSTAR.Domain;
using AOOSTAR.Guardian;

namespace AOOSTAR.Guardian.Tests;

/// <summary>
/// 判决状态机（M5 计划 §2.2 交付物 6）的逐转移钉死：全部用「now 参数」推时间
/// （状态机不持时钟，测试无 sleep、完全确定）。
/// </summary>
public sealed class GuardianStateMachineTests
{
    private readonly GuardianStateMachine _machine = new();

    private DateTimeOffset T(int seconds) => GuardianTestSupport.BaseTime.AddSeconds(seconds);

    [Fact]
    public void alive拍清零miss计数()
    {
        // 两次 miss（未达阈值 3）后一拍 alive：计数必须归零——抖动不能累积成判决。
        _machine.OnLivenessResult(alive: false, T(2));
        _machine.OnLivenessResult(alive: false, T(4));

        var transition = _machine.OnLivenessResult(alive: true, T(6));

        Assert.Equal(0, _machine.MissCount);
        Assert.Equal(GuardianPhase.Monitoring, _machine.Phase);
        Assert.Equal(GuardianEvent.None, transition.Event);
    }

    [Fact]
    public void 单拍或两拍miss不足以进入判决()
    {
        _machine.OnLivenessResult(alive: false, T(2));

        Assert.Equal(GuardianPhase.Monitoring, _machine.Phase);
        Assert.Equal(1, _machine.MissCount);
    }

    [Fact]
    public void 连续3次miss进入判决窗口()
    {
        _machine.OnLivenessResult(alive: false, T(2));
        _machine.OnLivenessResult(alive: false, T(4));
        var transition = _machine.OnLivenessResult(alive: false, T(6));

        Assert.Equal(GuardianEvent.EnteredJudgment, transition.Event);
        Assert.Equal(GuardianPhase.Monitoring, transition.From);
        Assert.Equal(GuardianPhase.Judgment, transition.To);
        Assert.Equal(T(6), _machine.JudgmentEnteredAt);
    }

    [Fact]
    public void 判决窗口内任一拍恢复回监控()
    {
        EnterJudgment();

        var transition = _machine.OnLivenessResult(alive: true, T(8));

        Assert.Equal(GuardianEvent.RecoveredDuringWindow, transition.Event);
        Assert.Equal(GuardianPhase.Monitoring, _machine.Phase);
        Assert.Equal(0, _machine.MissCount);
        Assert.Null(_machine.JudgmentEnteredAt);
    }

    [Fact]
    public void 窗口期满仍miss判死进入恢复()
    {
        EnterJudgment(); // 进入时刻 T(6)，窗口 10 s → T(16) 期满。

        // 窗口内的 miss：不判死。
        var within = _machine.OnLivenessResult(alive: false, T(8));
        Assert.Equal(GuardianEvent.None, within.Event);
        Assert.Equal(GuardianPhase.Judgment, _machine.Phase);

        // 窗口边界等号归期满（now - entered == window）：判死方向不迟疑。
        var expired = _machine.OnLivenessResult(alive: false, T(16));

        Assert.Equal(GuardianEvent.VerdictDead, expired.Event);
        Assert.Equal(GuardianPhase.Recovering, _machine.Phase);
    }

    [Fact]
    public void 判死后忽略存活结果直到恢复尝试()
    {
        EnterJudgment();
        _machine.OnLivenessResult(alive: false, T(16)); // 判死。

        // Recovering 期间 alive 不得「抢跑」回 Monitoring：回退与拉起在物理上占着时间线，
        // 此刻的 alive 是拉起间隙的旧信号（服务还没被拉起）。
        var aliveDuringRecovery = _machine.OnLivenessResult(alive: true, T(18));
        Assert.Equal(GuardianEvent.None, aliveDuringRecovery.Event);
        Assert.Equal(GuardianPhase.Recovering, _machine.Phase);

        var missDuringRecovery = _machine.OnLivenessResult(alive: false, T(20));
        Assert.Equal(GuardianEvent.None, missDuringRecovery.Event);
        Assert.Equal(GuardianPhase.Recovering, _machine.Phase);
    }

    [Fact]
    public void 恢复尝试后回监控并开启启动宽限期()
    {
        EnterJudgment();
        _machine.OnLivenessResult(alive: false, T(16)); // 判死 → Recovering。

        var transition = _machine.OnRecoveryAttempted(T(30));

        Assert.Equal(GuardianEvent.RecoveryCompleted, transition.Event);
        Assert.Equal(GuardianPhase.Monitoring, _machine.Phase);
        Assert.Equal(0, _machine.MissCount);

        // 宽限期（15 s）内的 miss 不计数：服务刚拉起，心跳尚未出现是预期形态。
        _machine.OnLivenessResult(alive: false, T(32));
        _machine.OnLivenessResult(alive: false, T(34));

        Assert.Equal(0, _machine.MissCount);
        Assert.Equal(GuardianPhase.Monitoring, _machine.Phase);
        Assert.True(_machine.IsInStartupGrace(T(40)));
    }

    [Fact]
    public void 宽限期结束后恢复miss计数并再次进判决()
    {
        EnterJudgment();
        _machine.OnLivenessResult(alive: false, T(16));
        _machine.OnRecoveryAttempted(T(30)); // 宽限期到 T(45)。

        // 宽限期内 2 次 miss（不计），期满后第 1 次真实 miss → 计 1。
        _machine.OnLivenessResult(alive: false, T(40));
        _machine.OnLivenessResult(alive: false, T(44));
        _machine.OnLivenessResult(alive: false, T(46));
        Assert.Equal(1, _machine.MissCount);

        // 满阈值 → 再次进判决。
        _machine.OnLivenessResult(alive: false, T(48));
        _machine.OnLivenessResult(alive: false, T(50));

        Assert.Equal(GuardianPhase.Judgment, _machine.Phase);
    }

    [Fact]
    public void 宽限期内的alive拍不延长宽限期()
    {
        EnterJudgment();
        _machine.OnLivenessResult(alive: false, T(16));
        _machine.OnRecoveryAttempted(T(30)); // 宽限期到 T(45)。

        // 宽限期内的 alive 拍只清零计数，不把宽限窗口往后推——
        // 若推后，一个「拉起后写了一两拍心跳又死」的服务会被无限宽限。
        _machine.OnLivenessResult(alive: true, T(40));
        _machine.OnLivenessResult(alive: false, T(46)); // 已过期：计 1。

        Assert.Equal(1, _machine.MissCount);
    }

    [Fact]
    public void 非恢复态调用恢复尝试是无效操作()
    {
        var transition = _machine.OnRecoveryAttempted(T(2));

        Assert.Equal(GuardianEvent.None, transition.Event);
        Assert.Equal(GuardianPhase.Monitoring, _machine.Phase);
    }

    [Fact]
    public void 自定义小阈值与窗口按注入值生效()
    {
        // 测试注入小值快速推演；生产默认取 GuardianPolicy（另在 GuardianPolicy 测试覆盖）。
        var machine = new GuardianStateMachine(missThreshold: 2, judgmentWindow: TimeSpan.FromSeconds(4));

        machine.OnLivenessResult(alive: false, T(2));
        var entered = machine.OnLivenessResult(alive: false, T(4));
        Assert.Equal(GuardianEvent.EnteredJudgment, entered.Event);

        var dead = machine.OnLivenessResult(alive: false, T(8));
        Assert.Equal(GuardianEvent.VerdictDead, dead.Event);
    }

    private void EnterJudgment()
    {
        _machine.OnLivenessResult(alive: false, T(2));
        _machine.OnLivenessResult(alive: false, T(4));
        _machine.OnLivenessResult(alive: false, T(6));
        Assert.Equal(GuardianPhase.Judgment, _machine.Phase);
    }
}

/// <summary>
/// GuardianPolicy 参数的自洽性（数值是跨进程契约，错一个就破坏 30 s 门槛的核算）。
/// </summary>
public sealed class GuardianPolicyTests
{
    [Fact]
    public void 预算链参数与计划定稿一致()
    {
        Assert.Equal(TimeSpan.FromSeconds(2), GuardianPolicy.LivenessTick);
        Assert.Equal(TimeSpan.FromSeconds(6), GuardianPolicy.StaleTimeout);
        Assert.Equal(3, GuardianPolicy.MissThreshold);
        Assert.Equal(TimeSpan.FromSeconds(10), GuardianPolicy.JudgmentWindow);
        Assert.Equal(TimeSpan.FromSeconds(2), GuardianPolicy.LockTimeout);
        // 全开 Open 实测 9805 ms（M3 证据）+ 余量 = 15 s（SDS §5.5 #68）。
        Assert.Equal(TimeSpan.FromSeconds(15), GuardianPolicy.ProviderInitBudget);
        Assert.Equal(TimeSpan.FromSeconds(2), GuardianPolicy.SetDefaultBudget);
        Assert.Equal(TimeSpan.FromSeconds(1), GuardianPolicy.ReadbackBudget);
        // 拉起宽限期 ≥ 全开初始化实测（服务就绪前不计数）。
        Assert.Equal(TimeSpan.FromSeconds(15), GuardianPolicy.StartupGrace);
    }
}
