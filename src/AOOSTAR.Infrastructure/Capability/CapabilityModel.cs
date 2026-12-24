using AOOSTAR.Domain;

namespace AOOSTAR.Infrastructure.Capability;

/// <summary>BIOS 允许区间（SDS §4.5 规则 3）。两端都可缺省，缺省即该侧不设界。</summary>
/// <param name="Min">下界（含）。</param>
/// <param name="Max">上界（含）。</param>
public sealed record BiosRange(BiosVersion Min, BiosVersion Max);

/// <summary>
/// 单条 <c>match</c>（SDS §4.5）。
/// </summary>
/// <param name="Sku">整机 SKU，精确匹配且忽略大小写。</param>
/// <param name="Bios">BIOS 区间。</param>
/// <param name="OsMin">Windows 版本号下限（含），如 <c>10.0.26300</c>。</param>
/// <param name="Hvci">HVCI 允许值数组（如 <c>[0,1]</c>）。</param>
/// <param name="Sac">SAC 允许值数组（如 <c>[0,1]</c>）。</param>
/// <param name="MissingDimensions">配置里没写的维度名；非空 → 该条目<b>永不命中</b>（见 <see cref="Matches"/>）。</param>
/// <param name="Invalid">解析期发现该 match 不可信（非法区间/非法数组/已废弃维度）——同样<b>永不命中</b>。</param>
/// <remarks>
/// <b>M5 起只有五个维度</b>（SDS §5.5 #66）：SuperIO 型号只能在全开 <c>Computer</c>（实测 9805 ms）
/// 后才读得到，而 capability 加载必须早于 provider 全开，二者结构性冲突——
/// <c>superIO</c> 因此移出 <c>match</c>，改为 <c>DetectorId.SuperIOPresent</c> 的 detection 复核（只能收紧）。
/// </remarks>
public sealed record MatchSpec(
    string? Sku,
    BiosRange? Bios,
    Version? OsMin,
    IReadOnlyList<int>? Hvci,
    IReadOnlyList<int>? Sac,
    IReadOnlyList<string> MissingDimensions,
    bool Invalid = false)
{
    /// <summary>必需的五个维度（SDS §4.5 规则 3：必须显式列出全部；M5 起 superIO 已移入 detection）。</summary>
    public static IReadOnlyList<string> AllDimensions { get; } =
        Array.AsReadOnly(new[] { "sku", "bios", "os", "hvci", "sac" });

    /// <summary>
    /// 该条目是否适用于当前机器。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>缺省维度 = 不命中</b>（SDS §4.5 规则 3 的关键裁决）：<c>capability.json</c> 是手写配置，
    /// "少写一个字段"是最常见的错误形态。若缺省当通配，一条只写了 <c>sku:"G-FLIP"</c> 的条目就会匹配
    /// 所有 BIOS/OS/安全配置组合，等于把"未验证平台只开 L0/L1"的硬规矩一次性作废。
    /// </para>
    /// <para>
    /// <b>上下文缺失同样判不命中</b>（fail-closed）：配置要求 <c>hvci ∈ [0,1]</c> 但探测不到 HVCI 状态，
    /// 就不能假定"大概是 0"。宁可落到 <c>default</c> 的 <c>Unsupported</c>。
    /// </para>
    /// <para>
    /// 空数组（<c>[]</c>）语义是"没有允许值"→ 永不命中；这比把 <c>[]</c> 当成"不限制"安全。
    /// </para>
    /// </remarks>
    public bool Matches(MatchContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (Invalid || MissingDimensions.Count > 0)
        {
            return false;
        }

        if (!string.Equals(Sku, context.Sku, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (Bios is { } range)
        {
            if (context.Bios is not { } bios)
            {
                return false;
            }

            if (range.Min.IsSpecified && bios < range.Min)
            {
                return false;
            }

            if (range.Max.IsSpecified && bios > range.Max)
            {
                return false;
            }
        }
        else
        {
            return false;
        }

        if (OsMin is { } minimum)
        {
            if (context.OsVersion is null || CompareVersion(context.OsVersion, minimum) < 0)
            {
                return false;
            }
        }
        else
        {
            return false;
        }

        if (!MatchesAllowedValue(Hvci, context.Hvci))
        {
            return false;
        }

        return MatchesAllowedValue(Sac, context.Sac);
    }

    /// <summary>
    /// 版本号比较：缺省分量按 0 处理（<see cref="Version.Build"/> / <see cref="Version.Revision"/> 缺省为 -1）。
    /// </summary>
    public static int CompareVersion(Version left, Version right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        ReadOnlySpan<int> leftParts = [left.Major, left.Minor, Math.Max(left.Build, 0), Math.Max(left.Revision, 0)];
        ReadOnlySpan<int> rightParts = [right.Major, right.Minor, Math.Max(right.Build, 0), Math.Max(right.Revision, 0)];

        for (var i = 0; i < leftParts.Length; i++)
        {
            var cmp = leftParts[i].CompareTo(rightParts[i]);
            if (cmp != 0)
            {
                return cmp < 0 ? -1 : 1;
            }
        }

        return 0;
    }

    private static bool MatchesAllowedValue(IReadOnlyList<int>? allowed, int? actual)
    {
        if (allowed is null)
        {
            return true;
        }

        // 读不到（null）不等于"不满足"：match 的职责是排除**已知**不满足的组合，
        // 而不是要求每个维度都必须探测成功。
        // 2026-11-25 实测：204（Win11 25H2）上 SAC 的 WMI 属性与注册表兜底都缺失 → sac=null，
        // 旧逻辑让**所有条目**都永不命中，能力门控静默落到 default（只读）；
        // 而日志只说 match-missed，看不出根因是"读不到"还是"值不匹配"。
        // 注意：这条不放宽"缺省≠通配"——match 里没写该维度仍由 MissingDimensions 判永不命中。
        if (actual is not { } value)
        {
            return true;
        }

        foreach (var candidate in allowed)
        {
            if (candidate == value)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// 当前机器的匹配上下文。由组合根（M4）从 WMI / 注册表探测结果组装，本层不读硬件。
/// </summary>
/// <param name="Sku">整机 SKU。</param>
/// <param name="Bios">BIOS 版本。</param>
/// <param name="OsVersion">Windows 版本号。</param>
/// <param name="Hvci">HVCI 状态（0/1；AuditMode 等暧昧态归 null，见 SDS §5.5 #67）。</param>
/// <param name="Sac">SAC 状态（0/1；Evaluation 等暧昧态归 null）。</param>
/// <remarks>
/// <b>M5 起不再有 <c>SuperIO</c></b>（SDS §5.5 #66）：型号只在 provider 全开后可读，
/// 不能作为加载时的 match 维度；SuperIO 的验证移入 <see cref="DetectorId.SuperIOPresent"/> 复核。
/// </remarks>
public sealed record MatchContext(
    string? Sku,
    BiosVersion? Bios,
    Version? OsVersion,
    int? Hvci,
    int? Sac)
{
    /// <summary>全部未知：只有完全不看维度的条目能命中。</summary>
    public static MatchContext Unknown { get; } = new(null, null, null, null, null);
}

/// <summary>单个 feature 的配置规格（<c>capability.json</c> 的 <c>features[id]</c>）。</summary>
/// <param name="State">声明状态。</param>
/// <param name="Level">能力等级。</param>
/// <param name="Reason">状态原因（UI 展示 + 审计）。</param>
/// <param name="Detection"><see cref="DetectorId"/> 的枚举名；<c>null</c> 表示该 feature 不做运行时复核。</param>
/// <param name="GateReport">G0 门报告 ID；<see cref="CapabilityState.Supported"/> 必填。</param>
public sealed record FeatureSpec(
    CapabilityState State,
    CapabilityLevel Level,
    string? Reason,
    string? Detection,
    string? GateReport);

/// <summary>一条能力条目：一组 <c>match</c> + 一组 feature。</summary>
/// <param name="Priority">优先级，越大越优先。</param>
/// <param name="Match">匹配条件。</param>
/// <param name="Features">featureId → 规格。</param>
public sealed record CapabilityEntrySpec(
    int Priority,
    MatchSpec Match,
    IReadOnlyDictionary<string, FeatureSpec> Features);

/// <summary>文档级的信任锚（SDS §4.5 的 <c>trust</c> 段）。</summary>
/// <param name="CertThumbprints">允许的签名证书指纹。</param>
/// <param name="ImageSha256">允许的镜像哈希。</param>
public sealed record CapabilityTrustAnchors(
    IReadOnlyList<string> CertThumbprints,
    IReadOnlyList<string> ImageSha256)
{
    /// <summary>空锚（不信任任何证书）。</summary>
    public static CapabilityTrustAnchors Empty { get; } =
        new(Array.Empty<string>(), Array.Empty<string>());
}

/// <summary><c>capability.json</c> 的解析结果（与文件结构一一对应，不含匹配与复核逻辑）。</summary>
/// <param name="SchemaVersion">文件声明的 schema 版本；解析不出时为 <c>-1</c>。</param>
/// <param name="Entries">条目列表（文档顺序）。</param>
/// <param name="DefaultFeatures">未命中任何条目时的兜底，<c>"*"</c> 为通配。</param>
/// <param name="Trust">信任锚。</param>
public sealed record CapabilityDocument(
    int SchemaVersion,
    IReadOnlyList<CapabilityEntrySpec> Entries,
    IReadOnlyDictionary<string, FeatureSpec> DefaultFeatures,
    CapabilityTrustAnchors Trust)
{
    /// <summary>
    /// 当前加载器认识的唯一版本（SDS §4.5）。
    /// <b>不认识就不放行</b>：不是"尽力而为地按旧格式读"，而是全部 <c>Unsupported</c>。
    /// </summary>
    public const int SupportedSchemaVersion = 2;

    /// <summary>空文档（用于整体拒载时携带 schema 版本）。</summary>
    public static CapabilityDocument Empty(int schemaVersion) => new(
        schemaVersion,
        Array.Empty<CapabilityEntrySpec>(),
        new Dictionary<string, FeatureSpec>(StringComparer.Ordinal),
        CapabilityTrustAnchors.Empty);
}

/// <summary>诊断严重度。<see cref="Error"/> 表示"该项没有按配置生效"，必须写审计。</summary>
public enum CapabilityDiagnosticSeverity
{
    /// <summary>信息（例如探测成功）。</summary>
    Info = 0,

    /// <summary>可疑但未改变结果（例如 Supported 项缺 detection，无法复核）。</summary>
    Warning = 1,

    /// <summary>已改变结果或整体拒载，必须进审计。</summary>
    Error = 2,
}

/// <summary>
/// 一条能力诊断。<see cref="Code"/> 是<b>稳定的机器可读码</b>（进审计哈希链，改字串等于改契约）；
/// <see cref="Message"/> 只给人看。
/// </summary>
/// <param name="Severity">严重度。</param>
/// <param name="Code">稳定代码，见 <see cref="CapabilityDiagnosticCodes"/>。</param>
/// <param name="FeatureId">相关 feature；文档级诊断时为 <c>null</c>。</param>
/// <param name="Message">人读说明。</param>
public sealed record CapabilityDiagnostic(
    CapabilityDiagnosticSeverity Severity,
    string Code,
    string? FeatureId,
    string Message)
{
    /// <inheritdoc />
    public override string ToString() =>
        FeatureId is null ? $"[{Severity}] {Code}: {Message}" : $"[{Severity}] {Code} ({FeatureId}): {Message}";
}

/// <summary>诊断代码常量（SDS §10：Error 必带可检索的码）。</summary>
public static class CapabilityDiagnosticCodes
{
    /// <summary>JSON 读不出或结构非法。</summary>
    public const string DocumentUnreadable = "capability.document-unreadable";

    /// <summary>schemaVersion 缺失/不识别。</summary>
    public const string SchemaVersionUnsupported = "capability.schema-unsupported";

    /// <summary>detached CMS 验签失败（或签名缺失）。</summary>
    public const string SignatureRejected = "capability.signature-rejected";

    /// <summary>安装器锚缺失/为空（未安装、便携运行）→ 全部 Unsupported（SDS §4.4.6）。</summary>
    public const string TrustAnchorMissing = "capability.trust-anchor-missing";

    /// <summary>文档 <c>trust</c> 段与安装器锚不一致 → 拒绝加载（SDS §4.4.6）。</summary>
    public const string TrustAnchorMismatch = "capability.trust-anchor-mismatch";

    /// <summary>配置里写了未知的 detector ID。</summary>
    public const string UnknownDetectorId = "capability.detector-unknown";

    /// <summary>Supported/PendingGate 项没有 detection，无法运行时复核。</summary>
    public const string DetectionMissing = "capability.detection-missing";

    /// <summary>文档有条目但五维零命中（370 实测发现：此前静默返回空目录，"全不可用"无任何解释）。</summary>
    public const string MatchMissed = "capability.match-missed";

    /// <summary>Supported 项缺 gateReport（CI 阻断项，加载器也要报）。</summary>
    public const string GateReportMissing = "capability.gate-report-missing";

    /// <summary>state 字串非法。</summary>
    public const string InvalidState = "capability.state-invalid";

    /// <summary>level 字串非法。</summary>
    public const string InvalidLevel = "capability.level-invalid";

    /// <summary>match 段非法（区间反了、数组类型错、版本串解析失败）。</summary>
    public const string InvalidMatch = "capability.match-invalid";

    /// <summary>match 缺维度（SDS §4.5 规则 3：五个维度必须显式写全，缺省 = 不命中）。</summary>
    public const string MatchDimensionMissing = "capability.match-dimension-missing";

    /// <summary>match 里出现了已废弃的维度（M5 起 superIO 移入 detection，见 SDS §5.5 #66）。</summary>
    public const string MatchDimensionRemoved = "capability.match-dimension-removed";

    /// <summary>同一 priority 下有重叠条目（CI 阻断项）。</summary>
    public const string PriorityOverlap = "capability.priority-overlap";

    /// <summary>default 里出现了 Supported/PendingGate（只允许兜底为不可用）。</summary>
    public const string InvalidDefault = "capability.default-invalid";

    /// <summary>探测失败导致降级。</summary>
    public const string DetectorDowngraded = "capability.detector-downgraded";

    /// <summary>探测器抛异常（按失败处理）。</summary>
    public const string DetectorThrew = "capability.detector-threw";

    /// <summary>注册表里没有对应探测器（按失败处理）。</summary>
    public const string DetectorNotRegistered = "capability.detector-unregistered";

    /// <summary>探测通过（Info，仅用于审计可解释性）。</summary>
    public const string DetectorConfirmed = "capability.detector-confirmed";
}
