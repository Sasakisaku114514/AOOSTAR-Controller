using AOOSTAR.Domain;
using AOOSTAR.Guardian;
using AOOSTAR.Infrastructure.Heartbeat;

namespace AOOSTAR.Guardian.Tests;

/// <summary>
/// 存活判定器（M5 计划 §2.2 交付物 5）的合取语义：严格合取、同一快照、读失败判 miss。
/// </summary>
public sealed class LivenessProbeTests : IDisposable
{
    private readonly TempDirectory _directory = new();

    private string HeartbeatPath => Path.Combine(_directory.Path, "heartbeat.bin");

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void 三个信号全真才判存活()
    {
        var now = GuardianTestSupport.BaseTime;
        GuardianTestSupport.WriteHeartbeat(HeartbeatPath, now.AddSeconds(-1), seq: 5);

        var probe = new LivenessProbe(
            ReaderFunc(),
            serviceAlivePresent: () => true);

        var result = probe.Evaluate(now);

        Assert.True(result.AliveMutexPresent);
        Assert.True(result.HeartbeatFresh);
        Assert.True(result.SeqMonotonic);
        Assert.True(result.IsAlive);
    }

    [Fact]
    public void 互斥体在而心跳不新鲜判miss()
    {
        // 心跳停在 30 s 前（远超 6 s 阈值），互斥体还在（进程挂着没死）：
        // 这正是「挂死」形态，必须判 miss。
        var now = GuardianTestSupport.BaseTime;
        GuardianTestSupport.WriteHeartbeat(HeartbeatPath, now.AddSeconds(-30), seq: 5);

        var probe = new LivenessProbe(ReaderFunc(), serviceAlivePresent: () => true);

        var result = probe.Evaluate(now);

        Assert.False(result.IsAlive);
        Assert.True(result.AliveMutexPresent);
        Assert.False(result.HeartbeatFresh);
    }

    [Fact]
    public void 互斥体缺席判miss_即使心跳新鲜()
    {
        var now = GuardianTestSupport.BaseTime;
        GuardianTestSupport.WriteHeartbeat(HeartbeatPath, now.AddSeconds(-1), seq: 5);

        var probe = new LivenessProbe(ReaderFunc(), serviceAlivePresent: () => false);

        var result = probe.Evaluate(now);

        Assert.False(result.IsAlive);
        Assert.False(result.AliveMutexPresent);
        Assert.True(result.HeartbeatFresh);
    }

    [Fact]
    public void 一次判定只读一次快照()
    {
        // SDS §5.5：新鲜度与 seq 单调必须基于同一份快照——读两次盘会在两次读之间
        // 被写入插队，得出「新鲜但 seq 不递增」的自相矛盾结论。用读计数钉死。
        var now = GuardianTestSupport.BaseTime;
        GuardianTestSupport.WriteHeartbeat(HeartbeatPath, now.AddSeconds(-1), seq: 5);

        var probe = new LivenessProbe(ReaderFunc(), serviceAlivePresent: () => true);

        _ = probe.Evaluate(now);

        Assert.Equal(1, probe.ReadCount);
    }

    [Fact]
    public void 心跳读失败判miss()
    {
        // 文件不存在：读返回 null → fresh 与 monotonic 双 false。fail-safe：
        // 拿不到可信心跳就当服务已死（HeartbeatReader 的契约）。
        var probe = new LivenessProbe(
            () => null,
            serviceAlivePresent: () => true);

        var result = probe.Evaluate(GuardianTestSupport.BaseTime);

        Assert.False(result.IsAlive);
        Assert.False(result.HeartbeatFresh);
        Assert.False(result.SeqMonotonic);
    }

    [Fact]
    public void 未来时间戳超过两倍阈值判miss()
    {
        // IsFresh 的未来时间戳规则：Age < -2 × StaleTimeout → 陈旧（时钟回拨/伪造）。
        // -12 s 是边界：不判陈旧；-13 s 起判陈旧。这里取 -30 s 明确越界。
        var now = GuardianTestSupport.BaseTime;
        GuardianTestSupport.WriteHeartbeat(HeartbeatPath, now.AddSeconds(30), seq: 5);

        var probe = new LivenessProbe(ReaderFunc(), serviceAlivePresent: () => true);

        var result = probe.Evaluate(now);

        Assert.False(result.IsAlive);
        Assert.False(result.HeartbeatFresh);
    }

    [Fact]
    public void seq回绕按非递增处理判miss()
    {
        // 上一拍 seq = uint.MaxValue，本拍 seq = 0：真回绕要 272 年，
        // 出现只可能是文件被伪造 → 判死比按模运算「贴心」安全得多。
        var now = GuardianTestSupport.BaseTime;

        var probe = new LivenessProbe(ReaderFunc(), serviceAlivePresent: () => true);

        // 先建立基线 uint.MaxValue。
        GuardianTestSupport.WriteHeartbeat(HeartbeatPath, now.AddSeconds(-2), seq: uint.MaxValue);
        _ = probe.Evaluate(now);

        // 下一拍回绕到 0。
        var next = now.AddSeconds(2);
        GuardianTestSupport.WriteHeartbeat(HeartbeatPath, next.AddSeconds(-1), seq: 0);
        var result = probe.Evaluate(next);

        Assert.False(result.IsAlive);
        Assert.False(result.SeqMonotonic);
    }

    [Fact]
    public void seq相等按非递增处理判miss()
    {
        // 服务挂死时心跳停止更新：若文件被手工复制（seq 相同），
        // ts 可能仍然新鲜，但 seq 停滞必须单独接住（严格合取的第二条腿）。
        var now = GuardianTestSupport.BaseTime;

        var probe = new LivenessProbe(ReaderFunc(), serviceAlivePresent: () => true);

        GuardianTestSupport.WriteHeartbeat(HeartbeatPath, now.AddSeconds(-2), seq: 7);
        _ = probe.Evaluate(now);

        var next = now.AddSeconds(2);
        GuardianTestSupport.WriteHeartbeat(HeartbeatPath, next.AddSeconds(-1), seq: 7);
        var result = probe.Evaluate(next);

        Assert.False(result.IsAlive);
        Assert.False(result.SeqMonotonic);
    }

    [Fact]
    public void 首次观察无基线按无证据违规处理()
    {
        // Guardian 刚启动时无从比较 seq：按「无证据违规」记基线（fresh 信号仍兜底，
        // 最多 StaleTimeout 后接住挂死服务），不为无基线制造 miss 噪声。
        var now = GuardianTestSupport.BaseTime;
        GuardianTestSupport.WriteHeartbeat(HeartbeatPath, now.AddSeconds(-1), seq: 42);

        var probe = new LivenessProbe(ReaderFunc(), serviceAlivePresent: () => true);

        var result = probe.Evaluate(now);

        Assert.True(result.SeqMonotonic);
    }

    [Fact]
    public void 重置基线后容忍服务重启的seq归一()
    {
        // 服务被拉起重启后 seq 从 1 重新计数：不清基线会把「重启」永远误判成「seq 倒退」。
        var now = GuardianTestSupport.BaseTime;

        var probe = new LivenessProbe(ReaderFunc(), serviceAlivePresent: () => true);

        GuardianTestSupport.WriteHeartbeat(HeartbeatPath, now.AddSeconds(-1), seq: 100);
        _ = probe.Evaluate(now);

        probe.ResetSeqBaseline();

        // 重启后的第一拍：seq=1（远小于旧基线 100），无基线 → 无证据违规。
        var restarted = now.AddSeconds(20);
        GuardianTestSupport.WriteHeartbeat(HeartbeatPath, restarted.AddSeconds(-1), seq: 1);
        var result = probe.Evaluate(restarted);

        Assert.True(result.IsAlive);
    }

    [Fact]
    public void 陈旧阈值可注入且默认取GuardianPolicy()
    {
        // 默认 6 s（3 次心跳周期）；注入 1 s 时同一年龄判定立刻翻转——阈值属于策略，不属于判定逻辑。
        var now = GuardianTestSupport.BaseTime;
        GuardianTestSupport.WriteHeartbeat(HeartbeatPath, now.AddSeconds(-2), seq: 5);

        var withDefault = new LivenessProbe(ReaderFunc(), serviceAlivePresent: () => true);
        Assert.True(withDefault.Evaluate(now).IsAlive);

        var withTight = new LivenessProbe(ReaderFunc(), serviceAlivePresent: () => true, staleTimeout: TimeSpan.FromSeconds(1));
        Assert.False(withTight.Evaluate(now).IsAlive);
    }

    private Func<HeartbeatSnapshot?> ReaderFunc()
    {
        var reader = new HeartbeatReader(HeartbeatPath);
        return reader.Read;
    }
}
