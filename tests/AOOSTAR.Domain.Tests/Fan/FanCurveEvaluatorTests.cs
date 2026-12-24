namespace AOOSTAR.Domain.Tests.Fan;

/// <summary>
/// <see cref="FanCurveEvaluator"/>：阶梯保持、滞回、输出端下限/上限、复位（SDS §7.2、#97）。
/// <para>
/// 这些用例是「曲线求值」这一层的唯一判据：全部为纯函数式断言（给定温度 → 固定占空比），
/// 不涉及硬件、时钟与线程。变异自验的两条基线（去掉滞回比较、去掉 max(duty, MinStartup)）
/// 分别由 <see cref="滞回_升到八十后小幅回落不降档"/> 与
/// <see cref="最低启动占空比_曲线给五_输出十五"/> 拦住。
/// </para>
/// </summary>
public sealed class FanCurveEvaluatorTests
{
    /// <summary>
    /// 测试用三点曲线：45/30 → 80/75 → 100/100（#106 之前的出厂锚点，字面量写死，
    /// 不跟 <see cref="FanCurveProfile.CreateDefault"/> 一起漂移——这样曲线的「阶梯/滞回」
    /// 语义断言始终针对同一组边界值）。
    /// </summary>
    private static FanCurve 平衡曲线() => 曲线((45.0, 30.0), (80.0, 75.0), (100.0, 100.0));

    private static FanCurve 曲线(params (double Temp, double Duty)[] points) =>
        new(points.Select(p => new FanCurvePoint(p.Temp, p.Duty)).ToArray());

    [Fact]
    public void 阶梯保持_区间内温度变化不改变占空比()
    {
        var evaluator = new FanCurveEvaluator(平衡曲线());

        // 取值刻意跨过区间两端附近：只要没到下一档的下边界，就仍然是 P[0] 的 30 %。
        Assert.Equal(30.0, evaluator.Evaluate(45.0), precision: 10);
        Assert.Equal(30.0, evaluator.Evaluate(52.0), precision: 10);
        Assert.Equal(30.0, evaluator.Evaluate(79.9), precision: 10);
    }

    [Fact]
    public void 档位边界_左闭右开()
    {
        var evaluator = new FanCurveEvaluator(平衡曲线());

        Assert.Equal(30.0, evaluator.Evaluate(79.999), precision: 10);
        Assert.Equal(75.0, evaluator.Evaluate(80.0), precision: 10);
        Assert.Equal(100.0, evaluator.Evaluate(100.0), precision: 10);
    }

    [Fact]
    public void 超出曲线范围_两端保持端点档位()
    {
        Assert.Equal(30.0, new FanCurveEvaluator(平衡曲线()).Evaluate(-20.0), precision: 10);
        Assert.Equal(100.0, new FanCurveEvaluator(平衡曲线()).Evaluate(120.0), precision: 10);
    }

    [Fact]
    public void 滞回_升到八十后小幅回落不降档()
    {
        var evaluator = new FanCurveEvaluator(平衡曲线());

        Assert.Equal(30.0, evaluator.Evaluate(79.0), precision: 10);
        Assert.Equal(75.0, evaluator.Evaluate(80.0), precision: 10);

        // 降到 79.9：按阶梯本应回到 30 %，但 79.9 未低于 80 - 2 = 78，必须保持 75 %。
        Assert.Equal(75.0, evaluator.Evaluate(79.9), precision: 10);

        // 恰好 78 不降档（判据是严格小于），78.0 仍在滞回带内侧。
        Assert.Equal(75.0, evaluator.Evaluate(78.0), precision: 10);

        // 低于 78 才降档。
        Assert.Equal(30.0, evaluator.Evaluate(77.9), precision: 10);
    }

    [Fact]
    public void 滞回为零_退化为纯阶梯()
    {
        var evaluator = new FanCurveEvaluator(平衡曲线(), hysteresisC: 0.0);

        Assert.Equal(75.0, evaluator.Evaluate(80.0), precision: 10);
        Assert.Equal(30.0, evaluator.Evaluate(79.9), precision: 10);
    }

    [Fact]
    public void 降档需逐档穿越各自的滞回带()
    {
        var evaluator = new FanCurveEvaluator(平衡曲线());

        Assert.Equal(100.0, evaluator.Evaluate(100.0), precision: 10);

        // 98 < 100 - 2 才能退出末档；此时落到第二档（80/75），而不是一路掉到 30 %。
        Assert.Equal(75.0, evaluator.Evaluate(97.9), precision: 10);

        // 再降到 79.9：仍未低于 78，保持 75 %。
        Assert.Equal(75.0, evaluator.Evaluate(79.9), precision: 10);
        Assert.Equal(30.0, evaluator.Evaluate(77.9), precision: 10);
    }

    [Fact]
    public void 最低启动占空比_曲线给五_输出十五()
    {
        var evaluator = new FanCurveEvaluator(曲线((40.0, 5.0), (70.0, 5.0), (90.0, 5.0)));

        // 曲线只给 5 %，低于实测地板的上沿 15 %（1–15 % 同为 ≈314 rpm，且更低只会更难被维持）：
        // 输出端必须抬到 15 %（FanCurveEvaluator.DefaultMinStartupPercent）。
        Assert.Equal(15.0, evaluator.Evaluate(50.0), precision: 10);
    }

    [Fact]
    public void 最低启动占空比_取曲线值与下限的较大者()
    {
        var evaluator = new FanCurveEvaluator(曲线((40.0, 5.0), (70.0, 5.0), (90.0, 5.0)), minStartupPercent: 35.0);

        Assert.Equal(35.0, evaluator.Evaluate(50.0), precision: 10);
    }

    [Fact]
    public void 最低启动占空比_不大于曲线值时不抬高()
    {
        var evaluator = new FanCurveEvaluator(平衡曲线(), minStartupPercent: 25.0);

        Assert.Equal(30.0, evaluator.Evaluate(50.0), precision: 10);
    }

    [Fact]
    public void 上限_曲线满值输出不越过一百()
    {
        // 曲线点本身在构造期已被限制在 0..100（超过 120 的点 FanCurve 直接拒绝，见 FanCurveProfileTests），
        // 这里只验证输出端夹取不会把 100 变成别的值。
        var evaluator = new FanCurveEvaluator(曲线((45.0, 30.0), (80.0, 100.0), (95.0, 100.0)));

        Assert.Equal(100.0, evaluator.Evaluate(90.0), precision: 10);
    }

    [Fact]
    public void 复位后_重新按温度落档而不是沿用旧档()
    {
        var evaluator = new FanCurveEvaluator(平衡曲线());

        Assert.Equal(75.0, evaluator.Evaluate(85.0), precision: 10);
        Assert.Equal(75.0, evaluator.Evaluate(79.5), precision: 10);

        // Reset 之后没有历史档位：79.5 落在 [45,80) 区间，必须从最低适用档（30 %）开始。
        evaluator.Reset();

        Assert.Equal(30.0, evaluator.Evaluate(79.5), precision: 10);
    }

    [Fact]
    public void 新建实例_首拍即为温度对应档位()
    {
        var evaluator = new FanCurveEvaluator(平衡曲线());

        Assert.Equal(-1, evaluator.LastBandIndex);

        // 没有历史档位就没有滞回可保持：79.5 落在 [45,80) 区间，首拍直接给 30 %。
        Assert.Equal(30.0, evaluator.Evaluate(79.5), precision: 10);
        Assert.Equal(0, evaluator.LastBandIndex);
    }

    [Fact]
    public void 温度非有限_请求满速且不推进档位()
    {
        var evaluator = new FanCurveEvaluator(平衡曲线());

        Assert.Equal(30.0, evaluator.Evaluate(50.0), precision: 10);
        Assert.Equal(100.0, evaluator.Evaluate(double.NaN), precision: 10);
        Assert.Equal(100.0, evaluator.Evaluate(double.PositiveInfinity), precision: 10);

        // 坏读数不得污染档位状态：恢复后仍在第 1 档。
        Assert.Equal(0, evaluator.LastBandIndex);
        Assert.Equal(30.0, evaluator.Evaluate(52.0), precision: 10);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.9)]
    [InlineData(100.1)]
    [InlineData(101.0)]
    [InlineData(double.NaN)]
    public void 最低启动占空比越界_抛参数越界异常(double minStartupPercent)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new FanCurveEvaluator(平衡曲线(), minStartupPercent: minStartupPercent));
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(double.NaN)]
    public void 滞回带宽为负或非有限_抛参数越界异常(double hysteresisC)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new FanCurveEvaluator(平衡曲线(), hysteresisC: hysteresisC));
    }

    [Fact]
    public void 曲线为空_抛空引用异常()
    {
        Assert.Throws<ArgumentNullException>(() => new FanCurveEvaluator(null!));
    }
}
