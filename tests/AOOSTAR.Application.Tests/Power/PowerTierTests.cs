using AOOSTAR.Application.Power;
using AOOSTAR.Application.Protocol;

namespace AOOSTAR.Application.Tests.Power;

/// <summary>
/// 档位推断：档位带来源 = <c>PowerPreset.BandOf</c>（全仓唯一来源，不再有第二套区间）。
/// </summary>
/// <remarks>
/// <para>
/// M10-4 三带：<b>安静 28–42 / 平衡 38–56 / 性能 43–70</b>，<b>允许交叠</b>。
/// 交叠下 STAPM 单独定位不再唯一（45 同时落平衡带与性能带），规则改为
/// <b>候选集 + Fast 交集消歧</b>：候选 = STAPM 落带的档，再用 Fast 同带过滤；
/// 恰一档即该档，多档或零档即"无法判定"。
/// </para>
/// <para>
/// 正常写入的三档三个分量都落在本档带内，所以预设三元组总能收敛出唯一结论；
/// 用户自定义（例如 45/45/45）在多个带内同时成立，必须报"无法判定"——
/// 按 STAPM 硬判会给出一个看起来确定、实际没人验证过的结论。
/// </para>
/// </remarks>
public sealed class PowerTierTests
{
    [Theory]
    [InlineData("shared", 30, 35, 40, PowerTierKind.Silent)]
    [InlineData("shared", 40, 45, 54, PowerTierKind.Balanced)]
    [InlineData("shared", 45, 54, 65, PowerTierKind.Performance)]
    [InlineData("shared", 40, 40, 40, PowerTierKind.Custom)]
    [InlineData("shared", 45, 45, 45, PowerTierKind.Custom)]
    [InlineData("shared", 54, 54, 54, PowerTierKind.Custom)]
    [InlineData("shared", 40, 47, 54, PowerTierKind.Indeterminate)]
    [InlineData("shared", 40, double.NaN, 54, PowerTierKind.Unknown)]
    [InlineData("7735u", 20, 25, 28, PowerTierKind.Balanced)]
    [InlineData("7735u", 25, 25, 25, PowerTierKind.Custom)]
    [InlineData("7735u", 45, 45, 45, PowerTierKind.Indeterminate)]
    [InlineData("nex395", 120, 120, 137, PowerTierKind.Custom)]
    [InlineData("nex395", 120, 120, 140, PowerTierKind.Performance)]
    [InlineData("gt37", 45, 45, 45, PowerTierKind.Balanced)]
    public void KnownTableChecksTheCompleteTarget(string table, double a, double b, double c, PowerTierKind expected)
    {
        var read = new PowerReadDto(a, b, c, "smu", false, DateTimeOffset.UtcNow) { PresetTable = table };
        Assert.Equal(expected, PowerTier.Infer(read).Kind);
    }

    [Theory]
    [InlineData("gt37", 45, 45, PowerTierKind.Balanced)]
    [InlineData("nex395", 120, 140, PowerTierKind.Performance)]
    public void CustomIntentBreaksOnlyExactTies(string table, double sustained, double fast, PowerTierKind preset)
    {
        var read = new PowerReadDto(sustained, sustained, fast, "smu", false, DateTimeOffset.UtcNow) { PresetTable = table };
        Assert.Equal(PowerTierKind.Custom, PowerTier.Infer(read, appliedCustomWatts: fast).Kind);
        Assert.Equal(preset, PowerTier.Infer(read, appliedCustomWatts: fast - 1).Kind);
        Assert.Equal(preset, PowerTier.Infer(read).Kind);
    }

    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(30.0, 35.0, 40.0, PowerTierKind.Silent)]      // 安静档 30/35/40：STAPM 候选仅安静，Fast 印证
    [InlineData(28.0, 42.0, 40.0, PowerTierKind.Silent)]      // 带端点同样收敛
    [InlineData(40.0, 45.0, 54.0, PowerTierKind.Balanced)]    // 平衡档 40/45/54：STAPM 40 双候选，Fast 54 消歧
    [InlineData(38.0, 45.0, 54.0, PowerTierKind.Balanced)]
    [InlineData(45.0, 54.0, 65.0, PowerTierKind.Performance)] // 性能档 45/54/65：STAPM 45 双候选，Fast 65 消歧
    [InlineData(43.0, 54.0, 70.0, PowerTierKind.Performance)]
    public void 三分量收敛出唯一档时判为该档(double stapm, double slow, double fast, PowerTierKind expected)
    {
        Assert.Equal(expected, Infer(stapm, slow, fast));
    }

    [Theory]
    [InlineData(40.0, 40.0, 54.0, PowerTierKind.Balanced)]    // 40/54→平衡：安静候选被 Fast 54 排除，性能候选被 STAPM 40 排除
    [InlineData(45.0, 45.0, 65.0, PowerTierKind.Performance)] // 45/65→性能：平衡候选被 Fast 65 排除
    public void 带交叠下Fast印证把候选收敛到唯一档(double stapm, double slow, double fast, PowerTierKind expected)
    {
        // 消歧三用例（M10-4 计划）：带交叠后"首中即返"会误判——stapm 40 先中安静带
        // 而 fast 54 不在安静带里；候选集 + 交集是交叠带下唯一诚实的定位法。
        Assert.Equal(expected, Infer(stapm, slow, fast));
    }

    [Theory]
    [InlineData(45.0, 45.0, 45.0)]  // 45/45/45：STAPM 与 Fast 都同时落平衡带与性能带 → 双候选
    [InlineData(40.0, 40.0, 40.0)]  // 40/40/40：同样双候选（安静带 ∩ 平衡带）
    public void 自定义值在多个带内同时成立时无法判定(double stapm, double slow, double fast)
    {
        // 自定义档不属于三档：三张档位卡全不亮（UI 契约），推断层必须给"无法判定"。
        Assert.Equal(PowerTierKind.Indeterminate, Infer(stapm, slow, fast));
    }

    [Fact]
    public void STAPM与Fast分属不同带时无法判定()
    {
        // STAPM 30 只落安静带、Fast 54 不在安静带：这不是任何一档的合法三元组
        // （三档都三分量同带收敛），说明读数是用户自定义值或串了。
        Assert.Equal(PowerTierKind.Indeterminate, Infer(stapm: 30, slow: 30, fast: 54));
    }

    [Theory]
    [InlineData(25.0)]   // 低于最低带（28）之下
    [InlineData(5.0)]    // 远低于所有带
    [InlineData(80.0)]   // 高于最高带（70）
    public void 落在任何档位带之外时无法判定(double stapm)
    {
        // 三带并集 [28,70] 连续，带外只剩两端；"读到了但解释不了"与"读不到"是两件事：
        // 前者 Indeterminate，后者 Unknown。
        Assert.Equal(PowerTierKind.Indeterminate, Infer(stapm, stapm, stapm));
    }

    [Theory]
    [InlineData(null, 54.0, 65.0)]
    [InlineData(45.0, null, 65.0)]
    [InlineData(45.0, 54.0, null)]
    public void 任一分量读不到时不判定(double? stapm, double? slow, double? fast)
    {
        var result = PowerTier.Infer(new PowerReadDto(stapm, slow, fast, "smu-pawnio", IsSealed: false, T0));

        Assert.Equal(PowerTierKind.Unknown, result.Kind);
        Assert.False(result.IsDetermined);
    }

    [Fact]
    public void 三个分量全空时不判定()
    {
        var result = PowerTier.Infer(new PowerReadDto(null, null, null, "smu-pawnio", IsSealed: false, T0));

        Assert.Equal(PowerTierKind.Unknown, result.Kind);
    }

    [Fact]
    public void 档位带数值定稿但档位识别仍未校准()
    {
        // M10-4 复核：带数值随三档单值化定稿（允许交叠），但"读数能否反推 BIOS 那档"
        // 没做过指纹采集——370 出厂基线 54/54/65（BIOS 为平衡）会被判成"性能"。
        // UI 的"待校准"徽标与"（区间推断）"后缀已在 M10-4 从页面删除（用户裁决），
        // 这个常量降级为内部记录项，保持 false。
        Assert.False(PowerTier.IsCalibrated);
    }

    private static PowerTierKind Infer(double? stapm, double? slow, double? fast) =>
        PowerTier.Infer(new PowerReadDto(stapm, slow, fast, "smu-pawnio", IsSealed: false, T0)).Kind;
}
