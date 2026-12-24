namespace AOOSTAR.Domain.Tests;

/// <summary>
/// 写失败滑窗（SDS v3.1 §3.3 规则 5）：3 次 / 5 min，任一成功清零，窗口外淘汰，
/// 乱序时间戳不得倒退窗口。纯逻辑，由 ControlWorker 持有。
/// <para>
/// 判定一律走 <see cref="WriteFailureWindow.ShouldTripAt"/>（显式传 now）：
/// 无参判定会在「5 分钟没有新写入」时停在旧结论上，形成幽灵触发。
/// </para>
/// </summary>
public sealed class WriteFailureWindowTests
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    private const int Threshold = 3;

    [Fact]
    public void 窗口内三次失败_触发锁定()
    {
        var window = new WriteFailureWindow(Threshold, Window);

        window.Record(TestData.At, success: false);
        window.Record(TestData.At.AddSeconds(10), success: false);

        Assert.False(window.ShouldTripAt(TestData.At.AddSeconds(10)));

        window.Record(TestData.At.AddSeconds(20), success: false);

        Assert.True(window.ShouldTripAt(TestData.At.AddSeconds(20)));
        Assert.Equal(3, window.FailureCount);
    }

    [Fact]
    public void 窗口内两次失败_不触发锁定()
    {
        var window = new WriteFailureWindow(Threshold, Window);

        window.Record(TestData.At, success: false);
        window.Record(TestData.At.AddMinutes(1), success: false);

        Assert.False(window.ShouldTripAt(TestData.At.AddMinutes(1)));
        Assert.Equal(2, window.FailureCount);
    }

    [Fact]
    public void 任一次成功即清零()
    {
        var window = new WriteFailureWindow(Threshold, Window);
        window.Record(TestData.At, success: false);
        window.Record(TestData.At.AddSeconds(10), success: false);

        window.Record(TestData.At.AddSeconds(20), success: true);

        Assert.Equal(0, window.FailureCount);
        Assert.False(window.ShouldTripAt(TestData.At.AddSeconds(20)));

        // 清零后需重新累积 3 次才再次触发。
        window.Record(TestData.At.AddSeconds(30), success: false);
        window.Record(TestData.At.AddSeconds(40), success: false);
        Assert.False(window.ShouldTripAt(TestData.At.AddSeconds(40)));
    }

    [Fact]
    public void 超出窗口的旧失败被淘汰()
    {
        var window = new WriteFailureWindow(Threshold, Window);
        window.Record(TestData.At, success: false);
        window.Record(TestData.At.AddSeconds(10), success: false);

        // 6 min 后才来的第三次：前两次已在窗口外。
        window.Record(TestData.At.AddMinutes(6), success: false);

        Assert.Equal(1, window.FailureCount);
        Assert.False(window.ShouldTripAt(TestData.At.AddMinutes(6)));
    }

    [Fact]
    public void 按给定时刻查询_不把过期失败算进去()
    {
        var window = new WriteFailureWindow(Threshold, Window);
        window.Record(TestData.At, success: false);
        window.Record(TestData.At.AddSeconds(1), success: false);
        window.Record(TestData.At.AddSeconds(2), success: false);

        Assert.True(window.ShouldTripAt(TestData.At.AddSeconds(3)));
        Assert.False(window.ShouldTripAt(TestData.At.AddMinutes(10)));
    }

    /// <summary>
    /// 幽灵触发的回归测试：三次失败之后<b>不再有任何新写入</b>，只把「现在」推到窗口之外，
    /// 判定必须变回 false。无参的 ShouldTrip 会在这种场景下永远停在 true。
    /// </summary>
    [Fact]
    public void 三次失败后等待超过窗口时长再按新时刻判定_不再触发()
    {
        var window = new WriteFailureWindow(Threshold, Window);
        window.Record(TestData.At, success: false);
        window.Record(TestData.At.AddSeconds(1), success: false);
        window.Record(TestData.At.AddSeconds(2), success: false);

        Assert.True(window.ShouldTripAt(TestData.At.AddSeconds(2)));

        // 期间没有任何 Record 调用，只是时间流逝。
        var later = TestData.At.AddSeconds(2) + Window + TimeSpan.FromSeconds(1);

        Assert.False(window.ShouldTripAt(later));
    }

    [Fact]
    public void 窗口边界_恰好等于窗口时长的失败仍计入()
    {
        var window = new WriteFailureWindow(Threshold, Window);
        window.Record(TestData.At, success: false);
        window.Record(TestData.At.AddSeconds(1), success: false);
        window.Record(TestData.At.AddSeconds(2), success: false);

        // 恰好在窗口右端上：三条都还能算（<= 窗口）。
        Assert.True(window.ShouldTripAt(TestData.At + Window));
    }

    [Fact]
    public void 乱序时间戳_窗口右端不倒退()
    {
        var window = new WriteFailureWindow(Threshold, Window);
        window.Record(TestData.At.AddMinutes(6), success: false);

        // 迟到的 6 分钟前的失败落在窗口外，必须被丢弃。
        window.Record(TestData.At, success: false);

        Assert.Equal(1, window.FailureCount);
        Assert.False(window.ShouldTripAt(TestData.At.AddMinutes(6)));
    }

    [Fact]
    public void 乱序但仍在窗口内的失败_正常计入()
    {
        var window = new WriteFailureWindow(Threshold, Window);
        window.Record(TestData.At.AddMinutes(4), success: false);
        window.Record(TestData.At.AddMinutes(3), success: false);
        window.Record(TestData.At.AddMinutes(2), success: false);

        Assert.True(window.ShouldTripAt(TestData.At.AddMinutes(4)));
        Assert.Equal(3, window.FailureCount);
    }

    [Fact]
    public void 乱序到达的成功_同样清零()
    {
        var window = new WriteFailureWindow(Threshold, Window);
        window.Record(TestData.At.AddMinutes(4), success: false);
        window.Record(TestData.At.AddMinutes(1), success: true);

        Assert.Equal(0, window.FailureCount);
        Assert.False(window.ShouldTripAt(TestData.At.AddMinutes(4)));
    }

    [Fact]
    public void 按安全策略创建_使用策略阈值与窗口()
    {
        var window = new WriteFailureWindow(SafetyPolicy.Default);

        window.Record(TestData.At, success: false);
        window.Record(TestData.At.AddSeconds(1), success: false);
        Assert.False(window.ShouldTripAt(TestData.At.AddSeconds(1)));

        window.Record(TestData.At.AddSeconds(2), success: false);
        Assert.True(window.ShouldTripAt(TestData.At.AddSeconds(2)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void 阈值非法_抛参数异常(int threshold)
    {
        Assert.Throws<ArgumentException>(() => new WriteFailureWindow(threshold, Window));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void 窗口非正_抛参数异常(int seconds)
    {
        Assert.Throws<ArgumentException>(() => new WriteFailureWindow(Threshold, TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void 策略为null_抛参数空异常()
    {
        Assert.Throws<ArgumentNullException>(() => new WriteFailureWindow((SafetyPolicy)null!));
    }
}
