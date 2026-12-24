using AOOSTAR.Application.Display;

namespace AOOSTAR.Application.Tests.Display;

/// <summary>
/// 内置屏不可用时的落点选择（SDS §5.5 / U-66 · U-69）。
/// </summary>
/// <remarks>
/// <para>
/// <b>这组用例守的是"成功但不可见"</b>：落点只要落在<b>已关闭</b>的内置矩形上，
/// 摆放就会返回成功、窗口却不在任何活屏里；随后 2 s 自检每一拍把它迁回同一个死坐标，
/// 状态条永久刷屏，用户唯一的出路是重启。这类故障在 395（单屏）上完全不可见。
/// </para>
/// <para>
/// 六种输入逐个钉死：缓存被覆盖 / 缓存不被覆盖 / 只有外接 / 多屏取非主 / 只剩一块 / 全空。
/// </para>
/// </remarks>
public sealed class UnresolvedPlacementTests
{
    private static readonly DisplayRect BuiltIn = new(1920, 0, 3840, 1080);
    private static readonly DisplayRect External = new(0, 0, 1920, 1080);
    private static readonly DisplayRect SecondExternal = new(3840, 0, 5760, 1080);

    [Fact]
    public void 缓存内置矩形被活动屏覆盖时用它()
    {
        // 扩展态：内置屏活动，缓存矩形就是它自己（被自己完整覆盖）。
        var landed = UnresolvedPlacement.Resolve(
            cachedBuiltIn: BuiltIn,
            activeTargets: new[] { External, BuiltIn },
            primary: External,
            isRemote: false);

        Assert.Equal(BuiltIn, landed);
    }

    [Fact]
    public void 缓存内置矩形不被覆盖时不能采用()
    {
        // 「仅外接」之后：缓存还指着 (1920,0) 那块已经关掉的屏。只剩一块活动屏 → 落点是它。
        var landed = UnresolvedPlacement.Resolve(
            cachedBuiltIn: BuiltIn,
            activeTargets: new[] { External },
            primary: External,
            isRemote: false);

        Assert.Equal(External, landed);
    }

    [Fact]
    public void 只有外接时落点就是那块外接屏()
    {
        // 计划 §6.4 的教训：② 的落点必须是唯一活动屏，不能是已关闭的内置矩形。
        var landed = UnresolvedPlacement.Resolve(
            cachedBuiltIn: null,
            activeTargets: new[] { External },
            primary: External,
            isRemote: false);

        Assert.Equal(External, landed);
    }

    [Fact]
    public void 多屏且无缓存时取非主屏那块()
    {
        var landed = UnresolvedPlacement.Resolve(
            cachedBuiltIn: null,
            activeTargets: new[] { External, BuiltIn },
            primary: External,
            isRemote: false);

        Assert.Equal(BuiltIn, landed);

        // 主屏在第二块时对称：取第一块。
        var flipped = UnresolvedPlacement.Resolve(
            cachedBuiltIn: null,
            activeTargets: new[] { BuiltIn, External },
            primary: External,
            isRemote: false);

        Assert.Equal(BuiltIn, flipped);
    }

    [Fact]
    public void 只剩一块活动屏时就是它()
    {
        // 主屏也不在这块上（例如主屏刚被拔掉）：仍然返回这块活动屏，而不是 null。
        var landed = UnresolvedPlacement.Resolve(
            cachedBuiltIn: null,
            activeTargets: new[] { SecondExternal },
            primary: null,
            isRemote: false);

        Assert.Equal(SecondExternal, landed);
    }

    [Fact]
    public void 没有活动屏时无解()
    {
        Assert.Null(UnresolvedPlacement.Resolve(External, Array.Empty<DisplayRect>(), External, isRemote: false));
    }

    [Fact]
    public void 远程会话一律无解()
    {
        Assert.Null(UnresolvedPlacement.Resolve(External, new[] { External, BuiltIn }, External, isRemote: true));
    }

    [Fact]
    public void 零面积缓存矩形不算被覆盖()
    {
        // 未解析出的矩形（0×0）落在任何屏里都"包含"成立，但它摆上去等于窗口 0×0。
        var landed = UnresolvedPlacement.Resolve(
            cachedBuiltIn: new DisplayRect(0, 0, 0, 0),
            activeTargets: new[] { External, BuiltIn },
            primary: External,
            isRemote: false);

        Assert.Equal(BuiltIn, landed);
    }

    [Fact]
    public void 返回的落点永远是活动矩形()
    {
        // 六种形态一起过一遍：无论输入怎么组合，结果都必须是活动集合里的某个矩形。
        var cases = new (DisplayRect? Cached, DisplayRect[] Active, DisplayRect? Primary)[]
        {
            (BuiltIn, new[] { External, BuiltIn }, External),
            (BuiltIn, new[] { External }, External),
            (null, new[] { External }, External),
            (null, new[] { External, BuiltIn }, External),
            (null, new[] { SecondExternal }, null),
        };

        foreach (var (cached, active, primary) in cases)
        {
            var landed = UnresolvedPlacement.Resolve(cached, active, primary, isRemote: false);

            Assert.NotNull(landed);
            Assert.Contains(landed!.Value, active);
        }
    }
}
