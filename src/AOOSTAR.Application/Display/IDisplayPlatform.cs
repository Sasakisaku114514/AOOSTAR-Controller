using AOOSTAR.Domain;

namespace AOOSTAR.Application.Display;

/// <summary>
/// 显示/触控的平台端口（SDS §4.7）。实现放在 Infrastructure（唯一一个 <c>net10.0-windows</c> 的适配类）。
/// </summary>
/// <remarks>
/// <para>
/// <b>本接口全部方法不抛异常</b>（与 <c>ITrustAnchorSource.Load</c> 同风格，SDS §5.7 #81.2）：
/// 失败一律折成 <see cref="DisplayCode"/> 返回。理由是这些调用发生在 UI 线程的按钮回调里，
/// 抛异常会直接穿透命令绑定变成"点一下按钮程序崩了"；而 Win32 的失败绝大多数是<b>可预期</b>的
/// （没这块屏、没这个模式、没这个 API），它们本来就是用户要看到的结果，不是程序缺陷。
/// </para>
/// <para>
/// <b>为什么同步</b>：这些调用是微秒级内核查询（<c>QueryDisplayConfig</c> / <c>GetPointerDevices</c> /
/// <c>SetDisplayConfig</c>），全部走内核、无 IO 等待。包成异步只会多一次线程切换与一次
/// 上下文捕获，且让"读回"与"写入"有被交错的机会。上层因此拿到的永远是已完成的 <c>Task</c>。
/// </para>
/// <para>
/// <b>实现层义务（不许上推给应用层）</b>：
/// <list type="number">
/// <item>设备→显示器的解析在实现内完成，只交出 <see cref="TouchDeviceView.MonitorGdiName"/> 字符串
/// （句柄不进跨层结构，也不进日志）。</item>
/// <item><c>SetMode</c> / <c>BindTouchTo</c> / <c>ShowOnly*</c> 的 <see cref="DisplayOperationResult.Ok"/>
/// <b>必须</b>由实现内部的读回得出，不得由"调用返回成功"直接给出（#74.3 / #77.7 / #79.7）。</item>
/// <item>拓扑切换前的快照与 <c>pending-topology.json</c> 的<b>可观测入口</b>是 <see cref="CaptureBackup"/>
/// （§4.7 第 7 条：服务在 S5 之前必须先看到它成功）。<b>实现层另外</b>在 <c>ShowOnly*</c> 内部再写一次
/// 快照 + pending（纵深防御）：万一调用方跳过 <see cref="CaptureBackup"/>（旧调用点、脚本化调用），
/// 屏幕被切黑时仍然有回滚依据。这份内部写入是冗余的、不是前置条件——服务仍必须自己先确认 S4a。</item>
/// </list>
/// </para>
/// </remarks>
public interface IDisplayPlatform
{
    // 默认拒绝。机型来自本机固件，不能由用户档案、CPU 候选或屏幕名称授予。
    bool IsGFlip => false;
    bool AutoMapTouch => IsGFlip;
    bool SetAutoMapTouch(bool enabled) => false;

    /// <summary>读取当前显示状态（全部 target + 活动集合 + 派生标志）。不抛异常。</summary>
    DisplayState ReadState();

    /// <summary>
    /// 读取全部触控设备的绑定视图。设备→显示器的映射解析在实现内完成。
    /// </summary>
    /// <remarks>
    /// 这是 <see cref="TouchBindingMatcher"/> 的输入；实现<b>不得</b>用设备自带的矩形去猜映射
    /// （未映射设备的矩形与整屏矩形相等，#76）。
    /// </remarks>
    IReadOnlyList<TouchBindingView> ReadTouchBindings();

    /// <summary>
    /// 把 <paramref name="display"/> 设为 <paramref name="width"/>×<paramref name="height"/>（精确匹配，不近似降级）。
    /// </summary>
    /// <remarks>成功判定必须来自读回（只比宽高，刷新率仅记录，#74.3）。</remarks>
    DisplayOperationResult SetMode(DisplayTarget display, int width, int height);

    /// <summary>切到「仅外接」：newPaths 只含物理外接组（虚拟屏永不进 newPaths，#79.3）。</summary>
    /// <param name="expectedTargetId">
    /// 应用层按 #79.3 规则（主屏优先、否则面积最大）算出的<b>预期</b> target 编号，回填进实现层的
    /// 读回校验；<c>null</c> = 应用层算不出来（没有可用外接），此时实现层只做构成校验。
    /// </param>
    /// <remarks>
    /// <b>为什么由应用层算、而不是读端口返回的目标</b>：结果是不可变 record 且契约里没有"选中了哪块"
    /// 的字段（加了就要改 §4.7 的公共契约）。而"预期是哪块"必须是<b>动手之前</b>就定下来的——
    /// 动手之后再问端口"你选了哪块"，得到的答案永远和自己一致，等于没有校验（§4.7 第 8 条）。
    /// </remarks>
    DisplayOperationResult ShowOnlyExternal(uint? expectedTargetId = null);

    /// <summary>切到「仅内置」：newPaths 只含内部组。</summary>
    DisplayOperationResult ShowOnlyInternal();

    /// <summary>
    /// 把 <paramref name="display"/> 设为 <paramref name="width"/>×<paramref name="height"/>，
    /// 并在动硬件之前写下<b>模式 pending</b>（B3b-1）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 与 <see cref="SetMode"/> 的唯一差别是"可回滚"：写 pending（<c>kind=mode</c>，含目标屏 GDI 名
    /// 与该屏<b>改之前</b>的宽×高）→ 动硬件 → 成功后把 pending 推进到 <see cref="PendingPhase.Applied"/>。
    /// 成功判定与 <see cref="SetMode"/> 完全一致（内部读回，只比宽高，#74.3）。
    /// </para>
    /// <para>
    /// <b>为什么 pending 由实现层写</b>（与 <see cref="SetExtendedTopology"/> 同构）：pending 的
    /// "写入时刻"必须与"读取改之前模式"处于同一把拓扑互斥体内，否则两件事之间插进来的另一个
    /// 显示变更会让 pending 记录的模式不是这次改写前的那一个。服务层拿不到这把锁。
    /// </para>
    /// <para>
    /// <b>写 pending 失败必须中止且不动硬件</b>：没有回滚依据的改分辨率，就是一次纯黑屏。
    /// </para>
    /// <para>
    /// <b>失败时 pending 保留</b>：调用方（服务）应立即调 <see cref="RestorePendingMode"/>；
    /// 若它也没成功，看门狗在 <c>deadlineUtc</c> 之后还会再试一次。
    /// </para>
    /// <para>
    /// <b>为什么给默认实现</b>（本批的边界）：UI 与各测试工程里有若干只做占位/脚本化的
    /// <see cref="IDisplayPlatform"/> 实现，它们不参与回滚链，也不该因为"端口多了一个能力"而全部改一遍。
    /// 默认实现返回 <see cref="DisplayCode.PlatformUnavailable"/> 而不是 <c>Ok</c>：
    /// 调用方据此走"回滚未成立"的分支，绝不会误以为屏幕已经退回去了。
    /// 真实实现（<c>Win32DisplayPlatform</c>）必须覆盖本方法——有单测按 <c>DeclaredOnly</c> 钉住这一点。
    /// </para>
    /// </remarks>
    DisplayOperationResult SetModeWithPending(DisplayTarget display, int width, int height) =>
        DisplayOperationResult.Failure(
            DisplayCode.PlatformUnavailable,
            "该端口未实现带 pending 的分辨率设置",
            "platform=default-interface-method");

    /// <summary>
    /// 按 pending 里记录的旧模式把那块屏恢复回去，成功后清 pending（B3b-1）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>只处理 <see cref="PendingKind.Mode"/></b>：pending 是拓扑变更时返回
    /// <see cref="DisplayCode.PendingUnresolved"/> 且<b>不动文件</b>——两种 pending 的回滚依据不同，
    /// 拿旧模式去"恢复"一份拓扑变更只会得到一次无意义的 <c>SetMode</c>。
    /// </para>
    /// <para>
    /// <b>幂等</b>：没有 pending 时返回 <see cref="DisplayCode.Ok"/>（清理是幂等的；
    /// 看门狗重试与用户连点「立即恢复」都不该因此报错）。
    /// </para>
    /// <para>
    /// <b>目标屏已不在（拔掉/关掉）时清 pending 并返回失败</b>：没有那块屏就没有"恢复分辨率"这件事；
    /// 留着 pending 会让后续所有显示操作被 <see cref="DisplayCode.PendingUnresolved"/> 永久挡死。
    /// </para>
    /// <para>
    /// <b>为什么给默认实现</b>：同 <see cref="SetModeWithPending"/>——占位实现不参与回滚链，
    /// 但默认值必须是失败（<see cref="DisplayCode.PlatformUnavailable"/>），否则一次"没实现"
    /// 会被上报成"已恢复"。
    /// </para>
    /// </remarks>
    DisplayOperationResult RestorePendingMode() =>
        DisplayOperationResult.Failure(
            DisplayCode.PlatformUnavailable,
            "该端口未实现按 pending 恢复分辨率",
            "platform=default-interface-method");

    /// <summary>
    /// 阶段 A：点亮「扩展」拓扑（内置 + 外接同时活动）。<b>不带</b> <c>SDC_SAVE_TO_DATABASE</c>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不落库</b>（SDS §5.2 / §7.2）：落库要等 Application 层六条读回校验全过之后的
    /// <see cref="ApplyPositions"/>（<see cref="PositionApplyMode.Persist"/>）那一次。这里就落库，
    /// 等于把"位置还没摆对"的中间态写进机器级显示库——用户重启后看到的是半成品。
    /// </para>
    /// <para>
    /// <b>带 <c>PATH_PERSIST_IF_REQUIRED</c></b>：它让系统按需持久化 path 拓扑，语义上不等于
    /// <c>SAVE_TO_DATABASE</c>，但也不是零副作用（SDS §5.2 明确要求 370 验证重启后是否仍是扩展态）。
    /// </para>
    /// <para>
    /// <b>pending/快照由实现层在写硬件之前落盘</b>（与 <see cref="ShowOnlyExternal"/> 同构）：
    /// 本轮事务的"变更前配置"就是此刻的状态，晚一步写就会把中间态当成快照，
    /// 回滚出来的是一份既不是旧配置也不是新配置的东西。服务层<b>不</b>直接写 pending。
    /// </para>
    /// </remarks>
    DisplayOperationResult SetExtendedTopology();

    /// <summary>
    /// 阶段 B：按 <paramref name="positions"/> 摆好各屏位置（<b>原样回灌</b>读回的 mode 数组，
    /// 只改 <c>sourceMode.position</c>）。
    /// </summary>
    /// <param name="positions">要摆的目标屏与桌面坐标（物理像素）。</param>
    /// <param name="mode">落库策略，见 <see cref="PositionApplyMode"/>。</param>
    /// <remarks>
    /// <para>
    /// <b>为什么"原样回灌"</b>（SDS §5.1）：自己拼 mode 数组等于重新声明一份配置——
    /// 像素时钟、消隐、刷新率有理数都会与显示器实际能力脱钩，轻则 87，重则静默换成另一条模式。
    /// </para>
    /// <para>
    /// <b>证据必须含 <c>allow-changes=true|false</c></b>：Application 层据此缓存
    /// <c>displayUsesAllowChanges</c>，下次直接从 <see cref="PositionApplyMode.AllowChanges"/> 起步
    /// （少闪一次屏）。这个事实只有实现层知道，所以只能走证据串。
    /// </para>
    /// <para>
    /// <b>本方法不写 pending/快照</b>：它属于 <see cref="SetExtendedTopology"/> 开启的那次事务，
    /// 再写一次会把快照覆盖成中间态，回滚就失去意义。
    /// </para>
    /// </remarks>
    DisplayOperationResult ApplyPositions(IReadOnlyList<DisplayPositionTarget> positions, PositionApplyMode mode);

    /// <summary>
    /// 把 <paramref name="devices"/> 这些触控设备映射到 <paramref name="display"/>。
    /// </summary>
    /// <param name="display">目标显示器（自带屏）。</param>
    /// <param name="devices">
    /// 设备<b>子集</b>（SDS §4.7 第 6 条）：默认集合 = 物理 HID，由应用层算好后传入；
    /// 用户在设置页逐设备勾选时（#78.3 / MX-C9）可能含虚拟数字化仪。
    /// <b>不允许</b>实现层自己再"补全成全部 TOUCH"——一次绑定全部 TOUCH 会劫持远程注入的数字化仪，
    /// 表现为远控时手指与光标错位（370 实测 2 个 TOUCH 里 1 个是 <c>\??\VIRTUAL_DIGITIZER</c>）。
    /// </param>
    /// <remarks>
    /// <para>
    /// 成功判定唯一来自读回（重新枚举设备 → 显示器 GDI 名比对，#77.7）；
    /// 任一设备读回不符即 <c>Ok=false</c> 且逐条列出，<b>不谎报部分成功</b>（#77.8）。
    /// </para>
    /// <para>
    /// 原生返回码（裸 syscall 的返回值，语义尚未定稿）由实现写进
    /// <see cref="DisplayOperationResult.Evidence"/>（<c>rc=</c> 行），<b>不参与</b>成功判定（#77.5）。
    /// </para>
    /// </remarks>
    DisplayOperationResult BindTouchTo(DisplayTarget display, IReadOnlyList<TouchDeviceView> devices);

    /// <summary>
    /// S4a：把当前配置写成 <c>display-backup.json</c>（幂等，同内容重复写不报错）。
    /// </summary>
    /// <remarks>
    /// <b>这是 S4 的可观测入口</b>（§4.7 第 7 条）：<c>newPaths</c> 的构造仍留在实现层，
    /// 但"快照到底写成了没有"必须能被服务看到——S5 之前快照没写成，回滚就没有依据，
    /// 此时切过去一旦失败就<b>无法</b>恢复，所以服务<b>不得</b>发起 S5。
    /// 在应用层"假定实现层会写"等于把一条安全前置条件变成不可观测的约定。
    /// </remarks>
    DisplayOperationResult CaptureBackup();

    /// <summary>S2：读残留的 <c>pending-topology.json</c>；没有返回 <c>null</c>（<b>不是</b>抛异常）。</summary>
    PendingTopology? ReadPending();

    /// <summary>S2：持锁清理，或按快照恢复（#80.12 明确要求"由 UI 先读先持锁恢复"）。</summary>
    DisplayOperationResult ResolvePending();

    /// <summary>S9：清 pending 并把新目标屏持久化（#80.9，下次启动不再回到不存在的屏）。</summary>
    DisplayOperationResult CommitPending();

    /// <summary>读上次的显示配置快照；没有备份返回 <c>null</c>（<b>不是</b>抛异常，也不是空对象）。</summary>
    DisplayConfigBackup? ReadBackup();

    /// <summary>按快照恢复（精确还原：不加 <c>ALLOW_CHANGES</c>，#80.11）。</summary>
    DisplayOperationResult RestoreFromBackup();

    /// <summary>
    /// DisplayWatchdog 是否存活（三合取：心跳年龄 ∧ seq 单调 ∧ 互斥体存在，#80.2）。
    /// </summary>
    /// <remarks>只看"最后一次探测的结果"还是现探由实现决定，但<b>必须</b>是廉价的内核检查。</remarks>
    bool IsWatchdogAlive();
}

/// <summary>
/// <see cref="IDisplayPlatform.ApplyPositions"/> 的落库策略（SDS §5.1）。
/// </summary>
/// <remarks>
/// <para>
/// 三档是<b>调用方的升级路径</b>，不是三种等价的选择：先 <see cref="Exact"/>（不通融），
/// 不通融就 <see cref="AllowChanges"/>（允许系统微调，之后仍要读回判定），
/// 六条校验全过之后才用 <see cref="Persist"/> 落库。
/// </para>
/// <para>
/// <b>为什么把三档做成枚举而不是三个接口方法</b>：它们的入参完全相同、差别只在 flag 组合与
/// "是否落库"这一步。拆成三个方法会让"允许系统微调却忘了读回"变成一个可以被单独调用的入口；
/// 收在一个方法里，实现层才有唯一的地方保证"落库只发生在成功之后"。
/// </para>
/// </remarks>
public enum PositionApplyMode
{
    /// <summary><c>USE_SUPPLIED | APPLY</c>：不通融。失败由调用方升级到 <see cref="AllowChanges"/>。</summary>
    Exact = 0,

    /// <summary><c>USE_SUPPLIED | APPLY | ALLOW_CHANGES</c>：系统可微调位置，调用方仍须读回判定。</summary>
    AllowChanges = 1,

    /// <summary>
    /// 内部先 <see cref="Exact"/> 再 <see cref="AllowChanges"/>，成功后 <c>| SAVE_TO_DATABASE</c>。
    /// </summary>
    /// <remarks>
    /// <b>只有这一档会写机器级显示库</b>（SDS §5.2）。前两档必须<b>不</b>带
    /// <c>SDC_SAVE_TO_DATABASE</c>，否则"位置还没校验就先落库"，失败回滚也回不到用户原来的配置。
    /// </remarks>
    Persist = 2,
}

/// <summary>
/// 要摆到桌面坐标 <paramref name="X"/>/<paramref name="Y"/> 的一块屏（SDS §5.1）。
/// </summary>
/// <param name="GdiDeviceName">
/// 目标屏的 GDI 名（形如 <c>\\.\DISPLAY2</c>）。这是跨层唯一的显示器身份（#76.1），
/// 不用 targetId：应用层拿到的是读回快照，targetId 只在同一次读回内可比。
/// </param>
/// <param name="X">桌面坐标 X（物理像素，允许负值：内置屏可以摆在外接左边）。</param>
/// <param name="Y">桌面坐标 Y（物理像素）。</param>
public readonly record struct DisplayPositionTarget(string GdiDeviceName, int X, int Y);
