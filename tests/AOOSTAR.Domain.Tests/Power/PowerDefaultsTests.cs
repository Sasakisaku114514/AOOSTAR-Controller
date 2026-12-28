using AOOSTAR.Domain.Power;

namespace AOOSTAR.Domain.Tests.Power;

/// <summary>
/// SKU 白名单目录（SDS §8.2）。<b>未知 SKU 必须解析失败</b>——
/// 白名单是"我方为这台机器的散热负责"的凭据，猜一个近似 SKU 就等于替没实测过的机器下注。
/// </summary>
public sealed class PowerDefaultsTests
{
    private const uint Hx370Family = 0x1A;
    private const string Name395 = "AMD RYZEN AI MAX+ 395 w/ Radeon 8060S";

    [Theory]
    [InlineData("NEX", "1.02", Name395, true)]
    [InlineData("NEX", "1.03", Name395, false)]
    [InlineData("NEX", "1.02", null, false)]
    [InlineData("NEX", "1.02", "AMD RYZEN AI MAX+ 395S w/ Radeon 8060S", false)]
    [InlineData("NEX 395S", "1.02", Name395, true)]
    [InlineData("NEX 395S", "1.02", "AMD Ryzen AI Max+ 3950", false)]
    [InlineData("G-FLIP", "1.02", Name395, false)]
    public void HaloRequiresExactIdentity(string sku, string bios, string? name, bool allowed)
    {
        Assert.Equal(allowed, PowerDefaults.TryResolve(sku, bios, 0x1A, 0x70, name, out _));
    }

    [Fact]
    public void SameAiMaxTableDoesNotCopyBoardSpecificBiosOrFanWiring()
    {
        Assert.True(PowerDefaults.TryResolve("NEX", "1.02", 0x1A, 0x70, Name395, out var nex));
        Assert.True(PowerDefaults.TryResolve("NEX 395S", "1.00", 0x1A, 0x70, "AMD Ryzen AI Max+ 395S", out var s));
        Assert.Equal(MachineModel.Nex395S, s.Board);
        Assert.Equal(nex.PresetTable, s.PresetTable);
        Assert.Same(nex.Presets, s.Presets);
        Assert.Equal(nex.HardMinW, s.HardMinW);
        Assert.Equal(nex.HardMaxW, s.HardMaxW);
        Assert.Equal(nex.ResolveCustomTarget(new(140, 140, 140)), s.ResolveCustomTarget(new(140, 140, 140)));
    }

    [Theory]
    [InlineData(40, 40)]
    [InlineData(119, 119)]
    [InlineData(120, 120)]
    [InlineData(121, 120)]
    [InlineData(140, 120)]
    public void HaloBurstRangeDoesNotRaiseSustainedLimit(double watts, double sustained)
    {
        Assert.True(PowerDefaults.TryResolve("NEX", "1.02", 0x1A, 0x70, Name395, out var profile));
        var target = profile.ResolveCustomTarget(new(watts, watts, watts));
        Assert.Equal(watts, target.PptFastW);
        Assert.Equal(sustained, target.PptSlowW);
        Assert.Equal(sustained, target.StapmW);
    }

    private const uint Hx370Model = 0x24;

    [Fact]
    public void 目录只放已适配的CPU家族且未实测档不锁BIOS()
    {
        // NEX 395 和 G-FLIP 370 分别校验 BIOS。空 SKU 只允许目录中定义的 CPU 匹配规则。
        Assert.All(PowerDefaults.Catalog, row =>
        {
            Assert.NotEqual(MachineModel.Auto, row.Board);
            Assert.Equal(3, row.Presets.Count);
            Assert.Contains(row.CpuFamily, new uint[] { Hx370Family, 0x19 });
        });

        Assert.Equal("1.02", PowerDefaults.Catalog.Single(r => r.Board == MachineModel.Nex395).BiosPattern);
        var strix = PowerDefaults.Catalog.Single(r => r.CpuFamily == Hx370Family && r.SkuPattern == "G-FLIP");
        Assert.Equal(string.Empty,
            PowerDefaults.Catalog.Single(r => r.CpuFamily == Hx370Family && r.SkuPattern == "MACO").BiosPattern);
        Assert.Equal(Hx370Model, strix.CpuModel);
        Assert.Equal("1.28", strix.BiosPattern);

        // 未实测的 Zen4 档不得假装锁了 BIOS（那会让人误以为"这个 BIOS 也测过"）。
        Assert.All(
            PowerDefaults.Catalog.Where(r => r.CpuFamily == 0x19),
            row => Assert.Equal(string.Empty, row.BiosPattern));

        // 7735U 是 28 W 级，2026-12-03 起以专属行存在（CpuNamePattern=7735U，硬夹 10–35）。
        Assert.Contains(PowerDefaults.Catalog, r => string.Equals(r.CpuNamePattern, "7735U", StringComparison.Ordinal));
        Assert.DoesNotContain(PowerDefaults.Catalog, r => r.CpuFamily == 0x19 && r.CpuModel == 0x74 && r.BiosPattern.Length > 0);
    }

    [Fact]
    public void 未实测机型的SKU不再命中()
    {
        // 395 的行删掉之后，它的 SKU 必须解析失败（只读），而不是"回落到最近的一行"。
        Assert.False(PowerDefaults.TryResolve("TianBei HCAIMAX-MI2", "1.03", Hx370Family, Hx370Model, out var defaults));
        Assert.Null(defaults);
    }

    [Fact]
    public void SKU匹配串为SMBIOS原串()
    {
        // 370 实测 Win32_BaseBoard.Product = "G-FLIP"（Manufacturer 不参与拼接）：
        // 若 pattern 写成 "TianBei G-FLIP"，线上永远 miss → 功耗页永久只读。
        Assert.True(PowerDefaults.TryResolve("G-FLIP", "1.28", Hx370Family, Hx370Model, out _));
        Assert.True(PowerDefaults.TryResolve("TianBei G-FLIP", "1.28", Hx370Family, Hx370Model, out _));
    }

    [Fact]
    public void 目录硬夹按行取值()
    {
        // M10-4：三档单值化（最低分量回到 30 = 安静 STAPM），M10-1 的 15 下限收回 30。
        // 自定义输入的合法下界与它恰齐（WithinClamp 用 >= 放行边界值）。上界不动。
        // 2026-12-03：7735U 专属行为 10–35（28 W 级，三档 15/20/25 等保守占位）。
        foreach (var row in PowerDefaults.Catalog)
        {
            if (row.IsAiMax395)
            {
                Assert.Equal(40, row.HardMinW);
                Assert.Equal(140, row.HardMaxW);
                Assert.Equal(120, row.SustainedMaxW);
                continue;
            }
            if (string.Equals(row.CpuNamePattern, "7735U", StringComparison.Ordinal))
            {
                Assert.Equal(PowerDefaults.HardMin7735U, row.HardMinW);
                Assert.Equal(PowerDefaults.HardMax7735U, row.HardMaxW);
                continue;
            }

            Assert.Equal(30.0, row.HardMinW);
            Assert.Equal(row.IsGt37 ? 54.0 : 70.0, row.HardMaxW);
        }
    }

    [Fact]
    public void 型号串区分7735U与6850H()
    {
        // 2026-12-03：7735U 与 6850H 同 CPUID（0x19/0x44），靠型号串区分。
        Assert.True(PowerDefaults.TryResolve(
            "MACO", "1.28", 0x19, 0x44, "AMD Ryzen 7 7735U with Radeon Graphics", out var u));
        Assert.Equal(PowerDefaults.HardMin7735U, u!.HardMinW);
        Assert.Equal(35.0, u.Presets.Single(p => p.Kind == PowerModeKind.Performance).PptFastW);
        // 档位带按机型覆盖：7735U 静音 12–27（默认 28–42 会拒写 15 W）。
        Assert.Equal((12.0, 27.0), u.Presets.Single(p => p.Kind == PowerModeKind.Quiet).Band);

        Assert.True(PowerDefaults.TryResolve(
            "MACO", "1.28", 0x19, 0x44, "AMD Ryzen 7 6850H with Radeon Graphics", out var h));
        Assert.Equal(65.0, h!.Presets.Single(p => p.Kind == PowerModeKind.Performance).PptFastW);
    }

    [Fact]
    public void 真机6850H的MACO_SKU应命中通用Rembrandt档()
    {
        // 2026-12-04：245 真机实测 6850H 的 SMBIOS Product = MACO（不是 G-FLIP）。
        // 它不含 7735U 型号串，应命中通用 Rembrandt 行（45/54/65），不能误中 7735U 专属档。
        Assert.True(PowerDefaults.TryResolve(
            "MACO", "1.00", 0x19, 0x44, "AMD Ryzen 7 PRO 6850H with Radeon Graphics", out var h));
        Assert.Equal(65.0, h!.Presets.Single(p => p.Kind == PowerModeKind.Performance).PptFastW);
        Assert.Equal(30.0, h.HardMinW);
    }

    [Fact]
    public void SKU不同也按CPU型号串命中7735U()
    {
        // 2026-12-03 用户裁决：功耗写入以 CPU 检测为准；MACO-L 的 SMBIOS 串尚未确认。
        Assert.True(PowerDefaults.TryResolve(
            "MACO-L Board", "1.00", 0x19, 0x44, "AMD Ryzen 7 7735U with Radeon Graphics", out var u));
        Assert.Equal(35.0, u!.Presets.Single(p => p.Kind == PowerModeKind.Performance).PptFastW);

        // 非 7735U 的 CPU 不得误中 7735U 专属档（35W）：6850H 命中自己的 MACO 通用档（65W）。
        Assert.True(PowerDefaults.TryResolve(
            "MACO-L Board", "1.00", 0x19, 0x44, "AMD Ryzen 7 6850H with Radeon Graphics", out var h));
        Assert.Equal(65.0, h!.Presets.Single(p => p.Kind == PowerModeKind.Performance).PptFastW);
        Assert.Equal(30.0, h.HardMinW);
    }

    [Fact]
    public void GFLIP的Zen4按8945HS适配()
    {
        // 2026-12-04 用户裁决：G-FLIP 的 Zen4 按 8945HS 适配即可。
        // 204 真机 8945HS = 0x19/0x75（Hawk Point），走全局三档 45/54/65。
        Assert.True(PowerDefaults.TryResolve("G-FLIP", "1.01", 0x19, 0x75,
            "AMD Ryzen 9 PRO 8945HS with Radeon Graphics", out var hs));
        Assert.Equal(65.0, hs!.Presets.Single(p => p.Kind == PowerModeKind.Performance).PptFastW);
        Assert.Equal(30.0, hs.HardMinW);

        Assert.True(PowerDefaults.TryResolve("G-FLIP", "1.01", 0x19, 0x74,
            "AMD Ryzen 7 8845HS", out _));
    }

    [Fact]
    public void MACO全系列按裁决命中对应架构档()
    {
        // 2026-12-04 用户裁决：MACO 系列按表格全面适配。
        // Zen3+：6850H（通用）、7735U（独一档）；Zen4：H255 / Pro8845HS / Pro8945HS；Zen5：HX470（放开 BIOS）。
        Assert.True(PowerDefaults.TryResolve("MACO", "1.00", 0x19, 0x44,
            "AMD Ryzen 7 PRO 6850H with Radeon Graphics", out var h));
        Assert.Equal(65.0, h!.Presets.Single(p => p.Kind == PowerModeKind.Performance).PptFastW);

        Assert.True(PowerDefaults.TryResolve("WORK", "1.00", 0x19, 0x44,
            "AMD Ryzen 7 7735U with Radeon Graphics", out var u));
        Assert.Equal(35.0, u!.Presets.Single(p => p.Kind == PowerModeKind.Performance).PptFastW);

        Assert.True(PowerDefaults.TryResolve("MACO", "1.00", 0x19, 0x74,
            "AMD Ryzen 7 H255", out var phx));
        Assert.Equal(65.0, phx!.Presets.Single(p => p.Kind == PowerModeKind.Performance).PptFastW);

        Assert.True(PowerDefaults.TryResolve("MACO", "1.00", 0x19, 0x75,
            "AMD Ryzen 9 PRO 8945HS", out var hawk));
        Assert.Equal(65.0, hawk!.Presets.Single(p => p.Kind == PowerModeKind.Performance).PptFastW);

        Assert.True(PowerDefaults.TryResolve("MACO", "1.00", 0x1A, 0x24,
            "AMD Ryzen 7 HX470", out var zen5));
        Assert.Equal(65.0, zen5!.Presets.Single(p => p.Kind == PowerModeKind.Performance).PptFastW);

        Assert.True(PowerDefaults.TryResolve("G-FLIP", "1.28", 0x1A, 0x24,
            "AMD Ryzen AI 9 HX 370", out var gflip));
        Assert.Equal("1.28", gflip!.BiosPattern);

        Assert.False(PowerDefaults.TryResolve("SomeOtherBoard", "1.00", 0x19, 0x75,
            "AMD Ryzen 9 PRO 8945HS", out _));
    }

    [Fact]
    public void 型号串读不到时7735U档fail_closed()
    {
        // 生产路径：名字空 -> 该 CPUID 存在型号串行 -> 拒绝（不回落通用 45/54/65）。
        Assert.False(PowerDefaults.TryResolve("G-FLIP", "1.28", 0x19, 0x44, null, out var d));
        Assert.Null(d);
        Assert.False(PowerDefaults.TryResolve("G-FLIP", "1.28", 0x19, 0x44, "  ", out _));

        Assert.False(PowerDefaults.TryResolve("G-FLIP", "1.28", 0x19, 0x44, out _));
        Assert.False(PowerDefaults.TryResolve("MACO", "1.28", 0x19, 0x44, out _));
    }

    [Theory]
    [InlineData("G-FLIP", "1.28")]
    [InlineData("TianBei G-FLIP", "1.28")]
    [InlineData("tianbei g-flip", "1.28")]
    [InlineData(" TianBei  G-FLIP ", "1.28")]
    public void 已知SKU按BIOS解析成功(string sku, string bios)
    {
        Assert.True(PowerDefaults.TryResolve(sku, bios, Hx370Family, Hx370Model, out var defaults));
        Assert.NotNull(defaults);
        Assert.Equal(3, defaults!.Presets.Count);
    }

    [Theory]
    [InlineData("TianBei G-FLIP", "1.28.0")]
    [InlineData("TianBei G-FLIP", "1.28.3")]
    public void BIOS补零与后段写法同样命中(string sku, string bios)
    {
        // 同一版本的不同书写（1.28 / 1.28.0）必须命中，否则线上会被一条无关的段位差挡住。
        Assert.True(PowerDefaults.TryResolve(sku, bios, Hx370Family, Hx370Model, out _));
    }

    [Theory]
    [InlineData("G-FLIP", "1.03")]
    [InlineData("G-FLIP", "")]
    [InlineData("G-FLIP", "1.280")]
    [InlineData("G-FLIP", "1.28a")]
    public void 未实测的BIOS解析失败(string sku, string bios)
    {
        // 1.03 是 395 的 BIOS：从没在 370 上验证过（#103），不能因为"值差不多"就放行。
        // 1.280 是数值 280 而非 28：逐段数值比较不会把它当成同一版本；
        // 1.28a 可能带不同微码，未实测就不放行（保守方向 → 只读）。
        Assert.False(PowerDefaults.TryResolve(sku, bios, Hx370Family, Hx370Model, out var defaults));
        Assert.Null(defaults);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("SomeOtherBoard")]
    [InlineData("GF-LIP")]
    [InlineData("AOOSTAR")]
    [InlineData("HCAIMAX-MI2")]
    public void 未知SKU解析失败(string sku)
    {
        Assert.False(PowerDefaults.TryResolve(sku, "1.28", Hx370Family, Hx370Model, out var defaults));
        Assert.Null(defaults);
    }

    [Fact]
    public void 未登记的变体不得按子串继承功耗档()
    {
        Assert.False(PowerDefaults.TryResolve("G-FLIP Pro", "1.28", Hx370Family, Hx370Model, out _));
        Assert.False(PowerDefaults.TryResolve("G-FLIP Pro", "1.28", Hx370Family, Hx370Model, "HX370", out _));
    }

    [Theory]
    [InlineData(0u, 0u)]
    [InlineData(0x19u, 0x24u)]
    [InlineData(0x1Au, 0x25u)]
    [InlineData(uint.MaxValue, uint.MaxValue)]
    public void 同SKU同BIOS换CPU后不能继承370功耗预设(uint family, uint model)
    {
        // 8945HS 的 CPUID 尚未实测；这里只钉住"任何非 370 身份都拒绝"的安全边界，不预填它的型号值。
        Assert.False(PowerDefaults.TryResolve("G-FLIP", "1.28", family, model, out var defaults));
        Assert.Null(defaults);
    }

    [Fact]
    public void 空SKU与空BIOS参数不抛异常()
    {
        Assert.False(PowerDefaults.TryResolve(null, null, Hx370Family, Hx370Model, out _));
        Assert.False(PowerDefaults.TryResolve("TianBei G-FLIP", null, Hx370Family, Hx370Model, out _));
    }

    [Fact]
    public void 预设越出硬夹的目录行在构造期被拒绝()
    {
        // 越夹的行永远写不进去（服务层会拒），留着只会让 UI 画出点了就报错的按钮。
        var tooHot = new PowerPreset(PowerModeKind.Performance, "性能", 54.0, 60.0, 75.0);
        var tooCold = new PowerPreset(PowerModeKind.Quiet, "安静", 25.0, 28.0, 30.0);

        Assert.Throws<ArgumentException>(() =>
            new PowerDefaults("TianBei TEST", 30.0, 70.0, new[] { tooHot }));

        Assert.Throws<ArgumentException>(() =>
            new PowerDefaults("TianBei TEST", 30.0, 70.0, new[] { tooCold }));
    }

    [Fact]
    public void 硬夹非法或预设为空的目录行在构造期被拒绝()
    {
        Assert.ThrowsAny<ArgumentException>(() =>
            new PowerDefaults("TianBei TEST", 70.0, 30.0, new[] { PowerPreset.Balanced }));

        Assert.ThrowsAny<ArgumentException>(() =>
            new PowerDefaults("TianBei TEST", 30.0, 70.0, Array.Empty<PowerPreset>()));

        Assert.ThrowsAny<ArgumentException>(() =>
            new PowerDefaults(" ", 30.0, 70.0, new[] { PowerPreset.Balanced }));
    }
}
