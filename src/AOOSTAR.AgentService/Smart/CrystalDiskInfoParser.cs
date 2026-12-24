using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AOOSTAR.AgentService.Smart;

/// <summary>
/// CrystalDiskInfo 文本报告解析器（SDS §3.3，纯函数、无 IO、无异常）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么编码不能由 ini 推断</b>：CDI 按进程 ANSI 代码页落盘，且退出时回写 ini——
/// 把 <c>Language="English"</c> 当成「输出一定是 ASCII」会在中文系统上直接读成乱码。
/// 因此固定三段探测：BOM → 严格 UTF-8 → GBK(936)。顺序不能反：GBK 是「什么字节都能解」的
/// 宽容编码，先试 GBK 会把合法 UTF-8 解成乱码且不会报错；严格 UTF-8 会抛，正好当作判据。
/// </para>
/// <para>
/// <b>为什么标签要 NFKC 归一</b>：CDI 的中文输出用全角冒号（<c>：</c>）与全角括号（<c>（）</c>），
/// 而字段别名表用半角书写；逐行 NFKC 把全角折成半角后，别名表与正则都只需一套写法。
/// </para>
/// <para>
/// <b>为什么「盘列表行」不会变成幽灵盘</b>：<c>-- Disk List --</c> 下每块盘有一行
/// <c>(01) ZHITAI Ti600 1TB : 1000.2 GB [0/0/0, sq] - nv</c>，它与块标题
/// <c>(01) ZHITAI Ti600 1TB</c> 同形。两者都会开启新块，但前者块内解析不出任何已知字段，
/// 于是被「零字段块丢弃」规则排除——靠字段数而不是靠字符串特征判定，未来格式微调也不会误伤。
/// </para>
/// <para>
/// <b>不抛异常</b>：解析器在服务进程里被 IPC 请求直接调用；抛异常会把「这盘没有 SMART 数据」
/// 升级成「服务 handler 崩了」。所有失败路径统一返回空列表 / null，由上层映射
/// <c>CdiParseEmpty</c> / <c>CdiNoMatch</c>。
/// </para>
/// <para>
/// <b>为什么既能静态调用又实现 <see cref="ICdiParser"/></b>：核心逻辑是无状态纯函数，
/// 单测与适配类都按静态方法调用最直白；而 Runner 按接口注入才能替换。二者用<b>显式接口实现</b>
/// 调和——静态 <c>Parse</c>/<c>Match</c> 是唯一实现，接口方法只转发，不产生第二份逻辑。
/// 直接注入时用 <see cref="Instance"/>（无状态，可共享）。
/// </para>
/// </remarks>
public sealed class CrystalDiskInfoParser : ICdiParser
{
    /// <summary>无状态实例（Runner 可直接注入，无需额外的适配类）。</summary>
    public static CrystalDiskInfoParser Instance { get; } = new();

    /// <summary>块标题行：<c>(01) ZHITAI Ti600 1TB</c>（行首空格数不限）。</summary>
    private static readonly Regex HeaderRegex =
        new(@"^\s*\(\d+\)\s+(.+)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>字段行：<c>Power On Hours : 737 hours</c>；标签不限 ASCII（中文标签必须能匹配）。</summary>
    private static readonly Regex FieldRegex =
        new(@"^\s*([^:：]{1,24})\s*[:：]\s*(.*)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>健康串：<c>Good (100 %)</c> / <c>良好（100 %）</c>（全半角括号、全角百分号均可）。</summary>
    private static readonly Regex HealthRegex =
        new(@"^(?<label>.+?)\s*[\(（]\s*(?<percent>\d+)\s*[%％]\s*[\)）]\s*$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>数值：允许千分位与小数（<c>1,896</c>、<c>1896.0</c>）。</summary>
    private static readonly Regex NumberRegex =
        new(@"-?\d[\d,]*(?:\.\d+)?", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>容量 + 单位：<c>1896 GB</c>、<c>3107.5 GB</c>、<c>54 TB</c>。</summary>
    private static readonly Regex QuantityRegex =
        new(@"(-?\d[\d,]*(?:\.\d+)?)\s*([A-Za-z\u4e00-\u9fff]*)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>SMART 属性行：<c>0D 000000000026 Unsafe Shutdowns</c>（ID / RawValues(6) / 名称）。</summary>
    private static readonly Regex SmartRowRegex =
        new(@"^\s*([0-9A-Fa-f]{2})\s+([0-9A-Fa-f]{12})\s+(.+)$", RegexOptions.Compiled);

    /// <summary>段表头（<c>-- S.M.A.R.T. --</c> / <c>-- Disk List --</c> 等）。</summary>
    private static readonly Regex SectionRegex =
        new(@"^\s*--\s*(?<name>[^-]+?)\s*-+\s*$", RegexOptions.Compiled);

    private static readonly Regex WhiteSpaceRegex =
        new(@"\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>严格 UTF-8（非法字节抛 <see cref="DecoderFallbackException"/>，用作编码判据）。</summary>
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>GBK(936) 惰性初始化：<c>CodePagesEncodingProvider</c> 必须先注册再取。</summary>
    private static readonly Lazy<Encoding?> Gbk936 = new(CreateGbk);

    /// <summary>中英标签别名表（键已归一化：小写、空格折叠）。SDS §3.3 字段映射表全量。</summary>
    private static readonly Dictionary<string, CdiField> Aliases = new(StringComparer.Ordinal)
    {
        ["model"] = CdiField.Model,
        ["型号"] = CdiField.Model,
        ["firmware"] = CdiField.Firmware,
        ["固件"] = CdiField.Firmware,
        ["serial number"] = CdiField.Serial,
        ["serial"] = CdiField.Serial,
        ["序列号"] = CdiField.Serial,
        ["interface"] = CdiField.Interface,
        ["接口"] = CdiField.Interface,
        ["transfer mode"] = CdiField.TransferMode,
        ["传输模式"] = CdiField.TransferMode,
        ["傳輸模式"] = CdiField.TransferMode,
        ["転送モード"] = CdiField.TransferMode,
        ["power on hours"] = CdiField.PowerOnHours,
        ["power on time"] = CdiField.PowerOnHours,
        ["通电时间"] = CdiField.PowerOnHours,
        ["power on count"] = CdiField.PowerCycles,
        ["通电次数"] = CdiField.PowerCycles,
        ["host reads"] = CdiField.HostReadBytes,
        ["total host reads"] = CdiField.HostReadBytes,
        ["主机读取量"] = CdiField.HostReadBytes,
        ["host writes"] = CdiField.HostWrittenBytes,
        ["total host writes"] = CdiField.HostWrittenBytes,
        ["主机写入量"] = CdiField.HostWrittenBytes,
        ["temperature"] = CdiField.Temperature,
        ["温度"] = CdiField.Temperature,
        ["health status"] = CdiField.Health,
        ["健康状态"] = CdiField.Health,
    };

    /// <summary>单位倍率（十进制：CDI 的 GB 就是 10^9 字节，与 SDS §3.1 的 1896GB→1896e9 一致）。</summary>
    private static readonly Dictionary<string, long> UnitMultipliers = new(StringComparer.OrdinalIgnoreCase)
    {
        [""] = 1L,
        ["B"] = 1L,
        ["BYTE"] = 1L,
        ["BYTES"] = 1L,
        ["字节"] = 1L,
        ["位元組"] = 1L,
        ["KB"] = 1_000L,
        ["MB"] = 1_000_000L,
        ["GB"] = 1_000_000_000L,
        ["TB"] = 1_000_000_000_000L,
    };

    private enum CdiField
    {
        Model,
        Firmware,
        Serial,
        Interface,
        // 2026-12-01：CDI 的「传输模式 / Transfer Mode」就是当前链路速率
        //（如 "PCIe 4.0 x4 | PCIe 4.0 x4"、"SATA/600 | SATA/600"）。
        TransferMode,
        PowerOnHours,
        PowerCycles,
        HostReadBytes,
        HostWrittenBytes,
        Temperature,
        Health,
    }

    /// <summary>
    /// 解析 <c>DiskInfo.txt</c> 原始字节（内部做编码探测）。任何失败返回空列表，不抛异常。
    /// </summary>
    /// <param name="raw">文件全部字节；空/null 返回空列表。</param>
    public static IReadOnlyList<CdiDiskInfo> Parse(byte[]? raw)
    {
        if (raw is null || raw.Length == 0)
        {
            return Array.Empty<CdiDiskInfo>();
        }

        return Parse(Decode(raw));
    }

    /// <summary>解析已解码的文本（BOM 已剥）。任何失败返回空列表，不抛异常。</summary>
    public static IReadOnlyList<CdiDiskInfo> Parse(string? text)
    {
        var result = new List<CdiDiskInfo>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        var builder = new BlockBuilder();
        var inSmartSection = false;
        foreach (var rawLine in SplitLines(text))
        {
            // NFKC：全角冒号/括号/百分号/空格 → 半角，别名表与正则只维护一套写法
            var line = rawLine.Normalize(NormalizationForm.FormKC);

            if (HeaderRegex.IsMatch(line))
            {
                Flush(builder, result);
                builder = new BlockBuilder();
                continue;
            }

            var section = SectionRegex.Match(line);
            if (section.Success)
            {
                // 段切换：只有 S.M.A.R.T. 段里的属性行才是 0D/0E 的数据源。
                inSmartSection = section.Groups["name"].Value.Trim()
                    .StartsWith("S.M.A.R.T", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (inSmartSection)
            {
                var smart = SmartRowRegex.Match(line);
                if (smart.Success)
                {
                    var id = smart.Groups[1].Value.ToUpperInvariant();

                    // 0D = Unsafe Shutdowns（不安全关机次数）、0E = Media and Data Integrity Errors
                    // （介质与数据完整性错误）——NVMe SMART/Health Log 原始计数，RawValues 为
                    // 6 字节十六进制（CDI 的 "RawValues(6)" 列）。这两项只存在于 SMART 属性表，
                    // 汇总行（Power On Hours 等）里没有。
                    if (long.TryParse(
                            smart.Groups[2].Value,
                            System.Globalization.NumberStyles.HexNumber,
                            System.Globalization.CultureInfo.InvariantCulture,
                            out var rawValue))
                    {
                        // 完整属性表（SDS 2026-11-24-smart-attr-table §1）：每条匹配都收集，
                        // 不再只挑 0D/0E；十进制换算在解析层完成（Convert 语义同 TryParse+HexNumber）。
                        builder.AddSmartAttribute(id, smart.Groups[3].Value.Trim(), rawValue);

                        // 0D/0E 的独立提取逻辑不动（UI 已消费这两个结论层字段）。
                        if (id == "0D")
                        {
                            builder.SetUnsafeShutdowns(rawValue);
                        }
                        else if (id == "0E")
                        {
                            builder.SetMediaErrors(rawValue);
                        }
                    }
                }

                continue;
            }

            var match = FieldRegex.Match(line);
            if (!match.Success)
            {
                continue;
            }

            if (!Aliases.TryGetValue(NormalizeLabel(match.Groups[1].Value), out var field))
            {
                // 「Temperature Sensor 1」这类带后缀的温度行先归到温度，再由 Apply 里的 Sensor 判定丢弃
                var label = NormalizeLabel(match.Groups[1].Value);
                if (!label.StartsWith("temperature", StringComparison.Ordinal)
                    && !label.StartsWith("温度", StringComparison.Ordinal))
                {
                    continue;
                }

                field = CdiField.Temperature;
            }

            builder.Apply(field, match.Groups[1].Value, match.Groups[2].Value.Trim());
        }

        Flush(builder, result);
        return result;
    }

    /// <summary>
    /// 按盘身份匹配（SDS §3.2 置信度分级）：SN 精确 → Model 规范化相等 → Model 前缀；全不中返回 null。
    /// </summary>
    /// <param name="disks">解析出的盘列表。</param>
    /// <param name="serial">请求里的序列号（可空：桥接盘无 SN 时上层只带 model）。</param>
    /// <param name="model">请求里的型号（可空）。</param>
    /// <returns>
    /// <c>serialMatched</c>（= 身份是否已唯一确定）为 true 有两种来源：
    /// ① SN 精确命中；② 型号在本次枚举里<b>唯一</b>（只可能对应这一块盘）。
    /// 只有"型号相同且不止一块"或"仅前缀命中"才是 false——此时界面提示「可能不是这块盘的」有意义。
    /// 之所以把 ② 也算 true：NVMe 在 Windows 描述符里报的是 NGUID 形态、CDI 报的是厂商 SN，
    /// 两者天生不可比；若按"SN 不相等"就报警，所有 NVMe 每次打开详情都会跳提示（2026-11-26 真机）。
    /// </returns>
    public static (CdiDiskInfo? Disk, bool SerialMatched) Match(
        IReadOnlyList<CdiDiskInfo>? disks,
        string? serial,
        string? model)
    {
        if (disks is null || disks.Count == 0)
        {
            return (null, false);
        }

        var wantedSerial = (serial ?? string.Empty).Trim();
        if (wantedSerial.Length > 0)
        {
            foreach (var disk in disks)
            {
                if (disk.Serial is { Length: > 0 } candidate
                    && string.Equals(candidate.Trim(), wantedSerial, StringComparison.OrdinalIgnoreCase))
                {
                    return (disk, true);
                }
            }
        }

        var wantedModel = NormalizeModel(model);
        if (wantedModel.Length == 0)
        {
            return (null, false);
        }

        // 型号在本次枚举里唯一 = 不可能认错盘：此时 SN 不可比（NVMe 的 NGUID 与 CDI 的厂商 SN
        // 是两种标识）不代表"可疑"，按"身份已唯一确定"返回 true。
        // 真错配的风险只剩"同机两块同型号盘"，那种情况会在下面继续按 false 上报，提示保留。
        var sameModelCount = 0;
        CdiDiskInfo? uniqueMatch = null;
        foreach (var disk in disks)
        {
            if (string.Equals(NormalizeModel(disk.Model), wantedModel, StringComparison.OrdinalIgnoreCase))
            {
                sameModelCount++;
                uniqueMatch ??= disk;
            }
        }

        if (sameModelCount == 1 && uniqueMatch is not null)
        {
            return (uniqueMatch, true);
        }

        if (uniqueMatch is not null)
        {
            return (uniqueMatch, false);
        }

        foreach (var disk in disks)
        {
            var candidate = NormalizeModel(disk.Model);
            if (candidate.Length > 0 && candidate.StartsWith(wantedModel, StringComparison.OrdinalIgnoreCase))
            {
                return (disk, false);
            }
        }

        return (null, false);
    }

    /// <inheritdoc />
    IReadOnlyList<CdiDiskInfo> ICdiParser.Parse(byte[] text) => Parse(text);

    /// <inheritdoc />
    (CdiDiskInfo? Disk, bool SerialMatched) ICdiParser.Match(
        IReadOnlyList<CdiDiskInfo> disks,
        string? serial,
        string? model) => Match(disks, serial, model);

    /// <summary>型号规范化：NFKC + Trim + 连续空白折叠（<c>ZHITAI  Ti600</c> 与 <c>ZHITAI Ti600</c> 等价）。</summary>
    private static string NormalizeModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return string.Empty;
        }

        // 去掉 NUL：WMI 的 Win32_DiskDrive.Model / SerialNumber 是固定长度缓冲区，
        // 尾部常带一串 '\0'。Trim() 只去空白，不去 NUL，会让
        // "BIWIN CE980Y48901-512G\0\0\0…" 与 CDI 的干净型号永不相等 → 永远 no-match
        // （2026-11-25 在 204 实测：审计 model 尾部 19 个 \u0000，disks=2 却匹配不上）。
        var sanitized = model.Replace("\0", string.Empty);
        return WhiteSpaceRegex.Replace(sanitized.Normalize(NormalizationForm.FormKC), " ").Trim();
    }

    /// <summary>标签归一化：NFKC 已由调用方完成，这里只做 Trim + 空白折叠 + 小写。</summary>
    private static string NormalizeLabel(string label)
    {
        return WhiteSpaceRegex.Replace(label, " ").Trim().ToLowerInvariant();
    }

    private static IEnumerable<string> SplitLines(string text)
    {
        return text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
    }

    private static void Flush(BlockBuilder builder, List<CdiDiskInfo> result)
    {
        // 零有效字段块 = 「-- Disk List --」的盘摘要行，或只有非法数值/空值的空盘，丢弃。
        // RecognizedFields 只在值真正写入后增加，不能按“标签出现过”计数。
        if (builder.RecognizedFields == 0 && builder.SmartAttributes is null)
        {
            return;
        }

        // HealthPercent 与 LifeRemainingPercent 当前同源（CDI 健康串里的那个百分比）：
        // 一个给 detail 观测用，一个给 UI 换算「已用%」，语义分叉留在契约层，解析器不复制逻辑。
        result.Add(new CdiDiskInfo(
            builder.Model,
            builder.Firmware,
            builder.Serial,
            builder.Interface,
            builder.PowerOnHours,
            builder.PowerCycles,
            builder.HostReadBytes,
            builder.HostWrittenBytes,
            builder.TemperatureCelsius,
            builder.HealthLabel,
            builder.LifeRemainingPercent,
            builder.LifeRemainingPercent,
            builder.UnsafeShutdowns,
            builder.MediaErrors,
            builder.SmartAttributes,
            builder.TransferMode));
    }

    private static string Decode(byte[] raw)
    {
        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
        {
            return new UTF8Encoding(false).GetString(raw, 3, raw.Length - 3);
        }

        if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(raw, 2, raw.Length - 2);
        }

        if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(raw, 2, raw.Length - 2);
        }

        try
        {
            return StrictUtf8.GetString(raw);
        }
        catch (DecoderFallbackException)
        {
            // 非合法 UTF-8 → 落到 GBK(936)；这是 ANSI 落盘的正常路径，不是错误
        }

        return Gbk936.Value?.GetString(raw) ?? Encoding.Latin1.GetString(raw);
    }

    private static Encoding? CreateGbk()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(936);
        }
        catch (ArgumentException)
        {
            // 缺 CodePages 提供程序时宁可降级（Latin1）也不让解析路径抛
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static long? ParseFirstInteger(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var match = NumberRegex.Match(value);
        if (!match.Success)
        {
            return null;
        }

        return double.TryParse(match.Value.Replace(",", string.Empty, StringComparison.Ordinal),
            NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? RoundToLong(number)
            : null;
    }

    private static long? ParseBytes(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var match = QuantityRegex.Match(value);
        if (!match.Success)
        {
            return null;
        }

        var unit = match.Groups[2].Value;
        if (!UnitMultipliers.TryGetValue(unit, out var multiplier))
        {
            return null;
        }

        return double.TryParse(match.Groups[1].Value.Replace(",", string.Empty, StringComparison.Ordinal),
            NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? RoundToLong(number * multiplier)
            : null;
    }

    private static long? RoundToLong(double number)
    {
        try
        {
            return checked((long)Math.Round(number, MidpointRounding.AwayFromZero));
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    /// <summary>单块盘的字段累加器（同名字段「先到先得」：真实输出里主温度行总在 Sensor 行之前）。</summary>
    private sealed class BlockBuilder
    {
        public int RecognizedFields { get; private set; }

        public string? Model { get; private set; }

        public string? Firmware { get; private set; }

        public string? Serial { get; private set; }

        public string? Interface { get; private set; }

        /// <summary>当前链路速率（CDI「传输模式」原样字符串，例如 <c>PCIe 4.0 x4</c>）。</summary>
        public string? TransferMode { get; private set; }

        public long? PowerOnHours { get; private set; }

        public long? PowerCycles { get; private set; }

        public long? HostReadBytes { get; private set; }

        public long? HostWrittenBytes { get; private set; }

        public double? TemperatureCelsius { get; private set; }

        public string? HealthLabel { get; private set; }

        public int? LifeRemainingPercent { get; private set; }

        public long? UnsafeShutdowns { get; private set; }

        public long? MediaErrors { get; private set; }

        // 完整 SMART 属性表：按报告顺序累积；Flush 时非空才写进盘记录，
        // 空表 → null（"没有这张表"与"表里一行都没有"是两个事实，见 CdiDiskInfo.Attributes）。
        private readonly List<CdiSmartAttribute> _smartAttributes = new();

        public IReadOnlyList<CdiSmartAttribute>? SmartAttributes =>
            _smartAttributes.Count == 0 ? null : _smartAttributes;

        public void AddSmartAttribute(string id, string name, long rawValue) =>
            _smartAttributes.Add(new CdiSmartAttribute(id, name, rawValue));

        public void SetUnsafeShutdowns(long value) => UnsafeShutdowns = value;

        public void SetMediaErrors(long value) => MediaErrors = value;

        public void Apply(CdiField field, string rawLabel, string value)
        {
            switch (field)
            {
                case CdiField.Model:
                    ApplyText(() => Model, v => Model = v, value);
                    break;
                case CdiField.Firmware:
                    ApplyText(() => Firmware, v => Firmware = v, value);
                    break;
                case CdiField.Serial:
                    ApplyText(() => Serial, v => Serial = v, value);
                    break;
                case CdiField.Interface:
                    ApplyText(() => Interface, v => Interface = v, value);
                    break;
                case CdiField.TransferMode:
                    ApplyText(() => TransferMode, v => TransferMode = v, value);
                    break;
                case CdiField.PowerOnHours:
                    ApplyNumber(() => PowerOnHours, v => PowerOnHours = v, ParseFirstInteger(value));
                    break;
                case CdiField.PowerCycles:
                    ApplyNumber(() => PowerCycles, v => PowerCycles = v, ParseFirstInteger(value));
                    break;
                case CdiField.HostReadBytes:
                    ApplyNumber(() => HostReadBytes, v => HostReadBytes = v, ParseBytes(value));
                    break;
                case CdiField.HostWrittenBytes:
                    ApplyNumber(() => HostWrittenBytes, v => HostWrittenBytes = v, ParseBytes(value));
                    break;
                case CdiField.Temperature:
                    // 「Temperature Sensor 1」这类传感器行不参与主温度（SDS §3.3）
                    if (rawLabel.Contains("sensor", StringComparison.OrdinalIgnoreCase)
                        || rawLabel.Contains("传感器", StringComparison.Ordinal))
                    {
                        break;
                    }

                    ApplyNumber(() => TemperatureCelsius, v => TemperatureCelsius = v, ParseFirstInteger(value));
                    break;
                case CdiField.Health:
                    ApplyHealth(value);
                    break;
            }
        }

        private void ApplyText(Func<string?> getter, Action<string?> setter, string value)
        {
            if (getter() is not null || NullIfEmpty(value) is not { } parsed)
            {
                return;
            }

            setter(parsed);
            RecognizedFields++;
        }

        private void ApplyNumber<T>(Func<T?> getter, Action<T?> setter, T? value) where T : struct
        {
            if (getter() is not null || value is not { } parsed)
            {
                return;
            }

            setter(parsed);
            RecognizedFields++;
        }

        private void ApplyHealth(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            var match = HealthRegex.Match(value);
            if (!match.Success)
            {
                ApplyText(() => HealthLabel, v => HealthLabel = v, value);
                return;
            }

            ApplyText(() => HealthLabel, v => HealthLabel = v, match.Groups["label"].Value.Trim());
            if (int.TryParse(match.Groups["percent"].Value, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var percent))
            {
                ApplyNumber(() => LifeRemainingPercent, v => LifeRemainingPercent = v, percent);
            }
        }

        private static string? NullIfEmpty(string value)
        {
            return value.Length == 0 ? null : value;
        }
    }
}
