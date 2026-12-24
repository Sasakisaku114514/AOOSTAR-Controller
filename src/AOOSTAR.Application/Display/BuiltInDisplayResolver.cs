namespace AOOSTAR.Application.Display;

/// <summary>
/// 目标屏解析的结果：选中的屏 + <b>是否降级</b>（SDS §5.2 第 0 级 + 五级；#73.2 ⑤）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不是直接返回 <see cref="DisplayTarget"/></b>：⑤ 兜底（识别不出小屏时取主屏）与
/// ①–③ 的正常命中返回的是同一个 <see cref="DisplayTarget"/>，调用方无法从返回值本身区分
/// "这就是小屏"和"我们没认出来，随便挑了一块主屏"。而这个区别正是状态条要显示的内容：
/// 只返回主屏而不带信号，等于把"降级"变成不可观测（#73.2 ⑤ 的原话）。
/// </para>
/// <para>
/// <b>为什么用 <c>readonly record struct</c></b>：每个 UI 拍一次，是热路径且没有身份语义；
/// 类会有一次堆分配，<c>record struct</c> 还白送值相等（用例可以直接比较整个结果）。
/// </para>
/// </remarks>
/// <param name="Target">目标屏；<c>null</c> = 本次不全屏。</param>
/// <param name="Degraded">是否走了 ⑤ 兜底（此时 <see cref="Target"/> 是"主屏"而不是"小屏"）。</param>
public readonly record struct ResolveTargetResult(DisplayTarget? Target, bool Degraded);

/// <summary>
/// 小屏识别（四级）与目标屏解析（0 级 + 五级）（SDS §5.2 / §5.7 #73.1–#73.2）。
/// </summary>
/// <remarks>
/// <para>
/// <b>纯函数、无 IO</b>：输入一份 <see cref="DisplayState"/>，输出"全屏该摆在哪块屏"。
/// 这样"多屏 RDP 会不会先命中第 3 级""小屏被关掉后落到哪"这类分支可以逐条单测，
/// 而不必在真机上反复改拓扑（改坏了要等看门狗兜底）。
/// </para>
/// <para>
/// <b>为什么不用设备自带的矩形/句柄做判据</b>：句柄在拓扑变化后会被回收，数值也不许进日志；
/// 全部身份比较都落在 <see cref="DisplayTarget.GdiDeviceName"/> 上（大小写不敏感）。
/// </para>
/// <para>
/// <b>为什么不直接信 <see cref="DisplayState.BuiltIn"/></b>：那是上一次的结果。它可能是「仅外接」
/// 之前的快照，也可能与 <see cref="DisplayState.AllTargets"/> 不一致。本类按 AllTargets 重算，
/// 只把 <c>BuiltIn</c> 当作诊断信息。<b>代价</b>：调用方必须传一份自洽的 state（活动集合来自同一帧）。
/// </para>
/// </remarks>
public static class BuiltInDisplayResolver
{
    /// <summary>友好名/EDID 里的小屏特征串（370 实测命中）。</summary>
    public const string BuiltInNameHint = "GEM12";

    /// <summary>
    /// 小屏识别四级：①<see cref="DisplayTarget.IsInternal"/> 且活动 → ②IsInternal（可能已被关掉）
    /// → ③友好名含 <see cref="BuiltInNameHint"/> 且活动 → ④唯一活动屏 → <c>null</c>（<b>不猜</b>）。
    /// </summary>
    /// <remarks>
    /// 第 ② 级刻意不看活动状态：用户点了「仅外接」之后内置屏就不活动了，
    /// 若这里只认活动屏，下一次点「开启自带显示器」时会因为"找不到小屏"而永远开不回来
    /// ——按钮变成单向的，这是本方法最重要的一个分支。
    /// </remarks>
    public static DisplayTarget? Resolve(DisplayState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        foreach (var target in state.AllTargets)
        {
            if (target.IsInternal && target.IsActive)
            {
                return target;
            }
        }

        foreach (var target in state.AllTargets)
        {
            if (target.IsInternal)
            {
                return target;
            }
        }

        foreach (var target in state.AllTargets)
        {
            if (target.IsActive && target.FriendlyName.Contains(BuiltInNameHint, StringComparison.OrdinalIgnoreCase))
            {
                return target;
            }
        }

        // 唯一活动屏：单屏机器上没有歧义，这是"不猜"的最后一级（再往下就是猜）。
        return state.ActiveTargets.Count == 1 ? state.ActiveTargets[0] : null;
    }

    /// <summary>
    /// 目标屏解析：第 0 级 + 五级（SDS §5.7 #73.2）。<see cref="ResolveTargetResult.Target"/> 为
    /// <c>null</c> 表示"不全屏"。
    /// </summary>
    /// <param name="state">当前显示状态。</param>
    /// <param name="isRemoteSession">
    /// 是否远程会话（<c>SM_REMOTESESSION</c>）。由 UI 采集后传入——
    /// Application 层拿不到系统度量，也不能为它加一个 Win32 依赖（#4.7 的端口里没有它）。
    /// </param>
    /// <param name="cachedBuiltIn">
    /// <c>ui-prefs</c> 里缓存的内置屏矩形（B1.5 §5.5；<c>null</c> = 没缓存过）。
    /// <b>只在被某块活动屏完整覆盖时才生效</b>——它可能是上一次「仅外接」之前的位置，
    /// 那块屏现在已经关了。用例与旧调用方不传，行为与之前一致。
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>第 0 级必须先判</b>：远程会话<b>有</b>活动显示器（RDP 会话自己就是一块虚拟屏），
    /// 所以"无活动屏"完全拦不住它；多屏 RDP 会在第 ③ 级被静默选中，
    /// 于是用户在远程桌面里看到一个"占了整块 RDP 画面"的全屏窗口。
    /// </para>
    /// <para>
    /// <b>"主屏"的定义</b>（审核 P3-2，B1.5-d §3.5 第 5 条）：
    /// 按 <see cref="DisplayTarget.IsPrimary"/>（<c>MONITORINFOF_PRIMARY</c> 的投影）判——
    /// 这是 Win32 对主屏的唯一权威定义。主屏可任一屏（「设为主屏」）之后，
    /// "主屏 == 桌面原点屏"只在默认布局下成立，不能再当判据。
    /// 标志位读不到（理论不可达）时才退化到桌面原点规则，再退化为活动集合的第一块，
    /// 并列时保持输入顺序（可重现，不依赖哈希）。
    /// </para>
    /// <para>
    /// <b><see cref="ResolveTargetResult.Degraded"/> 只在 ⑤ 为真</b>：⑤ 是"小屏识别四级<b>全部</b>失败"
    /// 之后按主屏兜底——此时选中的屏没有任何"这就是小屏"的依据。①–③ 都是按规则命中，
    /// 即使 ③ 在"小屏不在活动集"时取了别的活动屏，那也是规格写明的确定行为，不算降级
    /// （把它也标成降级会让状态条永远亮着，真正需要用户注意的降级反而被淹掉）。
    /// </para>
    /// <para>
    /// <b>②③⑤ 的<b>落点</b>统一由 <see cref="UnresolvedPlacement.Resolve"/> 决定</b>（SDS §5.5）：
    /// 这三支的共同前提都是"内置屏此刻不可用"，落点必须落在<b>活动</b>屏上。此前它们各自算落点，
    /// 于是有一支会摆到已关闭的内置矩形上——"切换成功、窗口不可见"，2 s 自检每拍迁回同一个死坐标。
    /// </para>
    /// <para>
    /// <b>但 <see cref="ResolveTargetResult.Target"/> 的 <c>null</c> 契约不变</b>：只有"无内置候选 ∧
    /// 无缓存 ∧ 无活动屏"才返回 <c>null</c>。把 ⑤ 改成返回 <c>null</c> 会让
    /// <c>DisplaySessionService</c> 回 <c>NoActiveDisplay</c>、设置页三行文本全错、
    /// 双屏开发机上永久报"没有活动显示器"——那些调用方把 <c>null</c> 读作"没有可显示的屏"。
    /// </para>
    /// </remarks>
    public static ResolveTargetResult ResolveTarget(
        DisplayState state,
        bool isRemoteSession,
        DisplayRect? cachedBuiltIn = null)
    {
        ArgumentNullException.ThrowIfNull(state);

        // 第 0 级（前置判据）：远程会话直接"不全屏"，不再往下解析。
        // 远程会话不是降级，是"这套 UI 形态在远程下不成立"，故 Degraded 为 false。
        if (isRemoteSession)
        {
            return new ResolveTargetResult(null, Degraded: false);
        }

        var builtIn = Resolve(state);
        var active = state.ActiveTargets;

        // ① 小屏活动 → 小屏。
        if (builtIn is { IsActive: true } && Contains(active, builtIn))
        {
            return new ResolveTargetResult(builtIn, Degraded: false);
        }

        // ④ 无活动屏 → 不全屏。必须先于 ②：否则"唯一活动屏"会在空集合上越界。
        if (active.Count == 0)
        {
            return new ResolveTargetResult(null, Degraded: false);
        }

        // ②③⑤ 统一走纯函数（SDS §5.5）。三支的差别只剩 Degraded 与"哪块屏"，落点算法只有一份。
        // 只喂<b>调用方给的缓存</b>（ui-prefs 的 builtInRect），不拿 builtIn.Bounds 顶替：
        // 内置屏此刻不活动，它的 Bounds 就是一块已关闭屏的旧坐标——那正是 §5.5 要避免的落点来源。
        var landing = UnresolvedPlacement.Resolve(
            cachedBuiltIn,
            BoundsOf(active),
            Primary(active).Bounds,
            isRemoteSession);

        if (landing is not { } rect)
        {
            // 纯函数只在"一块活动屏都没有"时给 null；上面已经拦过，这里是纵深防御。
            return new ResolveTargetResult(null, Degraded: false);
        }

        var target = TargetAt(active, rect) ?? active[0];

        // ⑤ 兜底（builtIn == null）**必须**置 Degraded——调用方据此在证据与状态条上标注降级。
        // ②③ 是按规则命中（内置屏确实存在，只是此刻不在活动集里），不算降级。
        return new ResolveTargetResult(target, Degraded: builtIn is null);
    }

    /// <summary>把活动 target 的矩形投影成纯几何列表（<see cref="UnresolvedPlacement"/> 的入参形态）。</summary>
    private static DisplayRect[] BoundsOf(IReadOnlyList<DisplayTarget> active)
    {
        var result = new DisplayRect[active.Count];
        for (var i = 0; i < active.Count; i++)
        {
            result[i] = active[i].Bounds;
        }

        return result;
    }

    /// <summary>把纯函数选出的矩形映射回具体的 <see cref="DisplayTarget"/>（必须是活动集合里的成员）。</summary>
    /// <remarks>
    /// 精确相等优先，其次"覆盖该矩形的那块"（缓存矩形可能比整屏小，例如用户改过分辨率）。
    /// 都不命中返回 <c>null</c>，由调用方退回第一块活动屏——落点绝不会因此跑到不活动的屏上。
    /// </remarks>
    private static DisplayTarget? TargetAt(IReadOnlyList<DisplayTarget> active, DisplayRect rect)
    {
        foreach (var target in active)
        {
            if (target.Bounds.Left == rect.Left && target.Bounds.Top == rect.Top
                && target.Bounds.Right == rect.Right && target.Bounds.Bottom == rect.Bottom)
            {
                return target;
            }
        }

        foreach (var target in active)
        {
            if (target.Bounds.Contains(rect))
            {
                return target;
            }
        }

        return null;
    }

    /// <summary>两块 target 是否同一块屏（按 GDI 名，大小写不敏感）。</summary>
    public static bool IsSameTarget(DisplayTarget left, DisplayTarget right) =>
        string.Equals(left.GdiDeviceName, right.GdiDeviceName, StringComparison.OrdinalIgnoreCase);

    /// <summary>活动屏里的 Windows 主屏（B1.5-d §3.5 第 5 条：按 <see cref="DisplayTarget.IsPrimary"/> 判）。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么首选 <c>MONITORINFOF_PRIMARY</c> 而不是原点</b>：原点判据在"主屏被挪离 (0,0)"
    /// 或克隆态（两块屏 Bounds 都在原点）下会给错屏；主屏标志位是 Win32 的唯一定义，
    /// 落点（全屏摆在哪）必须跟着真主屏走。
    /// </para>
    /// <para>
    /// <b>原点只作退化</b>：标志位读不到（理论不可达）时回落到桌面原点规则——与旧实现一致，
    /// 保证既有机器行为不变。再往下退化为活动集合首项（调用方已保证非空，"有屏却拒绝全屏"
    /// 会让 UI 卡在窗口化且没有可解释的原因）。
    /// </para>
    /// </remarks>
    private static DisplayTarget Primary(IReadOnlyList<DisplayTarget> active)
    {
        foreach (var target in active)
        {
            if (target.IsPrimary)
            {
                return target;
            }
        }

        foreach (var target in active)
        {
            if (target.Bounds.Left == 0 && target.Bounds.Top == 0)
            {
                return target;
            }
        }

        return active[0];
    }

    private static bool Contains(IReadOnlyList<DisplayTarget> targets, DisplayTarget candidate) =>
        Find(targets, candidate) is not null;

    private static DisplayTarget? Find(IReadOnlyList<DisplayTarget> targets, DisplayTarget candidate)
    {
        foreach (var target in targets)
        {
            if (IsSameTarget(target, candidate))
            {
                return target;
            }
        }

        return null;
    }
}
