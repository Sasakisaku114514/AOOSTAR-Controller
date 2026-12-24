namespace AOOSTAR.Domain.Tests;

/// <summary>FanLimits 不变量：允许在构造期抛 <see cref="ArgumentException"/>（配置期错误，非安全通道）。</summary>
public sealed class FanLimitsTests
{
    [Fact]
    public void 合法限值_正常构造()
    {
        var limits = new FanLimits(20.0, 100.0, 10.0, TimeSpan.FromSeconds(5));

        Assert.Equal(20.0, limits.MinPercent, precision: 10);
        Assert.Equal(100.0, limits.MaxPercent, precision: 10);
        Assert.Equal(10.0, limits.MaxStepPerSecond, precision: 10);
        Assert.Equal(TimeSpan.FromSeconds(5), limits.StaleTimeout);
    }

    [Fact]
    public void 下限恰为一_合法()
    {
        var limits = new FanLimits(1.0, 2.0, 0.5, TimeSpan.FromSeconds(5));

        Assert.Equal(1.0, limits.MinPercent, precision: 10);
    }

    [Theory]
    [InlineData(0.9)]
    [InlineData(0.0)]
    [InlineData(-5.0)]
    [InlineData(double.NaN)]
    public void 下限小于一_抛参数异常(double minPercent)
    {
        Assert.Throws<ArgumentException>(
            () => new FanLimits(minPercent, 100.0, 10.0, TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(50.0, 50.0)]
    [InlineData(60.0, 50.0)]
    [InlineData(20.0, double.NaN)]
    public void 下限不小于上限_抛参数异常(double minPercent, double maxPercent)
    {
        Assert.Throws<ArgumentException>(
            () => new FanLimits(minPercent, maxPercent, 10.0, TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    public void 每秒最大步进非正_抛参数异常(double maxStepPerSecond)
    {
        Assert.Throws<ArgumentException>(
            () => new FanLimits(20.0, 100.0, maxStepPerSecond, TimeSpan.FromSeconds(5)));
    }

    /// <summary>
    /// 上限超过 100 % 直接拒绝（N31）。
    /// </summary>
    /// <remarks>
    /// <b>为什么不能靠 <see cref="FanLimits.Clamp"/> 兜底</b>：夹紧会把 120 变成 100，
    /// 风扇长期满转、噪音换成"查不出来的硬件问题"。上限越界只可能来自上游换算错误
    /// （例如把 0–255 的原始值当百分比），这种错误必须在配置期炸出来。
    /// NaN 上限由前一条「下限不小于上限」的取反判据接住（抛 <see cref="ArgumentException"/>），
    /// 这里只钉"数值越界"这一类。
    /// </remarks>
    [Theory]
    [InlineData(120.0)]
    [InlineData(100.5)]
    [InlineData(double.PositiveInfinity)]
    public void 上限超过一百_抛越界异常(double maxPercent)
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(
            () => new FanLimits(20.0, maxPercent, 10.0, TimeSpan.FromSeconds(5)));

        Assert.Equal("maxPercent", error.ParamName);
    }

    [Fact]
    public void 上限恰为一百_合法()
    {
        var limits = new FanLimits(20.0, 100.0, 10.0, TimeSpan.FromSeconds(5));

        Assert.Equal(100.0, limits.MaxPercent, precision: 10);
    }

    [Fact]
    public void 夹取_把越界目标拉回限值范围()
    {
        var limits = new FanLimits(20.0, 90.0, 10.0, TimeSpan.FromSeconds(5));

        Assert.Equal(20.0, limits.Clamp(5.0), precision: 10);
        Assert.Equal(90.0, limits.Clamp(100.0), precision: 10);
        Assert.Equal(55.0, limits.Clamp(55.0), precision: 10);
    }

    /// <summary>
    /// 安全侧夹取（SDS v3.1 §3.3 规则 4）：<c>Math.Clamp(NaN, min, max)</c> 返回 NaN，
    /// NaN 会一路直达硬件。因此 NaN / ±Inf 必须落到 <see cref="FanLimits.MaxPercent"/>：
    /// 散热优先，宁可吵，不可过热。
    /// </summary>
    [Fact]
    public void 夹取_NaN落到上限而不是NaN()
    {
        var limits = new FanLimits(20.0, 90.0, 10.0, TimeSpan.FromSeconds(5));

        var clamped = limits.Clamp(double.NaN);

        Assert.False(double.IsNaN(clamped));
        Assert.Equal(90.0, clamped, precision: 10);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.PositiveInfinity)]
    public void 夹取_非有限输入一律落到上限(double value)
    {
        var limits = new FanLimits(20.0, 90.0, 10.0, TimeSpan.FromSeconds(5));

        Assert.Equal(90.0, limits.Clamp(value), precision: 10);
    }

    [Fact]
    public void 输入合法性判定_非NaN且有限才算合法()
    {
        Assert.False(FanLimits.IsValidInput(double.NaN));
        Assert.False(FanLimits.IsValidInput(double.PositiveInfinity));
        Assert.False(FanLimits.IsValidInput(double.NegativeInfinity));
        Assert.True(FanLimits.IsValidInput(0.0));
        Assert.True(FanLimits.IsValidInput(-1.0));
        Assert.True(FanLimits.IsValidInput(100.0));
    }
}

/// <summary>
/// FanCurve：构造期校验结构不变量（点数 3..8 / 严格递增 / 占空比 0..100 / 无 NaN），
/// <see cref="FanCurve.Validate"/> 只校验与机器限值相关的两项（SDS v3.1 §3.4）。
/// </summary>
public sealed class FanCurveTests
{
    private static readonly FanLimits Limits = new(20.0, 100.0, 10.0, TimeSpan.FromSeconds(5));

    [Fact]
    public void 构造时合法四点曲线_直接可用()
    {
        var curve = new FanCurve(ValidPoints());

        Assert.Equal(4, curve!.Points.Count);
    }

    [Fact]
    public void 构造时点集为null_抛参数空异常()
    {
        Assert.Throws<ArgumentNullException>(() => new FanCurve(null!));
    }

    [Fact]
    public void 构造时含null点_抛参数异常()
    {
        var points = new FanCurvePoint[] { ValidPoints()[0], null!, ValidPoints()[1] };

        Assert.Throws<ArgumentException>(() => new FanCurve(points));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(9)]
    public void 构造时点数不在三到八_抛参数异常(int count)
    {
        var points = Enumerable.Range(0, count)
            .Select(i => new FanCurvePoint(40.0 + i, 30.0 + i))
            .ToArray();

        var ex = Assert.Throws<ArgumentException>(() => new FanCurve(points));
        Assert.Contains("点数", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 构造时温度未严格递增_抛参数异常()
    {
        var points = new[]
        {
            new FanCurvePoint(40.0, 30.0),
            new FanCurvePoint(50.0, 30.0),
            new FanCurvePoint(50.0, 60.0),
            new FanCurvePoint(70.0, 80.0),
        };

        var ex = Assert.Throws<ArgumentException>(() => new FanCurve(points));
        Assert.Contains("严格大于", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 构造时温度递减_抛参数异常()
    {
        var points = new[]
        {
            new FanCurvePoint(70.0, 30.0),
            new FanCurvePoint(60.0, 40.0),
            new FanCurvePoint(80.0, 80.0),
        };

        Assert.Throws<ArgumentException>(() => new FanCurve(points));
    }

    [Fact]
    public void 构造时占空比超出零到一百_抛参数异常()
    {
        var points = new[]
        {
            new FanCurvePoint(40.0, 30.0),
            new FanCurvePoint(60.0, 55.0),
            new FanCurvePoint(80.0, 120.0),
        };

        var ex = Assert.Throws<ArgumentException>(() => new FanCurve(points));
        Assert.Contains("0..100", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 构造时占空比为负_抛参数异常()
    {
        var points = new[]
        {
            new FanCurvePoint(40.0, -1.0),
            new FanCurvePoint(60.0, 55.0),
            new FanCurvePoint(80.0, 90.0),
        };

        Assert.Throws<ArgumentException>(() => new FanCurve(points));
    }

    [Fact]
    public void 构造时含NaN温度_抛参数异常()
    {
        var points = new[]
        {
            new FanCurvePoint(40.0, 20.0),
            new FanCurvePoint(double.NaN, 50.0),
            new FanCurvePoint(80.0, 80.0),
        };

        Assert.Throws<ArgumentException>(() => new FanCurve(points));
    }

    [Fact]
    public void 构造时含NaN占空比_抛参数异常()
    {
        var points = new[]
        {
            new FanCurvePoint(40.0, 20.0),
            new FanCurvePoint(60.0, double.NaN),
            new FanCurvePoint(80.0, 80.0),
        };

        Assert.Throws<ArgumentException>(() => new FanCurve(points));
    }

    [Fact]
    public void 校验_合法曲线通过()
    {
        var result = new FanCurve(ValidPoints()).Validate(Limits, maxSlopePerDegree: 50.0);

        Assert.True(result.IsValid);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void 校验_占空比低于限值下限失败()
    {
        var points = new[]
        {
            new FanCurvePoint(40.0, 10.0),
            new FanCurvePoint(60.0, 55.0),
            new FanCurvePoint(80.0, 100.0),
        };

        var result = new FanCurve(points).Validate(Limits, maxSlopePerDegree: 50.0);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("限值范围", StringComparison.Ordinal));
    }

    [Fact]
    public void 校验_占空比高于限值上限失败()
    {
        var narrow = new FanLimits(20.0, 60.0, 10.0, TimeSpan.FromSeconds(5));
        var points = new[]
        {
            new FanCurvePoint(40.0, 20.0),
            new FanCurvePoint(60.0, 50.0),
            new FanCurvePoint(80.0, 100.0),
        };

        var result = new FanCurve(points).Validate(narrow, maxSlopePerDegree: 50.0);

        Assert.False(result.IsValid);
    }

    [Fact]
    public void 校验_相邻斜率超上限失败()
    {
        var points = new[]
        {
            new FanCurvePoint(40.0, 20.0),
            new FanCurvePoint(41.0, 60.0),
            new FanCurvePoint(80.0, 90.0),
        };

        var result = new FanCurve(points).Validate(Limits, maxSlopePerDegree: 10.0);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("斜率", StringComparison.Ordinal));
    }

    [Fact]
    public void 校验_相邻斜率恰为上限通过()
    {
        var points = new[]
        {
            new FanCurvePoint(40.0, 20.0),
            new FanCurvePoint(50.0, 40.0),
            new FanCurvePoint(60.0, 60.0),
        };

        var result = new FanCurve(points).Validate(Limits, maxSlopePerDegree: 2.0);

        Assert.True(result.IsValid);
    }

    [Fact]
    public void 校验_斜率上限非正失败()
    {
        var result = new FanCurve(ValidPoints()).Validate(Limits, maxSlopePerDegree: 0.0);

        Assert.False(result.IsValid);
    }

    [Fact]
    public void 校验_限值为null失败而不是抛异常()
    {
        var result = new FanCurve(ValidPoints()).Validate(null!, maxSlopePerDegree: 50.0);

        Assert.False(result.IsValid);
    }

    [Fact]
    public void 工厂_结构合法且限值合规_产出可直接下发的曲线()
    {
        var ok = FanCurve.TryCreate(Limits, 50.0, ValidPoints(), out var curve, out var errors);

        Assert.True(ok);
        Assert.NotNull(curve);
        Assert.Empty(errors);
        Assert.Equal(4, curve!.Points.Count);
    }

    [Fact]
    public void 工厂_结构非法_返回false且不抛异常()
    {
        var twoPoints = new[]
        {
            new FanCurvePoint(40.0, 20.0),
            new FanCurvePoint(60.0, 50.0),
        };

        var ok = FanCurve.TryCreate(Limits, 50.0, twoPoints, out var curve, out var errors);

        Assert.False(ok);
        Assert.Null(curve);
        Assert.NotEmpty(errors);
    }

    [Fact]
    public void 工厂_结构合法但限值不合规_返回false并给出限值错误()
    {
        var tooSteep = new[]
        {
            new FanCurvePoint(40.0, 20.0),
            new FanCurvePoint(41.0, 60.0),
            new FanCurvePoint(80.0, 90.0),
        };

        var ok = FanCurve.TryCreate(Limits, 10.0, tooSteep, out var curve, out var errors);

        Assert.False(ok);
        Assert.Null(curve);
        Assert.Contains(errors, e => e.Contains("斜率", StringComparison.Ordinal));
    }

    [Fact]
    public void 工厂_限值为null_返回false不抛异常()
    {
        var ok = FanCurve.TryCreate(null!, 50.0, ValidPoints(), out var curve, out var errors);

        Assert.False(ok);
        Assert.Null(curve);
        Assert.NotEmpty(errors);
    }

    [Fact]
    public void 工厂_点集为null_返回false不抛异常()
    {
        var ok = FanCurve.TryCreate(Limits, 50.0, null!, out var curve, out var errors);

        Assert.False(ok);
        Assert.Null(curve);
        Assert.NotEmpty(errors);
    }

    private static FanCurvePoint[] ValidPoints() => new[]
    {
        new FanCurvePoint(40.0, 20.0),
        new FanCurvePoint(60.0, 50.0),
        new FanCurvePoint(80.0, 80.0),
        new FanCurvePoint(95.0, 100.0),
    };
}

/// <summary>温升急停策略（MaxDutyDeltaC）。</summary>
public sealed class MaxDutyDeltaCTests
{
    private static readonly MaxDutyDeltaC Policy = new(
        Window: TimeSpan.FromSeconds(5),
        DegreesPerSecond: 2.0,
        EscalateToPercent: 100.0);

    [Fact]
    public void 温升速率超过阈值_触发急停()
    {
        // 5 s 内升 11 ℃ → 2.2 ℃/s > 2.0 ℃/s
        Assert.True(Policy.ShouldEscalate(tempAtWindowStartC: 40.0, currentTempC: 51.0));
    }

    [Fact]
    public void 温升速率恰为阈值_不触发()
    {
        Assert.False(Policy.ShouldEscalate(tempAtWindowStartC: 40.0, currentTempC: 50.0));
    }

    [Fact]
    public void 温度下降_不触发()
    {
        Assert.False(Policy.ShouldEscalate(tempAtWindowStartC: 60.0, currentTempC: 45.0));
    }

    [Fact]
    public void 窗口非法_不触发()
    {
        var broken = new MaxDutyDeltaC(TimeSpan.Zero, 2.0, 100.0);

        Assert.False(broken.ShouldEscalate(40.0, 90.0));
    }

    [Fact]
    public void 输入为NaN_不触发()
    {
        Assert.False(Policy.ShouldEscalate(double.NaN, 90.0));
        Assert.False(Policy.ShouldEscalate(40.0, double.NaN));
    }

    [Fact]
    public void 急停目标值只抬不降()
    {
        Assert.Equal(100.0, Policy.EscalatedTarget(40.0), precision: 10);
        Assert.Equal(100.0, Policy.EscalatedTarget(100.0), precision: 10);
    }
}
