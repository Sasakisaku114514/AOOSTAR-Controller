using System.Globalization;
using System.Text.Json;
using AOOSTAR.Domain;

namespace AOOSTAR.Infrastructure.Capability;

/// <summary>
/// <c>capability.json</c> → <see cref="CapabilityDocument"/> 的严格解析（SDS §4.5）。
/// </summary>
/// <remarks>
/// <para>
/// <b>刻意不用 <c>JsonSerializer.Deserialize&lt;T&gt;</c>：</b>反序列化会把"类型不对"折成默认值
/// （<c>"state": 5</c> → 静默变成 <c>Supported</c>），而这里的每一条字段错误都必须变成
/// <c>Unsupported</c> + 诊断。手写解析虽然啰嗦，但每个失败分支都能点名到字段。
/// </para>
/// <para>
/// 未知字段一律忽略（向前兼容）；但<b>已知字段的值非法</b>绝不忽略。
/// </para>
/// </remarks>
internal static class CapabilityJsonReader
{
    public static CapabilityDocument Read(string json, ICollection<CapabilityDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            diagnostics.Add(Error(
                CapabilityDiagnosticCodes.DocumentUnreadable,
                null,
                $"capability.json 不是合法 JSON：{ex.Message}"));
            return CapabilityDocument.Empty(-1);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                diagnostics.Add(Error(
                    CapabilityDiagnosticCodes.DocumentUnreadable,
                    null,
                    "capability.json 根节点不是对象。"));
                return CapabilityDocument.Empty(-1);
            }

            var schemaVersion = ReadSchemaVersion(root, diagnostics);
            if (schemaVersion != CapabilityDocument.SupportedSchemaVersion)
            {
                // 不认识的版本：不尝试"按 2 猜着读"，直接交白卷（规则 2）。
                diagnostics.Add(Error(
                    CapabilityDiagnosticCodes.SchemaVersionUnsupported,
                    null,
                    $"capability.json 的 schemaVersion={schemaVersion.ToString(CultureInfo.InvariantCulture)}，" +
                    $"加载器只认识 {CapabilityDocument.SupportedSchemaVersion}；全部能力按 Unsupported 处理。"));
                return CapabilityDocument.Empty(schemaVersion);
            }

            var entries = ReadEntries(root, diagnostics);
            var defaults = ReadDefaults(root, diagnostics);
            var trust = ReadTrust(root);

            return new CapabilityDocument(schemaVersion, entries, defaults, trust);
        }
    }

    private static int ReadSchemaVersion(JsonElement root, ICollection<CapabilityDiagnostic> diagnostics)
    {
        if (!root.TryGetProperty("schemaVersion", out var element) || element.ValueKind != JsonValueKind.Number)
        {
            diagnostics.Add(Error(
                CapabilityDiagnosticCodes.SchemaVersionUnsupported,
                null,
                "capability.json 缺少整数 schemaVersion。"));
            return -1;
        }

        if (!element.TryGetInt32(out var version))
        {
            diagnostics.Add(Error(
                CapabilityDiagnosticCodes.SchemaVersionUnsupported,
                null,
                $"schemaVersion 不是 32 位整数：{element.GetRawText()}。"));
            return -1;
        }

        return version;
    }

    private static List<CapabilityEntrySpec> ReadEntries(
        JsonElement root,
        ICollection<CapabilityDiagnostic> diagnostics)
    {
        var result = new List<CapabilityEntrySpec>();

        if (!root.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
        {
            // 没有 entries 是合法的（全部走 default），但要留痕：这通常意味着配置生成失败。
            diagnostics.Add(Warning(
                CapabilityDiagnosticCodes.DocumentUnreadable,
                null,
                "capability.json 没有 entries 数组，所有能力将走 default。"));
            return result;
        }

        var index = 0;
        foreach (var element in entries.EnumerateArray())
        {
            index++;

            if (element.ValueKind != JsonValueKind.Object)
            {
                diagnostics.Add(Error(
                    CapabilityDiagnosticCodes.DocumentUnreadable,
                    null,
                    $"entries[{index - 1}] 不是对象，已忽略。"));
                continue;
            }

            var priority = ReadPriority(element, index);
            var match = ReadMatch(element, index, diagnostics);
            var features = ReadFeatures(element, $"entries[{index - 1}]", diagnostics);

            result.Add(new CapabilityEntrySpec(priority, match, features));
        }

        return result;
    }

    private static int ReadPriority(JsonElement entry, int index)
    {
        if (!entry.TryGetProperty("priority", out var element))
        {
            return 0;
        }

        // 优先级只影响"谁赢"，非法值退化为 0 不会放宽任何能力；但也不静默——
        // 这里的 0 会让该条目几乎必然输给任何正常条目（安全检查方向正确）。
        return element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var value) ? value : 0;
    }

    /// <summary>
    /// 读 <c>match</c>。SDS §4.5 规则 3：<b>五个维度必须显式写全</b>，缺任一个 → 该条目永不命中。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 解析失败（区间反了、数组类型错）不在这里判"永不命中"，而是置 <see cref="MatchSpec.Invalid"/>；
    /// 两者的诊断码不同（<c>match-invalid</c> vs <c>match-dimension-missing</c>），便于 CI 区分"写错了"与"没写全"。
    /// </para>
    /// <para>
    /// <b>出现 <c>superIO</c> 字段按不可信处理</b>（M5，SDS §5.5 #66）：该维度已废弃并移入 detection 复核。
    /// 不能静默忽略——旧版配置里它语义是"型号必须相等"，忽略等于把一道收紧条件悄悄放开。
    /// </para>
    /// </remarks>
    private static MatchSpec ReadMatch(JsonElement entry, int index, ICollection<CapabilityDiagnostic> diagnostics)
    {
        var missing = new List<string>();

        if (!entry.TryGetProperty("match", out var match) || match.ValueKind == JsonValueKind.Null)
        {
            missing.AddRange(MatchSpec.AllDimensions);
            return new MatchSpec(null, null, null, null, null, missing);
        }

        if (match.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(Error(
                CapabilityDiagnosticCodes.InvalidMatch,
                null,
                $"entries[{index - 1}].match 不是对象，该条目永不命中。"));

            missing.AddRange(MatchSpec.AllDimensions);
            return new MatchSpec(null, null, null, null, null, missing, Invalid: true);
        }

        var invalid = false;

        // 废弃维度必须显式拒绝：superIO 已移入 detection 复核（SDS §5.5 #66），
        // 旧配置残留该字段说明生成端没按新规格走，整条按 Invalid 处理（永不命中）。
        if (match.TryGetProperty("superIO", out var removed)
            && removed.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            diagnostics.Add(Error(
                CapabilityDiagnosticCodes.MatchDimensionRemoved,
                null,
                $"entries[{index - 1}].match.superIO 已废弃（M5 起移入 detection 复核，SDS §5.5 #66），该条目永不命中。"));
            invalid = true;
        }

        var sku = ReadNonEmptyString(match, "sku");
        if (sku is null)
        {
            missing.Add("sku");
        }

        BiosRange? bios = null;
        if (match.TryGetProperty("bios", out var biosElement) && biosElement.ValueKind == JsonValueKind.Object)
        {
            var min = ReadBiosBound(biosElement, "min", index, diagnostics, ref invalid);
            var max = ReadBiosBound(biosElement, "max", index, diagnostics, ref invalid);
            if (min.IsSpecified || max.IsSpecified)
            {
                // min > max 时匹配算法天然恒假（候选不可能同时 ≥ min 且 ≤ max），无需特判。
                bios = new BiosRange(min, max);
            }
            else
            {
                missing.Add("bios");
            }
        }
        else
        {
            missing.Add("bios");

            if (biosElement.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            {
                diagnostics.Add(Error(
                    CapabilityDiagnosticCodes.InvalidMatch,
                    null,
                    $"entries[{index - 1}].match.bios 不是对象，该条目永不命中。"));
                invalid = true;
            }
        }

        Version? osMin = null;
        if (match.TryGetProperty("os", out var osElement) && osElement.ValueKind == JsonValueKind.Object)
        {
            var text = ReadOptionalString(osElement, "min");
            if (text is not null)
            {
                if (Version.TryParse(text, out var parsed))
                {
                    osMin = parsed;
                }
                else
                {
                    diagnostics.Add(Error(
                        CapabilityDiagnosticCodes.InvalidMatch,
                        null,
                        $"entries[{index - 1}].match.os.min = \"{text}\" 不是合法版本号，该条目永不命中。"));
                    invalid = true;
                }
            }

            if (osMin is null)
            {
                missing.Add("os");
            }
        }
        else
        {
            missing.Add("os");

            if (osElement.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            {
                diagnostics.Add(Error(
                    CapabilityDiagnosticCodes.InvalidMatch,
                    null,
                    $"entries[{index - 1}].match.os 不是对象，该条目永不命中。"));
                invalid = true;
            }
        }

        var hvci = ReadAllowedValues(match, "hvci", index, diagnostics, ref invalid, missing);
        var sac = ReadAllowedValues(match, "sac", index, diagnostics, ref invalid, missing);

        return new MatchSpec(sku, bios, osMin, hvci, sac, missing.AsReadOnly(), invalid);
    }

    private static BiosVersion ReadBiosBound(
        JsonElement biosElement,
        string name,
        int index,
        ICollection<CapabilityDiagnostic> diagnostics,
        ref bool invalid)
    {
        if (!biosElement.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return default;
        }

        if (element.ValueKind != JsonValueKind.String || !BiosVersion.TryParse(element.GetString(), out var version))
        {
            diagnostics.Add(Error(
                CapabilityDiagnosticCodes.InvalidMatch,
                null,
                $"entries[{index - 1}].match.bios.{name} 不是合法 BIOS 版本串，该条目永不命中。"));
            invalid = true;
            return default;
        }

        return version;
    }

    private static IReadOnlyList<int>? ReadAllowedValues(
        JsonElement match,
        string name,
        int index,
        ICollection<CapabilityDiagnostic> diagnostics,
        ref bool invalid,
        List<string> missing)
    {
        if (!match.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            missing.Add(name);
            return null;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            diagnostics.Add(Error(
                CapabilityDiagnosticCodes.InvalidMatch,
                null,
                $"entries[{index - 1}].match.{name} 不是数组，该条目永不命中。"));
            invalid = true;
            missing.Add(name);
            return null;
        }

        var values = new List<int>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var value))
            {
                diagnostics.Add(Error(
                    CapabilityDiagnosticCodes.InvalidMatch,
                    null,
                    $"entries[{index - 1}].match.{name} 含非整数值，该条目永不命中。"));
                invalid = true;
                return null;
            }

            values.Add(value);
        }

        // 空数组 = "没有允许值" = 永不命中（不是"不限制"，SDS §4.5 规则 3）。
        return values;
    }

    private static Dictionary<string, FeatureSpec> ReadFeatures(
        JsonElement container,
        string location,
        ICollection<CapabilityDiagnostic> diagnostics)
    {
        var result = new Dictionary<string, FeatureSpec>(StringComparer.Ordinal);

        if (!container.TryGetProperty("features", out var features) || features.ValueKind != JsonValueKind.Object)
        {
            if (container.TryGetProperty("features", out _))
            {
                diagnostics.Add(Error(
                    CapabilityDiagnosticCodes.DocumentUnreadable,
                    null,
                    $"{location}.features 不是对象。"));
            }

            return result;
        }

        foreach (var property in features.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Object)
            {
                diagnostics.Add(Error(
                    CapabilityDiagnosticCodes.DocumentUnreadable,
                    property.Name,
                    $"{location}.features[\"{property.Name}\"] 不是对象，已忽略该 feature。"));
                continue;
            }

            result[property.Name] = ReadFeatureSpec(property.Value, property.Name, location, diagnostics);
        }

        return result;
    }

    private static FeatureSpec ReadFeatureSpec(
        JsonElement feature,
        string featureId,
        string location,
        ICollection<CapabilityDiagnostic> diagnostics)
    {
        var state = ReadState(feature, featureId, location, diagnostics);
        var level = ReadLevel(feature, featureId, location, diagnostics);

        var reason = ReadOptionalString(feature, "reason");
        var gateReport = ReadOptionalString(feature, "gateReport");

        string? detection = null;
        if (feature.TryGetProperty("detection", out var detectionElement)
            && detectionElement.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            // 非字符串的 detection 保留原始 JSON 文本，让 DetectorIds.TryParse 判失败，
            // 从而走"未知 ID → Unsupported"，而不是被折成 null（= 不做复核）。
            detection = detectionElement.ValueKind == JsonValueKind.String
                ? detectionElement.GetString()
                : detectionElement.GetRawText();

            if (string.IsNullOrWhiteSpace(detection))
            {
                detection = null;
            }
        }

        return new FeatureSpec(state, level, reason, detection, gateReport);
    }

    private static CapabilityState ReadState(
        JsonElement feature,
        string featureId,
        string location,
        ICollection<CapabilityDiagnostic> diagnostics)
    {
        var text = ReadOptionalString(feature, "state");

        if (text is not null
            && Enum.TryParse<CapabilityState>(text, ignoreCase: false, out var state)
            && Enum.IsDefined(state))
        {
            return state;
        }

        diagnostics.Add(Error(
            CapabilityDiagnosticCodes.InvalidState,
            featureId,
            $"{location}.features[\"{featureId}\"].state = {(text is null ? "缺失" : $"\"{text}\"")} 不是合法 CapabilityState，按 Unsupported 处理。"));
        return CapabilityState.Unsupported;
    }

    private static CapabilityLevel ReadLevel(
        JsonElement feature,
        string featureId,
        string location,
        ICollection<CapabilityDiagnostic> diagnostics)
    {
        var text = ReadOptionalString(feature, "level");

        if (text is null)
        {
            return CapabilityLevel.L0;
        }

        if (Enum.TryParse<CapabilityLevel>(text, ignoreCase: false, out var level) && Enum.IsDefined(level))
        {
            return level;
        }

        diagnostics.Add(Error(
            CapabilityDiagnosticCodes.InvalidLevel,
            featureId,
            $"{location}.features[\"{featureId}\"].level = \"{text}\" 不是合法 CapabilityLevel，按 L0 处理。"));
        return CapabilityLevel.L0;
    }

    private static Dictionary<string, FeatureSpec> ReadDefaults(
        JsonElement root,
        ICollection<CapabilityDiagnostic> diagnostics)
    {
        if (!root.TryGetProperty("default", out var defaults) || defaults.ValueKind != JsonValueKind.Object)
        {
            return new Dictionary<string, FeatureSpec>(StringComparer.Ordinal);
        }

        return ReadFeatures(defaults, "default", diagnostics);
    }

    private static CapabilityTrustAnchors ReadTrust(JsonElement root)
    {
        if (!root.TryGetProperty("trust", out var trust) || trust.ValueKind != JsonValueKind.Object)
        {
            return CapabilityTrustAnchors.Empty;
        }

        return new CapabilityTrustAnchors(
            ReadStringArray(trust, "certThumbprints"),
            ReadStringArray(trust, "imageSha256"));
    }

    private static IReadOnlyList<string> ReadStringArray(JsonElement container, string name)
    {
        if (!container.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        var values = new List<string>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } text)
            {
                values.Add(text);
            }
        }

        return values;
    }

    private static string? ReadOptionalString(JsonElement container, string name)
    {
        if (!container.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return element.GetString();
    }

    /// <summary>非空字符串；<c>""</c> 与缺失等价（空 sku 不是"任何 sku"）。</summary>
    private static string? ReadNonEmptyString(JsonElement container, string name)
    {
        var text = ReadOptionalString(container, name);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static CapabilityDiagnostic Error(string code, string? featureId, string message) =>
        new(CapabilityDiagnosticSeverity.Error, code, featureId, message);

    private static CapabilityDiagnostic Warning(string code, string? featureId, string message) =>
        new(CapabilityDiagnosticSeverity.Warning, code, featureId, message);
}
