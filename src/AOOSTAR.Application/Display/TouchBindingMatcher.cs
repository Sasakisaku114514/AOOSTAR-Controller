namespace AOOSTAR.Application.Display;

/// <summary>
/// 触控绑定判定（SDS §5.7 #76）：<b>纯函数</b>，输入"设备列表 + 显示器列表"，输出每台设备的绑定结果。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么判据是"显示器身份"而不是设备自带的矩形</b>：370 实测
/// （<c>GetPointerDeviceRects</c> 的语义是"设备原始范围 + 所映射显示器的当前分辨率"）——
/// 未映射的 <c>\??\VIRTUAL_DIGITIZER</c> 拿到的矩形是 <c>(0,0)-(1920,1080)</c>，
/// 与整屏矩形<b>完全相等</b>。任何"矩形等于屏幕"式的判定都会把未映射设备判成已绑定，
/// 于是用户看到"已绑定"、手指却没有任何反应。
/// </para>
/// <para>
/// <b>身份首选显示器设备路径（<see cref="DisplayTarget.MonitorDevicePath"/>），不是 GDI 名</b>
/// （SDS §5.7）：<c>\\.\DISPLAYn</c> 在切换主屏后会重排，同一块内置屏在两次读回里可能是不同的
/// 名字；拿名字做身份，"绑在另一块屏上"会被读成"已绑到小屏"。path 才是那块玻璃的身份。
/// </para>
/// <para>
/// <b>为什么必须有退化口径</b>：370 的内建屏没有 EDID，且 path 里的 UID 段会随重插变化，
/// 某些驱动根本不回 target 名。任一侧拿不到 path 时退化为 <c>IsInternal + TargetId</c>，
/// 并在 <see cref="TouchBindingView.Identity"/> 上标 <see cref="TouchIdentity.Degraded"/>——
/// 退化可以接受，"假装比过 path"不可以。
/// </para>
/// <para>
/// <b>为什么不比较显示器的句柄数值</b>：句柄在拓扑变化后可能被回收复用，
/// 且它不允许进日志（#76.1）。
/// </para>
/// <para>
/// <b>本类不做物理/虚拟分类</b>：<see cref="TouchDeviceView.IsPhysicalHid"/> 由实现层按 #78
/// 的正向白名单给出，原样透传。分类逻辑放在应用层会让"路径前缀"这种平台知识漏到可单测层之外，
/// 而两处各分一次就是两套判据。
/// </para>
/// </remarks>
public static class TouchBindingMatcher
{
    /// <summary>
    /// 逐设备判定绑定关系，输出顺序与 <paramref name="devices"/> 一致。
    /// </summary>
    /// <param name="devices">设备列表（实现层枚举的原始结果）。</param>
    /// <param name="displays">可用于比对的显示器列表（通常是 AllTargets：小屏被关掉时它不在活动集合里，
    /// 但它仍是合法的映射目标）。</param>
    /// <remarks>
    /// <para>
    /// <paramref name="devices"/> 里 <see cref="TouchDeviceView.MonitorGdiName"/> 为 <c>null</c> 即
    /// <b>未映射</b>（<c>device.monitor == NULL</c>），此时输出 <c>MappedGdiName = null</c> ——
    /// <b>绝不</b>用"恰好等于某块屏"去补一个出来（#76.2 不猜）。
    /// </para>
    /// <para>
    /// 有映射名但没命中任何已知显示器时：<c>MappedGdiName</c> 保留设备侧原名（诊断价值：
    /// "映射到了一块已经不在的屏"），矩形填 <c>default</c>。
    /// </para>
    /// </remarks>
    public static IReadOnlyList<TouchBindingView> Match(
        IReadOnlyList<TouchDeviceView> devices,
        IReadOnlyList<DisplayTarget> displays)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(displays);

        var result = new List<TouchBindingView>(devices.Count);
        foreach (var device in devices)
        {
            if (device.MonitorGdiName is null)
            {
                // 未映射：矩形填 default（不是"设备的那个矩形"），理由见 TouchBindingView.DisplayRect。
                result.Add(new TouchBindingView(device, null, default));
                continue;
            }

            // 先按 path 找、找不到再按 GDI 名找：判断顺序与 IsBoundTo 必须一致，
            // 否则"Match 说这块屏、IsBoundTo 说不是"会在同一份证据里自相矛盾。
            var hit = FindDisplay(displays, device.MonitorDevicePath, device.MonitorGdiName);
            result.Add(hit is null
                ? new TouchBindingView(device, device.MonitorGdiName, default)
                : new TouchBindingView(device, hit.GdiDeviceName, hit.Bounds)
                {
                    MappedDisplay = hit,
                    Identity = UsePathIdentity(device.MonitorDevicePath, hit.MonitorDevicePath)
                        ? TouchIdentity.Path
                        : TouchIdentity.Degraded,
                });
        }

        return result;
    }

    /// <summary>
    /// 该绑定是否<b>确实</b>指向 <paramref name="display"/>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 幂等判定与服务读回都用它，避免两处各写一遍比较（一处漏了大小写就会变成"永远不幂等"，
    /// 表现为每次点按钮都要重跑一次裸 syscall）。
    /// </para>
    /// <para>
    /// <b>口径顺序固定为 path → IsInternal+TargetId</b>：path 两侧都有时以它为准
    /// （GDI 名重排也不会误判）；任一侧缺 path 时退化到"内置标记 + target 编号"，它同样不依赖
    /// 会重排的 GDI 名。<b>两条都不成立时一律判未绑定</b>：映射目标在本次显示器列表里解析不出来时，
    /// 手里只剩"名字相等"这一个线索，而名字跨快照会重排/复用——<b>没有身份就不宣称已绑定</b>。
    /// </para>
    /// </remarks>
    public static bool IsBoundTo(TouchBindingView binding, DisplayTarget display)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(display);

        if (binding.MappedGdiName is null)
        {
            return false;
        }

        if (UsePathIdentity(binding.Device.MonitorDevicePath, display.MonitorDevicePath))
        {
            return string.Equals(
                binding.Device.MonitorDevicePath, display.MonitorDevicePath, StringComparison.OrdinalIgnoreCase);
        }

        if (binding.MappedDisplay is { } mapped)
        {
            // 退化口径：用不随 GDI 名重排的两项拼身份。0 号 targetId 在真机上确实存在，
            // 因此不能拿"id != 0"当有效性判据；能比的只有"是不是同一块"。
            return mapped.IsInternal == display.IsInternal && mapped.TargetId == display.TargetId;
        }

        // 映射名在本次显示器列表里找不到对应的屏（MappedDisplay == null）：这不是"退化口径"，
        // 而是<b>没有任何身份可比</b>。剩下唯一能比的是名字，而名字在跨快照时会重排——
        // 同一块内置屏今天叫 \\.\DISPLAY1、明天可能叫 \\.\DISPLAY2；反过来，另一个输出口
        // 也可能刚领到这个名字。<b>名字相同不等于同一块玻璃</b>，所以这里直接判未绑定：
        // 判成"已绑定"的代价是用户看到 ✓、手指却没有反应（#76 的核心错误形态），
        // 判成"未绑定"最坏只是多点一次按钮（多跑一次幂等重绑）。
        return false;
    }

    /// <summary>
    /// 在 <paramref name="displays"/> 里找该设备映射到的那一块：<b>path 优先</b>，其次 GDI 名。
    /// </summary>
    /// <param name="displays">显示器列表。</param>
    /// <param name="monitorDevicePath">设备侧读到的显示器设备路径；<c>null</c>/空 = 未知。</param>
    /// <param name="gdiDeviceName">设备侧读到的显示器 GDI 名（path 未知时唯一可用的线索）。</param>
    public static DisplayTarget? FindDisplay(
        IReadOnlyList<DisplayTarget> displays,
        string? monitorDevicePath,
        string? gdiDeviceName)
    {
        ArgumentNullException.ThrowIfNull(displays);

        if (!string.IsNullOrEmpty(monitorDevicePath))
        {
            foreach (var display in displays)
            {
                if (string.Equals(display.MonitorDevicePath, monitorDevicePath, StringComparison.OrdinalIgnoreCase))
                {
                    return display;
                }
            }
        }

        if (!string.IsNullOrEmpty(gdiDeviceName))
        {
            foreach (var display in displays)
            {
                if (string.Equals(display.GdiDeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    return display;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// <paramref name="selection"/> 里的每台设备是否<b>全部</b>已绑到 <paramref name="display"/>（审核 P3-3 收拢）。
    /// </summary>
    /// <param name="matched"><see cref="Match"/> 现算出的绑定视图（与设置页的 ✓/✗ 同源）。</param>
    /// <param name="display">绑定目标（通常为内置屏）。</param>
    /// <param name="selection">要核验的设备集合（默认绑定集合或用户显式勾选的子集）。</param>
    /// <remarks>
    /// <para>
    /// <b>为什么收拢成一份</b>：幂等判定（#77.9）、读回判定（P2-14 的合取）与看门狗回滚后的
    /// 重绑评估共用同一条"全部已绑"判据。此前服务与看门狗各持一份逐字拷贝，必然随时间漂移——
    /// 某天一边补了大小写处理另一边没补，就会出现"看门狗说绑了、设置页说没绑"两个结论并存。
    /// </para>
    /// <para>
    /// 判据逐台走 <see cref="IsBoundTo"/>（path → IsInternal+TargetId 口径），<b>不读</b>端口视图里的
    /// <c>MappedGdiName</c> 字段——两套判据并存时，"端口说已绑、设备其实未映射"会让幂等判定
    /// 直接零调用返回成功（P1-10 的同一条教训）。
    /// </para>
    /// </remarks>
    public static bool AllBound(
        IReadOnlyList<TouchBindingView> matched,
        DisplayTarget display,
        IReadOnlyList<TouchDeviceView> selection)
    {
        ArgumentNullException.ThrowIfNull(matched);
        ArgumentNullException.ThrowIfNull(display);
        ArgumentNullException.ThrowIfNull(selection);

        foreach (var device in selection)
        {
            var bound = false;
            foreach (var view in matched)
            {
                if (!string.Equals(view.Device.DevicePath, device.DevicePath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bound = IsBoundTo(view, display);
                break;
            }

            if (!bound)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>两侧 path 都已知才构成"path 口径"，否则这次判定就是退化的。</summary>
    private static bool UsePathIdentity(string? devicePath, string? displayPath) =>
        !string.IsNullOrEmpty(devicePath) && !string.IsNullOrEmpty(displayPath);
}
