using System.Globalization;
using System.Text;
using System.Text.Json;
using AOOSTAR.Domain.Power;

namespace AOOSTAR.Infrastructure.Power;

/// <summary>
/// 档位偏好的机器级存储（SDS v1.2 §8.6）：<c>%ProgramData%\AOOSTARController\power-preset.json</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是机器级</b>：功耗是硬件状态，一台机器一份；开机自动恢复由服务（SYSTEM）执行，
/// 读不到用户目录。
/// </para>
/// <para>
/// <b>为什么原子替换</b>：与 pending / 固件基线同一纪律——原地截断重写的窗口里进程被杀，
/// 会留下半份 JSON，下次启动"读不出"与"没写过"无法区分。偏好文件坏了的代价虽然小
/// （按无记录处理），但修复方式应当一致：临时文件 → flush → 替换。
/// </para>
/// <para>
/// <b>为什么自备原子写而不用 <c>AOOSTAR.Adapters.Smu.AtomicFile</c></b>：那是适配器程序集的
/// internal 类型，Infrastructure 不引用 Adapters（层次方向相反）。约 40 行的写序复制
/// 换取层次不倒挂，值得；两边语义（同目录临时文件、WriteThrough、File.Replace）保持一致。
/// </para>
/// </remarks>
public sealed class PowerPresetStore : IPowerPresetStore
{
    /// <summary>
    /// 文件版本（<b>新增 <c>custom</c> 不升版本</b>）。
    /// </summary>
    /// <remarks>
    /// 升版本会让旧程序把整条偏好判成"版本不支持"——降级即失去开机恢复；
    /// 不升的代价是旧程序写回时丢掉 <c>custom</c>（已知的降级限制，见设计 §10）。
    /// 两害相权：丢掉自定义只损失一条偏好，判非法会让"只改过开关"的用户连开关一起丢。
    /// </remarks>
    private const int SchemaVersion = 1;

    private readonly object _sync = new();

    /// <summary>按路径创建（测试注入临时路径）。</summary>
    /// <exception cref="ArgumentException">路径为空。</exception>
    public PowerPresetStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        FilePath = path;
    }

    /// <summary>生产路径：<c>%ProgramData%\AOOSTARController\power-preset.json</c>。</summary>
    public static PowerPresetStore Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "AOOSTARController",
        "power-preset.json"));

    /// <summary>偏好文件路径。</summary>
    public string FilePath { get; }

    /// <inheritdoc />
    /// <remarks>
    /// 四态判定口径见 <see cref="PowerPresetReadStatus"/>：<b>读不出来（含未知版本）绝不等于没写过</b>，
    /// 因为写路径会据此决定"要不要覆盖"。
    /// </remarks>
    public PowerPresetReadResult Read()
    {
        string content;
        lock (_sync)
        {
            try
            {
                content = File.ReadAllText(FilePath);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // 目录都没有 = 从没写过；Exists 之后被删的竞态也落在这里（同 §8.7.2 的 Absent 判据）。
                return new PowerPresetReadResult(PowerPresetReadStatus.Missing, null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // 文件在、但读不出来（共享冲突 / ACL / IO）：与"没写过"必须分开，否则写路径会用缺省值覆盖它。
                return new PowerPresetReadResult(PowerPresetReadStatus.Unreadable, null);
            }
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Invalid();
            }

            // 版本：缺失或不是整数 → 内容坏（Invalid）；是整数但不是 1 → 未知版本（Unreadable）。
            // 后者可能是更高版本写的，字段我们看不懂——覆盖它等于整份抹掉未来版本的设置。
            if (!root.TryGetProperty("version", out var version) || !version.TryGetInt32(out var schema))
            {
                return Invalid();
            }

            if (schema != SchemaVersion)
            {
                return new PowerPresetReadResult(PowerPresetReadStatus.Unreadable, null);
            }

            // preset 允许缺失/null（settings-only 记录）；出现但类型不对 → 非法。
            string? preset = null;
            if (root.TryGetProperty("preset", out var presetElement))
            {
                if (presetElement.ValueKind == JsonValueKind.String)
                {
                    preset = presetElement.GetString();
                }
                else if (presetElement.ValueKind != JsonValueKind.Null)
                {
                    return Invalid();
                }
            }

            // autoApplyOnBoot 缺失按 true（§8.6 读取规则）；出现但不是布尔 → 非法。
            var autoApply = true;
            if (root.TryGetProperty("autoApplyOnBoot", out var autoApplyElement))
            {
                if (autoApplyElement.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    autoApply = autoApplyElement.GetBoolean();
                }
                else
                {
                    return Invalid();
                }
            }

            if (!root.TryGetProperty("updatedAt", out var updatedAtElement)
                || updatedAtElement.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(
                    updatedAtElement.GetString(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var updatedAt))
            {
                return Invalid();
            }

            // custom 允许缺失/null（旧文件、settings-only、档位记录）。
            // 出现就必须是一条齐全且自洽的三元组：缺字段/非数/0/负数/非有限/倒挂 → 整条记录非法。
            PowerLimitTriple? custom = null;
            if (root.TryGetProperty("custom", out var customElement)
                && customElement.ValueKind != JsonValueKind.Null)
            {
                if (!TryReadCustom(customElement, out var triple))
                {
                    return Invalid();
                }

                custom = triple;
            }

            // 互斥（§2.1）：档位名与自定义三元组不能同时存在——一条记录只能描述一个现场，
            // 两个都写会让"下次开机恢复到哪一个"变成实现细节。
            if (preset is not null && custom is not null)
            {
                return Invalid();
            }

            return new PowerPresetReadResult(
                PowerPresetReadStatus.Ok,
                new PowerPresetRecord(preset, autoApply, updatedAt, custom));
        }
        catch (JsonException)
        {
            // 坏 JSON 属于"内容非法"，可以覆盖自愈——与"读不出来"是两件事。
            return Invalid();
        }
        catch (FormatException)
        {
            return Invalid();
        }
    }

    /// <inheritdoc />
    public PowerPresetRecord? TryRead() => Read().Record;

    /// <summary>内容非法（可覆盖自愈）的统一出口。</summary>
    private static PowerPresetReadResult Invalid() =>
        new(PowerPresetReadStatus.Invalid, null);

    /// <inheritdoc />
    public bool TryWrite(PowerPresetRecord record)
    {
        lock (_sync)
        {
            try
            {
                AtomicWrite(FilePath, BuildJson(record));
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // 偏好写失败不抛（端口契约）：调用方只依赖返回值留审计。
                return false;
            }
        }
    }

    /// <summary>
    /// 解析并校验 <c>custom</c> 对象（§2.2）：三分量齐全、有限、&gt; 0、<c>STAPM ≤ SLOW ≤ FAST</c>。
    /// </summary>
    /// <remarks>
    /// <b>不设绝对上下限</b>：可写窗口由机型硬夹决定（当前 30–70 W），读侧再写一套区间会变成两套真相——
    /// 1 W 的记录能过读侧却被门拒，看起来像"恢复了但失败"；未来大功率机型还会被误判成记录非法。
    /// 越界值交给门拒绝，这里只挡"物理上讲不通"的值。
    /// </remarks>
    private static bool TryReadCustom(JsonElement element, out PowerLimitTriple triple)
    {
        triple = default;

        if (element.ValueKind != JsonValueKind.Object
            || !TryReadWatts(element, "stapmW", out var stapm)
            || !TryReadWatts(element, "fastW", out var fast)
            || !TryReadWatts(element, "slowW", out var slow))
        {
            return false;
        }

        // 单调性与 PowerPreset 的构造期不变量同口径：倒挂的三元组写下去会被 provider 拒，
        // 但它先会成为"可恢复目标"，让每次开机都白失败一次。
        if (stapm > slow || slow > fast)
        {
            return false;
        }

        triple = new PowerLimitTriple(stapm, fast, slow);
        return true;
    }

    /// <summary>读一个瓦数字段：必须是数字、有限且 &gt; 0。</summary>
    private static bool TryReadWatts(JsonElement element, string name, out double value)
    {
        value = 0;

        if (!element.TryGetProperty(name, out var property)
            || property.ValueKind != JsonValueKind.Number
            || !property.TryGetDouble(out value))
        {
            return false;
        }

        // IsFinite 挡住 NaN/±Infinity（JSON 文本表达不出，但 double 语义上仍要挡）；
        // 与 0 的比较同时排除 0 与负数。
        return double.IsFinite(value) && value > 0;
    }

    private static string BuildJson(PowerPresetRecord record)
    {
        var builder = new StringBuilder();
        builder.Append("{\n");
        builder.Append("  \"version\": ").Append(SchemaVersion.ToString(CultureInfo.InvariantCulture)).Append(",\n");
        builder.Append("  \"preset\": ")
            .Append(record.Preset is { } preset
                ? JsonSerializer.Serialize(preset)
                : "null")
            .Append(",\n");

        // 自定义三元组只在非空时出现：旧版本读这份文件时看不到未知字段，
        // 且 settings-only / 档位记录的文件形态与旧版逐字节一致（降级不会因格式被判非法）。
        if (record.Custom is { } custom)
        {
            builder.Append("  \"custom\": { \"stapmW\": ").Append(FormatWatts(custom.StapmW))
                .Append(", \"fastW\": ").Append(FormatWatts(custom.FastW))
                .Append(", \"slowW\": ").Append(FormatWatts(custom.SlowW))
                .Append(" },\n");
        }

        builder.Append("  \"autoApplyOnBoot\": ").Append(record.AutoApplyOnBoot ? "true" : "false").Append(",\n");
        builder.Append("  \"updatedAt\": \"")
            .Append(record.UpdatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture))
            .Append("\"\n");
        builder.Append("}\n");
        return builder.ToString();
    }

    /// <summary>瓦数写盘格式：不变文化 + 最短可往返表示（<c>45</c> 不写成 <c>45.0</c>，与样例一致）。</summary>
    private static string FormatWatts(double value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// 原子替换写（与 <c>AOOSTAR.Adapters.Smu.AtomicFile</c> 同一写序，见类型注释的层次说明）。
    /// </summary>
    private static void AtomicWrite(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // 临时文件放同目录：跨卷时 File.Replace 会失败，同目录保证同一卷。
        var temp = path + ".tmp";
        var moved = false;
        try
        {
            using (var stream = new FileStream(
                       temp,
                       FileMode.Create,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 4096,
                       FileOptions.WriteThrough))
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(path))
            {
                File.Replace(temp, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, path);
            }

            moved = true;
        }
        finally
        {
            if (!moved)
            {
                TryDelete(temp);
            }
        }
    }

    /// <summary>尽力删除临时文件（不掩盖调用方正在处理的真实异常）。</summary>
    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 清理失败不影响判定：下一次写用 FileMode.Create 覆盖同名临时文件。
        }
    }
}
