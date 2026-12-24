namespace AOOSTAR.Domain;

/// <summary>能力状态（SDS §3.1）。</summary>
public enum CapabilityState
{
    /// <summary>已过门且实测可用。</summary>
    Supported = 0,

    /// <summary>不支持：能力层判定不可用（含规则 1/4 的强制降级）。</summary>
    Unsupported = 1,

    /// <summary>待 G0 门验证，尚未得出可用性结论。</summary>
    PendingGate = 2,

    /// <summary>曾支持但读数已陈旧（超过 StaleTimeout 未刷新）。</summary>
    UnavailableStale = 3,

    /// <summary>控制通道不可用（例如独占被抢占、租约不在本进程）。</summary>
    ControlUnavailable = 4,
}

/// <summary>能力等级（SDS §3.1）。</summary>
public enum CapabilityLevel
{
    L0 = 0,
    L1 = 1,
    L2 = 2,
    L3 = 3,
}

/// <summary>控制状态：Auto（固件控制）/ Manual（本产品手动）/ Locked（回退锁定）。</summary>
public enum ControlState
{
    Auto = 0,
    Manual = 1,
    Locked = 2,
}

/// <summary>回退诱因。数值按 SDS §3.1 声明顺序。</summary>
public enum FallbackTrigger
{
    None = 0,
    TemperatureInvalid = 1,
    Watchdog = 2,
    WriteFailure = 3,
    FallbackFailed = 4,
    LeaseLost = 5,
    SuspendResume = 6,
    FirmwareTakeover = 7,
    Shutdown = 8,
}

/// <summary>传感器类别（SDS §3.1）。</summary>
/// <remarks>
/// 数值上线即契约（<see cref="SensorReading.Kind"/> 按值序列化），因此<b>只能追加、不得重排</b>。
/// <see cref="Throughput"/> 是追加值（8）：存储页要显示读写速率，"通量"既不等于
/// <see cref="Load"/>（占用率）也不等于 <see cref="Memory"/>（占用容量），折进任何一类
/// 都会让 UI 用错单位格式化。
/// </remarks>
public enum SensorKind
{
    Temperature = 0,
    Power = 1,
    FanRpm = 2,
    Control = 3,
    Load = 4,
    Memory = 5,
    Voltage = 6,
    Clock = 7,

    /// <summary>通量（MB/s）。</summary>
    Throughput = 8,
}

/// <summary>
/// 错误码。<b>数值是 IPC 契约，不得改动</b>（SDS §3.1）。
/// </summary>
public enum ErrorCode
{
    Ok = 0,

    NotSupported = 1001,
    Stale = 1002,
    ControlUnavailable = 1003,
    LeaseNotHeld = 1004,
    OutOfRange = 1005,
    WriteVerifyFailed = 1006,
    DriverUnavailable = 1007,
    DeviceBusy = 1008,
    RateLimited = 1009,
    Unauthorized = 1010,
    ProtocolMismatch = 1011,
    LeaseHeldByOther = 1012,
    AuditUnavailable = 1013,
    SafeMode = 1014,
    ReadbackMismatch = 1015,

    /// <summary>
    /// 内置 CrystalDiskInfo 不可用：文件缺失、复制失败，或运行前校验（SHA256 / 签名）不符（SDS §3.2）。
    /// </summary>
    /// <remarks>
    /// <b>不区分「没装」与「被换掉」</b>：两者对客户端的处置完全相同（扩展 SMART 读不到、显示不可用 + 重试），
    /// 而区分它们要把"校验值是多少"这类信息带给客户端——那是给替换 exe 的人做探测反馈。
    /// </remarks>
    CdiMissing = 1016,

    /// <summary>内置 CrystalDiskInfo 进程超时（8 s）被强杀（SDS §3.2）。</summary>
    CdiTimeout = 1017,

    /// <summary>
    /// 内置 CrystalDiskInfo 落盘的 <c>DiskInfo.txt</c> 为空 / 无法解析（SDS §3.3）。
    /// </summary>
    /// <remarks>
    /// <b>与 <see cref="CdiNoMatch"/> 分开</b>：前者是"根本没解析出盘"（文件空、格式变了、编码全乱），
    /// 后者是"解析出了盘，但没有一块与请求的 SN/Model 匹配"——后者往往是 UI 传了别的盘的标识，
    /// 两者排障方向完全相反。
    /// </remarks>
    CdiParseEmpty = 1018,

    /// <summary>解析出的盘列表里没有与请求 SN/Model 匹配的盘（SDS §3.2 置信度分级全不中）。</summary>
    CdiNoMatch = 1019,

    Internal = 1099,
}

/// <summary>
/// 显示/触控操作的结果码（SDS §5.7 #81.1，M6x 新增）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不复用 <see cref="ErrorCode"/></b>：<see cref="ErrorCode"/> 的数值是 IPC 契约（SDS §3.1 锁死），
/// 而显示/触控是<b>会话私有</b>操作——不经 IPC、不进 <c>state.get</c>、不进审计链（#72.2）。
/// 往 <see cref="ErrorCode"/> 里加 24 个只有 UI 认识的码，会让「IPC 契约」这张表变成杂物间，
/// 也会让协议层被迫为它们写永远不触发的分支。
/// </para>
/// <para>
/// <b>名字即契约</b>：日志的 <c>code</c> 字段与 UI 状态条文案都直接用枚举名（#81.1「配固定字符串映射」），
/// 所以<b>成员名不得改写</b>（改名等于改日志格式）。数值不参与任何契约，只在进程内使用，
/// 因此这里不给显式值——顺序与 #81.1 的列举顺序一致，便于人工比对。
/// </para>
/// </remarks>
public enum DisplayCode
{
    /// <summary>成功。唯一表示"读回与预期一致"的码。</summary>
    Ok = 0,

    /// <summary>没有活动显示器（或远程会话下目标屏解析短路），不做全屏。</summary>
    NoActiveDisplay = 1,

    /// <summary>远程会话：不全屏（F1 跳过）、F3 禁用、F2 默认集合为空。</summary>
    RemoteSession = 2,

    /// <summary>设备模式枚举里没有该分辨率；**不近似降级**（#74.4）。</summary>
    ModeUnsupported = 3,

    /// <summary>下发了但读回不符；也可能来自拓扑切完后的活动集合校验（#74.3 / #79.7）。</summary>
    ReadbackMismatch = 4,

    /// <summary>平台不可用（API 缺失、Win32 返回未映射的错误等）。</summary>
    PlatformUnavailable = 5,

    /// <summary>ACCESS_DENIED。<b>不得提示用户提权</b>（#72.3）。</summary>
    AccessDenied = 6,

    /// <summary>会话号不符（多会话下只允许操作本会话）。</summary>
    WrongSession = 7,

    /// <summary>没识别到自带显示器（小屏识别四级全失败，不猜）。</summary>
    NoBuiltIn = 8,

    /// <summary>没有物理 HID 触控设备（远程会话里只有虚拟数字化仪）。</summary>
    NoTouchDevice = 9,

    /// <summary>自带显示器当前不活动（「仅外接」态），绑定目标不存在。</summary>
    BuiltInInactive = 10,

    /// <summary>触控映射 API 缺失（按名取不到导出），F2 禁用。</summary>
    TouchMappingApiMissing = 11,

    /// <summary>API 地址一致性校验不符（#77.2），F2 禁用。</summary>
    TouchMappingApiMismatch = 12,

    /// <summary>没有物理外接显示器，"仅外接"会把用户关进黑屏。</summary>
    NoExternalDisplay = 13,

    /// <summary>剩余活动屏全是虚拟/远程屏（IddCx 等），关掉自带屏用户就看不见了。</summary>
    BlockedByVirtualOnly = 14,

    /// <summary>DisplayWatchdog 未存活，禁止拓扑切换（#80.1）。</summary>
    WatchdogNotAlive = 15,

    /// <summary>没有可恢复的显示配置快照。</summary>
    NoBackup = 16,

    /// <summary>已按快照回滚（失败路径的附加信息，不作为主码）。</summary>
    RolledBack = 17,

    /// <summary>逃生口热键注册失败（托盘通道仍在）。</summary>
    HotkeyUnavailable = 18,

    /// <summary>逃生口两条通道都不可用 → 禁止 F3（#73.6）。</summary>
    EscapeHatchMissing = 19,

    /// <summary>残留 pending-topology 未解决（S2 未能清理/恢复）。</summary>
    PendingUnresolved = 20,

    /// <summary>目标 target 连 inactive path 都没有，取不到 sourceInfo（#79.4）。</summary>
    NoPathForTarget = 21,

    /// <summary>配置非法（Win32 87 / VALIDATE 语义不足信，只作语法预检）。</summary>
    InvalidConfig = 22,

    /// <summary>拓扑调用本身失败（Win32 31 ERROR_GEN_FAILURE）。</summary>
    TopologyFailed = 23,

    /// <summary>
    /// 扩展态的桌面原点不在外接屏上（SDS §5.3 第 2 条）。此时内置屏会被挤到负坐标，
    /// 全屏窗口与净空落点全部按"外接在 (0,0)"算过，原点一错就整套几何都错。
    /// </summary>
    /// <remarks>
    /// <b>不再产生</b>（B1.5-d §3.5 第 2 条）：主屏判据已改为 <see cref="PrimaryMismatch"/>，
    /// "外接恒在 (0,0)"从硬约束降级为默认初始布局。保留本值只为不破坏既有日志契约
    /// （历史日志里可能出现），代码不得再返回它。
    /// </remarks>
    [Obsolete("B1.5-d §3.5 #2：改用 PrimaryMismatch（主屏=预期屏），本值不再产生，仅为日志契约保留")]
    PrimaryNotExternal = 24,

    /// <summary>
    /// 拓扑变更后触控身份复验不通过（SDS §5.3 第 5 条）：触控仍指向别的屏，
    /// 用户会在内置屏上看到"手指点在别处"。
    /// </summary>
    TouchIdentityMismatch = 25,

    /// <summary>
    /// 部分回滚（SDS §5.4）：拓扑（target/source/rotation/scaling/分辨率）已按快照还原，
    /// 但<b>桌面坐标</b>没还原——第三档降级（只还原拓扑、mode 数 0）的必然结果。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>口径</b>：<c>Ok=false</c> + <c>Code=PartialRestore</c>。它不是"成功"，也不是"回滚失败"——
    /// 屏幕已经能正常显示，只是内置屏/外接屏的相对位置不是用户原来的样子；
    /// 把它当成功会谎报"已按快照回滚"，当失败会让用户以为还在黑屏里。
    /// </para>
    /// <para>
    /// <b>为什么不并入 <see cref="ReadbackMismatch"/></b>：两者对用户的含义与后续动作不同——
    /// 读回不符要重试/走逃生口，部分回滚只需重摆一次位置（状态条给黄色而不是红色）。
    /// 日志的 <c>rollback</c> 字段仍是 <c>false</c>（回滚未完全成立），本码只落在 <c>code</c> 上，
    /// 因此不新增 JSON 键、不改任何字段类型（SDS §5.4 的硬约束）。
    /// </para>
    /// </remarks>
    PartialRestore = 26,

    /// <summary>
    /// 拓扑变更后触控自动重绑失败（B1.5-d §3.2）：拓扑目标已达成，只有触控映射没写上。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>部分成功形态</b>（§3.2 P2-5）：<c>Ok=true</c> + <c>Code=TouchRebindFailed</c>——
    /// 回滚拓扑只会让屏幕再黑一次而触控问题依旧，所以<b>不判整体失败</b>；
    /// 状态条按本码给黄色警告（与 <see cref="PartialRestore"/> 同一先例），
    /// 证据串里另有 <c>touch-rebind=failed:&lt;原因码&gt;</c> 一行可取证。
    /// </para>
    /// </remarks>
    TouchRebindFailed = 27,

    /// <summary>
    /// 读回的 Windows 主屏与本次应用的预期主屏不一致（B1.5-d §3.5 第 2 条）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 取代旧的 <c>PrimaryNotExternal</c>（值 24，已标废弃）：主屏可以任一屏
    /// （「设为主屏」落地后 "外接在原点"从硬约束降级为默认布局），所以读回校验不再要求
    /// "外接在 (0,0)"，只要求读回的 <c>MONITORINFOF_PRIMARY</c> 屏 == 本次应用传入的预期主屏。
    /// </para>
    /// </remarks>
    PrimaryMismatch = 28,
}

/// <summary>
/// 显示拓扑形态（用于 UI 文案与日志，不参与判定）。
/// </summary>
/// <remarks>
/// <see cref="Unknown"/> 的存在是刻意的：读不出拓扑时<b>不得</b>猜成
/// <see cref="Extended"/>——UI 会把"扩展"当成"两块屏都在"，从而给出错误的开关文案。
/// </remarks>
public enum TopologyKind
{
    /// <summary>仅内置屏。</summary>
    InternalOnly = 0,

    /// <summary>仅外接屏（内置屏被关掉）。</summary>
    ExternalOnly = 1,

    /// <summary>扩展（内置 + 外接同时活动）。</summary>
    Extended = 2,

    /// <summary>复制（两块屏显示同一画面）。</summary>
    Cloned = 3,

    /// <summary>读不出来（不得据此外推）。</summary>
    Unknown = 4,
}
