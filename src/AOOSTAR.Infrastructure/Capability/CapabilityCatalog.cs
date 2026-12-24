using System.Collections.ObjectModel;
using System.Security.Cryptography;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Security;

namespace AOOSTAR.Infrastructure.Capability;

/// <summary>加载结果：目录 + 全部诊断（诊断必须进审计，SDS §4.5 规则 2/0/4）。</summary>
/// <param name="Catalog">可直接使用的目录（加载失败时是一个"全部 Unsupported"的目录）。</param>
/// <param name="Diagnostics">解析、验签、匹配、校验产生的全部诊断。</param>
public sealed record CapabilityLoadResult(CapabilityCatalog Catalog, IReadOnlyList<CapabilityDiagnostic> Diagnostics);

/// <summary>
/// 能力目录（SDS §4.5）：加载 <c>capability.json</c>、按优先级取值、运行时复核。
/// </summary>
/// <remarks>
/// <para>
/// <b>失败方向恒定</b>：验签失败、schema 不识别、JSON 不合法、探测失败——全部收敛成
/// <c>Unsupported</c>（或 <c>UnavailableStale</c>）+ 诊断，<b>不抛异常、不放行</b>。
/// 加载器唯一的异常出口是参数为空（编程错误）。
/// </para>
/// <para>
/// <b>取值不做字段级合并</b>（规则 1）：同一 <c>featureId</c> 在多个命中条目里出现时，
/// 整条 feature（state/level/reason/detection/gateReport）取自 <c>priority</c> 最大的条目；
/// 同 priority 时取文档顺序靠前者（确定性）。绝不出现"state 来自 A、level 来自 B"的幽灵组合。
/// </para>
/// <para>
/// <b>线程模型</b>：加载后不可变；<see cref="Query"/> 只读已发布的字典快照，可并发；
/// <see cref="Revalidate"/> 重建整份快照后原子替换（<see cref="Volatile.Write{T}(ref T, T)"/>），
/// 读者要么看到旧快照、要么看到新快照，不会看到半成品。
/// </para>
/// <para>
/// <b>只能收紧</b>（规则 4）：<see cref="Revalidate"/> 只遍历 <c>Supported</c>/<c>PendingGate</c>，
/// 且只会把它们改成更低的状态。探测成功不构成提级依据——<c>Unsupported → Supported</c>
/// 只能由新版本配置给出。
/// </para>
/// </remarks>
public sealed class CapabilityCatalog
{
    private const string WildcardFeatureId = "*";

    private readonly object _revalidateSync = new();
    private readonly Dictionary<string, FeatureSpec> _defaults;
    private readonly CapabilityEntry? _uniform;
    private Dictionary<string, ResolvedFeature> _features;

    private CapabilityCatalog(
        int schemaVersion,
        CapabilityTrustAnchors trust,
        Dictionary<string, FeatureSpec> defaults,
        Dictionary<string, ResolvedFeature> features,
        CapabilityEntry? uniform)
    {
        SchemaVersion = schemaVersion;
        Trust = trust;
        _defaults = defaults;
        _features = features;
        _uniform = uniform;
    }

    /// <summary>加载时看到的 schema 版本（不识别时为原值或 -1）。</summary>
    public int SchemaVersion { get; }

    /// <summary>文档里的信任锚（M4 组装 <c>TrustPolicy</c> 时用）。</summary>
    public CapabilityTrustAnchors Trust { get; }

    /// <summary>当前已解析的 feature 快照（按 featureId 序数排序，便于 UI 与审计稳定输出）。</summary>
    public IReadOnlyList<CapabilityEntry> Entries
    {
        get
        {
            var snapshot = Volatile.Read(ref _features);

            var entries = new List<CapabilityEntry>(snapshot.Count);
            foreach (var resolved in snapshot.Values)
            {
                entries.Add(resolved.Entry);
            }

            entries.Sort(static (left, right) => string.CompareOrdinal(left.FeatureId, right.FeatureId));
            return new ReadOnlyCollection<CapabilityEntry>(entries);
        }
    }

    /// <summary>
    /// 构造一个"全部不可用"的目录。用于验签失败 / schema 不识别 / 文件读不出。
    /// </summary>
    public static CapabilityCatalog AllUnsupported(string reason) => new(
        schemaVersion: -1,
        CapabilityTrustAnchors.Empty,
        new Dictionary<string, FeatureSpec>(StringComparer.Ordinal),
        new Dictionary<string, ResolvedFeature>(StringComparer.Ordinal),
        new CapabilityEntry(
            FeatureId: string.Empty,
            State: CapabilityState.Unsupported,
            Level: CapabilityLevel.L0,
            Reason: reason,
            Detection: string.Empty,
            GateReportId: string.Empty));

    /// <summary>
    /// 从磁盘加载：读安装器锚 → 验签 → 解析 → 交叉校验锚 → 匹配。
    /// 任何一步失败都返回"全部 Unsupported"+ 诊断。
    /// </summary>
    /// <param name="capabilityJsonPath"><c>capability.json</c> 路径。</param>
    /// <param name="context">当前机器的匹配上下文。</param>
    /// <param name="trustAnchors">安装器写入的信任锚（生产 = <see cref="RegistryTrustAnchorSource"/>）。</param>
    /// <param name="verifierFactory">
    /// 验签器工厂；<c>null</c> → 由锚构造 <see cref="CmsSignatureVerifier"/>（生产路径）。
    /// <b>仅测试注入</b>：它决定"谁来验签"，但不影响锚的读取与交叉校验。
    /// </param>
    /// <param name="signaturePath">detached 签名路径；<c>null</c> → <c>{capabilityJsonPath}.p7s</c>。</param>
    public static CapabilityLoadResult Load(
        string capabilityJsonPath,
        MatchContext context,
        ITrustAnchorSource trustAnchors,
        Func<IReadOnlySet<string>, ISignatureVerifier>? verifierFactory = null,
        string? signaturePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capabilityJsonPath);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(trustAnchors);

        var diagnostics = new List<CapabilityDiagnostic>();

        var anchors = ReadAnchors(trustAnchors);

        if (!anchors.HasAnchors)
        {
            // 没有安装器锚 = 没有信任根。不得退化成"空白名单 → 接受任意签名"（SDS §4.4.6）。
            diagnostics.Add(new CapabilityDiagnostic(
                CapabilityDiagnosticSeverity.Error,
                CapabilityDiagnosticCodes.TrustAnchorMissing,
                null,
                $"未安装：信任锚缺失，全部能力按 Unsupported 处理（{anchors.Detail ?? "原因未知"}）。"));

            return new CapabilityLoadResult(
                AllUnsupported("未安装：信任锚缺失（%ProgramFiles% 下没有可信配置来源）"),
                diagnostics);
        }

        var verifier = (verifierFactory ?? DefaultVerifierFactory)(anchors.CertThumbprints);

        SignatureVerificationResult signature;
        try
        {
            signature = verifier.Verify(capabilityJsonPath, signaturePath);
        }
        catch (Exception ex)
        {
            // 验签器内部异常（证书链、IO）同样按"不可信"处理，绝不向上抛。
            signature = SignatureVerificationResult.Rejected($"验签抛出异常：{ex.GetType().Name}: {ex.Message}");
        }

        if (!signature.IsTrusted)
        {
            diagnostics.Add(new CapabilityDiagnostic(
                CapabilityDiagnosticSeverity.Error,
                CapabilityDiagnosticCodes.SignatureRejected,
                null,
                $"capability.json 验签失败，全部能力按 Unsupported 处理：{signature.Detail}"));

            return new CapabilityLoadResult(
                AllUnsupported($"配置验签失败：{signature.Detail}"),
                diagnostics);
        }

        byte[] raw;
        try
        {
            raw = File.ReadAllBytes(capabilityJsonPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(new CapabilityDiagnostic(
                CapabilityDiagnosticSeverity.Error,
                CapabilityDiagnosticCodes.DocumentUnreadable,
                null,
                $"capability.json 读取失败：{ex.Message}"));

            return new CapabilityLoadResult(AllUnsupported("配置不可读"), diagnostics);
        }

        // 验签的是验签器读到的字节，这里重读了一份：用<b>原始字节</b>的哈希把两者钉在一起，
        // 消除"验完签、解析前被换文件"的窗口。
        // 注意必须按字节算：按"解码再编码"算，带 BOM 的文件会因为 BOM 被解码器吃掉而误报不符。
        if (signature.ContentSha256 is { } expectedHash)
        {
            var actualHash = Convert.ToHexStringLower(SHA256.HashData(raw));
            if (!string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add(new CapabilityDiagnostic(
                    CapabilityDiagnosticSeverity.Error,
                    CapabilityDiagnosticCodes.SignatureRejected,
                    null,
                    "capability.json 的内容在验签与解析之间发生了变化（内容哈希不符）。"));

                return new CapabilityLoadResult(AllUnsupported("配置在验签后发生变化"), diagnostics);
            }
        }

        var json = DecodeUtf8WithoutBom(raw);
        var document = CapabilityJsonReader.Read(json, diagnostics);

        if (document.SchemaVersion != CapabilityDocument.SupportedSchemaVersion)
        {
            // 诊断已在 Reader 里发出（schemaVersion 不识别）。
            return new CapabilityLoadResult(
                AllUnsupported($"schemaVersion={document.SchemaVersion} 不受支持"),
                diagnostics);
        }

        // 交叉校验（SDS §4.4.6）：配置自带的 trust 段不能自证，必须与安装器锚<b>集合相等</b>。
        // 否则攻击者只要同时替换 capability.json 与它里面的 trust 段，就能用自己的证书"合法"签名。
        if (!TrustAnchorSet.AreEquivalent(document.Trust.CertThumbprints, anchors.CertThumbprints))
        {
            diagnostics.Add(new CapabilityDiagnostic(
                CapabilityDiagnosticSeverity.Error,
                CapabilityDiagnosticCodes.TrustAnchorMismatch,
                null,
                $"capability.json 的 trust.certThumbprints（{DescribeThumbprints(document.Trust.CertThumbprints)}）" +
                $"与安装器锚（{DescribeThumbprints(anchors.CertThumbprints)}）不一致，拒绝加载。"));

            return new CapabilityLoadResult(
                AllUnsupported("配置的信任锚与安装器锚不一致"),
                diagnostics);
        }

        return new CapabilityLoadResult(Build(document, context, diagnostics), diagnostics);
    }

    /// <summary>
    /// 生产默认验签器：白名单<b>只能</b>来自安装器锚。
    /// </summary>
    private static ISignatureVerifier DefaultVerifierFactory(IReadOnlySet<string> anchors) =>
        CmsSignatureVerifier.FromTrustAnchors(anchors);

    private static TrustAnchorSnapshot ReadAnchors(ITrustAnchorSource source)
    {
        try
        {
            return source.Load();
        }
        catch (Exception ex)
        {
            // 锚读取器抛异常 = 不知道信任谁 = 缺失（不是"没限制"）。
            return TrustAnchorSnapshot.Missing($"信任锚读取失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>诊断里的指纹列表（只报前几个字符，避免把整串指纹写进日志）。</summary>
    private static string DescribeThumbprints(IReadOnlyCollection<string> thumbprints)
    {
        if (thumbprints.Count == 0)
        {
            return "空";
        }

        var described = thumbprints
            .Select(static thumbprint => thumbprint.Length <= 8 ? thumbprint : thumbprint[..8] + "…")
            .OrderBy(static thumbprint => thumbprint, StringComparer.Ordinal);

        return string.Join(",", described);
    }

    /// <summary>
    /// 解码 UTF-8 并去掉 BOM：<c>JsonDocument.Parse(string)</c> 不接受以 U+FEFF 开头的文本，
    /// 而 <c>signtool</c> 签的是原始字节（可能带 BOM）。
    /// </summary>
    private static string DecodeUtf8WithoutBom(byte[] raw)
    {
        ReadOnlySpan<byte> span = raw;

        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            span = span[3..];
        }

        return System.Text.Encoding.UTF8.GetString(span);
    }

    /// <summary>
    /// 查询单个 feature。未命中任何条目 → <c>default.features[featureId]</c> → <c>default.features["*"]</c>
    /// → 内建 <c>Unsupported</c>。并发安全。
    /// </summary>
    public CapabilityEntry Query(string featureId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(featureId);

        if (_uniform is { } uniform)
        {
            return uniform with { FeatureId = featureId };
        }

        var snapshot = Volatile.Read(ref _features);
        if (snapshot.TryGetValue(featureId, out var resolved))
        {
            return resolved.Entry;
        }

        if (_defaults.TryGetValue(featureId, out var spec)
            || _defaults.TryGetValue(WildcardFeatureId, out spec))
        {
            return ToEntry(featureId, spec);
        }

        return new CapabilityEntry(
            featureId,
            CapabilityState.Unsupported,
            CapabilityLevel.L0,
            "未匹配任何 capability 条目，且配置没有 default",
            string.Empty,
            string.Empty);
    }

    /// <summary>便捷查询：只要状态。</summary>
    public CapabilityState GetState(string featureId) => Query(featureId).State;

    /// <summary>
    /// 运行时复核（SDS §4.5 规则 4）：对每个 <c>Supported</c>/<c>PendingGate</c> 项执行其 detection。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>降级规则</b>：探测失败 → 曾有值（<c>Supported</c>）变 <see cref="CapabilityState.UnavailableStale"/>，
    /// 从未证过（<c>PendingGate</c>）变 <see cref="CapabilityState.Unsupported"/>。
    /// </para>
    /// <para>
    /// <b>只收紧</b>：探测成功只是"不降级"，<b>永不提级</b>；<c>Unsupported</c> 项根本不进入本方法。
    /// </para>
    /// <para>
    /// <b>注册表缺探测器按失败处理</b>：拿不到探测器 = 无法证明可用。这一条会让"忘记接线"表现为能力缺失
    /// 而不是能力全开——方向正确。加载期没有 detection 的项不做复核（加载期已发 Warning）。
    /// </para>
    /// <para>幂等：已经降级过的项不在 <c>Supported</c>/<c>PendingGate</c> 集合里，重复调用不会再变。</para>
    /// </remarks>
    /// <param name="registry">探测器注册表（生产 = 组合根，测试 = 假实现）。</param>
    /// <returns>本次复核产生的诊断（失败项、未注册项、异常项各一条）。</returns>
    public IReadOnlyList<CapabilityDiagnostic> Revalidate(IDetectorRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        // 复核是"读快照 → 重建 → 换快照"的复合操作，必须串行：否则两个并发复核会互相覆盖
        // （后写者把先写者的降级结果丢了 = 悄悄放宽）。Query 不受这把锁影响。
        lock (_revalidateSync)
        {
            return RevalidateLocked(registry);
        }
    }

    private IReadOnlyList<CapabilityDiagnostic> RevalidateLocked(IDetectorRegistry registry)
    {
        var current = Volatile.Read(ref _features);
        if (current.Count == 0)
        {
            return Array.Empty<CapabilityDiagnostic>();
        }

        var diagnostics = new List<CapabilityDiagnostic>();
        Dictionary<string, ResolvedFeature>? next = null;

        foreach (var (featureId, resolved) in current)
        {
            var state = resolved.Entry.State;
            if (state is not (CapabilityState.Supported or CapabilityState.PendingGate))
            {
                continue;
            }

            if (resolved.Detector is not { } detectorId)
            {
                continue;
            }

            var (available, detail) = Probe(registry, detectorId, featureId, diagnostics);

            if (available)
            {
                diagnostics.Add(new CapabilityDiagnostic(
                    CapabilityDiagnosticSeverity.Info,
                    CapabilityDiagnosticCodes.DetectorConfirmed,
                    featureId,
                    $"{detectorId} 复核通过：{detail}"));

                continue;
            }

            var downgraded = state == CapabilityState.Supported
                ? CapabilityState.UnavailableStale
                : CapabilityState.Unsupported;

            next ??= new Dictionary<string, ResolvedFeature>(current, StringComparer.Ordinal);
            next[featureId] = resolved with
            {
                Entry = resolved.Entry with
                {
                    State = downgraded,
                    Reason = $"运行时复核失败（{detectorId}）：{detail}",
                },
            };

            diagnostics.Add(new CapabilityDiagnostic(
                CapabilityDiagnosticSeverity.Error,
                CapabilityDiagnosticCodes.DetectorDowngraded,
                featureId,
                $"{detectorId} 探测失败，{state} → {downgraded}：{detail}"));
        }

        if (next is not null)
        {
            Volatile.Write(ref _features, next);
        }

        return diagnostics;
    }

    private static (bool Available, string Detail) Probe(
        IDetectorRegistry registry,
        DetectorId detectorId,
        string featureId,
        ICollection<CapabilityDiagnostic> diagnostics)
    {
        if (!registry.TryGet(detectorId, out var detector))
        {
            const string detail = "注册表中没有该探测器，无法证明可用";
            diagnostics.Add(new CapabilityDiagnostic(
                CapabilityDiagnosticSeverity.Error,
                CapabilityDiagnosticCodes.DetectorNotRegistered,
                featureId,
                $"{detectorId}：{detail}"));

            return (false, detail);
        }

        try
        {
            var result = detector.Detect();
            return (result.Available, result.SafeDetail);
        }
        catch (Exception ex)
        {
            // 探测器抛异常 = 探测不出来 = 不可用（异常绝不穿透到采样/控制循环）。
            diagnostics.Add(new CapabilityDiagnostic(
                CapabilityDiagnosticSeverity.Error,
                CapabilityDiagnosticCodes.DetectorThrew,
                featureId,
                $"{detectorId} 抛出 {ex.GetType().Name}: {ex.Message}"));

            return (false, $"探测器异常 {ex.GetType().Name}");
        }
    }

    private static CapabilityCatalog Build(
        CapabilityDocument document,
        MatchContext context,
        List<CapabilityDiagnostic> diagnostics)
    {
        var winners = new Dictionary<string, Candidate>(StringComparer.Ordinal);
        var reportedOverlap = new HashSet<int>();
        var matchedEntryCount = 0;

        for (var index = 0; index < document.Entries.Count; index++)
        {
            var entry = document.Entries[index];

            if (entry.Match.MissingDimensions.Count > 0)
            {
                // SDS §4.5 规则 3：缺维度 = 不命中（不是通配）。这里必须显式报出来，
                // 否则"配置少写一个字段"会表现为"这台机器就是没匹配上"，没人会去查配置。
                diagnostics.Add(new CapabilityDiagnostic(
                    CapabilityDiagnosticSeverity.Error,
                    CapabilityDiagnosticCodes.MatchDimensionMissing,
                    null,
                    $"entries[{index}] 的 match 缺少维度：{string.Join("、", entry.Match.MissingDimensions)}；" +
                    $"该条目不参与匹配（六个维度必须全部显式写出，缺省不等于通配）。"));

                continue;
            }

            if (!entry.Match.Matches(context))
            {
                continue;
            }

            matchedEntryCount++;

            matchedEntryCount++;

            foreach (var (featureId, spec) in entry.Features)
            {
                var candidate = new Candidate(entry.Priority, spec);

                if (!winners.TryGetValue(featureId, out var current))
                {
                    winners[featureId] = candidate;
                    continue;
                }

                if (candidate.Priority > current.Priority)
                {
                    winners[featureId] = candidate;
                    continue;
                }

                if (candidate.Priority == current.Priority)
                {
                    // 整条替换掉（同优先级取文档序更早者）——结果确定，但配置本身违规（CI 会拦）。
                    if (reportedOverlap.Add(current.Priority))
                    {
                        diagnostics.Add(new CapabilityDiagnostic(
                            CapabilityDiagnosticSeverity.Warning,
                            CapabilityDiagnosticCodes.PriorityOverlap,
                            featureId,
                            $"priority={candidate.Priority} 有多条条目同时命中并定义了 {featureId}；" +
                            "按文档顺序取第一条（CI 应阻断同 priority 的重叠匹配）。"));
                    }
                }
            }
        }

        var features = new Dictionary<string, ResolvedFeature>(winners.Count, StringComparer.Ordinal);

        foreach (var (featureId, candidate) in winners)
        {
            var spec = Validate(candidate.Spec, featureId, diagnostics);

            DetectorId? detector = null;
            if (spec.Detection is { } detection && DetectorIds.TryParse(detection, out var parsed))
            {
                detector = parsed;
            }

            features[featureId] = new ResolvedFeature(ToEntry(featureId, spec), detector);
        }

        var defaults = ValidateDefaults(document.DefaultFeatures, diagnostics);

        // 370 实测发现（m7-capability-evidence.md §5）：五维全部未命中时本方法静默返回空目录，
        // 现场表现为"所有功能不可用但日志无一条解释"——违背"读失败必须留痕可诊断"的纪律。
        // 有条目却零命中时必须产出警告，把五维上下文原样带出来（都是设备维度，无用户输入）。
        if (document.Entries.Count > 0 && matchedEntryCount == 0)
        {
            diagnostics.Add(new CapabilityDiagnostic(
                CapabilityDiagnosticSeverity.Warning,
                CapabilityDiagnosticCodes.MatchMissed,
                null,
                $"文档含 {document.Entries.Count} 条条目但零命中：sku={context.Sku ?? "null"}, " +
                $"bios={(context.Bios is { } biosValue ? biosValue.ToString() : "null")}, " +
                $"os={(context.OsVersion is { } osValue ? osValue.ToString() : "null")}, " +
                $"hvci={context.Hvci?.ToString() ?? "null"}, sac={context.Sac?.ToString() ?? "null"}；" +
                "全部能力按 default 处理。请核对 capability.json 的 match 段与本机五维值。"));
        }

        return new CapabilityCatalog(
            document.SchemaVersion,
            document.Trust,
            defaults,
            features,
            uniform: null);
    }

    /// <summary>
    /// 单条 feature 的加载期校验：未知 detector ID、Supported 缺 gateReport、缺 detection 的复核项。
    /// </summary>
    private static FeatureSpec Validate(
        FeatureSpec spec,
        string featureId,
        ICollection<CapabilityDiagnostic> diagnostics)
    {
        if (spec.Detection is { } detection && !DetectorIds.TryParse(detection, out _))
        {
            // 规则 0：未知 ID 必须 Unsupported，不得静默通过（否则该 feature 会被当成"已验证"）。
            diagnostics.Add(new CapabilityDiagnostic(
                CapabilityDiagnosticSeverity.Error,
                CapabilityDiagnosticCodes.UnknownDetectorId,
                featureId,
                $"detection=\"{detection}\" 不是已知 DetectorId 枚举名，该项按 Unsupported 处理。"));

            spec = spec with
            {
                State = CapabilityState.Unsupported,
                Detection = null,
                Reason = $"detection \"{detection}\" 不是已知探测器 ID",
            };
        }

        if (spec.State == CapabilityState.Supported && string.IsNullOrWhiteSpace(spec.GateReport))
        {
            // 规则 5 由 CI 阻断；运行期同样不放行——gateReport 是"过门"的唯一证据，
            // 缺它就等于"声称可用但没有证据"，按 Unsupported 处理（失败方向正确，见报告）。
            diagnostics.Add(new CapabilityDiagnostic(
                CapabilityDiagnosticSeverity.Error,
                CapabilityDiagnosticCodes.GateReportMissing,
                featureId,
                "Supported 项缺少 gateReport，按 Unsupported 处理（CI 阻断项）。"));

            spec = spec with
            {
                State = CapabilityState.Unsupported,
                Reason = "Supported 缺少 gateReport（CI 阻断项），按 Unsupported 处理",
            };
        }

        if (spec.Detection is null
            && spec.State is CapabilityState.Supported or CapabilityState.PendingGate)
        {
            diagnostics.Add(new CapabilityDiagnostic(
                CapabilityDiagnosticSeverity.Warning,
                CapabilityDiagnosticCodes.DetectionMissing,
                featureId,
                $"{spec.State} 项没有 detection，运行时无法复核；状态按配置原样保留。"));
        }

        return spec;
    }

    private static Dictionary<string, FeatureSpec> ValidateDefaults(
        IReadOnlyDictionary<string, FeatureSpec> defaults,
        ICollection<CapabilityDiagnostic> diagnostics)
    {
        var result = new Dictionary<string, FeatureSpec>(defaults.Count, StringComparer.Ordinal);

        foreach (var (featureId, spec) in defaults)
        {
            var validated = spec;

            if (spec.State is CapabilityState.Supported or CapabilityState.PendingGate)
            {
                // default 是"没匹配到任何条目"的兜底，此时我们对该机型一无所知，
                // 允许它声明可用等于给未知机型开全权限。
                diagnostics.Add(new CapabilityDiagnostic(
                    CapabilityDiagnosticSeverity.Error,
                    CapabilityDiagnosticCodes.InvalidDefault,
                    featureId == WildcardFeatureId ? null : featureId,
                    $"default 里 {featureId} 声明为 {spec.State}，兜底项只允许不可用状态，按 Unsupported 处理。"));

                validated = spec with { State = CapabilityState.Unsupported, Reason = "default 不允许声明可用" };
            }

            if (validated.Detection is { } detection && !DetectorIds.TryParse(detection, out _))
            {
                diagnostics.Add(new CapabilityDiagnostic(
                    CapabilityDiagnosticSeverity.Warning,
                    CapabilityDiagnosticCodes.UnknownDetectorId,
                    featureId == WildcardFeatureId ? null : featureId,
                    $"default 里 {featureId} 的 detection=\"{detection}\" 不是已知 DetectorId，已忽略（default 不参与复核）。"));

                validated = validated with { Detection = null };
            }

            result[featureId] = validated;
        }

        return result;
    }

    private static CapabilityEntry ToEntry(string featureId, FeatureSpec spec) => new(
        FeatureId: featureId,
        State: spec.State,
        Level: spec.Level,
        Reason: spec.Reason ?? string.Empty,
        Detection: spec.Detection ?? string.Empty,
        GateReportId: spec.GateReport ?? string.Empty);

    /// <summary>候选：priority 大者胜；同 priority 时先到者胜（文档顺序即先到）。</summary>
    private readonly record struct Candidate(int Priority, FeatureSpec Spec);

    /// <summary>已解析的 feature：对外条目 + 复核用探测器。</summary>
    private sealed record ResolvedFeature(CapabilityEntry Entry, DetectorId? Detector);
}
