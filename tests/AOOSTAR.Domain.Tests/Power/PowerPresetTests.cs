using AOOSTAR.Domain.Ports;
using AOOSTAR.Domain.Power;

namespace AOOSTAR.Domain.Tests.Power;

/// <summary>
/// 功耗三档。数值来自 M10 grill 用户裁决 + 370 逐档实测（docs/impl/m10-1-verification.md），
/// 用例把它们钉成<b>字面值</b>：任何"顺手调一调"的改动都必须在这里显式改断言，而不是悄悄漂移。
/// </summary>
public sealed class PowerPresetTests
{
    [Theory]
    [InlineData(PowerModeKind.Quiet, 30.0, 35.0, 40.0)]
    [InlineData(PowerModeKind.Balanced, 40.0, 45.0, 54.0)]
    [InlineData(PowerModeKind.Performance, 45.0, 54.0, 65.0)]
    public void 三档预设参数与M10裁决值一致(PowerModeKind kind, double stapm, double slow, double fast)
    {
        var preset = PowerPreset.For(kind);

        Assert.NotNull(preset);
        Assert.Equal(kind, preset!.Kind);
        Assert.Equal(stapm, preset.StapmW);
        Assert.Equal(slow, preset.PptSlowW);
        Assert.Equal(fast, preset.PptFastW);
    }

    [Fact]
    public void 三档预设都满足Stapm不大于Slow不大于Fast()
    {
        foreach (var preset in new[] { PowerPreset.Quiet, PowerPreset.Balanced, PowerPreset.Performance })
        {
            Assert.True(
                preset.StapmW <= preset.PptSlowW && preset.PptSlowW <= preset.PptFastW,
                $"{preset.DisplayName}：{preset.StapmW}/{preset.PptSlowW}/{preset.PptFastW} 违反单调包络");
        }
    }

    [Theory]
    [InlineData(45.0, 40.0, 50.0)]
    [InlineData(35.0, 50.0, 45.0)]
    public void 构造期拒绝三参数倒挂(double stapm, double slow, double fast)
    {
        // 倒挂在固件里是未定义行为：宁可装配期炸，也不要在硬件上留一个写了一半的功耗状态。
        Assert.Throws<ArgumentException>(() =>
            new PowerPreset(PowerModeKind.Manual, "倒挂", stapm, slow, fast));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    public void 构造期拒绝非有限或非正的功率(double bad)
    {
        // NaN 流到 SMU 会被当成极大值，等于把档位写成"无限制"。
        Assert.Throws<ArgumentException>(() =>
            new PowerPreset(PowerModeKind.Manual, "非法", bad, bad, bad));
    }

    [Fact]
    public void 构造期拒绝空显示名()
    {
        Assert.ThrowsAny<ArgumentException>(() =>
            new PowerPreset(PowerModeKind.Manual, " ", 30.0, 30.0, 30.0));
    }

    [Fact]
    public void ToTarget按端口参数顺序映射StapmFastSlow()
    {
        // 端口记录是 (StapmW, PptFastW, PptSlowW)，本记录是 (Stapm, Slow, Fast)：
        // 顺序不一致是既有契约，映射只能有一个出口，所以钉死它。
        var target = PowerPreset.Balanced.ToTarget();

        Assert.Equal(40.0, target.StapmW);
        Assert.Equal(54.0, target.PptFastW);
        Assert.Equal(45.0, target.PptSlowW);
    }

    [Theory]
    [InlineData(PowerModeKind.Quiet, 28.0, 42.0)]
    [InlineData(PowerModeKind.Balanced, 38.0, 56.0)]
    [InlineData(PowerModeKind.Performance, 43.0, 70.0)]
    public void 档位带是字面值而非推算(PowerModeKind kind, double min, double max)
    {
        var band = PowerPreset.BandOf(kind);

        Assert.NotNull(band);
        Assert.Equal(min, band!.Value.MinW);
        Assert.Equal(max, band.Value.MaxW);
    }

    [Fact]
    public void 每档预设的三个分量都落在本档区间内()
    {
        foreach (var preset in new[] { PowerPreset.Quiet, PowerPreset.Balanced, PowerPreset.Performance })
        {
            var band = PowerPreset.BandOf(preset.Kind);
            Assert.NotNull(band);

            foreach (var value in new[] { preset.StapmW, preset.PptSlowW, preset.PptFastW })
            {
                Assert.InRange(value, band!.Value.MinW, band.Value.MaxW);
            }
        }
    }

    [Fact]
    public void 三档档位带允许交叠且并集连续覆盖28到70()
    {
        // M10-4：带交叠是刻意设计（三档单值化后相邻档目标值彼此贴近，带必须包住各自三个分量）。
        // 交叠带来的"一个值属多档"由 PowerTier 的 STAPM 候选集 + Fast 印证消歧处理，
        // 带本身不再承担唯一性责任；并集 [28,70] 连续，任何夹内自定义值都落进至少一条带。
        var quiet = PowerPreset.BandOf(PowerModeKind.Quiet)!.Value;
        var balanced = PowerPreset.BandOf(PowerModeKind.Balanced)!.Value;
        var performance = PowerPreset.BandOf(PowerModeKind.Performance)!.Value;

        Assert.True(quiet.MaxW >= balanced.MinW, $"安静上沿 {quiet.MaxW} 与平衡下沿 {balanced.MinW} 应交叠");
        Assert.True(balanced.MaxW >= performance.MinW, $"平衡上沿 {balanced.MaxW} 与性能下沿 {performance.MinW} 应交叠");
        Assert.Equal(28.0, quiet.MinW);
        Assert.Equal(70.0, performance.MaxW);
    }

    [Fact]
    public void 手动档没有内置预设也没有档位区间()
    {
        Assert.Null(PowerPreset.For(PowerModeKind.Manual));
        Assert.Null(PowerPreset.BandOf(PowerModeKind.Manual));
    }

    [Fact]
    public void 解构与位置记录同序()
    {
        var (kind, name, stapm, slow, fast) = PowerPreset.Performance;

        Assert.Equal(PowerModeKind.Performance, kind);
        Assert.Equal("性能", name);
        Assert.Equal(45.0, stapm);
        Assert.Equal(54.0, slow);
        Assert.Equal(65.0, fast);
    }

    [Fact]
    public void 预设是单例可直接引用()
    {
        // 三档是常量语义：每次 new 一份会让"值相等但引用不等"的判定在别处踩坑。
        Assert.Same(PowerPreset.Quiet, PowerPreset.For(PowerModeKind.Quiet));
        Assert.Same(PowerPreset.Balanced, PowerPreset.For(PowerModeKind.Balanced));
        Assert.Same(PowerPreset.Performance, PowerPreset.For(PowerModeKind.Performance));
    }
}
