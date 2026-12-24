using System.Globalization;

namespace AOOSTAR.Setup;

/// <summary>本次安装相对于本机现状的语义。</summary>
internal enum UpgradeKind
{
    /// <summary>本机没有可用安装：全新安装。</summary>
    Fresh = 0,

    /// <summary>包版本高于已装版本：就地升级。</summary>
    Upgrade = 1,

    /// <summary>包版本等于已装版本：修复安装（重装文件，不改数据）。</summary>
    Repair = 2,

    /// <summary>包版本低于已装版本：拒绝（避免用旧结构覆盖新数据）。</summary>
    DowngradeBlocked = 3,

    /// <summary>
    /// 已装版本无法判定（注册表缺可比较的版本号 / 存量机 <c>0.0.0.&lt;stamp&gt;</c> 五段号 / 手工改坏）：
    /// 拒绝自动安装，除非用户显式带 <c>--force-version-unknown</c>。
    /// </summary>
    VersionUnknownInstalled = 4,

    /// <summary>包缺少可比较的数字版本：同样拒绝自动安装，除非显式强制。</summary>
    VersionUnknownPackage = 5,
}

/// <summary>本机已安装事实（来自卸载注册表项 + 安装根是否真的可用）。</summary>
/// <param name="DisplayName">注册表 DisplayName（形如 <c>AOOSTARController V0.05</c>），缺失为空串。</param>
/// <param name="DisplayVersion">注册表 DisplayVersion（形如 <c>0.0.5</c>），缺失为空串。</param>
/// <param name="Root">注册表 InstallLocation（已 TrimEnd），缺失为空串。</param>
/// <param name="RootUsable">安装根存在且含 <c>manifest.json</c>：只有它成立才算"真的装着"。</param>
/// <param name="VersionUnknown">
/// 注册表 DWORD <c>VersionUnknown</c>：安装时就知道版本不可判定（存量 5 段号包）。
/// 给默认值是为了不惊动既有的构造点——"没写这个值"与"写了 0"在语义上相同。
/// </param>
internal readonly record struct InstalledState(
    string DisplayName,
    string DisplayVersion,
    string Root,
    bool RootUsable,
    bool VersionUnknown = false)
{
    /// <summary>没有安装（注册表缺失或安装根已不可用）。</summary>
    public static InstalledState None => new(string.Empty, string.Empty, string.Empty, false);

    /// <summary>人读的版本号：优先 DisplayVersion，退回 DisplayName 去掉产品名前缀。</summary>
    public string VersionLabel
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(DisplayVersion))
            {
                return DisplayVersion.Trim();
            }

            string name = DisplayName.Trim();
            int space = name.LastIndexOf(' ');

            // 没有空格时返回整串而不是空串（2026-11-13 审核 P1-10 的边界）：
            // 有人把 DisplayName 写成裸 "V0.06" 时，旧实现返回空 → 版本不可解析 → fail-open，
            // 降级又被放过一次。返回整串至少让 NormalizeVersionText 有机会认出 Vx.yy。
            return space >= 0 && space + 1 < name.Length ? name[(space + 1)..] : name;
        }
    }

    /// <summary>
    /// 给用户看的版本号：优先用 DisplayName 里的展示号（<c>AOOSTARController V0.05</c> → <c>V0.05</c>）。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="VersionLabel"/> 分开是因为两者服务不同对象：注册表 <c>DisplayVersion</c> 是
    /// 数字版本（<c>0.0.5</c>），用来比较；而完成页写 "0.0.5 → V0.06" 会把两套记法混在一行里，
    /// 用户装的是 "V0.05"，看到的却是 "0.0.5"。取不到展示号时回退数字版本。
    /// </remarks>
    public string FriendlyVersion
    {
        get
        {
            string name = DisplayName.Trim();
            int space = name.LastIndexOf(' ');
            if (space >= 0 && space + 2 < name.Length)
            {
                string tail = name[(space + 1)..].Trim();
                if ((tail[0] is 'V' or 'v') && char.IsDigit(tail[1]))
                {
                    return tail;
                }
            }

            return VersionLabel;
        }
    }
}

/// <summary>版本判定结论。所有字段都是"给 UI 用的事实"，判定本身不读注册表、不碰文件。</summary>
/// <param name="Kind">语义。</param>
/// <param name="Installed">已装事实（Fresh 时字段为空）。</param>
/// <param name="PackageLabel">包的展示版本（<c>V0.06</c>），只用于文案。</param>
/// <param name="PackageVersion">包的数字版本（<c>0.0.6</c>），比较与日志用。</param>
/// <param name="Note">判定过程中的异常事实（版本号无法解析等），进日志与报告，不直接给用户看。</param>
internal readonly record struct UpgradeDecision(
    UpgradeKind Kind,
    InstalledState Installed,
    string PackageLabel,
    string PackageVersion,
    string? Note)
{
    /// <summary>本机是否已有安装（含修复 / 阻断两种）。</summary>
    public bool IsInstalled => Kind != UpgradeKind.Fresh;

    /// <summary>
    /// 是否允许继续安装（降级阻断 / 版本未知时 UI 必须禁用主按钮）。
    /// </summary>
    /// <remarks>
    /// 白名单而不是"不等于降级"：新增的 <see cref="UpgradeKind.VersionUnknownInstalled"/> 与
    /// <see cref="UpgradeKind.VersionUnknownPackage"/> 恰恰是<b>不允许</b>直接装的那两档——
    /// 黑名单写法会让它们静默获得安装权限（2026-11-13 复审 #6）。
    /// </remarks>
    public bool CanInstall => Kind is UpgradeKind.Fresh or UpgradeKind.Upgrade or UpgradeKind.Repair;

    /// <summary>已装版本的展示文本（Fresh 时为空串）。</summary>
    public string InstalledLabel => Installed.FriendlyVersion;
}

/// <summary>
/// 安装语义判定（纯函数）：只回答"这次是全新安装 / 升级 / 修复 / 降级阻断"。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么单独成文件</b>：判定是安装器里唯一"错了会删错东西"的决策点（降级覆盖会让新版本的数据
/// 结构被旧程序读坏；把修复误判成全新安装会丢掉"保留数据"的承诺）。把它做成不依赖注册表、
/// 不依赖文件系统的纯函数，才能用单元测试把判定矩阵钉死——Setup 本体仍不引入任何项目引用。
/// </para>
/// <para>
/// <b>版本号解析为什么会失败</b>：V0.04 及更早的包在缺少 <c>packageVersionNumeric</c> 时会把
/// <c>0.0.0.&lt;builtStamp&gt;</c> 写进 DisplayVersion（见 install_aoostar.ps1 的兜底），
/// 用户也可能手改注册表。这类"不可比较"的状态<b>默认不开闸</b>：判成
/// <see cref="UpgradeKind.VersionUnknownInstalled"/> / <see cref="UpgradeKind.VersionUnknownPackage"/> 并禁用主按钮，
/// 只有用户显式强制（<c>--force-version-unknown</c>）才按升级放行。旧实现按升级放行，
/// 理由同样是"保守"，但它把"我不知道"和"我知道它更新"混成了同一个结论。
/// </para>
/// <para>
/// <b>为什么不用字符串比较</b>：<c>"0.0.10" &lt; "0.0.9"</c> 在字典序下成立，在版本语义下不成立。
/// 统一走 <see cref="Version.TryParse"/>；解析不出来才退回"无法判定"分支。
/// </para>
/// </remarks>
internal static class UpgradePlan
{
    /// <summary>根据已装事实与包版本给出结论。</summary>
    /// <param name="installed">已装事实；<c>null</c> 表示注册表没有该产品。</param>
    /// <param name="packageLabel">包展示版本（<c>V0.06</c>）；为空时用数字版本代替。</param>
    /// <param name="packageNumeric">包数字版本（<c>0.0.6</c>）。</param>
    /// <param name="packageVersionUnknown">包自报"没有可比较的数字版本"（manifest 的 <c>versionUnknown</c>）。</param>
    /// <param name="force">用户显式强制（<c>--force-version-unknown</c>）：两档未知态都降级成 <see cref="UpgradeKind.Upgrade"/>。</param>
    /// <remarks>
    /// <b>决策顺序即风险顺序</b>（SDS §3.2）：先确认"真的装着"，再确认"两边的版本都能比较"，
    /// 最后才比大小。顺序错了会出现"包版本不可解析 → 按升级放行 → 覆盖了更高的已装版本"，
    /// 也就是本闸要防的那种事故。
    /// </remarks>
    public static UpgradeDecision Decide(
        InstalledState? installed,
        string? packageLabel,
        string? packageNumeric,
        bool packageVersionUnknown,
        bool force)
    {
        string label = string.IsNullOrWhiteSpace(packageLabel) ? packageNumeric ?? string.Empty : packageLabel.Trim();
        string numeric = (packageNumeric ?? string.Empty).Trim();

        if (installed is not { RootUsable: true } state)
        {
            // 注册表在、目录没了（用户手删/盘符掉了）也走全新安装：
            // 覆盖一个不存在的目录没有"升级"可谈，残留键会在安装末尾被新值覆盖。
            return new UpgradeDecision(UpgradeKind.Fresh, InstalledState.None, label, numeric, null);
        }

        if (state.VersionUnknown)
        {
            return new UpgradeDecision(
                force ? UpgradeKind.Upgrade : UpgradeKind.VersionUnknownInstalled,
                state, label, numeric,
                force ? "forced-version-unknown" : "installed-version-unknown");
        }

        if (!TryParseComparable(state.VersionLabel, out Version current))
        {
            return new UpgradeDecision(
                force ? UpgradeKind.Upgrade : UpgradeKind.VersionUnknownInstalled,
                state, label, numeric,
                force
                    ? "forced-version-unknown"
                    : "installed-version-unparsable=" + state.VersionLabel);
        }

        if (packageVersionUnknown)
        {
            return new UpgradeDecision(
                force ? UpgradeKind.Upgrade : UpgradeKind.VersionUnknownPackage,
                state, label, numeric,
                force ? "forced-version-unknown" : "package-version-unknown");
        }

        if (!TryParseComparable(numeric, out Version package))
        {
            return new UpgradeDecision(
                force ? UpgradeKind.Upgrade : UpgradeKind.VersionUnknownPackage,
                state, label, numeric,
                force ? "forced-version-unknown" : "package-version-unparsable=" + numeric);
        }

        int cmp = package.CompareTo(current);
        if (cmp > 0)
        {
            return new UpgradeDecision(UpgradeKind.Upgrade, state, label, numeric, null);
        }

        if (cmp == 0)
        {
            return new UpgradeDecision(UpgradeKind.Repair, state, label, numeric, null);
        }

        return new UpgradeDecision(
            UpgradeKind.DowngradeBlocked, state, label, numeric,
            "downgrade-blocked installed=" + state.VersionLabel + " package=" + numeric);
    }

    /// <summary>
    /// 把展示记法换算成可比较的数字记法：<c>V0.05</c> → <c>0.0.5</c>（补零见 <see cref="TryParseComparable"/>）。
    /// </summary>
    /// <param name="raw">注册表里的版本文本（可能是 <c>0.0.5</c>、<c>V0.05</c>、<c>v0.6</c>）。</param>
    /// <remarks>
    /// <para>
    /// <b>为什么不能只剥前导 V</b>（2026-11-13 审核复核指出的算例错误）：<c>"V0.05"</c> 剥掉 V 是
    /// <c>"0.05"</c>，<see cref="Version.TryParse(string, out Version)"/> 会解析成 <b>0.5.0.0</b>，
    /// 而产品的 α 记法里 <c>V0.05 ⇔ 0.0.5</c>（见 <c>Directory.Build.props</c> 的两行单一来源）。
    /// 0.5.0.0 与 0.0.6 相比永远更大，降级就会被判成升级——这正是"降级拦截永不触发"的另一种形态。
    /// </para>
    /// <para>
    /// 只在比较处换算，<see cref="InstalledState.VersionLabel"/> 与完成页仍显示用户装的那个记法。
    /// </para>
    /// </remarks>
    internal static string NormalizeVersionText(string? raw)
    {
        string text = (raw ?? string.Empty).Trim();
        if (text.Length < 2 || (text[0] != 'V' && text[0] != 'v'))
        {
            return text;
        }

        string body = text[1..].Trim();
        string[] parts = body.Split('.');
        if (parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int major)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int minor))
        {
            return "0." + major.ToString(CultureInfo.InvariantCulture) + "." + minor.ToString(CultureInfo.InvariantCulture);
        }

        return body;
    }

    /// <summary>
    /// 解析成可比较的版本，缺段补零：<c>0.4.6</c> 与 <c>0.4.6.0</c> 视为同一个版本。
    /// </summary>
    /// <param name="raw">注册表或 manifest 里的版本文本。</param>
    /// <param name="version">补齐到四段的版本；返回 <c>false</c> 时是 <c>0.0.0.0</c>（调用方只看返回值）。</param>
    /// <remarks>
    /// <b>为什么必须补零</b>（2026-11-13 B6 真机）：<see cref="Version"/> 把"未写的段"记成 <c>-1</c>，
    /// 而 <c>-1 &lt; 0</c>。于是三段 <c>0.4.6</c> 与四段 <c>0.4.6.0</c> 比较得到 <c>-1</c>——
    /// 同一个版本的两种合法写法被判成"包更新"（反向则误判降级阻断）。370 上同版本升级就打了
    /// <c>mode=upgrade</c>。三段/四段只是记法差异（manifest 写 3 段、程序集版本常写 4 段），
    /// 比较前必须归一，否则"相同版本 → 修复安装"这条分支永远进不去。
    /// </remarks>
    private static bool TryParseComparable(string? raw, out Version version)
    {
        // 解析失败时给个占位值：返回值才是"能不能用"的判据，调用方不读这个 out。
        version = new Version(0, 0, 0, 0);
        if (!Version.TryParse(NormalizeVersionText(raw), out Version? parsed))
        {
            return false;
        }

        // Build/Revision 的 -1 表示"这一段没写"，语义是 0，不是"比 0 小"。
        version = new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0), Math.Max(parsed.Revision, 0));
        return true;
    }

    /// <summary>窗口大标题。</summary>
    /// <remarks>
    /// <para>
    /// 六个成员都<b>不用</b> <c>_ =&gt;</c> 兜底：新增 Kind 时兜底会把"说不清的安装语义"
    /// 静默画成默认文案，而这里恰恰是用户唯一能看出"为什么不让装"的地方。
    /// 删掉兜底后漏一个 Kind 就是编译错误（CS8509），强制补齐文案。
    /// </para>
    /// <para>
    /// 文案改从 <see cref="InstallerText"/> 取（M11-G G1a 第 5 批）：<b>判定逻辑一个字节都没动</b>，
    /// 换的只是每个臂的右值。键名 = <c>setup.upgrade.&lt;成员&gt;.&lt;kind&gt;</c>，
    /// 与源码坐标一一对应——同文的两个臂（如 <c>fresh</c> 与 <c>downgrade-blocked</c> 都写"安装"）
    /// 仍是两个键：键是坐标不是文案，共用键会让"某一档想换说法"变成动一处影响四档。
    /// </para>
    /// </remarks>
    public static string WindowTitle(UpgradeDecision decision) =>
        decision.Kind switch
        {
            UpgradeKind.Fresh => InstallerText.T("setup.upgrade.window-title.fresh"),
            UpgradeKind.Upgrade => InstallerText.T("setup.upgrade.window-title.upgrade"),
            UpgradeKind.Repair => InstallerText.T("setup.upgrade.window-title.repair"),
            UpgradeKind.DowngradeBlocked => InstallerText.T("setup.upgrade.window-title.downgrade-blocked"),
            UpgradeKind.VersionUnknownInstalled => InstallerText.T("setup.upgrade.window-title.version-unknown-installed"),
            UpgradeKind.VersionUnknownPackage => InstallerText.T("setup.upgrade.window-title.version-unknown-package"),
            _ => throw UnknownKind(decision.Kind),
        };

    /// <summary>主按钮文案。</summary>
    public static string PrimaryButton(UpgradeDecision decision) =>
        decision.Kind switch
        {
            UpgradeKind.Fresh => InstallerText.T("setup.upgrade.button.fresh"),
            UpgradeKind.Upgrade => InstallerText.T("setup.upgrade.button.upgrade"),
            UpgradeKind.Repair => InstallerText.T("setup.upgrade.button.repair"),
            UpgradeKind.DowngradeBlocked => InstallerText.T("setup.upgrade.button.downgrade-blocked"),
            // 这两档 CanInstall=false，按钮是禁用的：文案必须是"不能做什么"的事实，
            // 不能写"仍然安装"——那会让用户以为点得动，点下去毫无反应（B1 审核阻断 4）。
            UpgradeKind.VersionUnknownInstalled => InstallerText.T("setup.upgrade.button.version-unknown-installed"),
            UpgradeKind.VersionUnknownPackage => InstallerText.T("setup.upgrade.button.version-unknown-package"),
            _ => throw UnknownKind(decision.Kind),
        };

    /// <summary>位置页提示行（一至两行，沿用既有 2 行槽位）。</summary>
    /// <remarks>
    /// 两种"拼接"在这里必须分开处理（风险 R2）：
    /// <list type="bullet">
    /// <item><c>upgrade</c>/<c>repair</c>/<c>downgrade-blocked</c> 的片段<b>中间夹着版本变量</b>，
    /// 拆开翻译必然语序错 → 各自合成<b>一个整句模板</b>，版本号只做 <c>{installed}</c>/<c>{package}</c> 参数；</item>
    /// <item>两档 <c>version-unknown-*</c> 是<b>两段相邻的整句</b>（源码里本来就是两个连续字面量、
    /// 中间没有变量）→ 每段一个键、由这里用 <c>+</c> 接起来：既有语义（两行槽位）不变，
    /// 也不把一段完整的话硬拆成两条译文让译者猜衔接。</item>
    /// </list>
    /// Fresh 档仍原样返回入参 <paramref name="defaultHint"/>（<c>setup.guide.install.hint</c>，
    /// 第 2 批已键化）：那一档没有第二条文案。
    /// </remarks>
    public static string Hint(UpgradeDecision decision, string defaultHint) =>
        decision.Kind switch
        {
            UpgradeKind.Fresh => defaultHint,
            UpgradeKind.Upgrade =>
                InstallerText.T(
                    "setup.upgrade.hint.upgrade",
                    ("installed", decision.InstalledLabel),
                    ("package", decision.PackageLabel)),
            UpgradeKind.Repair =>
                InstallerText.T("setup.upgrade.hint.repair", ("package", decision.PackageLabel)),
            UpgradeKind.DowngradeBlocked =>
                InstallerText.T("setup.upgrade.hint.downgrade-blocked", ("installed", decision.InstalledLabel)),
            UpgradeKind.VersionUnknownInstalled =>
                InstallerText.T("setup.upgrade.hint.version-unknown-installed")
                + InstallerText.T("setup.upgrade.hint.version-unknown-installed.cont"),
            UpgradeKind.VersionUnknownPackage =>
                InstallerText.T("setup.upgrade.hint.version-unknown-package")
                + InstallerText.T("setup.upgrade.hint.version-unknown-package.cont"),
            _ => throw UnknownKind(decision.Kind),
        };

    /// <summary>完成页标题。</summary>
    /// <remarks>
    /// 四档落在"安装完成"（阻断/未知态在生产路径上装不成，只有 <c>--force</c> 才会走到这里）：
    /// 仍按 Kind 各给一个键，理由同 <see cref="WindowTitle"/>——键是坐标，同文不等于同义。
    /// </remarks>
    public static string CompletionTitle(UpgradeDecision decision) =>
        decision.Kind switch
        {
            UpgradeKind.Fresh => InstallerText.T("setup.upgrade.completion-title.fresh"),
            UpgradeKind.Upgrade => InstallerText.T("setup.upgrade.completion-title.upgrade"),
            UpgradeKind.Repair => InstallerText.T("setup.upgrade.completion-title.repair"),
            UpgradeKind.DowngradeBlocked => InstallerText.T("setup.upgrade.completion-title.downgrade-blocked"),
            UpgradeKind.VersionUnknownInstalled => InstallerText.T("setup.upgrade.completion-title.version-unknown-installed"),
            UpgradeKind.VersionUnknownPackage => InstallerText.T("setup.upgrade.completion-title.version-unknown-package"),
            _ => throw UnknownKind(decision.Kind),
        };

    /// <summary>完成页首行（版本变化或结果说明）。</summary>
    /// <remarks>
    /// 只有 Repair 那一臂带汉字（"（文件已重装，数据未改动）"），所以只有它需要键；
    /// 其余臂返回的纯版本号/箭头是数据，把"只有一个占位符的模板"塞进表里等于给译者一条空活。
    /// </remarks>
    public static string CompletionLead(UpgradeDecision decision) =>
        decision.Kind switch
        {
            UpgradeKind.Fresh => decision.PackageLabel,
            UpgradeKind.Upgrade => decision.InstalledLabel + " → " + decision.PackageLabel,
            UpgradeKind.Repair =>
                InstallerText.T("setup.upgrade.completion-lead.repair", ("package", decision.PackageLabel)),
            UpgradeKind.DowngradeBlocked => decision.PackageLabel,
            UpgradeKind.VersionUnknownInstalled => decision.PackageLabel,
            UpgradeKind.VersionUnknownPackage => decision.PackageLabel,
            _ => throw UnknownKind(decision.Kind),
        };

    /// <summary>完成页第二行（数据与启动说明）。</summary>
    public static string CompletionNote(UpgradeDecision decision) =>
        decision.Kind switch
        {
            UpgradeKind.Fresh => InstallerText.T("setup.upgrade.completion-note.fresh"),
            // 升级与修复共用这一句（"数据保留"对两者都成立），键名照臂的写法取 upgrade-repair。
            UpgradeKind.Upgrade or UpgradeKind.Repair => InstallerText.T("setup.upgrade.completion-note.upgrade-repair"),
            UpgradeKind.DowngradeBlocked => InstallerText.T("setup.upgrade.completion-note.downgrade-blocked"),
            UpgradeKind.VersionUnknownInstalled => InstallerText.T("setup.upgrade.completion-note.version-unknown-installed"),
            UpgradeKind.VersionUnknownPackage => InstallerText.T("setup.upgrade.completion-note.version-unknown-package"),
            _ => throw UnknownKind(decision.Kind),
        };

    /// <summary>
    /// 未命名枚举值的统一出口（不可达）。
    /// </summary>
    /// <remarks>
    /// <b>为什么留一个 <c>_</c> 臂</b>：枚举可以强制转换到未命名值，编译器对 switch 表达式
    /// 永远要求"含未命名值在内"的穷尽性（CS8524），删掉兜底臂会直接变成编译错误。
    /// 但这里<b>不是</b>静默兜底：它抛异常，而"新增 Kind 忘了写文案"由
    /// <c>UpgradePlanTests</c> 的穷举用例兜住（逐值调用六个成员，缺文案即抛即红）。
    /// </remarks>
    private static ArgumentOutOfRangeException UnknownKind(UpgradeKind kind) =>
        // 开发者异常：只进调试器/崩溃转储，永不上屏——按 SDS §2.2 第 4 条（排障信息不进表）
        // 豁免翻译。标记必须与字面量**同一行**：扫描器只认字面量起始行的 i18n:ignore。
        new(nameof(kind), kind, "未知的升级语义：没有对应的文案。"); // i18n:ignore 开发者异常（不上屏）
}
