using System.Globalization;
using AOOSTAR.Application.Display;
using AOOSTAR.Domain;

namespace AOOSTAR.Infrastructure.Display;

/// <summary>
/// 拓扑规划要处理的两个"组"（SDS §5.7 #79.3）。
/// </summary>
public enum TopologyGroup
{
    /// <summary>内部组：<c>targetAvailable==1 ∧ outputTechnology == INTERNAL</c>。</summary>
    Internal = 0,

    /// <summary>物理外接组：可用 ∧ 有显示器设备路径 ∧ 输出技术在白名单内。</summary>
    PhysicalExternal = 1,
}

/// <summary>
/// 一条显示 path 的<b>轻量投影</b>（<see cref="TopologyPlanner"/> 的唯一输入模型）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不用 <c>DISPLAYCONFIG_PATH_INFO</c> 直接当输入</b>：那个结构体属于 Win32，
/// 放进纯函数签名就会把"能不能测这条规则"变成"有没有真机"。用一份 9 个字段的投影之后，
/// #79.3 的去重、#79.4 的 sourceInfo 三级、#79.6 的 flag 组合全部可以在无显示器、
/// 无权限的测试进程里逐条钉死（395 实测的 324 条 path / 5 条 phantom source 也能照抄成用例）。
/// </para>
/// <para>
/// <b><see cref="SourceId"/> 是可空的</b>：<c>0xFFFFFFFF</c> 之类的"无 source"在
/// 三级取值里等价于"这条 path 拿不到 sourceInfo"（#79.4 ③）。用 <c>null</c> 表达比用哨兵值诚实——
/// 哨兵值会让"恰好等于 0xFFFFFFFF 的真实 id"和"没有 id"不可区分。
/// </para>
/// </remarks>
/// <param name="Index">在原始 path 数组里的下标（回填"要提交哪几条"用）。</param>
/// <param name="TargetId">target 编号（<b>去重键</b>，#79.3）。</param>
/// <param name="SourceId">source 编号；<c>null</c> = 该 path 没有可用的 sourceInfo。</param>
/// <param name="OutputTechnology"><c>outputTechnology</c> 原值（<c>INTERNAL = 0x80000000</c>）。</param>
/// <param name="TargetAvailable"><c>targetAvailable == 1</c>（<b>BOOL</b>，不是 bool）。</param>
/// <param name="HasMonitorDevicePath"><c>monitorDevicePath</c> 是否非空（物理外接的必要条件）。</param>
/// <param name="Active">path 的 <c>DISPLAYCONFIG_PATH_ACTIVE</c> 位。</param>
/// <param name="TargetIsPrimary">该 target 所在的显示器是否 <c>MONITORINFOF_PRIMARY</c>（读不到 → false）。</param>
/// <param name="TargetArea">该 target 所在显示器的像素面积（读不到 → 0；用于"无主取面积最大"）。</param>
public readonly record struct DisplayPathCandidate(
    int Index,
    uint TargetId,
    uint? SourceId,
    uint OutputTechnology,
    bool TargetAvailable,
    bool HasMonitorDevicePath,
    bool Active,
    bool TargetIsPrimary,
    long TargetArea);

/// <summary>sourceInfo 的取值来源（#79.4 的前两级）。</summary>
public enum SourceDecisionKind
{
    /// <summary>① 该 target 的 <b>active</b> path 的 <c>sourceInfo</c>。</summary>
    ActivePath = 0,

    /// <summary>② 该 target 的 inactive path 里 <c>sourceId</c> 最小、且未被其它被选 target 占用者。</summary>
    InactiveMinSource = 1,
}

/// <summary>
/// 一条被选 target 的 source 决策（`newPaths` 里 <c>sourceInfo.id</c> 的来源）。
/// </summary>
/// <param name="TargetId">target 编号。</param>
/// <param name="SourceId">选定的 source 编号。</param>
/// <param name="Kind">取自哪一级（诊断与测试断言用）。</param>
/// <param name="PathIndex">提供该 sourceId 的那条 path 的原始下标（证据用）。</param>
public readonly record struct SourceAssignment(uint TargetId, uint SourceId, SourceDecisionKind Kind, int PathIndex);

/// <summary>
/// 拓扑规划结果：要提交的 path 下标集合 + source 决策 + 预检错误码。
/// </summary>
/// <remarks>
/// <b>不含任何 Win32 类型</b>：本 record 可以原样进测试与日志。
/// </remarks>
/// <param name="Code"><see cref="DisplayCode.Ok"/> 表示规划成功，其余为预检拒绝码。</param>
/// <param name="Group">本次规划的组。</param>
/// <param name="SelectedTargetId">选中的 target（关内置 = 外接屏；开内置 = 内置屏）；失败时 0。</param>
/// <param name="PathIndices">要提交的 path 在<b>原始数组</b>里的下标（已按 targetId 去重）。</param>
/// <param name="Sources">每条被选 path 的 source 决策。</param>
/// <param name="Diagnostics">可复制的预检证据（逐条）。</param>
public sealed record TopologyPlan(
    DisplayCode Code,
    TopologyGroup Group,
    uint SelectedTargetId,
    IReadOnlyList<int> PathIndices,
    IReadOnlyList<SourceAssignment> Sources,
    IReadOnlyList<string> Diagnostics)
{
    /// <summary>规划是否成功。</summary>
    public bool Ok => Code == DisplayCode.Ok;
}

/// <summary>
/// 拓扑规划（SDS §5.7 #79.3 / #79.4 / #79.5 / #79.6）：<b>纯函数，零 P/Invoke</b>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么这些规则必须离开平台实现</b>：它们的失效方式都是"看起来成功"——
/// 提交 5 条同 target 的配置时 <c>VALIDATE</c> 返回 0；source 共用时得到的是 clone 而不是 extend；
/// 两个 idx 只置一个时返回 87 但错误码不指向根因。这类缺陷只能在"输入→输出"层面钉死，
/// 而真机上根本无法构造（395 只有一块屏）。
/// </para>
/// <para>
/// <b>唯一一份物理外接过滤器</b>（#79.3）：<see cref="IsPhysicalExternalGroupMember"/> 同时供
/// `newPaths` 构造与 <c>DisplayState.HasPhysicalExternal</c> 使用。两处各写一遍，等于让
/// "按钮说外接屏存在"与"提交时找不到外接屏"可以同时为真。
/// </para>
/// </remarks>
public static class TopologyPlanner
{
    // ── flag 组合（#79.6，常量唯一来源，禁止在别处写魔法数） ────────────────

    /// <summary>
    /// 主调用：<c>USE_SUPPLIED | APPLY | ALLOW_CHANGES</c>。
    /// </summary>
    /// <remarks>
    /// <b><c>ALLOW_CHANGES</c> 必须配 <c>USE_SUPPLIED</c></b>：它是"允许系统在我的配置基础上做调整"
    /// 的许可位，脱离显式 path 数组时语义为空，单独使用返回 87。
    /// </remarks>
    public const uint PrimaryApplyFlags =
        DisplayConfigNative.SdcUseSuppliedDisplayConfig | DisplayConfigNative.SdcApply | DisplayConfigNative.SdcAllowChanges;

    /// <summary>落库：主调用 flag 再 <c>| SAVE_TO_DATABASE</c>（#79.6 的第二步）。</summary>
    public const uint PrimaryPersistFlags = PrimaryApplyFlags | DisplayConfigNative.SdcSaveToDatabase;

    /// <summary>
    /// 「关内置」的降级：<c>TOPOLOGY_EXTERNAL | APPLY | PATH_PERSIST_IF_REQUIRED</c>。
    /// </summary>
    /// <remarks>
    /// <b>不得加 <c>SAVE</c>/<c>ALLOW</c></b>：<c>SAVE</c> 只配 <c>USE_SUPPLIED</c>，
    /// <c>ALLOW_CHANGES</c> 同理；<c>PATH_PERSIST_IF_REQUIRED</c> 只能配 <c>TOPOLOGY_*</c>。
    /// 这条降级<b>不承诺</b>关掉内置屏（#79.1），所以调用后必须读回。
    /// </remarks>
    public const uint ExternalFallbackFlags =
        DisplayConfigNative.SdcTopologyExternal | DisplayConfigNative.SdcApply | DisplayConfigNative.SdcPathPersistIfRequired;

    /// <summary>「开内置」的降级：<c>TOPOLOGY_INTERNAL | APPLY | PATH_PERSIST_IF_REQUIRED</c>。</summary>
    public const uint InternalFallbackFlags =
        DisplayConfigNative.SdcTopologyInternal | DisplayConfigNative.SdcApply | DisplayConfigNative.SdcPathPersistIfRequired;

    /// <summary>
    /// 阶段 A「点亮扩展」：<c>TOPOLOGY_EXTEND | APPLY | PATH_PERSIST_IF_REQUIRED</c>（SDS §7.2）。
    /// </summary>
    /// <remarks>
    /// <b>刻意不带 <c>SAVE_TO_DATABASE</c></b>：落库只发生在六条读回校验全过之后的
    /// <see cref="ApplyPositionsPersistFlags"/> 那一次。这里带上的 <c>PATH_PERSIST_IF_REQUIRED</c>
    /// 只让系统"按需持久化 path 拓扑"，<b>不是</b>落库，但也<b>不是零副作用</b>
    /// （SDS §5.2 要求 370 验证阶段 A 之后重启是否仍为扩展态）。
    /// </remarks>
    public const uint ExtendedTopologyFlags =
        DisplayConfigNative.SdcTopologyExtend | DisplayConfigNative.SdcApply | DisplayConfigNative.SdcPathPersistIfRequired;

    /// <summary>
    /// 阶段 B 第一档：<c>USE_SUPPLIED | APPLY</c>（不通融，SDS §7.2）。
    /// </summary>
    /// <remarks>
    /// <b>不带 <c>ALLOW_CHANGES</c></b>：这一档的用途就是"精确摆位"，系统一旦被允许微调，
    /// 六条校验里"外接在 (0,0)"这条会变成随机结果。
    /// </remarks>
    public const uint ApplyPositionsExactFlags =
        DisplayConfigNative.SdcUseSuppliedDisplayConfig | DisplayConfigNative.SdcApply;

    /// <summary>阶段 B 第二档：<see cref="ApplyPositionsExactFlags"/> <c>| ALLOW_CHANGES</c>。</summary>
    public const uint ApplyPositionsAllowChangesFlags =
        ApplyPositionsExactFlags | DisplayConfigNative.SdcAllowChanges;

    /// <summary>
    /// 阶段 B 落库档：<see cref="ApplyPositionsExactFlags"/> <c>| SAVE_TO_DATABASE</c>（SDS §7.2）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>只在 Exact 档成功时用</b>。落库那一次的 flag 必须与"刚刚成功的那一档"一致：
    /// 如果本机必须带 <c>ALLOW_CHANGES</c> 才能摆好（Exact 返回 87 这种"参数不被接受"），
    /// 再用不带它的 flag 落库必然同样失败——表现是"摆位成功、校验通过、落库失败、回滚"，
    /// 用户每次点扩展都要经历两三次真实拓扑切换再退回单屏，功能等于永远不可用。
    /// </para>
    /// <para>
    /// 位置在落库之前已经由六条校验确认过，所以 Exact 成功时不需要再允许系统微调。
    /// </para>
    /// </remarks>
    public const uint ApplyPositionsPersistFlags =
        ApplyPositionsExactFlags | DisplayConfigNative.SdcSaveToDatabase;

    /// <summary>
    /// 阶段 B 落库档（AllowChanges 版）：<see cref="ApplyPositionsAllowChangesFlags"/> <c>| SAVE_TO_DATABASE</c>。
    /// </summary>
    /// <remarks>
    /// 本机是靠 <c>ALLOW_CHANGES</c> 才摆好的，落库就必须用同一档：
    /// 换成 <see cref="ApplyPositionsPersistFlags"/> 会因为同一个限制再失败一次（见其 remarks）。
    /// </remarks>
    public const uint ApplyPositionsAllowChangesPersistFlags =
        ApplyPositionsAllowChangesFlags | DisplayConfigNative.SdcSaveToDatabase;

    /// <summary>
    /// 精确还原：<c>USE_SUPPLIED | APPLY | SAVE_TO_DATABASE</c>（#80.11，<b>不加</b> <c>ALLOW_CHANGES</c>）。
    /// </summary>
    /// <remarks>
    /// 加了 <c>ALLOW_CHANGES</c> 就不是"精确还原"了：系统会顺手把不可行的 path 改成它认为可行的，
    /// 于是"逐 path 相等"（MX-C7）永远过不了，而用户以为配置已经回到原样。
    /// </remarks>
    public const uint RestoreExactFlags =
        DisplayConfigNative.SdcUseSuppliedDisplayConfig | DisplayConfigNative.SdcApply | DisplayConfigNative.SdcSaveToDatabase;

    /// <summary>还原失败后的降级：<see cref="RestoreExactFlags"/> <c>| ALLOW_CHANGES</c>。</summary>
    public const uint RestoreDegradedFlags = RestoreExactFlags | DisplayConfigNative.SdcAllowChanges;

    // ── 入口 ─────────────────────────────────────────────────────────────────

    /// <summary>规划「仅外接」：<c>newPaths</c> = 物理外接组（虚拟/远程屏<b>永不</b>入选）。</summary>
    /// <param name="paths">全部 path 的轻量投影（<c>QDC_ALL_PATHS</c>）。</param>
    /// <param name="preferredTargetId">
    /// 应用层<b>动手之前</b>算出的预期 target（#79.7）；该 id 在组内时优先选它，
    /// 不在组内则忽略（证据里注明），由规划器按"主屏 → 面积最大"自行决定。
    /// </param>
    /// <remarks>没有物理外接 → <see cref="DisplayCode.NoExternalDisplay"/>（不猜、不退化成"随便留一块屏"）。</remarks>
    public static TopologyPlan PlanOnlyExternal(IReadOnlyList<DisplayPathCandidate> paths, uint? preferredTargetId = null) =>
        Plan(paths, TopologyGroup.PhysicalExternal, DisplayCode.NoExternalDisplay, "没有可用的物理外接显示器", preferredTargetId);

    /// <summary>规划「仅内置」：<c>newPaths</c> = 内部组。</summary>
    /// <param name="paths">全部 path 的轻量投影（<c>QDC_ALL_PATHS</c>）。</param>
    /// <param name="preferredTargetId">同 <see cref="PlanOnlyExternal"/> 的语义（开屏时应用层一般不传）。</param>
    /// <remarks>没有内置 target → <see cref="DisplayCode.NoBuiltIn"/>。</remarks>
    public static TopologyPlan PlanOnlyInternal(IReadOnlyList<DisplayPathCandidate> paths, uint? preferredTargetId = null) =>
        Plan(paths, TopologyGroup.Internal, DisplayCode.NoBuiltIn, "没有可用的内置显示器", preferredTargetId);

    // ── 技术/过滤器（唯一一份，#79.3） ──────────────────────────────────────

    /// <summary>是否内部屏输出技术（<c>INTERNAL = 0x80000000</c>，370 实测）。</summary>
    public static bool IsInternalTechnology(uint outputTechnology) =>
        outputTechnology == DisplayConfigNative.OutputTechnologyInternal;

    /// <summary>
    /// 是否<b>物理</b>外接输出技术（#79.3 白名单，逐值列举，不做区间判断）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 白名单而不是黑名单：IddCx（<c>INDIRECT_WIRED</c>/<c>INDIRECT_VIRTUAL</c>）与 Miracast
    /// 会随驱动与系统版本继续增加新值，黑名单式的"排除已知虚拟技术"必然漏。
    /// </para>
    /// <para>
    /// <b>不含</b> <c>LVDS(6)</c>/<c>DISPLAYPORT_EMBEDDED(11)</c>/<c>UDI_EMBEDDED(13)</c>/<c>SDI(9)</c>：
    /// 它们要么是嵌入式面板、要么是专业采集链，都不是"用户插上去的第二块屏"。
    /// </para>
    /// </remarks>
    public static bool IsPhysicalExternalTechnology(uint outputTechnology) =>
        outputTechnology is
            DisplayConfigNative.OutputTechnologyHd15 or
            DisplayConfigNative.OutputTechnologySvideo or
            DisplayConfigNative.OutputTechnologyComposite or
            DisplayConfigNative.OutputTechnologyComponent or
            DisplayConfigNative.OutputTechnologyDvi or
            DisplayConfigNative.OutputTechnologyHdmi or
            DisplayConfigNative.OutputTechnologyDJapan or
            DisplayConfigNative.OutputTechnologyDisplayPortExternal or
            DisplayConfigNative.OutputTechnologyUdiExternal;

    /// <summary>是否虚拟/远程外接（<b>只作诊断</b>，永不进 <c>newPaths</c>）。</summary>
    public static bool IsVirtualExternalTechnology(uint outputTechnology) =>
        outputTechnology is
            DisplayConfigNative.OutputTechnologyMiracast or
            DisplayConfigNative.OutputTechnologyIndirectWired or
            DisplayConfigNative.OutputTechnologyIndirectVirtual;

    /// <summary>内部组成员判定（#79.3 内部组：可用 ∧ <c>INTERNAL</c>）。</summary>
    public static bool IsInternalGroupMember(in DisplayPathCandidate candidate) =>
        candidate.TargetAvailable && IsInternalTechnology(candidate.OutputTechnology);

    /// <summary>
    /// 物理外接组成员判定（#79.3 物理外接组，<b>与 <c>HasPhysicalExternal</c> 同一过滤器</b>）。
    /// </summary>
    public static bool IsPhysicalExternalGroupMember(in DisplayPathCandidate candidate) =>
        candidate.TargetAvailable
        && candidate.HasMonitorDevicePath
        && IsPhysicalExternalTechnology(candidate.OutputTechnology);

    /// <summary>
    /// 从"全部 target 视图"里挑出<b>物理外接组</b>的成员（<see cref="IsPhysicalExternalGroupMember"/> 是唯一判据）。
    /// </summary>
    /// <param name="candidates">去重后的 path 候选（<c>QDC_ALL_PATHS</c> 的轻量投影）。</param>
    /// <param name="targets">跨层视图（含不活动的）。</param>
    /// <remarks>
    /// <para>
    /// <b>为什么这个函数必须存在</b>（M6x 审核 P1-3）：应用层要算「仅外接」的预期 <c>targetId</c>。
    /// 它若自己按"非内置 + 可用 + 有显示器路径"再判一遍，判据就比这里<b>宽</b>——IddCx 虚拟屏
    /// 同样可用、同样带设备路径，于是「活动虚拟屏 + 物理 HDMI」时预期 target 会落到虚拟屏上，
    /// 读回必然不符并触发一次无意义的回滚。把判定与选取都收敛到这一份实现，
    /// <c>DisplayState.PhysicalExternalTargets</c> 与 <c>newPaths</c> 才不可能各说一套。
    /// </para>
    /// <para>
    /// 关联键是 <c>targetId</c>：候选是 path 级的（同 target 可能有多条），视图是按 target 去重的。
    /// 输出顺序沿用 <paramref name="targets"/> 的原序，方便调用方做"主屏优先"这类稳定选取。
    /// </para>
    /// </remarks>
    public static IReadOnlyList<DisplayTarget> SelectPhysicalExternalTargets(
        IReadOnlyList<DisplayPathCandidate> candidates,
        IReadOnlyList<DisplayTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(targets);

        var memberIds = new HashSet<uint>();
        foreach (var candidate in candidates)
        {
            if (IsPhysicalExternalGroupMember(candidate))
            {
                memberIds.Add(candidate.TargetId);
            }
        }

        if (memberIds.Count == 0)
        {
            return Array.Empty<DisplayTarget>();
        }

        var result = new List<DisplayTarget>(memberIds.Count);
        foreach (var target in targets)
        {
            if (memberIds.Contains(target.TargetId))
            {
                result.Add(target);
            }
        }

        return result;
    }

    /// <summary>
    /// 按 <c>targetId</c> 去重，每 target 只留一条代表（原序输出，索引升序）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么必须去重</b>：395 实测 <c>QDC_ALL_PATHS</c> 是 source×target 的笛卡尔积——
    /// 324 条里 <c>available==1</c> 的 5 条是<b>同一块 target 配 5 个 phantom source</b>。
    /// 照收就会提交 5 条同 target 的配置，而 <c>VALIDATE</c> 仍然返回 0：得到一份
    /// "能过校验但语义是垃圾"的配置，屏幕上什么都不会变（用户只看到按钮点了没反应）。
    /// </para>
    /// <para>
    /// <b>代表的选择顺序</b>：可用优先 → active 优先（active path 才有真实 modeInfo）→
    /// <c>sourceId</c> 最小 → 原始下标最小。"最小"而不是"第一个"是为了让结果不依赖
    /// <c>QueryDisplayConfig</c> 的返回顺序。
    /// </para>
    /// </remarks>
    public static IReadOnlyList<DisplayPathCandidate> DeduplicateByTarget(IReadOnlyList<DisplayPathCandidate> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        var result = new List<DisplayPathCandidate>();
        foreach (var group in GroupByTarget(paths))
        {
            var representative = PickRepresentative(group.Paths);
            if (representative is { } chosen)
            {
                result.Add(chosen);
            }
        }

        result.Sort(static (left, right) => left.Index.CompareTo(right.Index));
        return result;
    }

    // ── 规划核心 ─────────────────────────────────────────────────────────────

    private static TopologyPlan Plan(
        IReadOnlyList<DisplayPathCandidate> paths,
        TopologyGroup group,
        DisplayCode emptyCode,
        string emptyMessage,
        uint? preferredTargetId)
    {
        ArgumentNullException.ThrowIfNull(paths);

        var diagnostics = new List<string>
        {
            $"group={GroupName(group)}",
            $"paths={paths.Count.ToString(CultureInfo.InvariantCulture)}",
        };

        var groups = GroupByTarget(paths);
        diagnostics.Add($"targets={groups.Count.ToString(CultureInfo.InvariantCulture)}");

        // ① 每组选代表（去重），② 再按组的过滤器筛 target。
        var members = new List<TargetGroup>(groups.Count);
        foreach (var item in groups)
        {
            if (PickRepresentative(item.Paths) is not { } representative)
            {
                continue;
            }

            var member = group == TopologyGroup.Internal
                ? IsInternalGroupMember(representative)
                : IsPhysicalExternalGroupMember(representative);

            if (member)
            {
                members.Add(item);
            }
        }

        diagnostics.Add($"candidates={members.Count.ToString(CultureInfo.InvariantCulture)}");

        if (members.Count == 0)
        {
            diagnostics.Add("decision=reject：" + emptyMessage);
            return new TopologyPlan(emptyCode, group, 0, Array.Empty<int>(), Array.Empty<SourceAssignment>(), diagnostics);
        }

        var selected = SelectTarget(members, preferredTargetId);
        if (preferredTargetId is { } preferred && selected.TargetId != preferred)
        {
            diagnostics.Add(
                "expected-target=" + preferred.ToString(CultureInfo.InvariantCulture) + " not-usable，按规则改选");
        }

        var selectedRepresentative = PickRepresentative(selected.Paths)!.Value;

        diagnostics.Add(
            "selected-target=" + selectedRepresentative.TargetId.ToString(CultureInfo.InvariantCulture)
            + " primary=" + (selectedRepresentative.TargetIsPrimary ? "true" : "false")
            + " area=" + selectedRepresentative.TargetArea.ToString(CultureInfo.InvariantCulture));

        // ③ sourceInfo 三级取值（#79.4）。当前两种组都只选一块 target，
        //    但仍按"多 target 不得共用 sourceId"实现——规则留在代码里，将来放开通往 clone 的路时会用到。
        var assignments = new List<SourceAssignment>(1);
        var usedSourceIds = new HashSet<uint>();
        if (!TryDecideSource(selected, usedSourceIds, diagnostics, out var assignment))
        {
            diagnostics.Add(
                "decision=reject：target "
                + selectedRepresentative.TargetId.ToString(CultureInfo.InvariantCulture)
                + " 连 inactive path 都取不到 sourceInfo");
            return new TopologyPlan(DisplayCode.NoPathForTarget, group, 0, Array.Empty<int>(), Array.Empty<SourceAssignment>(), diagnostics);
        }

        usedSourceIds.Add(assignment.SourceId);
        assignments.Add(assignment);

        return new TopologyPlan(
            DisplayCode.Ok,
            group,
            selectedRepresentative.TargetId,
            new[] { selectedRepresentative.Index },
            assignments,
            diagnostics);
    }

    /// <summary>
    /// 为<b>一组</b>被选 target 决定 sourceInfo（#79.4 的三级取值，含"不得共用 sourceId"）。
    /// </summary>
    /// <param name="paths">全部 path 的轻量投影。</param>
    /// <param name="selectedTargetIds">被选 target 的编号（顺序即分配顺序）。</param>
    /// <param name="diagnostics">追加证据（逐级记录取到哪一条）。</param>
    /// <param name="assignments">每块 target 的 source 决策；失败时为空。</param>
    /// <returns>是否全部成功；任一 target 取不到 sourceInfo 即 false。</returns>
    /// <remarks>
    /// <b>为什么单独暴露这一层</b>：当前两种组都只选一块 target，"共用 sourceId"这条规则在
    /// 端到端路径上不可达，而它恰恰是"两块屏变成 clone"的根因。把决策抽出来之后，
    /// 这条规则可以被<b>直接</b>钉死（传两块 target 进去看拿到的 sourceId 是否不同），
    /// 而不是等某个里程碑真的放开多外接再补测。
    /// </remarks>
    public static bool TryDecideSources(
        IReadOnlyList<DisplayPathCandidate> paths,
        IReadOnlyList<uint> selectedTargetIds,
        List<string> diagnostics,
        out IReadOnlyList<SourceAssignment> assignments)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(selectedTargetIds);
        ArgumentNullException.ThrowIfNull(diagnostics);

        var groups = GroupByTarget(paths);
        var byId = new Dictionary<uint, TargetGroup>(groups.Count);
        foreach (var group in groups)
        {
            byId[group.TargetId] = group;
        }

        var result = new List<SourceAssignment>(selectedTargetIds.Count);
        var used = new HashSet<uint>();
        foreach (var targetId in selectedTargetIds)
        {
            if (!byId.TryGetValue(targetId, out var group)
                || !TryDecideSource(group, used, diagnostics, out var assignment))
            {
                assignments = Array.Empty<SourceAssignment>();
                return false;
            }

            used.Add(assignment.SourceId);
            result.Add(assignment);
        }

        assignments = result;
        return true;
    }

    /// <summary>
    /// 三级取值：① active path 的 sourceInfo；② inactive 里 <c>sourceId</c> 最小且未被占用者；
    /// ③ 都没有 → false（由调用方折成 <see cref="DisplayCode.NoPathForTarget"/>，<b>不猜</b>）。
    /// </summary>
    /// <remarks>
    /// <b>为什么"不得与其它被选 target 共用 sourceId"</b>：同一个 source 挂在两个 target 上
    /// 在 Win32 里就是 clone（两块屏显示同一画面），语义与"extend 到第二块屏"完全不同。
    /// 如果两块被选 target 都取到最小的那个 sourceId，提交的就不是用户要的拓扑。
    /// </remarks>
    private static bool TryDecideSource(
        TargetGroup target,
        HashSet<uint> usedSourceIds,
        List<string> diagnostics,
        out SourceAssignment assignment)
    {
        assignment = default;

        // ① active path 优先：它带的是"现在真的在用"的那条 source。
        foreach (var path in target.Paths)
        {
            if (path.TargetAvailable && path.Active && path.SourceId is { } activeSourceId)
            {
                assignment = new SourceAssignment(target.TargetId, activeSourceId, SourceDecisionKind.ActivePath, path.Index);
                diagnostics.Add(
                    $"source=active path={path.Index.ToString(CultureInfo.InvariantCulture)} sourceId={activeSourceId.ToString(CultureInfo.InvariantCulture)}");
                return true;
            }
        }

        // ② inactive 里取最小 sourceId，跳过已被别的被选 target 用掉的。
        DisplayPathCandidate? best = null;
        foreach (var path in target.Paths)
        {
            if (!path.TargetAvailable || path.Active || path.SourceId is not { } sourceId)
            {
                continue;
            }

            if (usedSourceIds.Contains(sourceId))
            {
                diagnostics.Add(
                    $"source=skip sourceId={sourceId.ToString(CultureInfo.InvariantCulture)}（已被其它被选 target 占用）");
                continue;
            }

            if (best is null
                || sourceId < best.Value.SourceId!.Value
                || (sourceId == best.Value.SourceId!.Value && path.Index < best.Value.Index))
            {
                best = path;
            }
        }

        if (best is null)
        {
            return false;
        }

        assignment = new SourceAssignment(
            target.TargetId,
            best.Value.SourceId!.Value,
            SourceDecisionKind.InactiveMinSource,
            best.Value.Index);
        diagnostics.Add(
            $"source=inactive-min path={best.Value.Index.ToString(CultureInfo.InvariantCulture)} sourceId={best.Value.SourceId!.Value.ToString(CultureInfo.InvariantCulture)}");
        return true;
    }

    /// <summary>
    /// 多块候选屏里选一块：<c>MONITORINFOF_PRIMARY</c> 优先，无主取面积最大，面积并列取下标最小。
    /// </summary>
    /// <remarks>
    /// <b>为什么不是"第一块"</b>：<c>QueryDisplayConfig</c> 的返回顺序不承诺与桌面主屏一致
    /// （395 上同一 target 的 5 条 path 的先后就与 source 编号有关）。用户期望"沿主屏那条链路继续用"，
    /// 所以主屏是唯一有语义的排序键，面积只是没有主屏时的兜底。
    /// </remarks>
    private static TargetGroup SelectTarget(List<TargetGroup> members, uint? preferredTargetId)
    {
        if (preferredTargetId is { } preferred)
        {
            foreach (var member in members)
            {
                if (member.TargetId == preferred && PickRepresentative(member.Paths) is not null)
                {
                    return member;
                }
            }
        }

        var best = members[0];
        var bestRepresentative = PickRepresentative(best.Paths)!.Value;

        for (var i = 1; i < members.Count; i++)
        {
            var candidate = members[i];
            var candidateRepresentative = PickRepresentative(candidate.Paths)!.Value;

            if (IsBetter(candidateRepresentative, bestRepresentative))
            {
                best = candidate;
                bestRepresentative = candidateRepresentative;
            }
        }

        return best;
    }

    private static bool IsBetter(in DisplayPathCandidate candidate, in DisplayPathCandidate current)
    {
        if (candidate.TargetIsPrimary != current.TargetIsPrimary)
        {
            return candidate.TargetIsPrimary;
        }

        if (candidate.TargetArea != current.TargetArea)
        {
            return candidate.TargetArea > current.TargetArea;
        }

        return candidate.Index < current.Index;
    }

    /// <summary>
    /// 选代表：可用优先 → active 优先 → <c>sourceId</c> 最小 → 下标最小。
    /// 该 target 没有任何可用 path 时返回 <c>null</c>（不进任何组）。
    /// </summary>
    private static DisplayPathCandidate? PickRepresentative(IReadOnlyList<DisplayPathCandidate> paths)
    {
        DisplayPathCandidate? best = null;
        foreach (var path in paths)
        {
            if (!path.TargetAvailable)
            {
                continue;
            }

            if (best is null || IsBetterPath(path, best.Value))
            {
                best = path;
            }
        }

        return best;
    }

    private static bool IsBetterPath(in DisplayPathCandidate candidate, in DisplayPathCandidate current)
    {
        if (candidate.Active != current.Active)
        {
            return candidate.Active;
        }

        var candidateSource = candidate.SourceId ?? uint.MaxValue;
        var currentSource = current.SourceId ?? uint.MaxValue;
        if (candidateSource != currentSource)
        {
            return candidateSource < currentSource;
        }

        return candidate.Index < current.Index;
    }

    private static List<TargetGroup> GroupByTarget(IReadOnlyList<DisplayPathCandidate> paths)
    {
        var groups = new List<TargetGroup>();
        var slots = new Dictionary<uint, int>();

        foreach (var path in paths)
        {
            if (!slots.TryGetValue(path.TargetId, out var slot))
            {
                slot = groups.Count;
                slots.Add(path.TargetId, slot);
                groups.Add(new TargetGroup(path.TargetId));
            }

            groups[slot].Paths.Add(path);
        }

        return groups;
    }

    private static string GroupName(TopologyGroup group) =>
        group == TopologyGroup.Internal ? "internal" : "physical-external";

    private sealed class TargetGroup
    {
        internal TargetGroup(uint targetId) => TargetId = targetId;

        internal uint TargetId { get; }

        internal List<DisplayPathCandidate> Paths { get; } = new();
    }
}
