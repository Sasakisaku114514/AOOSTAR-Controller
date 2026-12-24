namespace AOOSTAR.Domain;

/// <summary>
/// 机器型号（机型意愿，新增项只追加）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么 <see cref="Auto"/> 是 0 而不是"未知"</b>：默认状态是"按检测结果走"，
/// 而不是"检测失败"——两者在界面上是同一个词（自动），但语义方向相反：
/// 前者是用户的意愿，后者是事实的缺失。把 0 留给意愿，读取端才不需要给默认值做特判。
/// </para>
/// <para>
/// <b>枚举取值显式写死</b>：它会被序列化进偏好文件与安装器注册表（token 见
/// <see cref="MachineModelTokens"/>），顺序变化会让旧文件被读成另一个型号——那是一种
/// "装完什么都不会报错、行为却变了"的缺陷。扩值只允许追加，禁止重排。
/// </para>
/// <para>
/// <b>为什么 <see cref="Hx370"/> 保留但废弃</b>：M14 把"HX370 版 GEM12"记成了机型；
/// M14.1 起它只是 G-FLIP-AMD 机型下的一颗 CPU。枚举值删掉会让旧偏好/注册表里的
/// <c>hx370</c> 读成野值，迁移判断（<see cref="MachineModelMigration"/>）就无法识别
/// "这是一条旧值"——保留枚举值只作读迁移判定，任何新写入路径都不应产生它。
/// </para>
/// </remarks>
public enum MachineModel
{
    /// <summary>按检测到的硬件名自动判断；识别不了时保持本值（= 未识别）。</summary>
    Auto = 0,

    /// <summary>天钡 GEM12。</summary>
    Gem12 = 1,

    /// <summary>废弃值（M14 的"机型 HX370"；仅作读迁移判定，映射目标为 <see cref="AOOSTARAmd"/>）。</summary>
    Hx370 = 2,

    /// <summary>天钡 GEM12 Max。</summary>
    Gem12Max = 3,

    /// <summary>天钡 GEM12+。</summary>
    Gem12Plus = 4,

    /// <summary>MACO-L（L 后缀为板载内存，机型整体名已隐含，不再单独建模）。</summary>
    MacoL = 5,

    /// <summary>MACO。</summary>
    Maco = 6,

    /// <summary>G-FLIP-AMD（含 M14 旧值 <see cref="Hx370"/> 所指的 HX370 平台）。</summary>
    AOOSTARAmd = 7,

    /// <summary>G-FLIP-Intel。</summary>
    AOOSTARIntel = 8,
    Gem12Intel = 9,
    Gem12ProMax = 10,
    Gem12PlusPro = 11,
    Gem10 = 12,
    Gt37 = 13,
    Nex395 = 14,
    Nex395S = 15,
    Work = 16,
    GodY = 17,
    GodZ = 18,
    N1Pro = 19,
}

/// <summary>
/// <see cref="MachineModel"/> 与持久化 token的双向映射。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么映射在枚举层只有一个出入口</b>：偏好文件（JSON）、安装器注册表（HKLM）、审计日志
/// 都写同一批 token，映射散在各写入端迟早分叉（某处漏了新机型，装机记录就多一种读不回的值）。
/// </para>
/// <para>
/// <b>为什么 <see cref="FromToken"/> 对 <c>hx370</c> 返回废弃值而不是直接折成 G-FLIP-AMD</b>：
/// 枚举层不做映射——"旧值算哪台机器"是迁移语义，映射判据在 <see cref="MachineModelMigration"/>
/// （偏好/注册表读取处调用）。让 FromToken 直接折叠，读取端就再也分不清"这条记录是旧值"，
/// 迁移补 CPU（CpuModel 空时补 hx370）的动作就没地方安放了。
/// </para>
/// </remarks>
public static class MachineModelTokens
{
    /// <summary>机型枚举 → 持久化 token（与 <see cref="MachineCatalog"/> 的机型 token 同形）。</summary>
    /// <param name="model">机型枚举值（野值按 auto 处理）。</param>
    /// <returns>持久化用的字符串。</returns>
    public static string ToToken(MachineModel model) => model switch
    {
        MachineModel.Gem12 => "gem12",
        MachineModel.Hx370 => "hx370",
        MachineModel.Gem12Max => "gem12max",
        MachineModel.Gem12Plus => "gem12plus",
        MachineModel.MacoL => "macol",
        MachineModel.Maco => "maco",
        MachineModel.AOOSTARAmd => "aoostaramd",
        MachineModel.AOOSTARIntel => "aoostarintel",
        MachineModel.Gem12Intel => "gem12intel",
        MachineModel.Gem12ProMax => "gem12promax",
        MachineModel.Gem12PlusPro => "gem12pluspro",
        MachineModel.Gem10 => "gem10",
        MachineModel.Gt37 => "gt37",
        MachineModel.Nex395 => "nex395",
        MachineModel.Nex395S => "nex395s",
        MachineModel.Work => "work",
        MachineModel.GodY => "gody",
        MachineModel.GodZ => "godz",
        MachineModel.N1Pro => "n1pro",
        _ => "auto",
    };

    /// <summary>持久化 token → 机型枚举。</summary>
    /// <param name="token">持久化里读出的字符串（可为 <c>null</c>/空白）。</param>
    /// <returns>
    /// 认得出的机型（含废弃值 <see cref="MachineModel.Hx370"/>，供迁移判断）；
    /// 认不出（含 <c>null</c>/空白/手改的野值）回 <see cref="MachineModel.Auto"/>
    /// ——"读不懂"只能解释为"按检测走"，猜一个机型等于替用户编造一条部署记录。
    /// </returns>
    public static MachineModel FromToken(string? token) => token?.Trim().ToLowerInvariant() switch
    {
        "gem12" => MachineModel.Gem12,
        "hx370" => MachineModel.Hx370,
        "gem12max" => MachineModel.Gem12Max,
        "gem12plus" => MachineModel.Gem12Plus,
        "macol" => MachineModel.MacoL,
        "maco" => MachineModel.Maco,
        "aoostaramd" => MachineModel.AOOSTARAmd,
        "aoostarintel" => MachineModel.AOOSTARIntel,
        "gem12intel" => MachineModel.Gem12Intel,
        "gem12promax" => MachineModel.Gem12ProMax,
        "gem12pluspro" => MachineModel.Gem12PlusPro,
        "gem10" => MachineModel.Gem10,
        "gt37" => MachineModel.Gt37,
        "nex395" => MachineModel.Nex395,
        "nex395s" => MachineModel.Nex395S,
        "work" => MachineModel.Work,
        "gody" => MachineModel.GodY,
        "godz" => MachineModel.GodZ,
        "n1pro" => MachineModel.N1Pro,
        _ => MachineModel.Auto,
    };
}

/// <summary>
/// 机型偏好的读迁移（M14 旧值 → M14.1 新目录形态）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么迁移是"读时"的</b>：盘上旧值不改（改盘需要写入权限与原子性，读路径未必具备）；
/// 读取端把内存形态折成新目录语义，下一次用户显式保存时自然写成新值。读时迁移与
/// <see cref="MachineModelSource"/> 的既有坏值回落同一条哲学：读不懂/读出旧值都不该挡住启动。
/// </para>
/// <para>
/// <b>为什么迁移与成对校验合在同一入口</b>：两者都是"把持久化里的 (机型, CPU) 对折成本版本
/// 读得懂的形态"，偏好文件（ReadPrefs 组装处）、设置页视图模型构造、HKLM 读侧三方共用；
/// 拆成两个入口，总有一天一边补了迁移逻辑忘了校验（或反过来），半旧半新的记录就出现了。
/// </para>
/// </remarks>
public static class MachineModelMigration
{
    /// <summary>M14 旧机型值 <c>hx370</c> 迁移后补的 CPU token（HX370 只是 G-FLIP-AMD 的一颗 CPU）。</summary>
    public const string DeprecatedHx370CpuToken = "hx370";

    /// <summary>
    /// 把持久化读出的 (机型, CPU) 折成 M14.1 形态：旧值迁移 + 成对校验。
    /// </summary>
    /// <param name="model">持久化里的机型枚举值（可含废弃值）。</param>
    /// <param name="cpuToken">持久化里的 CPU token（可空）。</param>
    /// <returns>迁移与校验后的 (机型, CPU)；CPU 不在该机型的清单里时回空串（= 未指定）。</returns>
    /// <remarks>
    /// <b>迁移规则</b>（SDS §2）：机型为废弃值 <see cref="MachineModel.Hx370"/> →
    /// <see cref="MachineModel.AOOSTARAmd"/>，且 CPU 为空时补 <c>hx370</c>（旧文件机型记了
    /// HX370 而当时还没有 CPU 维度，不补会让"用户选过 HX370"这一事实丢成"未指定"）。
    /// </remarks>
    public static (MachineModel Model, string CpuToken) Normalize(MachineModel model, string? cpuToken)
    {
        var migrated = model;
        var token = Canonical(cpuToken);

        if (migrated == MachineModel.Hx370)
        {
            migrated = MachineModel.AOOSTARAmd;
            if (token.Length == 0)
            {
                token = DeprecatedHx370CpuToken;
            }
        }

        // 成对校验（SDS §3）：CPU 不在机型的清单里（other 恒真）→ 回空串，
        // 绝不保留一个不属于该机型的 CPU——那等于按错误硬件口径下发参数。
        if (token.Length > 0 && !MachineCatalog.TryGetCpu(migrated, token, out _))
        {
            token = string.Empty;
        }

        return (migrated, token);
    }

    /// <summary>token 的规范形态（去空白 + 转小写；token 是白名单标记，不是报告串）。</summary>
    private static string Canonical(string? token) =>
        string.IsNullOrWhiteSpace(token) ? string.Empty : token.Trim().ToLowerInvariant();
}

/// <summary>
/// 机型偏好 → 具体型号的解析与显示名（UI 与安装器共用的唯一判据）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么解析放在 Domain 而不是 UI</b>：安装器只把用户选的值记进注册表，UI 只显示结果，
/// 而"这个字符串算哪一型"必须只有一处判据——两边各写一份关键词表，迟早出现
/// "设置页显示一个型号、程序按另一个型号跑"这种最难查的分叉。
/// </para>
/// <para>
/// <b>为什么关键词匹配而不是精确相等</b>：检测源给的是硬件报告串（CPU 名 / 显卡名 / 主板名），
/// 型号只是其中一个词，且不同来源的分隔符（空格、连字符、下划线）不一致。
/// 先归一化再匹配子串，是这类"从报告里认机型"的通用做法。
/// </para>
/// </remarks>
public static class MachineModelResolver
{
    /// <summary><see cref="MachineModel.Auto"/> 的显示名（未识别时也是这一句）。</summary>
    public const string AutoDisplayName = "自动";

    /// <summary>
    /// 解析出本次生效的具体型号。
    /// </summary>
    /// <param name="preference">用户/安装器选择的偏好。</param>
    /// <param name="detectedName">检测到的硬件名（CPU 名、显卡名，可拼在一起；可为 <c>null</c>）。</param>
    /// <returns>
    /// 显式选择时原样返回该型号；<see cref="MachineModel.Auto"/> 时按
    /// <paramref name="detectedName"/> 的关键词判断，识别不了返回 <see cref="MachineModel.Auto"/>
    /// （= 未识别，界面上仍显示「自动」）。
    /// </returns>
    /// <remarks>
    /// <para>
    /// <b>显式选择优先于检测</b>：用户/安装器明确说了型号时，检测串只用于诊断；
    /// 让检测结果推翻显式选择，会造成"安装时选了 A、程序却按 B 跑"的静默错配。
    /// </para>
    /// <para>
    /// 处理器可能跨机型使用。单独的 HX370 不再代表 G-FLIP，旧偏好仍执行原迁移。
    /// </para>
    /// </remarks>
    public static MachineModel Resolve(MachineModel preference, string? detectedName)
    {
        if (preference != MachineModel.Auto)
        {
            return preference;
        }

        return MachineModelTokens.FromToken(MachineCatalog.Devices.Detect(detectedName));
    }

    /// <summary>
    /// 型号的显示名（查 <see cref="MachineCatalog"/>；产品代号不进字典的裁决不变）。
    /// </summary>
    /// <param name="model">型号。</param>
    /// <returns>界面上直接上屏的名字。</returns>
    /// <remarks>
    /// <para>
    /// <b>为什么改查目录</b>：机型面扩到 7 台之后，显示名是目录数据的一部分
    /// （GEM12 Max / GEM12+ / MACO-L …）——在 resolver 里另写一份 switch，加机型时必然漏改一处。
    /// </para>
    /// <para>
    /// <b>为什么 <see cref="MachineModel.Auto"/> 叫「自动」而不是「未知」</b>：这一行分不清
    /// "用户选了自动"与"自动没认出来"，而两种情况下程序的行为完全相同（不做机型特化），
    /// 界面上给出一个更吓人的词只会制造一个不存在的问题。
    /// </para>
    /// </remarks>
    public static string Describe(MachineModel model) => model switch
    {
        // 废弃值不在目录里：迁移前的读侧兜底显示（正常路径已折成 G-FLIP-AMD）。
        MachineModel.Hx370 => "HX370",
        _ => MachineCatalog.TryGetMachine(model, out var machine) ? machine.DisplayName : AutoDisplayName,
    };
}

/// <summary>
/// 检测串归一化（"从报告串认型号"的唯一判据，机型识别与 CPU 目录共用）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么从 <see cref="MachineModelResolver"/> 抽出来</b>：<see cref="MachineCatalog.DetectCpu"/>
/// 也要做同一件事，而 MachineModelResolver.Normalize 原来是 private——两边各写一份归一化，
/// 迟早分叉：<c>HX-370</c> 在一处认得出、在另一处认不出，于是设置页说 HX370、CPU 清单说未识别。
/// 同一份判据只允许一份实现。
/// </para>
/// <para>
/// <b>为什么是 internal</b>：它服务的两个调用方（resolver 与 catalog）都在本程序集内，
/// 没有理由把"怎么把报告串折成关键词串"暴露成公共契约——暴露了就会有人往里加业务分支。
/// </para>
/// </remarks>
internal static class DetectionText
{
    /// <summary>
    /// 归一化检测串：转小写并去掉空格、连字符、下划线、斜杠与括号。
    /// </summary>
    /// <param name="name">原始检测串。</param>
    /// <returns>只含字母数字的小写串；空串表示没有可用输入。</returns>
    /// <remarks>
    /// <b>为什么字母数字之外一律丢弃</b>：本方法只服务于关键词子串匹配，
    /// 保留标点没有任何收益，反而会让 <c>HX-370</c>、<c>HX 370</c>、<c>HX_370</c>
    /// 各写一条关键词。
    /// </remarks>
    public static string Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var buffer = new System.Text.StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buffer.Append(char.ToLowerInvariant(ch));
            }
        }

        return buffer.ToString();
    }
}

/// <summary>
/// 机型偏好的来源三态：区分"从未在软件内选过"与"明确选了自动"。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不用 bool</b>：<see cref="ExplicitAuto"/> 与 <see cref="Unset"/> 的行为不同
/// （是否让安装器写下的值生效）。压成一个 bool 之后两者再也分不开——那不是"少一个字段"，
/// 是"装完机型静默错配"（SDS v1.0 §2.1）。
/// </para>
/// <para>
/// <b>枚举取值显式写死</b>：它会被序列化进偏好文件（token <c>unset|auto|explicit</c>），
/// 顺序变化会让旧文件被读成另一个来源——与 <see cref="MachineModel"/> 同一条纪律。
/// </para>
/// </remarks>
public enum MachineModelSource
{
    /// <summary>用户从未在软件内选过 → 允许采用安装器写下的值。</summary>
    Unset = 0,

    /// <summary>用户在软件内明确选了「自动」→ 安装器的值必须让位。</summary>
    ExplicitAuto = 1,

    /// <summary>用户在软件内选了具体型号。</summary>
    Explicit = 2,
}

/// <summary>
/// <see cref="MachineModelSource"/> 与序列化 token（<c>unset|auto|explicit</c>）的双向映射。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么放在 Domain 而不是偏好存储里</b>：软件内偏好（JSON）与安装器审计（注册表/日志）
/// 都要写这三种 token，映射留在某一侧，另一侧就得抄一份——两个"唯一写法"必然分叉。
/// </para>
/// </remarks>
public static class MachineModelSourceTokens
{
    /// <summary>「从未选过」的 token。</summary>
    public const string Unset = "unset";

    /// <summary>「显式选了自动」的 token。</summary>
    public const string ExplicitAuto = "auto";

    /// <summary>「显式选了具体型号」的 token。</summary>
    public const string Explicit = "explicit";

    /// <summary>来源 → token。</summary>
    /// <param name="source">来源。</param>
    /// <returns>持久化用的字符串。</returns>
    public static string ToToken(MachineModelSource source) => source switch
    {
        MachineModelSource.ExplicitAuto => ExplicitAuto,
        MachineModelSource.Explicit => Explicit,
        _ => Unset,
    };

    /// <summary>token → 来源。</summary>
    /// <param name="token">持久化里读出的字符串（可为 <c>null</c>/空白）。</param>
    /// <returns>
    /// 认得出的三态之一；认不出（含 <c>null</c>/空白/手改的野值）回
    /// <see cref="MachineModelSource.Unset"/>——"读不懂"只能解释为"没选过"，
    /// 猜成另两态都会错误地让安装器值失效或凭空变成显式选择。
    /// </returns>
    public static MachineModelSource FromToken(string? token) => token switch
    {
        ExplicitAuto => MachineModelSource.ExplicitAuto,
        Explicit => MachineModelSource.Explicit,
        Unset => MachineModelSource.Unset,
        _ => MachineModelSource.Unset,
    };
}
