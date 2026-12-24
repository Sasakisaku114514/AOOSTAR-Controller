#if GLFIP_DEVCONNECT
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace AOOSTAR.Infrastructure.Security;

/// <summary>
/// devToken 文件 ACL 检查抽象（SDS §4.4.6：<c>Users</c> 无读权限；实现另外拒绝写/删/改权限）。
/// </summary>
/// <remarks>
/// 抽象出来是为了让"一次性 + 定长比较"这套逻辑能在<b>普通用户权限</b>下被测试：
/// 真实 ACL 检查需要能读安全描述符、并且测试环境不一定有 SYSTEM/Administrators 的明确 ACE。
/// 生产实现 = <see cref="WindowsDevTokenAclChecker"/>。
/// </remarks>
public interface IDevTokenAclChecker
{
    /// <summary>该文件的 ACL 是否满足"只有 SYSTEM 与 Administrators 持有有效权限"。</summary>
    /// <param name="path">文件路径。</param>
    /// <param name="error">不满足时的原因；满足时为 <c>null</c>。</param>
    bool IsSecure(string path, out string? error);
}

/// <summary>
/// 开发通道的一次性令牌（SDS §4.4.6，<b>只在开发构建存在</b>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>语义</b>：不是"文件存在即放行"，而是客户端必须在 <c>hello.args</c> 里提交 base64(32B)，
/// 服务端读出文件内容做<b>定长时间比较</b>，通过后<b>立即删除文件</b>。因此：
/// </para>
/// <list type="bullet">
/// <item>重放同一个 token 必然失败（文件没了）；</item>
/// <item>提交错误 token 不会消耗掉文件（避免普通用户用错误 token 做 DoS）；</item>
/// <item>比较用 <see cref="CryptographicOperations.FixedTimeEquals(ReadOnlySpan{byte}, ReadOnlySpan{byte})"/>，
/// 不泄漏"前几位对了"这种信息。</item>
/// </list>
/// <para>
/// <b>不做什么</b>：不调 <c>GetNamedPipeClientProcessId</c>、不校验镜像签名与命令行——那些是 M4 的事，
/// 本类型只负责"令牌本身"这一环，保持纯逻辑可测。
/// </para>
/// <para>
/// <b>并发</b>：进程内用私有锁串行；跨进程靠 <see cref="FileShare.Delete"/> 独占读
/// （只共享 delete，不共享 read ⇒ 别人打不开，我们仍能删）。
/// </para>
/// </remarks>
public sealed class DevToken
{
    /// <summary>令牌字节数（固定 32 字节，SDS §4.4.6）。</summary>
    public const int TokenSizeBytes = 32;

    /// <summary>安装目录下的约定文件名。</summary>
    public const string DefaultFileName = "AOOSTAR.devtoken";

    private readonly object _sync = new();
    private readonly string _path;
    private readonly IDevTokenAclChecker _aclChecker;

    private DevToken(string path, IDevTokenAclChecker aclChecker)
    {
        _path = path;
        _aclChecker = aclChecker;
    }

    /// <summary>令牌文件路径（规范化后）。</summary>
    public string TokenFilePath => _path;

    /// <summary>
    /// 生成新令牌并写盘（部署脚本用；文件名建议 <see cref="DefaultFileName"/>）。
    /// </summary>
    /// <param name="path">令牌文件路径。</param>
    /// <param name="aclChecker">ACL 校验器。</param>
    /// <param name="token">生成的 32 字节令牌（调用方通过受控渠道交给客户端）。</param>
    /// <exception cref="InvalidOperationException">文件已存在、写失败，或写完后 ACL 不满足要求（文件会被删除）。</exception>
    public static DevToken Create(string path, IDevTokenAclChecker aclChecker, out byte[] token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(aclChecker);

        var fullPath = Path.GetFullPath(path);

        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        token = new byte[TokenSizeBytes];
        RandomNumberGenerator.Fill(token);

        WriteExclusive(fullPath, token);

        if (!aclChecker.IsSecure(fullPath, out var aclError))
        {
            TryDelete(fullPath);
            throw new InvalidOperationException(
                $"devToken 文件 ACL 不满足要求（{aclError}），已删除：{fullPath}");
        }

        return new DevToken(fullPath, aclChecker);
    }

    /// <summary>生成新令牌并写盘（不需要原始令牌值时使用）。</summary>
    public static DevToken Create(string path, IDevTokenAclChecker aclChecker) =>
        Create(path, aclChecker, out _);

    /// <summary>打开一个已存在的令牌文件（服务端启动时调用）。</summary>
    public static DevToken Open(string path, IDevTokenAclChecker aclChecker)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(aclChecker);

        return new DevToken(Path.GetFullPath(path), aclChecker);
    }

    /// <summary>
    /// 校验并消耗令牌。<b>成功即删除文件</b>（一次性）。
    /// </summary>
    /// <param name="submittedBase64">客户端提交的 base64 字符串（32 字节）。</param>
    /// <param name="error">失败原因；成功时为 <c>null</c>。</param>
    /// <returns>通过并已删除文件 → <c>true</c>；其余一切情况 → <c>false</c>。</returns>
    /// <remarks>
    /// 失败原因会写审计（<c>AttemptedDevConnect</c>），但<b>不得回显给客户端</b>——
    /// 区分"文件不存在"与"值不对"等于给出爆破反馈。调用方统一返回 <c>Unauthorized</c>。
    /// </remarks>
    public bool TryConsume(string? submittedBase64, out string? error)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(submittedBase64))
        {
            error = "没有提交 devToken";
            return false;
        }

        Span<byte> submitted = stackalloc byte[64];
        if (!Convert.TryFromBase64String(submittedBase64, submitted, out var submittedLength))
        {
            error = "devToken 不是合法 base64";
            return false;
        }

        if (submittedLength != TokenSizeBytes)
        {
            error = $"devToken 长度必须是 {TokenSizeBytes} 字节，实际 {submittedLength}";
            return false;
        }

        lock (_sync)
        {
            if (!File.Exists(_path))
            {
                error = "devToken 文件不存在（可能已被使用）";
                return false;
            }

            if (!_aclChecker.IsSecure(_path, out var aclError))
            {
                error = $"devToken 文件 ACL 不满足要求：{aclError}";
                return false;
            }

            byte[] stored;
            try
            {
                using var stream = new FileStream(
                    _path,
                    FileMode.Open,
                    FileAccess.Read,
                    // 只共享 delete：别人（含另一个服务实例之外的进程）打不开读句柄，
                    // 我们自己仍能删除——避免"读取后、删除前"被第二个调用者消费两次。
                    FileShare.Delete);

                if (stream.Length != TokenSizeBytes)
                {
                    error = $"devToken 文件长度异常（{stream.Length} 字节）";
                    return false;
                }

                stored = new byte[TokenSizeBytes];
                stream.ReadExactly(stored);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = $"devToken 文件读取失败：{ex.Message}";
                return false;
            }

            try
            {
                if (!CryptographicOperations.FixedTimeEquals(stored, submitted[..TokenSizeBytes]))
                {
                    error = "devToken 不匹配";
                    return false;
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(stored);
            }

            // 通过后必须落地删除；删不掉就等于还能被重放，按失败处理。
            try
            {
                File.Delete(_path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = $"devToken 校验通过但无法删除（拒绝重放）：{ex.Message}";
                return false;
            }

            return true;
        }
    }

    private static void WriteExclusive(string path, byte[] token)
    {
        try
        {
            // 创建时就把 ACL 钉死，不留"先按继承权限建文件、再收紧"的窗口。
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl,
                AccessControlType.Allow));

            using var stream = FileSystemAclExtensions.Create(
                new FileInfo(path),
                FileMode.CreateNew,
                FileSystemRights.FullControl,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.None,
                security);

            stream.Write(token);
            stream.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            TryDelete(path);
            throw new InvalidOperationException($"写入 devToken 失败：{ex.Message}", ex);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 清理失败不掩盖原始错误。
        }
    }
}

/// <summary>
/// 生产 ACL 校验：只有 SYSTEM 与 Administrators 允许持有<b>任何有效权限</b>，且 ACL 不得继续继承父目录。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不能只查"读"：</b>devToken 是"文件内容 == 唯一凭据"的模型，
/// 任何能<b>替换</b>文件（<c>WriteData</c> / <c>AppendData</c> / <c>Delete</c>）或<b>改写它的 ACL</b>
/// （<c>ChangePermissions</c> / <c>TakeOwnership</c>）的身份，都能先把 token 换成自己知道的值，
/// 再以"合法客户端"身份通过定长比较——不需要读到原值。只查读权限会漏掉这条更短的攻击路径。
/// </para>
/// <para>
/// <b>反向枚举而不是正向白名单</b>：任何"非 SYSTEM / 非 Administrators"的允许 ACE 都判失败，
/// 包括 <c>Users</c>、<c>Everyone</c>、<c>Authenticated Users</c>、<c>INTERACTIVE</c> 以及某个具体用户 SID。
/// 正向只查 <c>Users</c> 会漏掉"安装脚本顺手给当前用户授了权限"这类真实事故。
/// </para>
/// </remarks>
public sealed class WindowsDevTokenAclChecker : IDevTokenAclChecker
{
    /// <summary>危险权限集合：能读、能改、能删、能改 ACL 的都算。</summary>
    private const FileSystemRights DangerousRights =
        FileSystemRights.ReadData
        | FileSystemRights.ReadAttributes
        | FileSystemRights.ReadExtendedAttributes
        | FileSystemRights.ReadPermissions
        | FileSystemRights.WriteData
        | FileSystemRights.AppendData
        | FileSystemRights.WriteAttributes
        | FileSystemRights.WriteExtendedAttributes
        | FileSystemRights.Delete
        | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.ChangePermissions
        | FileSystemRights.TakeOwnership;

    /// <inheritdoc />
    public bool IsSecure(string path, out string? error)
    {
        try
        {
            var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);

            if (!security.AreAccessRulesProtected)
            {
                error = "ACL 仍在继承父目录权限（未设置保护）";
                return false;
            }

            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

            foreach (FileSystemAccessRule rule in security.GetAccessRules(
                         includeExplicit: true,
                         includeInherited: true,
                         targetType: typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow)
                {
                    continue;
                }

                if ((rule.FileSystemRights & DangerousRights) == 0)
                {
                    continue;
                }

                if (rule.IdentityReference is not SecurityIdentifier sid)
                {
                    error = "ACL 中存在无法识别的身份";
                    return false;
                }

                if (!sid.Equals(systemSid) && !sid.Equals(adminsSid))
                {
                    error = $"非特权身份 {sid} 拥有有效权限（{rule.FileSystemRights & DangerousRights}）";
                    return false;
                }
            }

            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            error = $"读取 ACL 失败：{ex.Message}";
            return false;
        }
    }
}
#endif
