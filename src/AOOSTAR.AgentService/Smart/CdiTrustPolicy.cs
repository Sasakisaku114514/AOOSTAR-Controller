using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using AOOSTAR.Infrastructure.Ipc;

namespace AOOSTAR.AgentService.Smart;

/// <summary>CDI 执行信任检查的结论。</summary>
/// <param name="IsTrusted">是否允许执行。</param>
/// <param name="Reason">固定原因标识（进审计，不含路径或异常消息）。</param>
/// <param name="SignerSubject">校验成功时的签名者 CN；失败时可为空。</param>
public sealed record CdiTrustResult(bool IsTrusted, string Reason, string? SignerSubject = null);

/// <summary>
/// 运行目录权限与可执行文件签名策略。抽成端口让 Runner 单测使用自制二进制，
/// 生产路径始终选择 <see cref="WindowsCdiTrustPolicy"/>。
/// </summary>
public interface ICdiTrustPolicy
{
    /// <summary>在复制任何文件前收紧运行目录 ACL。</summary>
    void PrepareRuntimeDirectory(string runDirectory);

    /// <summary>校验来源/运行目录可信，并用 WinVerifyTrust 校验 exe 的真实签名者。</summary>
    CdiTrustResult Validate(string executablePath, string runDirectory, string sourceDirectory);
}

/// <summary>
/// Windows 生产策略：运行目录只允许服务身份/系统/管理员写，来源不接受普通用户写权限，
/// 可执行文件必须同时具有有效 Authenticode 信任链与内置 CDI 签名证书的精确指纹。
/// </summary>
/// <remarks>
/// 非 Windows 一律 fail-closed。WinVerifyTrust 不持有文件流；Runner 在它成功后立即启动，
/// 避免“校验时持锁导致 CDI 无法读取”以及检查到使用之间的额外 IO 窗口。
/// </remarks>
public sealed class WindowsCdiTrustPolicy : ICdiTrustPolicy
{
    private const FileSystemRights WriteRights =
        FileSystemRights.WriteData | FileSystemRights.CreateFiles | FileSystemRights.AppendData
        | FileSystemRights.CreateDirectories | FileSystemRights.WriteAttributes
        | FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete
        | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions
        | FileSystemRights.TakeOwnership;

    private static readonly Lazy<SecurityIdentifier[]> TrustedIdentities = new(() =>
    [
        WindowsIdentity.GetCurrent().User!,
        new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
        new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
        new SecurityIdentifier("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"),
    ]);

    private readonly Func<bool> _isWindows;

    /// <summary>生产构造；平台判定可注入仅用于覆盖非 Windows 的 fail-closed 策略。</summary>
    public WindowsCdiTrustPolicy() : this(OperatingSystem.IsWindows)
    {
    }

    internal WindowsCdiTrustPolicy(Func<bool> isWindows) => _isWindows = isWindows;

    /// <summary>真机有效签名者的实际 CN（SDS v0.3 原写法 Crystal Dew World 已证伪）。</summary>
    public const string ExpectedSignerCommonName = "CrystalMark Inc.";

    /// <summary>内置 CDI 9.7.2 签名证书的 SHA-1 指纹；与固定 exe 哈希一起锁定发布来源。</summary>
    public const string ExpectedSignerThumbprint = "AEDECD29C5EEECB55F96D97650E7ECDF5B1C3BE5";

    /// <inheritdoc />
    public void PrepareRuntimeDirectory(string runDirectory)
    {
        if (!_isWindows())
        {
            return;
        }

        var serviceSid = WindowsIdentity.GetCurrent().User!;
        SecurityIdentifier[] trusted =
        [
            serviceSid,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
        ];

        HardenDirectory(new DirectoryInfo(runDirectory), trusted, serviceSid);
        foreach (var directory in Directory.EnumerateDirectories(runDirectory, "*", SearchOption.AllDirectories))
        {
            HardenDirectory(new DirectoryInfo(directory), trusted, serviceSid);
        }

        foreach (var file in Directory.EnumerateFiles(runDirectory, "*", SearchOption.AllDirectories))
        {
            HardenFile(new FileInfo(file), trusted, serviceSid);
        }
    }

    private static void HardenDirectory(
        DirectoryInfo info,
        IEnumerable<SecurityIdentifier> trusted,
        SecurityIdentifier owner)
    {
        var security = info.GetAccessControl();
        security.SetOwner(owner);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        RemoveExplicitRules(security);
        AddTrustedRules(security, trusted, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
        info.SetAccessControl(security);
    }

    private static void HardenFile(FileInfo info, IEnumerable<SecurityIdentifier> trusted, SecurityIdentifier owner)
    {
        var security = info.GetAccessControl();
        security.SetOwner(owner);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        RemoveExplicitRules(security);
        AddTrustedRules(security, trusted, InheritanceFlags.None);
        info.SetAccessControl(security);
    }

    private static void RemoveExplicitRules(FileSystemSecurity security)
    {
        foreach (var rule in security.GetAccessRules(true, includeInherited: false, typeof(SecurityIdentifier))
                     .OfType<FileSystemAccessRule>())
        {
            security.RemoveAccessRuleSpecific(rule);
        }
    }

    private static void AddTrustedRules(
        FileSystemSecurity security,
        IEnumerable<SecurityIdentifier> trusted,
        InheritanceFlags inheritance)
    {
        foreach (var sid in trusted.Distinct())
        {
            security.AddAccessRule(new FileSystemAccessRule(
                sid,
                FileSystemRights.FullControl,
                inheritance,
                PropagationFlags.None,
                AccessControlType.Allow));
        }
    }

    /// <inheritdoc />
    public CdiTrustResult Validate(string executablePath, string runDirectory, string sourceDirectory)
    {
        if (!_isWindows())
        {
            return new CdiTrustResult(false, "trust-unsupported-platform");
        }

        if (!IsRuntimeDirectoryProtected(runDirectory))
        {
            return new CdiTrustResult(false, "run-directory-acl-untrusted");
        }

        if (!IsSourceDirectoryTrusted(sourceDirectory))
        {
            return new CdiTrustResult(false, "tool-source-acl-untrusted");
        }

        return VerifySignature(executablePath);
    }

    /// <summary>签名证书指纹必须精确匹配；不接受名称包含或同 CN 的替代证书。</summary>
    internal static bool IsExpectedSignerThumbprint(string? signerThumbprint) =>
        string.Equals(signerThumbprint, ExpectedSignerThumbprint, StringComparison.OrdinalIgnoreCase);

    internal static bool IsRuntimeDirectoryProtected(string runDirectory)
    {
        try
        {
            return IsProtectedTree(new DirectoryInfo(runDirectory), requireProtection: true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException
                                   or InvalidOperationException or NotSupportedException)
        {
            return false;
        }
    }

    internal static bool IsSourceDirectoryTrusted(string sourceDirectory)
    {
        try
        {
            return IsProtectedTree(new DirectoryInfo(sourceDirectory), requireProtection: false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException
                                   or InvalidOperationException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsProtectedTree(DirectoryInfo root, bool requireProtection)
    {
        if (!IsTrustedSecurity(root.GetAccessControl(), requireProtection))
        {
            return false;
        }

        foreach (var directory in Directory.EnumerateDirectories(root.FullName, "*", SearchOption.AllDirectories))
        {
            if (!IsTrustedSecurity(new DirectoryInfo(directory).GetAccessControl(), requireProtection))
            {
                return false;
            }
        }

        foreach (var file in Directory.EnumerateFiles(root.FullName, "*", SearchOption.AllDirectories))
        {
            if (!IsTrustedSecurity(new FileInfo(file).GetAccessControl(), requireProtection))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsTrustedSecurity(FileSystemSecurity security, bool requireProtection) =>
        (!requireProtection || security.AreAccessRulesProtected)
        && !IsUntrustedIdentity(security.GetOwner(typeof(SecurityIdentifier)))
        && !HasUntrustedWriteRule(security);

    private static bool IsUntrustedIdentity(IdentityReference? identity) =>
        identity is not SecurityIdentifier sid || !TrustedIdentities.Value.Any(sid.Equals);

    private static bool HasUntrustedWriteRule(FileSystemSecurity security)
    {
        return security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>()
            .Any(rule => rule.AccessControlType == AccessControlType.Allow
                && !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)
                && (rule.FileSystemRights & WriteRights) != 0
                && IsUntrustedIdentity(rule.IdentityReference));
    }

    private static CdiTrustResult VerifySignature(string executablePath)
    {
        if (!File.Exists(executablePath))
        {
            return new CdiTrustResult(false, "authenticode-file-missing");
        }

        try
        {
            var result = new WinVerifyTrustVerifier().Verify(executablePath, fileHandle: null);
            if (!result.Verified)
            {
                return new CdiTrustResult(false, "authenticode-invalid:0x" + result.Win32Error.ToString("X8"));
            }

            return IsExpectedSignerThumbprint(result.SignerThumbprint)
                ? new CdiTrustResult(true, "ok", ExpectedSignerCommonName)
                : new CdiTrustResult(false, "authenticode-signer-mismatch");
        }
        catch (Exception ex) when (ex is CryptographicException or IOException
                                   or UnauthorizedAccessException or ArgumentException)
        {
            return new CdiTrustResult(false, "authenticode-read-failed:" + ex.GetType().Name);
        }
    }
}
