namespace AOOSTAR.Application.Display;

/// <summary>
/// 一块活动屏的摆位规划输入（<see cref="ExtendedLayoutPlanner"/> 的唯一输入单元）。
/// </summary>
/// <param name="GdiDeviceName">显示器 GDI 名（跨层唯一身份，#76.1）。</param>
/// <param name="Bounds">该屏当前整屏物理矩形（宽高必须为正，否则规划拒绝）。</param>
public sealed record LayoutScreen(string GdiDeviceName, DisplayRect Bounds);

/// <summary>
/// 泛化摆位规划（B1.5-d §3.1 P3-1）：<b>纯函数、零 IO、零 Win32</b>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么收拢成一份</b>：此前摆位逻辑只有"外接恒 (0,0) + 内置在左/右"一种
/// （<c>DisplaySessionService.TryBuildPlannedPositions</c>），「设为主屏」（换锚）与
/// 「任意 offset」都是它的泛化特例。两份摆位逻辑并存时，"UI 画布算的"与"服务算的"
/// 必然漂移，而漂移的表现是"应用后读回不符 → 回滚"，用户只看到闪屏。
/// </para>
/// <para>
/// <b>统一规则</b>：锚屏（=预期主屏）摆到桌面原点 (0,0)，其余屏落在
/// 「锚的目标位置 + 该屏相对锚的偏移」上。偏移的来源两种：<b>显式 override</b>
/// （如内置屏的期望 offset）或<b>保持当前相对位形</b>（该屏当前左上角 − 锚当前左上角）。
/// 三种特例全部归约到它：
/// <list type="bullet">
/// <item>左/右预设：对非锚屏给出换算后的 override（<see cref="TryConvertPreset"/>）。</item>
/// <item>自定义 offset（相对锚）：直接作为 override。</item>
/// <item>换锚（=设为主屏）：锚=目标屏、无 override——其余屏按当前相对位形整体平移。</item>
/// </list>
/// </para>
/// <para>
/// <b>为什么校验也在这里</b>（计划 §6 风险第 1 条）：Windows 会拒绝重叠/越界的位置
/// （错误码不指向根因），与 Windows 相同的边界校验必须在下发前完成——非法组合在这里
/// 拒绝，调用方回滚，而不是等系统返回 87 之后猜原因。
/// </para>
/// </remarks>
public static class ExtendedLayoutPlanner
{
    /// <summary>
    /// 规划全部活动屏的绝对位置：锚屏 → (0,0)，其余屏 → 锚目标位置 + 相对锚的偏移。
    /// </summary>
    /// <param name="screens">全部参与规划的<b>活动</b>屏（含锚；不活动的屏不进规划，调用方过滤）。</param>
    /// <param name="anchorGdiDeviceName">锚屏（=预期主屏）的 GDI 名；必须在 <paramref name="screens"/> 里。</param>
    /// <param name="overrideOffsets">
    /// 显式指定「相对锚的偏移」的屏（如内置屏的期望 offset）；<c>null</c> = 全部屏保持当前相对位形。
    /// <b>契约：锚屏自身不允许被 override</b>（调用方保证——锚是主屏，恒落 (0,0)；
    /// 内置屏持主屏标志时服务已丢弃面向内置屏的 offset）。若调用方违反契约给锚屏 override，
    /// 本函数按确定性规则处理（override 生效、锚不再保证在原点）而不抛出，
    /// 后续的六条读回校验会拦下该布局并回滚——错误在下游可观测，不在规划层静默。
    /// </param>
    /// <param name="diagnostics">追加规划证据（<c>planned=…</c> 或拒绝原因，进调用方证据串）。</param>
    /// <param name="positions">规划结果（输入顺序，每屏一条）；失败时为空。</param>
    /// <returns>是否规划成功；拒绝原因追加在 <paramref name="diagnostics"/> 里。</returns>
    /// <remarks>
    /// <para>
    /// <b>克隆态拒绝</b>（参照 <c>Win32DisplayPlatform.TryBuildPositionRequest</c> 的既有判定）：
    /// 两块屏的当前矩形<b>完全相等</b>意味着它们共用同一条 source（复制态）——
    /// 复制态无法给两块屏分别摆位，规划必须直接拒绝而不是产出一份"能提交但语义是垃圾"的配置。
    /// </para>
    /// <para>
    /// <b>整数像素无需再校验</b>：<see cref="DisplayRect"/> 与 <see cref="LayoutOffset"/> 都是
    /// <c>int</c> 载体，非整数像素在类型层面不可表达；这条"校验"由类型系统承担。
    /// </para>
    /// </remarks>
    public static bool TryPlan(
        IReadOnlyList<LayoutScreen> screens,
        string anchorGdiDeviceName,
        IReadOnlyList<(string GdiDeviceName, LayoutOffset Offset)>? overrideOffsets,
        List<string> diagnostics,
        out IReadOnlyList<DisplayPositionTarget> positions)
    {
        ArgumentNullException.ThrowIfNull(screens);
        ArgumentNullException.ThrowIfNull(diagnostics);

        positions = Array.Empty<DisplayPositionTarget>();

        if (screens.Count == 0)
        {
            diagnostics.Add("plan=reject screens=empty");
            return false;
        }

        // 矩形面积必须为正：零矩形（读不到显示器）摆上去等于"屏在 0×0"，
        // 与两块屏叠在原点（复制态）无法区分，六条校验的第 1b 条会拦，但下发前就该拦。
        foreach (var screen in screens)
        {
            if (screen.Bounds.Width <= 0 || screen.Bounds.Height <= 0)
            {
                diagnostics.Add("plan=reject rect=unresolved gdi=" + screen.GdiDeviceName);
                return false;
            }
        }

        var anchor = FindScreen(screens, anchorGdiDeviceName);
        if (anchor is null)
        {
            diagnostics.Add("plan=reject anchor=missing gdi=" + anchorGdiDeviceName);
            return false;
        }

        // 克隆态（共用 source）：两块屏矩形完全相等 → 无法分别摆位，直接拒绝。
        for (var i = 0; i < screens.Count; i++)
        {
            for (var j = i + 1; j < screens.Count; j++)
            {
                if (SameBounds(screens[i].Bounds, screens[j].Bounds))
                {
                    diagnostics.Add("plan=reject clone=shared-source a=" + screens[i].GdiDeviceName
                        + " b=" + screens[j].GdiDeviceName);
                    return false;
                }
            }
        }

        // 每屏的相对锚偏移：override 优先，其余保持当前相对位形（左上角差）。
        // 锚自身的当前相对偏移恒为 (0,0)——锚的目标位置就是原点。
        var planned = new List<DisplayPositionTarget>(screens.Count);
        var plannedRects = new List<DisplayRect>(screens.Count);

        foreach (var screen in screens)
        {
            var overrideOffset = FindOverride(overrideOffsets, screen.GdiDeviceName);
            var relative = overrideOffset
                ?? new LayoutOffset(
                    screen.Bounds.Left - anchor.Bounds.Left,
                    screen.Bounds.Top - anchor.Bounds.Top);

            planned.Add(new DisplayPositionTarget(screen.GdiDeviceName, relative.X, relative.Y));
            plannedRects.Add(new DisplayRect(
                relative.X,
                relative.Y,
                relative.X + screen.Bounds.Width,
                relative.Y + screen.Bounds.Height));
        }

        // 两两不重叠：Windows 会拒绝重叠位置（错误码不指向根因），这里先行拒绝。
        for (var i = 0; i < plannedRects.Count; i++)
        {
            for (var j = i + 1; j < plannedRects.Count; j++)
            {
                if (plannedRects[i].IntersectsWith(plannedRects[j]))
                {
                    diagnostics.Add("plan=reject overlap a=" + screens[i].GdiDeviceName
                        + " b=" + screens[j].GdiDeviceName);
                    return false;
                }
            }
        }

        // planned 行沿用旧 TryBuildPlannedPositions 的形态：一次调用一行，屏位可复制取证。
        var parts = new List<string>(screens.Count + 1) { "planned anchor=" + anchorGdiDeviceName };
        foreach (var position in planned)
        {
            parts.Add($"{position.GdiDeviceName}@({position.X},{position.Y})");
        }

        diagnostics.Add(string.Join(" ", parts));
        positions = planned;
        return true;
    }

    /// <summary>
    /// 左/右预设换算成「非锚屏相对锚的 offset」（B1.5-d §3.5 第 6 条：<b>相对主屏</b>定义）。
    /// </summary>
    /// <param name="layout">预设方向（内置在外接的左/右）。</param>
    /// <param name="builtInIsAnchor">锚（预期主屏）是否为内置屏。</param>
    /// <param name="builtInBounds">内置屏当前矩形（宽度用于算"内置在左"的负偏移）。</param>
    /// <param name="externalBounds">外接屏当前矩形（宽度用于算"内置在右"的正偏移）。</param>
    /// <param name="offset">换算结果；失败时无效。</param>
    /// <param name="error">拒绝原因（宽度读不到时给出是哪块屏）。</param>
    /// <returns>是否换算成功。</returns>
    /// <remarks>
    /// <para>
    /// <b>为什么换算与矩形有关</b>：预设的语义是"内置在外接的左/右"，落成坐标需要另一块的宽度。
    /// 内置不在原点时同样以读回矩形计算（§3.5 第 6 条）——宽度来自系统报告的整屏物理像素，
    /// 与桌面坐标同单位。
    /// </para>
    /// <para>
    /// <b>锚是内置时方向取反</b>：预设描述的是内置与外接的<b>相对关系</b>，锚换成内置后，
    /// "内置在右"意味着外接在内置的左侧（负偏移），而不是把内置搬到右侧。
    /// </para>
    /// </remarks>
    public static bool TryConvertPreset(
        ExtendedLayout layout,
        bool builtInIsAnchor,
        DisplayRect builtInBounds,
        DisplayRect externalBounds,
        out LayoutOffset offset,
        out string error)
    {
        var builtInWidth = builtInBounds.Width;
        var externalWidth = externalBounds.Width;

        if (builtInIsAnchor)
        {
            if (layout == ExtendedLayout.BuiltInRight)
            {
                if (externalWidth <= 0)
                {
                    error = "width=unresolved external";
                    offset = default;
                    return false;
                }

                offset = new LayoutOffset(-externalWidth, 0);
            }
            else
            {
                if (builtInWidth <= 0)
                {
                    error = "width=unresolved builtIn";
                    offset = default;
                    return false;
                }

                offset = new LayoutOffset(builtInWidth, 0);
            }
        }
        else
        {
            if (layout == ExtendedLayout.BuiltInRight)
            {
                if (externalWidth <= 0)
                {
                    error = "width=unresolved external";
                    offset = default;
                    return false;
                }

                offset = new LayoutOffset(externalWidth, 0);
            }
            else
            {
                if (builtInWidth <= 0)
                {
                    error = "width=unresolved builtIn";
                    offset = default;
                    return false;
                }

                offset = new LayoutOffset(-builtInWidth, 0);
            }
        }

        error = string.Empty;
        return true;
    }

    private static LayoutScreen? FindScreen(IReadOnlyList<LayoutScreen> screens, string gdiDeviceName)
    {
        foreach (var screen in screens)
        {
            if (string.Equals(screen.GdiDeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                return screen;
            }
        }

        return null;
    }

    private static LayoutOffset? FindOverride(
        IReadOnlyList<(string GdiDeviceName, LayoutOffset Offset)>? overrideOffsets,
        string gdiDeviceName)
    {
        if (overrideOffsets is null)
        {
            return null;
        }

        foreach (var entry in overrideOffsets)
        {
            if (string.Equals(entry.GdiDeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                return entry.Offset;
            }
        }

        return null;
    }

    private static bool SameBounds(DisplayRect left, DisplayRect right) =>
        left.Left == right.Left && left.Top == right.Top
        && left.Right == right.Right && left.Bottom == right.Bottom;
}
