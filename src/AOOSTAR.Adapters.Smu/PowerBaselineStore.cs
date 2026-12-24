using System.Globalization;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AOOSTAR.Domain.Power;

namespace AOOSTAR.Adapters.Smu;

/// <summary>
/// 固件基线（SDS v1.2 §8.7.3）：<c>%ProgramData%\AOOSTARController\trust\power-baseline.json</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么独立子目录</b>：<c>%ProgramData%\AOOSTARController</c> 被 <c>VendorToolLock</c> 授权 <c>Users:Modify</c>，
/// 基线放在那里等于让任何本地用户把它改成"用户自己写的值"。<c>trust</c> 子目录在首次使用时收紧为
/// 仅 SYSTEM + Administrators 可写、Users 只读。
/// </para>
/// <para>
/// <b>为什么只捕获一次</b>：覆盖等于把用户改过的值当固件值。只在"从未写过"（pending 为
/// <c>Absent</c> 且文件不存在）时捕获，此后永不更新；<c>capturedAt</c> 供事前/事后判断"是不是已经被人改过"。
/// </para>
/// <para>
/// <b>ACL 收紧是惰性的（构造期不建目录、不改 ACL）</b>：构造一个 store 只是记路径，真正的
/// 「建目录 + 收紧 ACL」发生在第一次读 <see cref="IsTrusted"/> 时。<b>已知偏差</b>：SDS 写的是
/// "目录创建时收紧"；这里把"创建"推迟到"需要判定可信性"，因为捕获本身不需要可信性，
/// 而在构造期就改生产目录 ACL 会让纯读路径（<see cref="TryRead"/>）产生写副作用。
/// </para>
/// <para>
/// <b>ACL 失败不抛、不阻断</b>：<see cref="IsTrusted"/> 变 false，只影响"能否证明非上浮"（§8.8.3），
/// 不退回"信任可篡改文件"。
/// </para>
/// </remarks>
public sealed class PowerBaselineStore : IPowerBaselineStore
{
    private const int SchemaVersion = 1;

    private readonly object _sync = new();

    private bool? _trusted;

    /// <summary>
    /// ACL 收紧探针。生产传 <c>null</c>（用真实实现）；测试注入"无法收紧"以覆盖
    /// `IsTrusted=false` 的降级路径。
    /// </summary>
    /// <remarks>
    /// <b>为什么留这个口子</b>：ACL 失败只发生在非 NTFS / 权限不足的机器上，打包机复现不了。
    /// 没有注入点，"基线不可信 → 恢复降级到 before"这条安全路径就只能靠 370 碰运气验证。
    /// </remarks>
    private readonly Func<string, bool>? _trustProvisioner;

    /// <summary>按路径创建（测试注入临时路径）。</summary>
    /// <param name="path">基线文件完整路径。</param>
    /// <param name="trustProvisioner">ACL 收紧探针；<c>null</c> = 用真实实现。</param>
    /// <exception cref="ArgumentException">路径为空。</exception>
    public PowerBaselineStore(string path, Func<string, bool>? trustProvisioner = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        FilePath = path;
        _trustProvisioner = trustProvisioner;
    }

    /// <summary>旧版单文件路径；仅保留给显式指定路径的兼容调用，生产多机型路径必须用 <see cref="ForMachine"/>。</summary>
    public static PowerBaselineStore Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "AOOSTARController",
        "trust",
        "power-baseline.json"));

    /// <summary>CPU/SKU/BIOS 身份无法确认时的空实现：不读取、也不捕获任何旧机器基线。</summary>
    public static IPowerBaselineStore Unavailable { get; } = new UnavailablePowerBaselineStore();

    /// <summary>按 CPU/SKU/BIOS 身份隔离固件基线；身份变化后不复用旧 CPU 的 SMU 读数。</summary>
    public static PowerBaselineStore ForMachine(string sku, string bios, uint cpuFamily, uint cpuModel)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sku);
        ArgumentException.ThrowIfNullOrWhiteSpace(bios);

        var identity = string.Join("\n",
            sku.Trim().ToUpperInvariant(),
            bios.Trim().ToUpperInvariant(),
            cpuFamily.ToString("X8", CultureInfo.InvariantCulture),
            cpuModel.ToString("X8", CultureInfo.InvariantCulture));
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));

        return new PowerBaselineStore(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "AOOSTARController",
            "trust",
            "machines",
            key,
            "power-baseline.json"));
    }

    /// <summary>基线文件路径。</summary>
    public string FilePath { get; }

    /// <inheritdoc />
    public bool IsTrusted
    {
        get
        {
            lock (_sync)
            {
                return _trusted ??= TryProvisionTrustedDirectory();
            }
        }
    }

    /// <inheritdoc />
    public bool TryRead(out PowerLimitTriple baseline)
    {
        baseline = default;

        string content;
        lock (_sync)
        {
            try
            {
                content = File.ReadAllText(FilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return false;
            }
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!root.TryGetProperty("version", out var version)
                || !version.TryGetInt32(out var schema)
                || schema != SchemaVersion)
            {
                return false;
            }

            if (!TryReadNumber(root, "stapmW", out var stapm)
                || !TryReadNumber(root, "fastW", out var fast)
                || !TryReadNumber(root, "slowW", out var slow))
            {
                return false;
            }

            baseline = new PowerLimitTriple(stapm, fast, slow);
            return true;
        }
        catch (JsonException)
        {
            // 非法 JSON = 没有可信基线（SDS §8.7.3 "缺失/非法 → IsTrusted=false 同口径"）。
            return false;
        }
    }

    /// <inheritdoc />
    public bool TryCaptureOnce(PowerLimitTriple baseline, DateTimeOffset at)
    {
        lock (_sync)
        {
            try
            {
                // 已存在则不覆盖：覆盖等于把用户改过的值当固件值。
                if (File.Exists(FilePath))
                {
                    return false;
                }

                AtomicFile.Write(FilePath, BuildJson(baseline, at));
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return false;
            }
        }
    }

    private static bool TryReadNumber(JsonElement root, string name, out double value)
    {
        value = 0;
        return root.TryGetProperty(name, out var element)
               && element.ValueKind == JsonValueKind.Number
               && element.TryGetDouble(out value);
    }

    private static string BuildJson(PowerLimitTriple baseline, DateTimeOffset at)
    {
        // 字段名与 SDS §8.7.3 的样例一致（stapmW / fastW / slowW / capturedAt）。
        var builder = new StringBuilder();
        builder.Append("{\n");
        builder.Append("  \"version\": ").Append(SchemaVersion.ToString(CultureInfo.InvariantCulture)).Append(",\n");
        builder.Append("  \"stapmW\": ").Append(FormatNumber(baseline.StapmW)).Append(",\n");
        builder.Append("  \"fastW\": ").Append(FormatNumber(baseline.FastW)).Append(",\n");
        builder.Append("  \"slowW\": ").Append(FormatNumber(baseline.SlowW)).Append(",\n");
        builder.Append("  \"capturedAt\": \"")
            .Append(at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture))
            .Append("\"\n");
        builder.Append("}\n");
        return builder.ToString();
    }

    private static string FormatNumber(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>
    /// 建 <c>trust</c> 目录并收紧 ACL：仅 SYSTEM + Administrators 可写，Users 只读。
    /// </summary>
    /// <returns>收紧成功返回 true；任何失败（非 NTFS / 权限不足 / 目录不可用）返回 false，不抛。</returns>
    private bool TryProvisionTrustedDirectory()
    {
        var directory = Path.GetDirectoryName(FilePath);
        if (string.IsNullOrEmpty(directory))
        {
            return false;
        }

        if (_trustProvisioner is { } provisioner)
        {
            try
            {
                return provisioner(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return false;
            }
        }

        try
        {
            Directory.CreateDirectory(directory);

            var info = new DirectoryInfo(directory);
            var security = info.GetAccessControl();

            // 断开继承并清空显式规则：否则继承来的 Users:Modify（ProgramData\AOOSTARController 的既有结论）
            // 会继续生效，"Users 只读"只是纸面结论。
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var rule in security
                         .GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
                         .OfType<FileSystemAccessRule>())
            {
                security.RemoveAccessRuleSpecific(rule);
            }

            var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl,
                inherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl,
                inherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.ReadAndExecute,
                inherit,
                PropagationFlags.None,
                AccessControlType.Allow));

            info.SetAccessControl(security);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PrivilegeNotHeldException
                                       or InvalidOperationException or NotSupportedException
                                       or System.Security.SecurityException or ArgumentException)
        {
            // 只影响"能否证明非上浮"（§8.8.3）：不抛、不阻断，由调用方读 IsTrusted 决定要不要确认。
            return false;
        }
    }
}

internal sealed class UnavailablePowerBaselineStore : IPowerBaselineStore
{
    public bool IsTrusted => false;

    public bool TryRead(out PowerLimitTriple baseline)
    {
        baseline = default;
        return false;
    }

    public bool TryCaptureOnce(PowerLimitTriple baseline, DateTimeOffset at) => false;
}
