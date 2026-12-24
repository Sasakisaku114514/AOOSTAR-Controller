using AOOSTAR.Application.Control;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Tests.Control;

/// <summary>
/// <see cref="FanCurveService"/>：纯编排（SDS §7.1 选择器→下发之间）。
/// <para>
/// 本类刻意<b>不</b>引用 <c>IFanControlProvider</c>：这些用例证明「给定温度 → 下发目标 + 理由」
/// 可以在没有硬件、没有租约、没有时钟的条件下被完整判定（A 类用例）。执行前置
/// （capability / lease / 固件接管）由控制环判，不在本层。
/// </para>
/// </summary>
public sealed class FanCurveServiceTests
{
    private static FanCurveProfile 配置(bool enabled = true) => new(
        FanCurveProfile.CurrentVersion,
        "平衡",
        [
            new FanCurvePoint(45.0, 30.0),
            new FanCurvePoint(80.0, 75.0),
            new FanCurvePoint(100.0, 100.0),
        ],
        HysteresisC: 2.0,
        MinStartupPercent: 20.0,
        Enabled: enabled);

    [Fact]
    public void 未启用_返回空值由调用方交还固件()
    {
        var service = new FanCurveService(配置(enabled: false));

        // null 是「交还固件」的信号（调用方须走 SetDefaultAsync），不是一个占空比。
        Assert.Null(service.Tick(70.0));
        Assert.False(service.IsEnabled);
    }

    [Fact]
    public void 启用_按档位给出占空比与理由()
    {
        var service = new FanCurveService(配置());

        var decision = service.Tick(72.0);

        Assert.NotNull(decision);
        Assert.Equal(30.0, decision!.DutyPercent, precision: 10);
        Assert.Contains("曲线档 1/3", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("30", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void 启用_升档后滞回在服务层同样生效()
    {
        var service = new FanCurveService(配置());

        Assert.Equal(75.0, service.Tick(85.0)!.DutyPercent, precision: 10);
        Assert.Equal(75.0, service.Tick(79.5)!.DutyPercent, precision: 10);
        Assert.Equal(30.0, service.Tick(77.5)!.DutyPercent, precision: 10);
    }

    [Fact]
    public void 曲线值低于启动下限_输出被抬到最低启动且理由注明()
    {
        var profile = new FanCurveProfile(
            FanCurveProfile.CurrentVersion,
            "静音",
            [
                new FanCurvePoint(40.0, 5.0),
                new FanCurvePoint(70.0, 5.0),
                new FanCurvePoint(90.0, 5.0),
            ],
            HysteresisC: 2.0,
            MinStartupPercent: 20.0,
            Enabled: true);

        var decision = new FanCurveService(profile).Tick(50.0);

        Assert.NotNull(decision);
        Assert.Equal(20.0, decision!.DutyPercent, precision: 10);
        Assert.Contains("最低启动", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void 温度非有限_请求满速并说明原因()
    {
        var service = new FanCurveService(配置());

        var decision = service.Tick(double.NaN);

        Assert.NotNull(decision);
        Assert.Equal(100.0, decision!.DutyPercent, precision: 10);
        Assert.Contains("满速", decision.Reason, StringComparison.Ordinal);

        // 坏读数不推进档位：恢复后仍按温度落档。
        Assert.Equal(30.0, service.Tick(50.0)!.DutyPercent, precision: 10);
    }

    [Fact]
    public void 复位_转发给选择器()
    {
        var service = new FanCurveService(配置());

        Assert.Equal(75.0, service.Tick(85.0)!.DutyPercent, precision: 10);
        Assert.Equal(75.0, service.Tick(79.5)!.DutyPercent, precision: 10);

        service.Reset();

        // 复位后不再保持旧档位：79.5 落在 [45,80) → 30 %。
        Assert.Equal(30.0, service.Tick(79.5)!.DutyPercent, precision: 10);
    }

    [Fact]
    public void 非法配置_构造即抛参数异常()
    {
        var profile = new FanCurveProfile(
            FanCurveProfile.CurrentVersion,
            "坏配置",
            [
                new FanCurvePoint(45.0, 30.0),
                new FanCurvePoint(80.0, 75.0),
            ],
            HysteresisC: 2.0,
            MinStartupPercent: 20.0,
            Enabled: true);

        Assert.Throws<ArgumentException>(() => new FanCurveService(profile));
    }

    [Fact]
    public void 配置为空_抛空引用异常()
    {
        Assert.Throws<ArgumentNullException>(() => new FanCurveService(null!));
    }
}
