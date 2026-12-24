using AOOSTAR.Domain;

namespace AOOSTAR.Application.Display;

/// <summary>
/// 桌面坐标下的矩形（<b>物理像素</b>，单位与 Win32 的桌面坐标一致）。
/// </summary>
/// <remarks>
/// <para>
/// 用 <c>Left/Top/Right/Bottom</c> 而不是 <c>X/Y/Width/Height</c>：多屏下窗口矩形是按边界拼的
/// （副屏可能在负坐标），边界表达让"是否落在屏内""是否相交"这类判定不需要再做一次加法，
/// 少一次加法就少一处"忘了 Right 是排他边界"的错误。
/// </para>
/// <para>
/// 本工程是 <c>net10.0</c>（无 <c>-windows</c>），所以这里<b>只放纯数据</b>：
/// Win32 的矩形/句柄结构一律留在实现层，跨层只用这个结构体。
/// </para>
/// </remarks>
public readonly record struct DisplayRect(int Left, int Top, int Right, int Bottom)
{
    /// <summary>宽度（物理像素）。可能为 0（未解析出的矩形）。</summary>
    public int Width => Right - Left;

    /// <summary>高度（物理像素）。可能为 0（未解析出的矩形）。</summary>
    public int Height => Bottom - Top;

    /// <summary>
    /// <paramref name="other"/> 是否<b>完整</b>落在本矩形内。
    /// </summary>
    /// <remarks>
    /// 用于"覆盖层可见性判定"（#80.6）：倒计时覆盖层必须<b>整个</b>落在某块活动屏里，
    /// 只是"相交"是不够的——被切掉一半的"保持"按钮，用户点不到也看不全，
    /// 功能会退化成"必然自动回滚"。因此这里是包含而非相交。
    /// </remarks>
    public bool Contains(DisplayRect other) =>
        other.Left >= Left && other.Top >= Top && other.Right <= Right && other.Bottom <= Bottom;

    /// <summary>是否与 <paramref name="other"/> 有正面积的重叠（用于"窗口是否还在某块屏上"）。</summary>
    public bool IntersectsWith(DisplayRect other) =>
        Left < other.Right && other.Left < Right && Top < other.Bottom && other.Top < Bottom;
}

/// <summary>显示器模式（物理像素 + 刷新率，纯数据投影）。</summary>
/// <param name="Width">水平像素。</param>
/// <param name="Height">垂直像素。</param>
/// <param name="RefreshHz">刷新率；未知时为 0。</param>
/// <param name="BitsPerPel">每像素位数；未知时为 0。</param>
public readonly record struct DisplayMode(int Width, int Height, int RefreshHz, int BitsPerPel)
{
    /// <inheritdoc />
    public override string ToString() => $"{Width}x{Height}@{RefreshHz}";
}

/// <summary>
/// 扩展态下内置屏相对外接屏的位置（SDS §5.2 阶段 B / §5.9 设置页「相对位置」）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么默认是右侧</b>：370 出厂与既有文档（可行性 §C8）都按"外接在 (0,0)、内置在右"约定；
/// 默认值必须与既有实测布局一致，否则第一次 <c>EnsureExtendedAsync</c> 会把两块屏平移一次，
/// 用户看到的是"设置了一下就闪屏"。
/// </para>
/// <para>
/// <b>只影响内置屏的坐标</b>：外接屏默认占据桌面原点 (0,0)——这是<b>默认初始布局</b>而不是硬约束
/// （B1.5-d §3.5：主屏可被「设为主屏」改到任一屏），所以这里只有两个成员，没有对称形态。
/// 需要任意偏移时走 <see cref="LayoutOffset"/>（相对主屏定义）。
/// </para>
/// </remarks>
public enum ExtendedLayout
{
    /// <summary>内置屏在外接屏右侧：内置摆到 <c>(外接宽, 0)</c>。</summary>
    BuiltInRight = 0,

    /// <summary>内置屏在外接屏左侧：内置摆到 <c>(−内置宽, 0)</c>。</summary>
    BuiltInLeft = 1,
}

/// <summary>
/// 一块屏相对<b>主屏</b>（锚）的桌面偏移（B1.5-d §3.5 第 6 条：物理像素，可为负）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是相对主屏而不是绝对坐标</b>：主屏可任一屏（「设为主屏」），以主屏为 (0,0) 锚后，
/// 同一份 offset 在"换主屏"与"整体平移"下语义都稳定——UI 画布拖出来的值可以直接存档复放。
/// </para>
/// <para>
/// <b>为什么不用 <c>System.Windows.Point</c></b>：本工程是 <c>net10.0</c>（无 <c>-windows</c>），
/// Application 层不得引入任何 WPF 类型；两个 int 的 record struct 就是全部所需。
/// </para>
/// </remarks>
public readonly record struct LayoutOffset(int X, int Y);

/// <summary>
/// 适配器标识的纯数据形态：设备名 + 标识的高/低 32 位。
/// </summary>
/// <remarks>
/// 实现层拿它做 <c>SetDisplayConfig</c> 的 path 匹配；应用层只把它当作"不透明的主键"原序回灌
/// （#79.5 的 modeInfo 回灌必须与快照同序，任何重排都会静默换模式）。
/// 这里之所以拆成两个整数而不是引用 Win32 的适配器标识结构：本工程没有 <c>-windows</c> 目标框架，
/// Win32 结构体根本进不来（引入会直接编译失败）。
/// </remarks>
public readonly record struct DisplayAdapterId(string AdapterDeviceName, uint HighPart, uint LowPart);

/// <summary>
/// 一块显示器（物理或虚拟）的只读视图。
/// </summary>
/// <param name="GdiDeviceName">
/// GDI 设备名（形如 <c>\\.\DISPLAY1</c>）。这是跨层<b>唯一</b>的显示器身份：
/// 句柄值在拓扑变化后可能被回收，且数值不允许进日志（#76.1）。
/// </param>
/// <param name="MonitorDevicePath">显示器设备接口路径（物理外接判定要用它是否非空，见 #79.3）。</param>
/// <param name="FriendlyName">友好名（小屏识别的第 3 级判据含 <c>GEM12</c>）。</param>
/// <param name="Bounds">整屏物理矩形（<b>含任务栏</b>，不是工作区）。</param>
/// <param name="OutputTechnology">输出技术枚举原值（<c>INTERNAL</c> = <c>0x80000000</c>）。</param>
/// <param name="IsInternal">是否为内置屏（SDS 小屏识别第 1 级）。</param>
/// <param name="IsActive">当前是否在活动拓扑里。</param>
/// <param name="TargetAvailable">target 是否可用（<c>targetAvailable==1</c>，构造 path 的必要条件）。</param>
/// <param name="CurrentMode">当前模式；读不到时为 <c>null</c>（<b>不得</b>当 0×0 处理）。</param>
public sealed record DisplayTarget(
    string GdiDeviceName,
    string MonitorDevicePath,
    string FriendlyName,
    DisplayRect Bounds,
    uint OutputTechnology,
    bool IsInternal,
    bool IsActive,
    bool TargetAvailable,
    DisplayMode? CurrentMode)
{
    /// <summary>
    /// target 编号（<c>DISPLAYCONFIG_PATH_TARGET_INFO.targetId</c> 的纯 <c>uint</c> 投影）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么这一层必须带 id</b>（SDS §4.7 第 8 条 / #79.7）：读回校验要求"活动集合里
    /// <b>含预期的 targetId</b>"。应用层看不到 path 数组，手里只有 <see cref="DisplayTarget"/>；
    /// 若不把 id 投影上来，"两块物理外接时选错了屏"这件事在应用层完全不可见——
    /// 活动集合是"1 条外部"，数的个数一模一样，判定却静默通过，用户盯着外接屏找不到窗口。
    /// </para>
    /// <para>
    /// <b>不引 Win32 类型</b>：这里只用纯 <c>uint</c>，LUID 之类仍留在实现层（§4.7 开头）。
    /// </para>
    /// </remarks>
    public uint TargetId { get; init; }

    /// <summary>
    /// 是否为 Windows 主屏（<c>GetMonitorInfo</c> 的 <c>MONITORINFOF_PRIMARY</c> 位）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不用"源位置 == (0,0)"推断</b>（B1.5-d §3.1）：克隆态两块屏的 Bounds 都在原点，
    /// 位置口径必然双标；<c>MONITORINFOF_PRIMARY</c> 在克隆态下仍唯一。原点判据只作退化
    /// （枚举不到该位时主屏识别回落到桌面原点规则，见 <c>BuiltInDisplayResolver</c>）。
    /// </para>
    /// <para>
    /// <b>读不到时为 false</b>（理论不可达）：<c>DisplayState</c> 没有证据串载体，
    /// 降级只体现在操作日志里，不给枚举层加通道（§3.1 审核 P2-2）。
    /// </para>
    /// </remarks>
    public bool IsPrimary { get; init; }
}

/// <summary>
/// 触控设备视图。
/// </summary>
/// <param name="DevicePath">设备接口路径（<b>只用于诊断，绝不进操作日志</b>，含序列号）。</param>
/// <param name="ProductName">产品名（进日志与证据的只有它）。</param>
/// <param name="MonitorGdiName">
/// 该触控设备当前映射到的显示器 GDI 名；<b><c>null</c> = 未映射</b>（#76.2 不猜）。
/// 实现层负责把设备→显示器的解析做完，只把字符串交出来（#76.1）。
/// </param>
/// <param name="IsPhysicalHid">是否物理 HID（#78 的分类结果，应用层不重新分类）。</param>
public sealed record TouchDeviceView(string DevicePath, string ProductName, string? MonitorGdiName, bool IsPhysicalHid)
{
    /// <summary>
    /// 该触控设备所映射显示器的<b>设备接口路径</b>（<c>\\?\DISPLAY#…</c>），<c>null</c> = 未知。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>它只是身份，不是绑定入参</b>（SDS §5.7）：绑定 API 是
    /// <c>NtUserSetDisplayMapping(handle, HMONITOR)</c>，只吃句柄；实际调用链仍是
    /// path → GDI 名 → <c>HMONITOR</c>。把 path 当入参传下去会在句柄解析那一步直接断掉。
    /// </para>
    /// <para>
    /// <b>为什么需要它</b>：<see cref="MonitorGdiName"/> 在切换主屏后会重排——370 实测同一块
    /// 内置屏今天叫 <c>\\.\DISPLAY1</c>、明天可能叫 <c>\\.\DISPLAY2</c>。用 GDI 名做身份，
    /// 会把"绑在另一块屏上"读成"已绑到小屏"，而用户的手指没有任何反应。path 才是显示器身份。
    /// </para>
    /// <para>
    /// <b>为什么允许为 <c>null</c></b>：370 的内建屏<b>没有 EDID</b>（<c>edid-id=(no EDID)</c>），
    /// 且路径里的 UID 段（<c>UID1792</c>）会随重插/重启变化；某些驱动也不回 target 名。
    /// 这种时候只能退化到"内置标记 + target 编号"，判定方必须把这次退化标成
    /// <c>identity=degraded</c>，不能假装做过身份比对。
    /// </para>
    /// </remarks>
    public string? MonitorDevicePath { get; init; }
}

/// <summary>
/// 一台触控设备的绑定判定结果（#76.5 纯函数输出）。
/// </summary>
/// <param name="Device">原始设备视图（含分类标记，原样透传）。</param>
/// <param name="MappedGdiName">
/// 判定出的映射目标：<c>null</c> = 未映射；与显示器命中时是<b>显示器</b>的 GDI 名；
/// 有句柄但没命中已知显示器时保留设备侧原名（便于诊断"映射到了一块已经不在的屏"）。
/// </param>
/// <param name="DisplayRect">
/// 命中的显示器整屏矩形；<b>未命中/未映射时为 <c>default</c></b>。
/// 刻意<b>不</b>填设备自带的那个"原始范围 + 当前分辨率"矩形：它<b>不是</b>桌面坐标
/// （370 实测：未映射设备的该矩形与整屏矩形完全相等，用它判绑定会把未映射判成已绑定，#76）。
/// 填 <c>default</c> 是为了让任何"顺手拿它做判定"的代码立刻显形（全零矩形不会命中任何屏）。
/// </param>
public sealed record TouchBindingView(TouchDeviceView Device, string? MappedGdiName, DisplayRect DisplayRect)
{
    /// <summary>
    /// 命中（<see cref="MappedGdiName"/> 在显示器列表里解析出）的那块屏；未映射/未命中为 <c>null</c>。
    /// </summary>
    /// <remarks>
    /// <b>为什么把整块 <see cref="DisplayTarget"/> 留在视图里</b>：身份比对退化时要用
    /// <c>IsInternal + TargetId</c>（SDS §5.7），而 <see cref="MappedGdiName"/> 只有一个字符串，
    /// 拿它回查显示器列表会让 <see cref="TouchBindingMatcher.IsBoundTo"/> 多一个"显示器列表"入参——
    /// 五个调用点各传一次，任何一处传错（例如传了活动集合而不是全部集合）都会静默变成假判定。
    /// 命中结果在 <see cref="TouchBindingMatcher.Match"/> 里已经算过，这里原样留下即可。
    /// </remarks>
    public DisplayTarget? MappedDisplay { get; init; }

    /// <summary>本次判定实际使用的身份口径（证据里据此标 <c>identity=path</c> / <c>identity=degraded</c>）。</summary>
    public TouchIdentity Identity { get; init; }
}

/// <summary>触控绑定判定所使用的显示器身份口径（SDS §5.7）。</summary>
/// <remarks>
/// <b>为什么要把它显式写出来</b>：两种口径的可靠性差一个量级，而界面上"✓"长得一样。
/// 不标出来时，一次"退化成 target 编号"的判定与"按显示器路径逐字相等"的判定在证据里无法区分，
/// 事后排查"为什么换了个扩展坞就绑错了"时没有任何线索。
/// </remarks>
public enum TouchIdentity
{
    /// <summary>没有可用的身份口径：未映射，或映射名在本次枚举里找不到那块屏。</summary>
    Unknown = 0,

    /// <summary>按显示器设备路径比对（两侧 path 都已知，首选口径）。</summary>
    Path = 1,

    /// <summary>任一侧缺 path：退化为 <c>IsInternal + TargetId</c>，可靠性弱于 <see cref="Path"/>。</summary>
    Degraded = 2,
}

/// <summary>
/// 一次 <c>ReadState</c> 的完整显示状态快照。
/// </summary>
/// <param name="AllTargets">全部 target（含不可用/不活动的）。</param>
/// <param name="ActiveTargets">当前活动拓扑里的 target（读回校验的对象，#79.7）。</param>
/// <param name="BuiltIn">识别出的自带显示器；未识别为 <c>null</c>（不猜）。</param>
/// <param name="HasPhysicalExternal">是否存在<b>物理</b>外接屏（与 #79.3 的物理外接组同一过滤器）。</param>
/// <param name="HasVirtualExternal">是否存在虚拟/远程外接屏（IddCx 等，<b>永不</b>进 newPaths）。</param>
/// <param name="Topology">拓扑形态（仅供文案与日志）。</param>
/// <param name="PhysicalExternalTargets">
/// <b>物理外接组</b>的成员（#79.3 的唯一一份过滤器：可用 ∧ 显示器设备路径非空 ∧ 输出技术在白名单内）。
/// </param>
/// <remarks>
/// <para>
/// <b>为什么把这一组单独列出来（M6x 审核 P1-3）</b>：应用层要用"哪块是物理外接"来算
/// <c>ShowOnlyExternal</c> 的预期 <c>targetId</c>。它自己按"非内置 + 可用 + 有路径"再判一遍时，
/// 判据比 #79.3 的物理外接组<b>更宽</b>——IddCx 虚拟屏同样有设备路径、同样可用。于是
/// 「活动虚拟屏 + 物理外接」同时存在时，预期 target 会落到虚拟屏上，读回必然判失败并触发一次
/// 无意义的回滚。这里把实现层<b>已经算过的</b>那一组直接交出来，应用层不再有第二份判据。
/// </para>
/// <para>
/// 列表含<b>不活动</b>的成员（回滚后的"预期"仍可能指向它），是否只在活动集合里挑由应用层决定。
/// </para>
/// </remarks>
public sealed record DisplayState(
    IReadOnlyList<DisplayTarget> AllTargets,
    IReadOnlyList<DisplayTarget> ActiveTargets,
    DisplayTarget? BuiltIn,
    bool HasPhysicalExternal,
    bool HasVirtualExternal,
    TopologyKind Topology,
    IReadOnlyList<DisplayTarget> PhysicalExternalTargets);

/// <summary>
/// 一条显示路径的快照（#80.3 <c>paths[]</c> 的元素）。
/// </summary>
/// <remarks>
/// <para>
/// <b>rotation / scaling / scanLineOrdering / refreshRate 必须在这里</b>：395 实测这四项位于
/// path 的 target 信息里，<b>不在</b> modeInfo 里。少了它们，"恢复上次显示配置"只能恢复分辨率与位置，
/// 旋转与缩放会悄悄回到系统默认（MX-C7 的"逐 path 相等"永远过不了）。
/// </para>
/// <para>
/// <see cref="TargetModeInfoIdx"/> / <see cref="SourceModeInfoIdx"/> 保留原值：
/// #79.5 的配方 (b) 要求把 mode 数组原序整体回灌，一旦重排或裁剪就会换来 Win32 的 87。
/// </para>
/// </remarks>
/// <param name="AdapterId">适配器标识（纯数据）。</param>
/// <param name="TargetId">target 在本适配器内的编号（快照与读回校验的关联键）。</param>
/// <param name="SourceId">source 编号。</param>
/// <param name="TargetModeInfoIdx">target 侧 mode 索引（原值，可能为 <c>0xFFFFFFFF</c>）。</param>
/// <param name="SourceModeInfoIdx">source 侧 mode 索引（原值）。</param>
/// <param name="Rotation">旋转（path target 信息里的原值，不做归一化）。</param>
/// <param name="Scaling">缩放方式（同上）。</param>
/// <param name="ScanLineOrdering">扫描线顺序（同上）。</param>
/// <param name="RefreshRate">
/// 该 path 生效的刷新率模式（<b>取整后的展示值</b>）。字段名沿用 SDS §4.7 的写法；
/// 它<b>不是</b>路径自身的属性，而是 path 指向的那条模式记录——原序回灌时必须与
/// <see cref="TargetModeInfoIdx"/> 一致。回灌用的是原始有理数（<see cref="RefreshNum"/>/<see cref="RefreshDen"/>）。
/// </param>
/// <param name="Active">是否活动路径（<c>pathFlags</c> 只保留这一位，#79.5）。</param>
/// <param name="PathFlags">原始 flags（回灌时只保留活动位）。</param>
public sealed record PathSnapshot(
    DisplayAdapterId AdapterId,
    uint TargetId,
    uint SourceId,
    uint TargetModeInfoIdx,
    uint SourceModeInfoIdx,
    uint Rotation,
    uint Scaling,
    uint ScanLineOrdering,
    DisplayMode RefreshRate,
    bool Active,
    uint PathFlags)
{
    /// <summary>
    /// path 生效刷新率的<b>原始有理数分子</b>（<c>DISPLAYCONFIG_RATIONAL.Numerator</c>）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不能只留 <see cref="RefreshRate"/></b>（M6x 审核 P1-2）：<see cref="DisplayMode.RefreshHz"/>
    /// 是取整后的 Hz（<c>59951/1000 → 60</c>），而 <c>SetDisplayConfig</c> 的 path 需要的是有理数本身。
    /// 只用取整值回灌，59.94 Hz 的屏会被写成 60.00 Hz——系统可能拒绝（87），也可能静默换成另一条模式，
    /// 而"逐 path 相等"的读回校验从此永远过不了。
    /// </para>
    /// <para>
    /// <b>保留 <see cref="RefreshRate"/></b>：它是按钮文案与既有测试的构造入口；
    /// 回灌以 <see cref="RefreshNum"/>/<see cref="RefreshDen"/> 为准，二者为 0（旧快照）时才退回它。
    /// 用 <c>init</c> 属性而不是位置参数，是为了不改动既有构造点。
    /// </para>
    /// </remarks>
    public uint RefreshNum { get; init; }

    /// <summary>path 生效刷新率的<b>原始有理数分母</b>；0 = 快照没带这个值（回灌退回 <see cref="RefreshRate"/>）。</summary>
    public uint RefreshDen { get; init; }
}

/// <summary>
/// 模式快照（<c>modes[]</c> 的元素，#80.3）。
/// </summary>
/// <remarks>
/// <para>
/// 字段足够实现层原序回灌即可：<see cref="InfoType"/> 区分 source/target 模式记录，
/// <see cref="Id"/> 是该记录的自编号，<see cref="AdapterId"/> 与 <see cref="Width"/> 等是回灌内容。
/// <b>不裁剪、不重排</b>（#4.7 第 5 条）——裁剪或重排会换来 87 或静默换模式。
/// </para>
/// <para>
/// <b>target 模式的计时参数必须逐字段存</b>（M6x 审核 P1-2）：<see cref="PixelRate"/>、
/// <see cref="HSyncNum"/>/<see cref="HSyncDen"/>、<see cref="TotalWidth"/>/<see cref="TotalHeight"/>、
/// <see cref="VideoStandard"/>、<see cref="ScanLineOrdering"/> 都不能由尺寸与刷新率反推。
/// 反推出来的是一条"自洽但不属于该显示器"的模式：轻则 87，重则被系统改成另一条模式而读回看不出原因。
/// </para>
/// </remarks>
/// <param name="InfoType">模式记录类型（source / target）。</param>
/// <param name="Id">模式记录编号。</param>
/// <param name="AdapterId">所属适配器。</param>
/// <param name="Width">像素宽（target 模式 = <c>activeSize.cx</c>）。</param>
/// <param name="Height">像素高（target 模式 = <c>activeSize.cy</c>）。</param>
/// <param name="PixelFormat">像素格式原值（source 模式）。</param>
/// <param name="PositionX">桌面坐标 X（source 模式）。</param>
/// <param name="PositionY">桌面坐标 Y（source 模式）。</param>
/// <param name="TargetWidth">target 侧记录的总宽（历史字段，保留以兼容既有构造点；回灌用 <see cref="TotalWidth"/>）。</param>
/// <param name="TargetHeight">target 侧记录的总高（同上）。</param>
/// <param name="VsyncNum">垂直同步分子。</param>
/// <param name="VsyncDen">垂直同步分母。</param>
public readonly record struct ModeSnapshot(
    uint InfoType,
    uint Id,
    DisplayAdapterId AdapterId,
    uint Width,
    uint Height,
    uint PixelFormat,
    int PositionX,
    int PositionY,
    uint TargetWidth,
    uint TargetHeight,
    uint VsyncNum,
    uint VsyncDen)
{
    /// <summary>
    /// 像素时钟（<c>targetVideoSignalInfo.pixelRate</c>，Hz）。
    /// </summary>
    /// <remarks>
    /// <b>为什么必须原样存</b>（M6x 审核 P1-2）：它<b>不能</b>由"宽 × 高 × 刷新"推出来——
    /// 那个乘积只是可见像素率，真实像素时钟还含消隐（1920×1080@60 是 148.5 MHz，不是 124.4 MHz）。
    /// 早期实现按乘积重建，只要系统对像素时钟做一致性校验就会返回 87；即使被接受，
    /// 写进去的也是一条"不存在于该显示器 EDID 里"的模式。
    /// </remarks>
    public ulong PixelRate { get; init; }

    /// <summary>水平同步频率分子（<c>hSyncFreq</c> 原始有理数）。</summary>
    public uint HSyncNum { get; init; }

    /// <summary>水平同步频率分母（0 = 快照没带，回灌时退回按垂直参数重建的旧行为）。</summary>
    public uint HSyncDen { get; init; }

    /// <summary>视频标准（<c>videoStandard</c> 原值，不做解释）。</summary>
    public uint VideoStandard { get; init; }

    /// <summary>扫描线顺序（<c>scanLineOrdering</c> 原值；与 path 上的同名字段语义不同，不要互相顶替）。</summary>
    public uint ScanLineOrdering { get; init; }

    /// <summary>含消隐的水平总像素（<c>totalSize.cx</c>）。</summary>
    /// <remarks>
    /// 与 <see cref="TargetWidth"/> 的区别：后者是早期实现里被塞进 <c>totalSize</c> 的字段，
    /// 语义含混。这里把 <c>activeSize</c>（<see cref="Width"/>/<see cref="Height"/>）与
    /// <c>totalSize</c> 分开存，回灌才可能逐字段一致。
    /// </remarks>
    public uint TotalWidth { get; init; }

    /// <summary>含消隐的垂直总行数（<c>totalSize.cy</c>）。</summary>
    public uint TotalHeight { get; init; }
}

/// <summary>
/// 显示配置备份（<c>display-backup.json</c> 的内容，#80.4）。
/// </summary>
/// <param name="Paths">路径快照（原序）。</param>
/// <param name="Modes">模式快照（原序，<b>不裁剪</b>）。</param>
/// <param name="Topology">备份时的拓扑形态。</param>
/// <param name="CapturedAt">捕获时刻（UTC）。</param>
public sealed record DisplayConfigBackup(
    IReadOnlyList<PathSnapshot> Paths,
    IReadOnlyList<ModeSnapshot> Modes,
    TopologyKind Topology,
    DateTimeOffset CapturedAt);

/// <summary>
/// <c>pending-topology.json</c> 的阶段（SDS #80.3 的 <c>phase</c> 字段，取值钉死为三个）。
/// </summary>
/// <remarks>
/// <b>为什么阶段必须落盘</b>：看门狗的兜底判据是「<c>deadlineUtc</c> 已过 ∧ <c>phase != committed</c>」。
/// 若不带阶段，UI 正常提交之后那一份残留文件会让看门狗在下一次启动时把一份<b>用户已经确认过</b>的
/// 配置回滚掉——用户会看到"刚点过保持，重启后又变回去了"。
/// </remarks>
public enum PendingPhase
{
    /// <summary>即将执行 S5（此时拓扑<b>还没有</b>被改，但马上要改）。</summary>
    AboutToApply = 0,

    /// <summary>S5 已下发、倒计时进行中。</summary>
    Applied = 1,

    /// <summary>用户确认（或超时后回滚完成），已提交。</summary>
    Committed = 2,
}

/// <summary>
/// pending 的<b>变更种类</b>（B3b-1：拓扑变更 / 分辨率变更共用同一份 pending）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不做成两个文件</b>（<c>pending-topology.json</c> + <c>pending-mode.json</c>）：
/// pending 的作用是"同一时刻只允许一个未结算的显示变更"，而这条互斥只有在<b>单文件</b>上才成立——
/// 拆成两份之后，"拓扑 pending 与模式 pending 同时存在"变成一个必须另写代码才能排除的形态，
/// 而它恰恰是最危险的一种：看门狗先回滚拓扑、再恢复分辨率，两次都基于不同时刻的快照。
/// 单文件 + 种类判别符把互斥交给文件本身，代价只是多两个可选字段。
/// </para>
/// <para>
/// <b>为什么 <see cref="Topology"/> 是默认值</b>：v1 的旧 pending 文件里没有 <c>kind</c> 字段，
/// 缺字段必须读成"拓扑变更"（旧语义），否则升级后第一次启动会把用户正卡在黑屏里的残留
/// 判成损坏并归档，那次回滚就永远不会发生。
/// </para>
/// </remarks>
public enum PendingKind
{
    /// <summary>拓扑变更（S5 改的是 path 组合，回滚依据是快照的 paths/modes）。</summary>
    Topology = 0,

    /// <summary>分辨率变更（回滚依据是"这块屏在改之前的宽×高"，见 <see cref="PendingModeTarget"/>）。</summary>
    Mode = 1,
}

/// <summary>
/// 模式 pending 的回滚依据：<b>哪块屏</b> + <b>改之前的具体宽×高</b>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不复用 <see cref="DisplayConfigBackup"/> 的整套快照</b>：分辨率变更只动了这块屏的
/// mode，拓扑/位置/触控都没动。用整套快照回滚（<c>RestoreFromBackup</c>）会连拓扑、位置、触控
/// 一起退回去——用户只是想把小屏改成 1080p，回滚却把他刚摆好的扩展布局也拆了。
/// 回滚必须与变更<b>同宽</b>：改了什么就退什么。
/// </para>
/// <para>
/// <b>为什么只记宽×高、不记刷新率</b>：回滚走的是同一套 <c>SetMode</c> 语义（刷新率按当前模式就近选，
/// #74.3 明确只比宽高）。记下刷新率却无法保证回灌，反而会让"回滚成功"的判据变成假的。
/// </para>
/// </remarks>
/// <param name="GdiDeviceName">目标屏的 GDI 名（跨层唯一身份，#76.1）。</param>
/// <param name="Width">改之前的像素宽。</param>
/// <param name="Height">改之前的像素高。</param>
public readonly record struct PendingModeTarget(string GdiDeviceName, int Width, int Height)
{
    /// <inheritdoc />
    public override string ToString() => $"{GdiDeviceName} {Width}x{Height}";
}

/// <summary>
/// <c>pending-topology.json</c> 的内容（SDS #80.3 的 schema v1，纯数据投影）。
/// </summary>
/// <remarks>
/// <para>
/// 这份文件是"未完成的拓扑变更"的唯一凭证：UI 与看门狗<b>都</b>只通过它判断"是否需要回滚"，
/// 因此字段集合与 <see cref="DisplayConfigBackup"/> 必须同源（同样的 paths/modes 原序、不裁剪），
/// 否则两边各自恢复出一份不同的配置。
/// </para>
/// <para>
/// <b><c>Crc32</c> 只用于发现截断/手改</b>，不是防篡改（写入方是用户态同权限进程）。
/// 校验不过时的动作是"只告警不动手"（#80.10），而不是拿一份半截配置去 <c>SetDisplayConfig</c>。
/// </para>
/// </remarks>
/// <param name="Version">schema 版本（当前固定 1）。</param>
/// <param name="TimestampUtc">写入时刻（UTC）。</param>
/// <param name="DeadlineUtc">超时界线（提交时刻 + 20 s，UI 与看门狗读同一字段）。</param>
/// <param name="Phase">阶段（见 <see cref="PendingPhase"/>）。</param>
/// <param name="UiPid">发起变更的 UI 进程号（诊断用）。</param>
/// <param name="UiSessionId">发起变更的会话号（#80.10 要求与当前活动会话比对）。</param>
/// <param name="Topology">目标拓扑形态。</param>
/// <param name="Paths">路径快照（原序）。</param>
/// <param name="Modes">模式快照（原序，不裁剪）。</param>
/// <param name="Crc32">内容校验值。</param>
public sealed record PendingTopology(
    int Version,
    DateTimeOffset TimestampUtc,
    DateTimeOffset DeadlineUtc,
    PendingPhase Phase,
    int UiPid,
    int UiSessionId,
    TopologyKind Topology,
    IReadOnlyList<PathSnapshot> Paths,
    IReadOnlyList<ModeSnapshot> Modes,
    uint Crc32)
{
    /// <summary>本次未结算变更的种类；v1 旧文件缺 <c>kind</c> 字段 → <see cref="PendingKind.Topology"/>。</summary>
    /// <remarks>
    /// 用 <c>init</c> 属性而不是位置参数：既有构造点（平台、夹具、测试）都按位置传 10 个参数，
    /// 加第 11 个位置参数会让它们全部编译失败，而其中大多数与"模式 pending"毫无关系。
    /// </remarks>
    public PendingKind Kind { get; init; } = PendingKind.Topology;

    /// <summary>
    /// <see cref="PendingKind.Mode"/> 时的回滚依据（目标屏 + 旧模式）；拓扑 pending 为 <c>null</c>。
    /// </summary>
    /// <remarks>
    /// <b>为 <c>null</c> 不等于"没有回滚依据"</b>：拓扑 pending 的依据是 <see cref="Paths"/>/<see cref="Modes"/>。
    /// 两种依据按 <see cref="Kind"/> 二选一，任何一方都不许拿另一方的字段去拼凑配置。
    /// </remarks>
    public PendingModeTarget? ModeTarget { get; init; }
}

/// <summary>
/// 显示/触控操作的结果（三个 <c>IDisplayPlatform</c> 写操作与服务方法的统一返回）。
/// </summary>
/// <param name="Ok">
/// 是否达成。<b>只有读回与预期一致才能为 <c>true</c></b>：
/// "调用返回成功"不等于"屏幕真的换了"（#74.3 明确禁止把 <c>DISP_CHANGE_SUCCESSFUL</c> 当达成）。
/// 例外是触控自动重绑失败的部分成功形态（<see cref="DisplayCode.TouchRebindFailed"/>，
/// B1.5-d §3.2）：拓扑目标已达成时不因触控映射判整体失败。
/// </param>
/// <param name="Code">结果码（<see cref="DisplayCode"/>，名字即日志/文案契约）。</param>
/// <param name="Message">给用户看的短文案（不含设备路径）。</param>
/// <param name="Evidence">
/// 可复制的诊断证据（逐条）。约定：<c>rc=</c> 开头的行携带原生返回码，
/// 服务会把它解析进操作日志的 <c>rc</c> 字段（#79.9 要求 rc 原样记录）。
/// </param>
public sealed record DisplayOperationResult(bool Ok, DisplayCode Code, string Message, IReadOnlyList<string> Evidence)
{
    /// <summary>构造成功结果。</summary>
    /// <remarks>
    /// 只保留 <c>params</c> 一个形态：再加重载会让 <c>Success("m", stringArray)</c> 在
    /// <c>string[]</c> 与 <c>IReadOnlyList&lt;string&gt;</c> 之间产生歧义（CS0121）。
    /// 调用方已有集合时传 <c>list.ToArray()</c> 即可。
    /// </remarks>
    public static DisplayOperationResult Success(string message, params string[] evidence) =>
        new(true, DisplayCode.Ok, message, evidence);

    /// <summary>构造失败结果。</summary>
    public static DisplayOperationResult Failure(DisplayCode code, string message, params string[] evidence) =>
        new(false, code, message, evidence);
}

/// <summary>触控<b>自动</b>重绑（B1.5-d §3.2 quiet 内层函数）的子结果状态。</summary>
/// <remarks>
/// <para>
/// <b>为什么不是复用 <see cref="DisplayCode"/></b>：自动重绑是"成功拓扑的下游补偿动作"，
/// 它的三种结局（绑好 / 没什么可绑 / 绑失败）与"拓扑操作本身的成败"是两个维度；
/// 混进 <see cref="DisplayCode"/> 会让调用方把"没绑"误读成"没切"。
/// 失败时的<b>原因码</b>仍用 <see cref="DisplayCode"/>（端口码原样透出，#81.2），见
/// <see cref="TouchRebindOutcome.Code"/>。
/// </para>
/// </remarks>
internal enum TouchRebindStatus
{
    /// <summary>重绑已执行且读回确认全部绑上。</summary>
    Ok = 0,

    /// <summary>无事可做：内置屏不活动 / 无物理触控设备 / 读回已全部绑上。</summary>
    NoOp = 1,

    /// <summary>尝试了绑定但失败（原因在 <see cref="TouchRebindOutcome.Code"/> 与 <see cref="TouchRebindOutcome.Reason"/>）。</summary>
    Failed = 2,
}

/// <summary>
/// 触控自动重绑的子结果（B1.5-d §3.2 P2-6）：不写 <c>bind-touch</c> 操作日志，
/// 由调用方拼进自己动作的证据串。
/// </summary>
/// <param name="Status">三种结局（见 <see cref="TouchRebindStatus"/>）。</param>
/// <param name="Code">
/// 失败原因码（端口/判定码原样透出，#81.2 应用层不二次映射）；<see cref="TouchRebindStatus.Ok"/> /
/// <see cref="TouchRebindStatus.NoOp"/> 时为 <see cref="DisplayCode.Ok"/>。
/// </param>
/// <param name="Reason">人类可读的 no-op 原因或失败原因（进证据串）。</param>
/// <param name="Bindings">
/// 重绑<b>之后</b>重新经 <see cref="TouchBindingMatcher.Match"/> 现算的绑定视图（P1-10 同一口径）。
/// 调用方据此拼设备清单（✓/✗ 行）与日志的触控设备字段。
/// </param>
internal sealed record TouchRebindOutcome(
    TouchRebindStatus Status,
    DisplayCode Code,
    string Reason,
    IReadOnlyList<TouchBindingView> Bindings)
{
    /// <summary>拼进宿主动作证据串的一行（§3.2：<c>touch-rebind=ok|no-op|failed:&lt;原因码&gt;</c>）。</summary>
    public string ToEvidenceLine() => Status switch
    {
        TouchRebindStatus.Ok => "touch-rebind=ok",
        TouchRebindStatus.NoOp => "touch-rebind=no-op（" + Reason + "）",
        _ => "touch-rebind=failed:" + Code.ToString(),
    };
}
