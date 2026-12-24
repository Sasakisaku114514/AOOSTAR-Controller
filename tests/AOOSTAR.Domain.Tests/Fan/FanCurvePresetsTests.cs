namespace AOOSTAR.Domain.Tests.Fan;

/// <summary>
/// <see cref="FanCurvePresets"/>：三预设的结构、斜率峰值、最低点固化（SDS #106、§4 验收 A1–A4）。
/// <para>
/// 这批断言防的是「预设曲线看着低、实际下发却高」这类静默失效：曲线首点 15 % 若没有配套的
/// <see cref="FanCurvePreset.MinStartupPercent"/>=15，<see cref="FanCurveEvaluator"/> 会在输出端
/// 把它抬回默认值，需求原地作废而没有任何报错。故这里既断言曲线点，也断言阈值与输出。
/// </para>
/// <para>
/// 校验一律用<b>生产限值</b>（<see cref="FanCurvePresets.ProductionLimits"/>，与装配层同一口径）。
/// 用一条虚构的宽限值（例如下限 1 %）去校验，会让「预设首点低于设备下限」这类错误逃过测试。
/// </para>
/// </summary>
public sealed class FanCurvePresetsTests
{
    /// <summary>三预设（顺序固定，便于按 key 定位失败项）。</summary>
    public static TheoryData<string> 预设键 => new() { "quiet", "standard", "aggressive" };

    private static FanCurvePreset 预设(string key)
    {
        if (!FanCurvePresets.TryGet(key, out var preset))
        {
            throw new InvalidOperationException($"预设 {key} 不存在");
        }

        return preset;
    }

    [Fact]
    public void 三预设_均通过生产限值的设备侧校验()
    {
        Assert.Equal(3, FanCurvePresets.All.Count);

        foreach (var preset in FanCurvePresets.All)
        {
            var result = preset.Curve.Validate(
                FanCurvePresets.ProductionLimits,
                FanCurvePresets.MaxSlopePerDegree);

            Assert.True(result.IsValid, $"{preset.Name}：{string.Join("；", result.Errors)}");
        }
    }

    [Theory]
    [MemberData(nameof(预设键))]
    public void 首点落在曲线域左边界_末点九十度满转(string key)
    {
        var points = 预设(key).Points;

        // 2026-11-11 用户给定曲线：首点落在曲线域内（安静/性能 30 ℃、平衡 40 ℃），
        // 末点必须是 100 ℃ / 100 %（配置入库与下发的硬判据）。
        Assert.Equal(30.0, points[0].TempC, precision: 10);
        Assert.Equal(100.0, points[^1].TempC, precision: 10);
        Assert.Equal(100.0, points[^1].DutyPercent, precision: 10);

        // "90 ℃ 必须满转"：90 ℃ 的求值结果（采样点或插值）必须是 100 %。
        var evaluator = new FanCurveEvaluator(预设(key).Curve, 2.0, FanCurvePresets.MinStartupPercent);
        Assert.Equal(100.0, evaluator.Evaluate(90.0), precision: 10);
    }

    [Theory]
    [MemberData(nameof(预设键))]
    public void 点数不超过八_且温度严格递增(string key)
    {
        var points = 预设(key).Points;

        // 2026-11-11 用户给定曲线：安静 8 点、平衡 8 点、性能 7 点（协议上限 8）。
        Assert.InRange(points.Count, 3, 8);
        for (var i = 1; i < points.Count; i++)
        {
            Assert.True(
                points[i].TempC > points[i - 1].TempC,
                $"{key} 第 {i} 点温度 {points[i].TempC} 未大于前一点 {points[i - 1].TempC}");
        }
    }

    [Theory]
    [MemberData(nameof(预设键))]
    public void 所有点占空比_不低于十五(string key)
    {
        // 独立断言，不靠 FanLimits 夹：下限 15 % 是产品口径，不是设备限值（设备下限是 1 %）。
        foreach (var point in 预设(key).Points)
        {
            Assert.True(point.DutyPercent >= 15.0, $"{key} 存在低于 15 % 的点：{point.DutyPercent}");
        }
    }

    [Theory]
    [InlineData("quiet", 4.0)]
    [InlineData("standard", 2.5)]
    [InlineData("aggressive", 2.0)]
    public void 峰值斜率_锁到新曲线的最陡段(string key, double expectedPeak)
    {
        // 2026-11-11 曲线：安静 80→85→90 两段各 4 %/℃（用户要求 80 ℃ 60 %、90 ℃ 100 % 的必然结果），
        // 平衡最陡 70→78 = 2.5 %/℃，性能 55→65 = 2.0 %/℃。上限常量已抬到 4.5 覆盖这些值。
        var peak = 峰值斜率(预设(key).Points);

        Assert.Equal(expectedPeak, peak, precision: 10);
        Assert.True(peak <= FanCurvePresets.MaxSlopePerDegree);
    }

    [Theory]
    [MemberData(nameof(预设键))]
    public void 最低启动占空比_十五_与曲线首点一致(string key)
    {
        var preset = 预设(key);

        Assert.Equal(15.0, preset.MinStartupPercent, precision: 10);
        Assert.Equal(FanCurvePresets.MinStartupPercent, preset.MinStartupPercent, precision: 10);
        // 首点：安静/平衡 30 %、性能 35 %（用户给定区间的上沿），地板仍是 15 %。
        Assert.True(preset.Points[0].DutyPercent >= preset.MinStartupPercent);
        Assert.True(preset.Points[0].DutyPercent <= 35.0);
    }

    [Theory]
    [MemberData(nameof(预设键))]
    public void 求值器_低温段输出模板首档三十(string key)
    {
        var preset = 预设(key);
        var evaluator = new FanCurveEvaluator(
            preset.Curve,
            preset.HysteresisC,
            preset.MinStartupPercent);

        // 首点以下按首点值（求值器的夹取语义）：30 ℃ 与 0 ℃ 都给首点占空比。
        var firstDuty = preset.Points[0].DutyPercent;
        Assert.Equal(firstDuty, evaluator.Evaluate(30.0), precision: 10);
        Assert.Equal(firstDuty, evaluator.Evaluate(0.0), precision: 10);
    }

    /// <summary>
    /// 逐点数值锁定（审核 P1-2）：只断言结构与斜率峰值不足以发现「中间点被微调」——
    /// 变异实验证明把平衡预设 60 ℃ 的 40 改成 39 时全部用例仍绿。这里把 18 个点
    /// 全部写死成字面量（不从 FanCurvePresets 反读），任何一点漂移都必须红。
    /// </summary>
    [Theory]
    [InlineData("quiet", 30.0, 30.0)]
    [InlineData("quiet", 55.0, 30.0)]
    [InlineData("quiet", 65.0, 35.0)]
    [InlineData("quiet", 72.0, 45.0)]
    [InlineData("quiet", 80.0, 60.0)]
    [InlineData("quiet", 85.0, 80.0)]
    [InlineData("quiet", 90.0, 100.0)]
    [InlineData("quiet", 100.0, 100.0)]
    [InlineData("standard", 30.0, 30.0)]
    [InlineData("standard", 50.0, 35.0)]
    [InlineData("standard", 60.0, 45.0)]
    [InlineData("standard", 70.0, 60.0)]
    [InlineData("standard", 78.0, 80.0)]
    [InlineData("standard", 85.0, 95.0)]
    [InlineData("standard", 90.0, 100.0)]
    [InlineData("standard", 100.0, 100.0)]
    [InlineData("aggressive", 30.0, 35.0)]
    [InlineData("aggressive", 35.0, 35.0)]
    [InlineData("aggressive", 45.0, 40.0)]
    [InlineData("aggressive", 55.0, 55.0)]
    [InlineData("aggressive", 65.0, 75.0)]
    [InlineData("aggressive", 75.0, 90.0)]
    [InlineData("aggressive", 82.0, 100.0)]
    [InlineData("aggressive", 100.0, 100.0)]
    public void 预设逐点数值_锁定字面量(string key, double tempC, double dutyPercent)
    {
        Assert.True(FanCurvePresets.TryGet(key, out var preset));
        var point = preset.Curve.Points.SingleOrDefault(p => p.TempC == tempC);
        Assert.NotNull(point);
        Assert.Equal(dutyPercent, point!.DutyPercent);
    }

    [Fact]
    public void 默认最低启动占空比_十五()
    {
        Assert.Equal(15.0, FanCurveEvaluator.DefaultMinStartupPercent, precision: 10);
    }

    [Theory]
    [InlineData("quiet", "安静")]
    [InlineData("standard", "平衡")]
    [InlineData("aggressive", "性能")]
    public void 显示名按D1裁决_用安静平衡性能且与功率页同词(string key, string expectedName)
    {
        // 2026-11-12 用户裁决 D1：推翻 SDS #102/#106 的"风扇另起一套名"，统一用功率页用语。
        // 跨页同词是有意的——两处描述同一台机器的同一种取舍，两套词只会让用户来回换算。
        var preset = 预设(key);

        Assert.Equal(expectedName, preset.Name);
    }

    [Fact]
    public void 显示名与落盘键_不随改名而变动()
    {
        // 改名只动显示层：key 已写进用户配置与诊断日志，动它就等于让存量配置"选了却找不回"。
        Assert.Equal("quiet", FanCurvePresets.Quiet.Key);
        Assert.Equal("standard", FanCurvePresets.Standard.Key);
        Assert.Equal("aggressive", FanCurvePresets.Aggressive.Key);
    }

    [Fact]
    public void 按键取预设_命中()
    {
        Assert.True(FanCurvePresets.TryGet("quiet", out var quiet));
        Assert.Same(FanCurvePresets.Quiet, quiet);
        Assert.Equal("安静", quiet.Name);

        Assert.True(FanCurvePresets.TryGet("aggressive", out var aggressive));
        Assert.Same(FanCurvePresets.Aggressive, aggressive);
    }

    [Theory]
    [InlineData("balanced")]
    [InlineData("QUIET")]
    [InlineData("")]
    [InlineData(null)]
    public void 按键取预设_未命中_返回空(string? key)
    {
        Assert.False(FanCurvePresets.TryGet(key, out var preset));
        Assert.Null(preset);
    }

    private static double 峰值斜率(IReadOnlyList<FanCurvePoint> points)
    {
        var peak = 0.0;
        for (var i = 1; i < points.Count; i++)
        {
            var slope = Math.Abs(points[i].DutyPercent - points[i - 1].DutyPercent)
                / (points[i].TempC - points[i - 1].TempC);
            peak = Math.Max(peak, slope);
        }

        return peak;
    }
}
