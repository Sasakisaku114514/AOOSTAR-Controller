using System.Security.AccessControl;
using System.Security.Principal;

namespace AOOSTAR.Setup;

internal enum InstallPathIssue
{
    None,
    InvalidPath,
    NetworkPath,
    VolumeRoot,
    WindowsDirectory,
    SystemDirectory,
    ProfileDirectory,
    UntrustedParent,
}

internal sealed record InstallPathFacts(
    string VolumeRoot,
    string WindowsRoot,
    string ProgramFilesRoot,
    string ProgramFilesX86Root,
    string ProgramDataRoot,
    IReadOnlyList<string> ProfileRoots,
    bool ParentChainProtected,
    bool NetworkVolume = false);

/// <summary>
/// Install-root and ACL policy shared by Setup and the linked Tools tests.
/// The decision methods only inspect supplied values; the parent-chain reader is the single
/// filesystem adapter and never changes permissions.
/// </summary>
internal static class InstallSecurityPolicy
{
    private static readonly SecurityIdentifier SystemSid = new("S-1-5-18");
    private static readonly SecurityIdentifier AdministratorsSid = new("S-1-5-32-544");
    private static readonly SecurityIdentifier UsersSid = new("S-1-5-32-545");
    private static readonly SecurityIdentifier TrustedInstallerSid =
        new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    // 不使用 Modify/FullControl 这类复合位做“相交”判断：它们包含读/同步位，会把只读 ACE 误判为可写。
    // 只列能改名、删除、改属性或夺取控制权的具体权限；CreateFiles/CreateDirectories 不能改名现有子项。
    private const FileSystemRights UnsafeParentRights =
        FileSystemRights.Delete |
        FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.WriteAttributes |
        FileSystemRights.WriteExtendedAttributes |
        FileSystemRights.ChangePermissions |
        FileSystemRights.TakeOwnership;

    public static InstallPathIssue EvaluateLocation(string normalizedPath, InstallPathFacts facts)
    {
        if (!Path.IsPathFullyQualified(normalizedPath))
        {
            return InstallPathIssue.InvalidPath;
        }
        if (normalizedPath.StartsWith(@"\\", StringComparison.Ordinal) || facts.NetworkVolume)
        {
            return InstallPathIssue.NetworkPath;
        }

        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(normalizedPath));
        if (Same(full, facts.VolumeRoot))
        {
            return InstallPathIssue.VolumeRoot;
        }
        if (SameOrInside(full, facts.WindowsRoot))
        {
            return InstallPathIssue.WindowsDirectory;
        }
        if (Same(full, facts.ProgramFilesRoot) ||
            Same(full, facts.ProgramFilesX86Root) ||
            Same(full, facts.ProgramDataRoot))
        {
            return InstallPathIssue.SystemDirectory;
        }
        if (facts.ProfileRoots.Any(root => !string.IsNullOrWhiteSpace(root) && SameOrInside(full, root)))
        {
            return InstallPathIssue.ProfileDirectory;
        }

        return facts.ParentChainProtected ? InstallPathIssue.None : InstallPathIssue.UntrustedParent;
    }

    /// <summary>
    /// Every existing ancestor must be a non-reparse directory owned by a privileged principal,
    /// with no non-privileged allow ACE that can rename/delete the subtree or take ownership.
    /// Read/create-child permissions are not enough to rename an existing child and are allowed.
    /// </summary>
    public static bool IsParentChainProtected(string fullPath)
    {
        try
        {
            if (Directory.Exists(fullPath) && HasReparsePoint(fullPath))
            {
                return false;
            }

            string? probe = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(fullPath));
            while (!string.IsNullOrEmpty(probe) && !Directory.Exists(probe))
            {
                probe = Path.GetDirectoryName(probe);
            }
            if (string.IsNullOrEmpty(probe))
            {
                return false;
            }

            for (DirectoryInfo? dir = new(probe); dir is not null; dir = dir.Parent)
            {
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }

                DirectorySecurity security = dir.GetAccessControl(
                    AccessControlSections.Owner | AccessControlSections.Access);
                if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner ||
                    !IsPrivilegedOwner(owner))
                {
                    return false;
                }

                foreach (FileSystemAccessRule rule in security.GetAccessRules(
                    includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
                {
                    // A drive root cannot itself be renamed or removed. DELETE_CHILD and
                    // ACL takeover still let a principal replace the protected install directory.
                    if (dir.Parent is null && (rule.FileSystemRights &
                        (FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions |
                         FileSystemRights.TakeOwnership)) == 0) continue;
                    if (IsUnsafeParentAllow(rule))
                    {
                        return false;
                    }
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   System.Security.SecurityException or ArgumentException or
                                   NotSupportedException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    public static bool IsUnsafeParentAllow(FileSystemAccessRule rule) =>
        rule.AccessControlType == AccessControlType.Allow &&
        !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly) &&
        !IsPrivilegedOwner(rule.IdentityReference as SecurityIdentifier) &&
        ((rule.FileSystemRights & UnsafeParentRights) != 0 ||
         rule.FileSystemRights == FileSystemRights.FullControl);

    public static bool IsPrivilegedOwner(SecurityIdentifier? sid) =>
        sid is not null && (SameSid(sid, SystemSid) || SameSid(sid, AdministratorsSid) ||
                            SameSid(sid, TrustedInstallerSid));

    /// <summary>
    /// Approved install-tree DACL: SYSTEM/Administrators have full control; Users can only
    /// read/execute so the unelevated UI remains launchable. Any extra or writable Users ACE fails.
    /// </summary>
    public static bool IsApprovedInstallAcl(
        SecurityIdentifier owner, IEnumerable<FileSystemAccessRule> rules, bool isDirectory)
    {
        if (!IsPrivilegedOwner(owner))
        {
            return false;
        }

        InheritanceFlags inheritance = isDirectory
            ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit
            : InheritanceFlags.None;
        var expected = new Dictionary<string, (FileSystemRights Rights, InheritanceFlags Inheritance)>
        {
            [SystemSid.Value] = (FileSystemRights.FullControl, inheritance),
            [AdministratorsSid.Value] = (FileSystemRights.FullControl, inheritance),
            // FileSystemAccessRule 在 Windows 上会自动补 Synchronize；它不授予写权限，必须纳入期望值。
            [UsersSid.Value] = (FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize, inheritance),
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.AccessControlType != AccessControlType.Allow ||
                rule.IdentityReference is not SecurityIdentifier sid ||
                !expected.TryGetValue(sid.Value, out var want) ||
                !seen.Add(sid.Value) ||
                rule.FileSystemRights != want.Rights ||
                rule.InheritanceFlags != want.Inheritance ||
                rule.PropagationFlags != PropagationFlags.None)
            {
                return false;
            }
        }

        return seen.Count == expected.Count;
    }

    private static bool HasReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool Same(string left, string right)
    {
        string normalizedLeft = Normalize(left);
        string normalizedRight = Normalize(right);
        return normalizedLeft.Length > 0 && normalizedRight.Length > 0 &&
               string.Equals(normalizedLeft, normalizedRight, StringComparison.OrdinalIgnoreCase);
    }

    private static bool SameOrInside(string path, string root)
    {
        string normalizedRoot = Normalize(root);
        if (normalizedRoot.Length == 0)
        {
            return false;
        }

        string normalizedPath = Normalize(path);
        return Same(normalizedPath, normalizedRoot) ||
               normalizedPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string path) =>
        string.IsNullOrWhiteSpace(path)
            ? ""
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool SameSid(SecurityIdentifier left, SecurityIdentifier right) =>
        left.Value.Equals(right.Value, StringComparison.Ordinal);
}
