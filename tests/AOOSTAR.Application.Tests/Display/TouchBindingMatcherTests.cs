using AOOSTAR.Application.Display;

namespace AOOSTAR.Application.Tests.Display;

/// <summary>
/// 触控绑定判定（SDS §5.7 #76 / AT-2）。
/// </summary>
/// <para>
/// 本文件的每一条断言都在防同一个错误：<b>把"看起来绑好了"当成"绑好了"</b>。
/// 370 实测里未映射设备的矩形与整屏矩形完全相等，所以"矩形相等"这条捷径一定会被踩。
/// </para>
public sealed class TouchBindingMatcherTests
{
    [Fact]
    public void 未映射设备即使矩形等于整屏也判未绑定()
    {
        // 这是 #76 的核心反证：VIRTUAL_DIGITIZER 的 monitor 是 0x0（未映射），
        // 而它的 displayRect 恰好是 (0,0)-(1920,1080)。用矩形判绑定会把它判成"已绑到小屏"，
        // 于是用户在远控时手指与光标错位，而界面上写着"已绑定"。
        var virtualTouch = DisplayTestData.RemoteTouch();
        var displays = new[] { DisplayTestData.Internal() };

        var matched = TouchBindingMatcher.Match(new[] { virtualTouch }, displays);

        Assert.Single(matched);
        Assert.Null(matched[0].MappedGdiName);
        Assert.Equal(default, matched[0].DisplayRect);
    }

    [Fact]
    public void 按显示器GDI名匹配且大小写不敏感()
    {
        // 大小写差异在 GDI 名上真实存在（不同 API 返回的大小写不一致）。
        // 若这里写成区分大小写的比较，幂等判定会永远为假 —— 每次点按钮都重跑一次裸 syscall。
        var touch = DisplayTestData.PhysicalTouch(monitorGdiName: @"\\.\display1");
        var builtIn = DisplayTestData.Internal(gdi: @"\\.\DISPLAY1");

        var matched = TouchBindingMatcher.Match(new[] { touch }, new[] { builtIn });

        Assert.Equal(builtIn.GdiDeviceName, matched[0].MappedGdiName);
        Assert.Equal(builtIn.Bounds, matched[0].DisplayRect);
        Assert.True(TouchBindingMatcher.IsBoundTo(matched[0], builtIn));
    }

    [Fact]
    public void 映射名没命中已知显示器时保留原名且矩形为空()
    {
        // 设备映射到了一块"已经不在"的屏（拔掉了）。此时不能判成未映射（那会丢掉诊断线索），
        // 也不能给出一个矩形（那是猜）。
        var touch = DisplayTestData.PhysicalTouch(monitorGdiName: @"\\.\DISPLAY9");

        var matched = TouchBindingMatcher.Match(new[] { touch }, new[] { DisplayTestData.Internal() });

        Assert.Equal(@"\\.\DISPLAY9", matched[0].MappedGdiName);
        Assert.Equal(default, matched[0].DisplayRect);
        Assert.False(TouchBindingMatcher.IsBoundTo(matched[0], DisplayTestData.Internal()));
    }

    [Fact]
    public void 物理HID标记原样透传不在本类重新分类()
    {
        // #78 的分类是实现层的事（正向白名单 + 路径前缀）。应用层若"顺手再判一次"，
        // 两处判据迟早不一致，而分歧的表现是"设备被静默移出默认集合"。
        var physical = DisplayTestData.PhysicalTouch();
        var remote = DisplayTestData.RemoteTouch();

        var matched = TouchBindingMatcher.Match(new[] { physical, remote }, new[] { DisplayTestData.Internal() });

        Assert.True(matched[0].Device.IsPhysicalHid);
        Assert.False(matched[1].Device.IsPhysicalHid);
        Assert.Same(physical, matched[0].Device);
        Assert.Same(remote, matched[1].Device);
    }

    [Fact]
    public void 输出顺序与输入设备顺序一致()
    {
        // 设置页按输出顺序逐行渲染"设备 X ✓"。顺序不稳会让用户看到列表自己在跳。
        var first = DisplayTestData.PhysicalTouch("MPI7003");
        var second = DisplayTestData.PhysicalTouch("MPI7004", monitorGdiName: null);

        var matched = TouchBindingMatcher.Match(new[] { first, second }, new[] { DisplayTestData.Internal() });

        Assert.Equal("MPI7003", matched[0].Device.ProductName);
        Assert.Equal("MPI7004", matched[1].Device.ProductName);
    }

    [Fact]
    public void 路径相同而GDI名不同时仍判为已绑定()
    {
        // SDS §5.7：切换主屏后 \\.\DISPLAYn 会重排，同一块内置屏可能从 DISPLAY1 变成 DISPLAY2。
        // 设备侧记的还是旧名字，但 path 指向的是同一块玻璃——按名字比会判"未绑定"，
        // 于是每次点按钮都重跑一次裸 syscall（#77.9 的幂等直接失效），而手指其实一直绑对了。
        var builtIn = DisplayTestData.Internal(gdi: @"\\.\DISPLAY1");
        var external = DisplayTestData.External(gdi: @"\\.\DISPLAY2");
        var touch = DisplayTestData.PhysicalTouch(
            monitorGdiName: external.GdiDeviceName,
            monitorDevicePath: builtIn.MonitorDevicePath);

        var matched = TouchBindingMatcher.Match(new[] { touch }, new[] { builtIn, external });

        // 前提断言：设备侧<b>原始</b>映射名与目标屏不同。Match 会把 MappedGdiName 改写成
        // path 命中那块屏的名字，若不钉住原始值，"path 比较改回 GDI 名"这个变异会被改写后的名字
        // 掩盖而仍然通过——这条用例就只是在复述实现，没有钉住 path 口径。
        Assert.NotEqual(builtIn.GdiDeviceName, touch.MonitorGdiName);

        Assert.Equal(TouchIdentity.Path, matched[0].Identity);
        Assert.Equal(builtIn.GdiDeviceName, matched[0].MappedGdiName);
        Assert.True(TouchBindingMatcher.IsBoundTo(matched[0], builtIn));
        Assert.False(TouchBindingMatcher.IsBoundTo(matched[0], external));
    }

    [Fact]
    public void 映射名不在显示器列表里时不得判为已绑定()
    {
        // 设备自报映射到 \\.\DISPLAY2，但本次枚举里根本没有这块屏（拔掉了，或 QDC 读失败少了一条）。
        // 此时 Match 解析不出 MappedDisplay，手里只剩"名字相等"这一个线索——而名字在跨快照时
        // 会重排/复用：同一块内置屏今天叫 DISPLAY1、明天可能叫 DISPLAY2，另一个输出口也可能
        // 刚领到这个名字。没有身份就不宣称"已绑定"：判错成 ✓ 的代价是"界面说绑好了，手指没反应"
        // （#76 的核心错误形态），判成未绑定最坏只是多点一次按钮。
        var touch = DisplayTestData.PhysicalTouch(monitorGdiName: @"\\.\DISPLAY2");
        var builtIn = DisplayTestData.Internal(gdi: @"\\.\DISPLAY1");

        var matched = TouchBindingMatcher.Match(new[] { touch }, new[] { builtIn });

        // 前提：设备侧没带 path、映射屏不在本次枚举里 → 身份未知，证据里不能出现"已绑定"。
        Assert.Null(touch.MonitorDevicePath);
        Assert.Null(matched[0].MappedDisplay);
        Assert.Equal(TouchIdentity.Unknown, matched[0].Identity);
        Assert.Equal(@"\\.\DISPLAY2", matched[0].MappedGdiName);

        // 拿一块 GDI 名恰好等于设备自报名的屏来问：名字对上了，但它不在本次枚举里 → 不得判已绑定。
        var lookalike = DisplayTestData.External(gdi: @"\\.\DISPLAY2");
        Assert.False(TouchBindingMatcher.IsBoundTo(matched[0], lookalike));

        // 反面同样成立：名字对不上的那块当然也不绑定（否则这条用例只是在测"名字比不比"）。
        Assert.False(TouchBindingMatcher.IsBoundTo(matched[0], builtIn));
    }

    [Fact]
    public void 路径不同时即使GDI名相同也判为未绑定()
    {
        // GDI 名口径最危险的形态：名字对上了，但那已经是另一块屏。
        // 只比名字会把"绑在外接屏上"读成"已绑到内置屏"，用户点小屏没有反应，界面却写着 ✓。
        var builtIn = DisplayTestData.Internal(gdi: @"\\.\DISPLAY1");
        var external = DisplayTestData.External(gdi: @"\\.\DISPLAY1");
        var touch = DisplayTestData.PhysicalTouch(
            monitorGdiName: builtIn.GdiDeviceName,
            monitorDevicePath: external.MonitorDevicePath);

        var matched = TouchBindingMatcher.Match(new[] { touch }, new[] { builtIn, external });

        Assert.Equal(TouchIdentity.Path, matched[0].Identity);
        Assert.False(TouchBindingMatcher.IsBoundTo(matched[0], builtIn));
        Assert.True(TouchBindingMatcher.IsBoundTo(matched[0], external));
    }

    [Fact]
    public void 设备侧路径未知时退化为内置标记与target编号并标降级()
    {
        // 370 的内建屏没有 EDID，路径里的 UID 段还会随重插变化，某些驱动干脆不回 target 名。
        // 这时判"未绑定"是错的（设备确实指在内置屏上），判"已绑定"却不说降级也是错的
        // （它没做过路径比对）——正确做法是退化到 IsInternal + TargetId 并显式标 degraded。
        var builtIn = DisplayTestData.Internal(targetId: 100);
        var external = DisplayTestData.External(targetId: 200);
        var touch = DisplayTestData.PhysicalTouch(monitorGdiName: builtIn.GdiDeviceName);

        var matched = TouchBindingMatcher.Match(new[] { touch }, new[] { builtIn, external });

        Assert.Equal(TouchIdentity.Degraded, matched[0].Identity);
        Assert.True(TouchBindingMatcher.IsBoundTo(matched[0], builtIn));

        // 退化口径仍要能区分"不是这块屏"：外接屏的 IsInternal 与 target 编号都不同。
        Assert.False(TouchBindingMatcher.IsBoundTo(matched[0], external));
    }

    [Fact]
    public void 两侧都没路径时匹配不到显示器()
    {
        // 设备没有 path、显示器列表里也没有 path（虚拟屏）：FindDisplay 只能按 GDI 名找。
        // 这里刻意让名字也对不上，输出必须是"有映射名但没命中"——不猜、不给矩形。
        var touch = DisplayTestData.PhysicalTouch(monitorGdiName: @"\\.\DISPLAY9");

        var matched = TouchBindingMatcher.Match(new[] { touch }, new[] { DisplayTestData.Virtual() });

        Assert.Null(matched[0].MappedDisplay);
        Assert.Equal(TouchIdentity.Unknown, matched[0].Identity);
        Assert.Equal(default, matched[0].DisplayRect);
    }
}
