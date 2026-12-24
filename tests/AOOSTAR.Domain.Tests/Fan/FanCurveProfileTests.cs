namespace AOOSTAR.Domain.Tests.Fan;

/// <summary>
/// <see cref="FanCurveProfile"/>：结构校验与出厂预设（SDS §7.7、§7.8）。
/// <para>
/// 重点是把「配置期错误」与「设备限值错误」分开：本类只判前者（点数、温度递增、各字段范围），
/// 斜率与机器限值仍由 <see cref="FanCurve.Validate"/> 判——所以这里的用例<b>不</b>引用
/// <see cref="FanLimits"/>，除非是为了证明预设确实能过设备侧校验。
/// </para>
/// </summary>
public sealed class FanCurveProfileTests
{
    private static FanCurveProfile 配置(
        IReadOnlyList<FanCurvePoint> points,
        double hysteresisC = 2.0,
        double minStartupPercent = 20.0,
        bool enabled = true) =>
        new(FanCurveProfile.CurrentVersion, "测试", points, hysteresisC, minStartupPercent, enabled);

    private static FanCurvePoint[] 合法点集() =>
    [
        new FanCurvePoint(45.0, 30.0),
        new FanCurvePoint(80.0, 75.0),
        new FanCurvePoint(100.0, 100.0),
    ];

    [Fact]
    public void 出厂预设_通过校验且锚点与SDS一致()
    {
        var profile = FanCurveProfile.CreateDefault();

        var result = profile.Validate();
        Assert.True(result.IsValid, string.Join("；", result.Errors));

        // V0.1.9（2026-11-11 用户给定）：默认 profile = 平衡预设八点，
        // 首点 30 ℃ / 30 %（重放自查要求首点 ≤30 ℃），末点 100 ℃ / 100 %。
        // 显示名随 D1（2026-11-12）改为功率页用语：此处断言的是「默认指向平衡预设」这件事。
        Assert.Equal("平衡", profile.Name);
        Assert.Equal(FanCurveProfile.CurrentVersion, profile.Version);
        Assert.Equal(8, profile.Points.Count);
        Assert.Equal(30.0, profile.Points[0].TempC, precision: 10);
        Assert.Equal(30.0, profile.Points[0].DutyPercent, precision: 10);
        Assert.Equal(100.0, profile.Points[^1].TempC, precision: 10);
        Assert.Equal(100.0, profile.Points[^1].DutyPercent, precision: 10);
        Assert.Equal(2.0, profile.HysteresisC, precision: 10);
        Assert.Equal(15.0, profile.MinStartupPercent, precision: 10);
    }

    [Fact]
    public void 出厂预设_未启用_接管需用户显式确认()
    {
        // 预设只是「填好的表单」；默认开启等于安装即接管风扇，进程崩溃会把用户留在手动曲线上。
        Assert.False(FanCurveProfile.CreateDefault().Enabled);
    }

    [Fact]
    public void 出厂预设_能被设备侧校验接受()
    {
        // 证明预设可直接下发：满足 FanCurve 结构不变量，且点间斜率在出厂阈值内。
        // 阈值直接用常量而不是写死 2.0：用户给定的曲线在 80–90 ℃ 段是 4 %/℃，
        // 常量抬到 4.5 时这里必须跟着走，否则"预设能下发"的证明就失效了。
        var profile = FanCurveProfile.CreateDefault();
        var limits = new FanLimits(15.0, 100.0, 10.0, TimeSpan.FromSeconds(5));

        var created = FanCurve.TryCreate(limits, FanCurvePresets.MaxSlopePerDegree, profile.Points, out var curve, out var errors);

        Assert.True(created, string.Join("；", errors));
        Assert.NotNull(curve);
    }

    [Fact]
    public void 出厂预设_求值符合阶梯语义()
    {
        var profile = FanCurveProfile.CreateDefault();
        var evaluator = new FanCurveEvaluator(
            new FanCurve(profile.Points),
            profile.HysteresisC,
            profile.MinStartupPercent);

        // 平衡预设（2026-11-11）：40 ℃ 仍是 30 %，50 ℃ 正好落在 35 % 采样点，
        // 85 ℃ 落在 95 % 采样点，90 ℃ 满转（且 100 ℃ 及更高同样满转）。
        Assert.Equal(30.0, evaluator.Evaluate(40.0), precision: 10);
        Assert.Equal(35.0, evaluator.Evaluate(50.0), precision: 10);
        Assert.Equal(95.0, evaluator.Evaluate(85.0), precision: 10);
        Assert.Equal(100.0, evaluator.Evaluate(90.0), precision: 10);
        Assert.Equal(100.0, evaluator.Evaluate(100.0), precision: 10);
    }

    [Fact]
    public void 旧三点profile_写死字面量仍合法_不随默认值漂移()
    {
        // #106 之前的出厂曲线（45/30 → 80/75 → 100/100，MinStartup=20、Hyst=2）仍在用户落盘文件里。
        // 这里刻意全部写死字面量、不调 CreateDefault：一旦有人再改默认值，本用例也不会跟着变味，
        // 从而真正守住「旧配置加载后仍能通过校验与求值」这条兼容性。
        var legacy = new FanCurveProfile(
            FanCurveProfile.CurrentVersion,
            "平衡",
            new[]
            {
                new FanCurvePoint(45.0, 30.0),
                new FanCurvePoint(80.0, 75.0),
                new FanCurvePoint(100.0, 100.0),
            },
            HysteresisC: 2.0,
            MinStartupPercent: 20.0,
            Enabled: true);

        Assert.True(legacy.Validate().IsValid);

        var limits = new FanLimits(20.0, 100.0, 10.0, TimeSpan.FromSeconds(5));
        Assert.True(
            FanCurve.TryCreate(limits, 2.0, legacy.Points, out var curve, out var errors),
            string.Join("；", errors));
        Assert.NotNull(curve);

        var evaluator = new FanCurveEvaluator(
            curve,
            legacy.HysteresisC,
            legacy.MinStartupPercent);

        // 60 ℃ 落在 [45,80) → 30 %；90 ℃ 落在 [80,100) → 75 %。
        Assert.Equal(30.0, evaluator.Evaluate(60.0), precision: 10);
        Assert.Equal(75.0, evaluator.Evaluate(90.0), precision: 10);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(8)]
    public void 点数在合法范围_通过校验(int count)
    {
        var points = Enumerable.Range(0, count)
            .Select(i => new FanCurvePoint(40.0 + (i * 5.0), 30.0))
            .ToArray();

        Assert.True(配置(points).Validate().IsValid);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(9)]
    public void 点数越界_校验失败(int count)
    {
        var points = Enumerable.Range(0, count)
            .Select(i => new FanCurvePoint(40.0 + (i * 5.0), 30.0))
            .ToArray();

        var result = 配置(points).Validate();

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("曲线点数", StringComparison.Ordinal));
    }

    [Fact]
    public void 占空比超过一百_校验失败而不是抛异常()
    {
        // 120 % 这种值来自用户输入/落盘文件：Profile.Validate 必须把它当成可报告的配置错误，
        // 这样加载流程才能「拒绝加载并回落默认」，而不是让控制环崩在一次反序列化上。
        var profile = 配置(
        [
            new FanCurvePoint(45.0, 30.0),
            new FanCurvePoint(80.0, 120.0),
            new FanCurvePoint(100.0, 120.0),
        ]);

        var result = profile.Validate();

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("120", StringComparison.Ordinal));
    }

    [Fact]
    public void 占空比超过一百的配置_不可能进入求值器()
    {
        // 上层唯一的构造路径是 new FanCurve(profile.Points)，它在构造期就拒绝越界点，
        // 因此 FanCurveEvaluator 永远拿到的是一条合法曲线（SDS §7.2 的上限由此双重保证）。
        var profile = 配置(
        [
            new FanCurvePoint(45.0, 30.0),
            new FanCurvePoint(80.0, 120.0),
            new FanCurvePoint(100.0, 120.0),
        ]);

        Assert.Throws<ArgumentException>(() => new FanCurve(profile.Points));
    }

    [Fact]
    public void 温度未严格递增_校验失败()
    {
        var result = 配置(
        [
            new FanCurvePoint(45.0, 30.0),
            new FanCurvePoint(45.0, 50.0),
            new FanCurvePoint(100.0, 100.0),
        ]).Validate();

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("未严格大于", StringComparison.Ordinal));
    }

    [Fact]
    public void 点含非有限值_校验失败()
    {
        var result = 配置(
        [
            new FanCurvePoint(45.0, 30.0),
            new FanCurvePoint(double.NaN, 50.0),
            new FanCurvePoint(100.0, 100.0),
        ]).Validate();

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("NaN", StringComparison.Ordinal));
    }

    [Fact]
    public void 点集为空_校验失败且不抛异常()
    {
        var result = new FanCurveProfile(FanCurveProfile.CurrentVersion, "测试", null!, 2.0, 20.0, true)
            .Validate();

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("null", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(5.1)]
    [InlineData(double.NaN)]
    public void 滞回越界_校验失败(double hysteresisC)
    {
        var result = 配置(合法点集(), hysteresisC: hysteresisC).Validate();

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("滞回", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.9)]
    [InlineData(100.5)]
    [InlineData(double.NaN)]
    public void 最低启动占空比越界_校验失败(double minStartupPercent)
    {
        var result = 配置(合法点集(), minStartupPercent: minStartupPercent).Validate();

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("最低启动", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 启用位任意取值_校验均通过(bool enabled)
    {
        Assert.True(配置(合法点集(), enabled: enabled).Validate().IsValid);
    }
}
