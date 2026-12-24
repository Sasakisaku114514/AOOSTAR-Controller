using AOOSTAR.Application.Safety;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Tests.Safety;

/// <summary>
/// 关键温度窗口（SDS §3.6 ControlContext 的组装义务、§6.2、§6.3）。
/// <para>
/// 四条必须钉死的性质：Manual 态<b>立刻</b>跟随失效（不等窗口）；Auto/Locked 必须连续满窗口；
/// 中间断一拍重计；恰好等于窗口边界时放行（闭区间，对应 §3.6 的「≥ 30 s」）。
/// </para>
/// </summary>
public sealed class CriticalTemperatureMonitorTests
{
    private static readonly TimeSpan ThirtySeconds = TimeSpan.FromSeconds(30);

    [Fact]
    public void 从未采样时Auto不满足()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);

        Assert.False(monitor.IsSatisfied(ControlState.Auto, TestData.At));
        Assert.False(monitor.IsCurrentlyValid(TestData.At));
        Assert.Empty(monitor.LastInvalid);
    }

    [Fact]
    public void 单拍有效但未满窗口时Auto不满足()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);
        monitor.Record(TestData.At, TestData.Frame(TestData.At));

        Assert.False(monitor.IsSatisfied(ControlState.Auto, TestData.At.AddSeconds(10)));
    }

    [Fact]
    public void 连续有效满窗口后Auto满足()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);
        FeedContinuous(monitor, seconds: 31);

        Assert.True(monitor.IsSatisfied(ControlState.Auto, TestData.At.AddSeconds(31)));
    }

    [Fact]
    public void 恰好满三十秒时满足_闭区间边界()
    {
        // 判定用闭区间：now - validSince >= 30 s。规格原文是「连续有效 ≥30 s」，
        // 用 > 会让 30 s 窗口在 1 Hz 采样下实际变成 31 s。
        var monitor = NewMonitor(SafetyPolicy.Default);
        monitor.Record(TestData.At, TestData.Frame(TestData.At));

        var exactly = TestData.At.Add(ThirtySeconds);
        for (var second = 1; second < 30; second++)
            monitor.Record(TestData.At.AddSeconds(second), TestData.Frame(TestData.At.AddSeconds(second)));
        monitor.Record(exactly, TestData.Frame(exactly));

        Assert.True(monitor.IsSatisfied(ControlState.Auto, exactly));
    }

    [Fact]
    public void 差一毫秒不满三十秒时不满足()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);
        var justBefore = TestData.At.Add(ThirtySeconds).AddTicks(-1);
        monitor.Record(TestData.At, TestData.Frame(TestData.At));
        monitor.Record(justBefore, TestData.Frame(justBefore));

        Assert.False(monitor.IsSatisfied(ControlState.Auto, justBefore));
    }

    [Fact]
    public void 中间断一拍即清零重计()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);

        var cursor = TestData.At;
        for (var i = 0; i < 20; i++)
        {
            monitor.Record(cursor, TestData.Frame(cursor));
            cursor = cursor.AddSeconds(1);
        }

        // 第 20 拍无效 → 起点清零。
        monitor.Record(cursor, TestData.Frame(cursor, cpuTemp: null));
        cursor = cursor.AddSeconds(1);

        // 之后重新连续有效 10 拍：总时长 30 s，但连续有效只有 10 s。
        for (var i = 0; i < 10; i++)
        {
            monitor.Record(cursor, TestData.Frame(cursor));
            cursor = cursor.AddSeconds(1);
        }

        Assert.False(monitor.IsSatisfied(ControlState.Auto, cursor));
    }

    [Fact]
    public void 连续有效起点是第一次连续有效的那一拍()
    {
        // 稀疏采样（每 10 s 一拍）：若起点被实现成"每一拍都重置"，连续时长永远是 0，
        // 30 s 窗口永远凑不满；若起点是"第一次连续有效的那一拍"，第 4 拍时刚好满 30 s。
        // 目标机在采样被抢占时就会出现这种稀疏序列，两种实现的结论必须不同。
        var monitor = NewMonitor(SafetyPolicy.Default);
        for (var i = 0; i <= 30; i++)
        {
            var at = TestData.At.AddSeconds(i);
            monitor.Record(at, TestData.Frame(at));
        }

        Assert.False(monitor.IsSatisfied(ControlState.Auto, TestData.At.AddSeconds(20)));
        Assert.True(monitor.IsSatisfied(ControlState.Auto, TestData.At.AddSeconds(30)));
    }

    [Fact]
    public void Manual态只要此刻有效_无需任何窗口()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);
        monitor.Record(TestData.At, TestData.Frame(TestData.At));

        // 刚进 Manual 1 s 就必须允许继续手动：Manual 用的是"即时有效性"，不是 30 s 窗口。
        Assert.True(monitor.IsSatisfied(ControlState.Manual, TestData.At.AddSeconds(1)));
    }

    [Fact]
    public void Manual态失效立刻返回不满足_不等三十秒()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);
        monitor.Record(TestData.At, TestData.Frame(TestData.At));
        Assert.True(monitor.IsSatisfied(ControlState.Manual, TestData.At));

        // 下一拍失效：必须<立刻>不满足（这是 §6.3「最高优先级回退」的触发条件）。
        monitor.Record(TestData.At.AddSeconds(1), TestData.Frame(TestData.At.AddSeconds(1), cpuTemp: null));

        Assert.False(monitor.IsSatisfied(ControlState.Manual, TestData.At.AddSeconds(1)));
        Assert.False(monitor.IsSatisfied(ControlState.Manual, TestData.At.AddSeconds(2)));
    }

    [Fact]
    public void Manual态在窗口期满三十秒前后结论相同()
    {
        // 反向断言：若把 Manual 也套上 30 s 窗口，30 s 之前会返回 false。
        var monitor = NewMonitor(SafetyPolicy.Default);

        // 采样与判定必须同一条时间线（N33 之后"查询早于最后一拍"会被判不新鲜，
        // 这正是语义变更本身）：先喂到第 3 秒判一次，再喂满 30 s 判一次。
        FeedContinuous(monitor, seconds: 3);
        Assert.True(monitor.IsSatisfied(ControlState.Manual, TestData.At.AddSeconds(2)));

        FeedContinuous(monitor, seconds: 28, from: TestData.At.AddSeconds(3));
        Assert.True(monitor.IsSatisfied(ControlState.Manual, TestData.At.AddSeconds(30)));
    }

    [Fact]
    public void Locked态必须连续满三十秒()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);
        FeedContinuous(monitor, seconds: 20);

        Assert.False(monitor.IsSatisfied(ControlState.Locked, TestData.At.AddSeconds(20)));
    }

    [Fact]
    public void Locked态满三十秒后可解锁()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);
        FeedContinuous(monitor, seconds: 31);

        Assert.True(monitor.IsSatisfied(ControlState.Locked, TestData.At.AddSeconds(31)));
    }

    [Fact]
    public void Locked态窗口取ManualUnlockValidDuration()
    {
        // 两个窗口分离：解锁窗口 10 s、再入窗口 40 s —— 20 s 时 Locked 应满足、Auto 不满足。
        var policy = SafetyPolicy.Default with
        {
            ManualUnlockValidDuration = TimeSpan.FromSeconds(10),
            ReentryValidDuration = TimeSpan.FromSeconds(40),
        };
        var monitor = NewMonitor(policy);
        FeedContinuous(monitor, seconds: 21);

        var now = TestData.At.AddSeconds(21);
        Assert.True(monitor.IsSatisfied(ControlState.Locked, now));
        Assert.False(monitor.IsSatisfied(ControlState.Auto, now));
    }

    [Fact]
    public void 读数陈旧超过StaleTimeout即判无效()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);
        var reading = TestData.Frame(TestData.At);

        // 读数自身时间戳比本轮时刻早 6 s（> 5 s StaleTimeout）→ 这一拍无效。
        monitor.Record(TestData.At.AddSeconds(6), reading);

        Assert.False(monitor.IsCurrentlyValid(TestData.At.AddSeconds(6)));
        Assert.Equal(new[] { TestData.Cpu }, monitor.LastInvalid);
    }

    [Fact]
    public void 恰好等于StaleTimeout时算新鲜()
    {
        // 与 ReadingStateMachine.IsStale 同口径：严格大于才判陈旧。
        var monitor = NewMonitor(SafetyPolicy.Default);
        monitor.Record(TestData.At.AddSeconds(5), TestData.Frame(TestData.At));

        Assert.True(monitor.IsCurrentlyValid(TestData.At.AddSeconds(5)));
    }

    /// <summary>
    /// 采样时刻在未来超过一个窗口时也必须判不新鲜（N33）。
    /// </summary>
    /// <remarks>
    /// <b>为什么这条必须存在</b>：旧实现只看 <c>now - _lastRecordAt &lt;= StaleTimeout</c>，
    /// 未来时刻的差恒为负，永远满足。一次时钟回拨就能把"最后一拍"永久冻结成新鲜，
    /// 关键温度窗口据此放行——而它放行的是十分钟前的读数。
    /// </remarks>
    [Fact]
    public void 采样时刻在未来超过一个窗口时判不新鲜()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);
        var future = TestData.At.AddSeconds(120);

        monitor.Record(future, TestData.Frame(future));

        Assert.False(monitor.IsCurrentlyValid(TestData.At));
        Assert.False(monitor.IsSatisfied(ControlState.Manual, TestData.At));
    }

    [Fact]
    public void 采样时刻在未来一个窗口以内仍算新鲜()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);
        var slightlyAhead = TestData.At.AddSeconds(2);

        monitor.Record(slightlyAhead, TestData.Frame(slightlyAhead));

        Assert.True(monitor.IsCurrentlyValid(TestData.At));
    }

    [Fact]
    public void 采样停摆后不再满足_不沿用旧结论()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);
        FeedContinuous(monitor, seconds: 31);
        Assert.True(monitor.IsSatisfied(ControlState.Auto, TestData.At.AddSeconds(31)));

        // 十秒没有任何新采样：validSince 早就满 30 s，但数据已经不新鲜，不能据此放行。
        Assert.False(monitor.IsSatisfied(ControlState.Auto, TestData.At.AddSeconds(40)));
        Assert.False(monitor.IsSatisfied(ControlState.Manual, TestData.At.AddSeconds(40)));
    }

    [Fact]
    public void 值为null时判无效()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);
        monitor.Record(TestData.At, TestData.Frame(TestData.At, cpuTemp: null));

        Assert.False(monitor.IsCurrentlyValid(TestData.At));
    }

    [Fact]
    public void 值为NaN时判无效()
    {
        // NaN 与 null 同义（SDS §3.3 规则 4）：不得因为"有值"就当成有效。
        var monitor = NewMonitor(SafetyPolicy.Default);
        monitor.Record(TestData.At, new[] { TestData.Temp(double.NaN, TestData.At) });

        Assert.False(monitor.IsCurrentlyValid(TestData.At));
        Assert.Equal(new[] { TestData.Cpu }, monitor.LastInvalid);
    }

    [Fact]
    public void 值为无穷大时判无效()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);
        monitor.Record(TestData.At, new[] { TestData.Temp(double.PositiveInfinity, TestData.At) });

        Assert.False(monitor.IsCurrentlyValid(TestData.At));
    }

    [Fact]
    public void 关键传感器不在帧里时判无效()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);
        var other = new SensorReading(
            new SensorId("board.temperature.superio1"),
            SensorKind.Temperature,
            38.0,
            "°C",
            TestData.At,
            CapabilityState.Supported,
            ErrorCode.Ok,
            "SuperIO");

        monitor.Record(TestData.At, new[] { other });

        Assert.False(monitor.IsCurrentlyValid(TestData.At));
        Assert.Equal(new[] { TestData.Cpu }, monitor.LastInvalid);
    }

    [Fact]
    public void 非关键传感器无效不影响判定()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);
        var board = new SensorReading(
            new SensorId("board.temperature.superio1"),
            SensorKind.Temperature,
            null,
            "°C",
            TestData.At,
            CapabilityState.UnavailableStale,
            ErrorCode.Stale,
            "SuperIO");

        monitor.Record(TestData.At, new[] { TestData.Temp(60.0, TestData.At), board });

        Assert.True(monitor.IsCurrentlyValid(TestData.At));
        Assert.Empty(monitor.LastInvalid);
    }

    [Fact]
    public void 多个关键传感器任一失效即不满足()
    {
        var second = new SensorId("gpu.temperature.edge");
        var policy = SafetyPolicy.Default with
        {
            CriticalSensors = new[] { SafetyPolicy.DefaultCriticalSensor, second },
        };
        var monitor = new CriticalTemperatureMonitor(policy.CriticalSensors, policy);

        monitor.Record(TestData.At, new[]
        {
            TestData.Temp(60.0, TestData.At),
            new SensorReading(
                second, SensorKind.Temperature, null, "°C", TestData.At, CapabilityState.UnavailableStale, ErrorCode.Stale, "GPU"),
        });

        Assert.False(monitor.IsCurrentlyValid(TestData.At));
        Assert.Equal(new[] { second }, monitor.LastInvalid);
    }

    [Fact]
    public void LastInvalid反映最近一轮()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);
        monitor.Record(TestData.At, TestData.Frame(TestData.At, cpuTemp: null));
        Assert.Single(monitor.LastInvalid);

        monitor.Record(TestData.At.AddSeconds(1), TestData.Frame(TestData.At.AddSeconds(1)));
        Assert.Empty(monitor.LastInvalid);
    }

    [Fact]
    public void 乱序到达的旧帧不倒退窗口起点()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);
        FeedContinuous(monitor, seconds: 31);

        // 一个迟到 20 s 的旧帧（时刻更早）不得把 validSince 拉回去。
        monitor.Record(TestData.At.AddSeconds(11), TestData.Frame(TestData.At.AddSeconds(11)));

        Assert.True(monitor.IsSatisfied(ControlState.Auto, TestData.At.AddSeconds(31)));
    }

    [Fact]
    public void 乱序帧不得清除本轮失效()
    {
        // B3：原先只保护 validSince 不被拉回，_lastRoundValid 却会被迟到的旧帧覆盖。
        // 先记 t=31 失效（Manual 下这意味着必须回退），再记 t=11 有效，判据就变回"有效" ——
        // 一个乱序包把回退抹掉了。设备门重排、线程调度都可能产生这种顺序。
        var monitor = NewMonitor(SafetyPolicy.Default);
        var bad = TestData.At.AddSeconds(31);
        monitor.Record(bad, TestData.Frame(bad, cpuTemp: null));
        Assert.False(monitor.IsSatisfied(ControlState.Manual, bad));

        var late = TestData.At.AddSeconds(11);
        monitor.Record(late, TestData.Frame(late));

        Assert.False(monitor.IsSatisfied(ControlState.Manual, bad));
        Assert.False(monitor.IsCurrentlyValid(bad));
        Assert.Equal(new[] { TestData.Cpu }, monitor.LastInvalid);
    }

    [Fact]
    public void 关键传感器集合为空时构造即抛()
    {
        // A4：空集合 ⇒ 每拍"全部有效" ⇒ 30 s 后无条件满足 ⇒ 用户零温度依据进手动，
        // 进 Manual 后也永不因温度回退。这是把 §6.3 的安全闸门静默关掉，必须在构造期炸。
        var ex = Assert.Throws<ArgumentException>(
            () => new CriticalTemperatureMonitor(Array.Empty<SensorId>(), SafetyPolicy.Default));

        Assert.Contains("安全闸门", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 失效后恢复需要重新累积满窗口()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);
        FeedContinuous(monitor, seconds: 31);

        var bad = TestData.At.AddSeconds(32);
        monitor.Record(bad, TestData.Frame(bad, cpuTemp: null));
        Assert.False(monitor.IsSatisfied(ControlState.Auto, bad));

        var cursor = bad.AddSeconds(1);
        for (var i = 0; i < 20; i++)
        {
            monitor.Record(cursor, TestData.Frame(cursor));
            cursor = cursor.AddSeconds(1);
        }

        Assert.False(monitor.IsSatisfied(ControlState.Auto, cursor));

        FeedContinuous(monitor, seconds: 15, from: cursor);
        Assert.True(monitor.IsSatisfied(ControlState.Auto, cursor.AddSeconds(15)));
    }

    [Fact]
    public void 未知状态一律不满足()
    {
        var monitor = NewMonitor(SafetyPolicy.Default);
        FeedContinuous(monitor, seconds: 31);

        Assert.False(monitor.IsSatisfied((ControlState)99, TestData.At.AddSeconds(31)));
    }

    private static CriticalTemperatureMonitor NewMonitor(SafetyPolicy policy) =>
        new(policy.CriticalSensors, policy);

    /// <summary>从 <see cref="TestData.At"/> 起每秒记录一拍有效温度。</summary>
    private static void FeedContinuous(CriticalTemperatureMonitor monitor, int seconds, DateTimeOffset? from = null)
    {
        var cursor = from ?? TestData.At;
        for (var i = 0; i < seconds; i++)
        {
            monitor.Record(cursor, TestData.Frame(cursor));
            cursor = cursor.AddSeconds(1);
        }
    }
}
