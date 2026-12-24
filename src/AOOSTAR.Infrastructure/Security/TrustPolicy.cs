namespace AOOSTAR.Infrastructure.Security;

/// <summary>
/// 信任锚（SDS §4.4.6）：安装根、允许的证书指纹、允许的镜像哈希。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么路径判定不能直接 <c>StartsWith</c>：</b>
/// <c>C:\Program Files\AOOSTARControllerEvil\x.exe</c> 以 <c>C:\Program Files\AOOSTARController</c> 开头，字符串前缀比较会放行一个
/// <b>完全不在安装目录里</b>的可执行文件——这正是"占坑伪造服务端/客户端"的第一步。
/// 因此判定按<b>路径分段</b>比较（段数 ≥ 根段数，且逐段相等）。
/// </para>
/// <para>
/// <b>规范化顺序（先收紧再比较）</b>：
/// </para>
/// <list type="number">
/// <item>拒绝 UNC（<c>\\server\share</c>）与设备路径（<c>\\?\</c>、<c>\\.\</c>）——
/// 设备路径能绕开所有基于路径的检查，且 IPC 客户端镜像不该出现在那里。</item>
/// <item>拒绝非完全限定路径（<c>foo\bar</c>、<c>C:foo</c>）：相对路径的展开依赖当前目录，不可复现。</item>
/// <item><see cref="Path.GetFullPath(string)"/> 折叠 <c>.</c>/<c>..</c> 与重复分隔符。</item>
/// <item>存在时解析重解析点（junction / symlink）到最终目标：安装目录里的链接指向外部 ⇒
/// "在安装目录下"这个结论就不再成立，必须按目标位置判定。解析失败 ⇒ 拒绝。</item>
/// <item>存在时展开 8.3 短名（<c>PROGRA~1</c> ⇒ <c>Program Files</c>）：短名与长名是同一个目录的两种写法，
/// 不展开会造成"同一个文件两种结论"。展开失败 ⇒ 拒绝（不做"猜"）。</item>
/// <item><b>上两步循环到不动点</b>（M4-B 修订 B5）：展开出的长名上可能又挂着链接，
/// 解出的目标里又可能含短名；只做一轮时后者会漏。</item>
/// <item>去掉尾部斜杠后比较。</item>
/// </list>
/// <para>
/// <b>不存在的路径</b>只做字符串层面的规范化（没有进程能从不存在的位置加载镜像），但仍走完整的分段比较。
/// </para>
/// <para>全部比较用 <see cref="StringComparison.OrdinalIgnoreCase"/>：NTFS 大小写不敏感。</para>
/// </remarks>
public sealed class TrustPolicy
{
    /// <summary>重解析点解析的最大层数（只用于兜住环，正常路径 1–2 层就解析完）。</summary>
    private const int MaxReparseDepth = 32;

    /// <summary>「解链接 + 展开 8.3」的轮数上限（到不动点即提前退出；正常 2 轮内收敛）。</summary>
    private const int MaxNormalizeRounds = 4;

    private readonly string[] _installRootSegments;

    /// <summary>建立信任锚。</summary>
    /// <param name="installRoot">安装根，例如 <c>%ProgramFiles%\AOOSTARController</c>。必须是完全限定路径。</param>
    /// <param name="certThumbprints">允许的签名证书指纹（SHA-1 或 SHA-256 十六进制）。</param>
    /// <param name="imageSha256">允许的镜像 SHA-256（十六进制）。</param>
    /// <exception cref="ArgumentException">安装根为空、非完全限定、UNC 或设备路径。</exception>
    public TrustPolicy(
        string installRoot,
        IEnumerable<string> certThumbprints,
        IEnumerable<string> imageSha256)
    {
        ArgumentNullException.ThrowIfNull(certThumbprints);
        ArgumentNullException.ThrowIfNull(imageSha256);

        if (!TryNormalize(installRoot, out var normalizedRoot, out var reason))
        {
            throw new ArgumentException($"安装根不可用（{reason}）：\"{installRoot}\"", nameof(installRoot));
        }

        InstallRoot = normalizedRoot;
        _installRootSegments = SplitSegments(normalizedRoot);

        CertThumbprints = ToNormalizedSet(certThumbprints);
        ImageSha256 = ToNormalizedSet(imageSha256);
    }

    /// <summary>规范化后的安装根（无尾部斜杠）。</summary>
    public string InstallRoot { get; }

    /// <summary>允许的签名证书指纹（已去分隔符、大写）。</summary>
    public IReadOnlySet<string> CertThumbprints { get; }

    /// <summary>允许的镜像 SHA-256（已去空白、大写）。</summary>
    public IReadOnlySet<string> ImageSha256 { get; }

    /// <summary>
    /// 判定路径是否位于安装根之下（含根自身）。
    /// </summary>
    /// <remarks>
    /// <b>任何规范化失败都返回 <c>false</c></b>，不抛异常：这是安全检查，调用方（M4 的 <c>hello</c> 校验）
    /// 的失败分支必须是"断开连接 + 审计"，而不是"因为抛异常走进某个兜底分支"。
    /// </remarks>
    public bool IsUnderInstallRoot(string? path)
    {
        if (!TryNormalize(path, out var normalized, out _))
        {
            return false;
        }

        var candidate = SplitSegments(normalized);
        if (candidate.Length < _installRootSegments.Length)
        {
            return false;
        }

        for (var i = 0; i < _installRootSegments.Length; i++)
        {
            if (!string.Equals(candidate[i], _installRootSegments[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>镜像哈希是否在允许集合内（忽略大小写与空白）。</summary>
    public bool IsTrustedImageHash(string? sha256) =>
        !string.IsNullOrWhiteSpace(sha256) && ImageSha256.Contains(NormalizeHex(sha256));

    /// <summary>证书指纹是否在允许集合内（忽略大小写与分隔符）。</summary>
    public bool IsTrustedThumbprint(string? thumbprint) =>
        !string.IsNullOrWhiteSpace(thumbprint) && CertThumbprints.Contains(NormalizeHex(thumbprint));

    /// <summary>
    /// 规范化一个候选路径。<b>失败即拒绝</b>，<paramref name="reason"/> 只用于日志。
    /// </summary>
    public static bool TryNormalize(string? path, out string normalized, out string? reason)
    {
        normalized = string.Empty;

        if (string.IsNullOrWhiteSpace(path))
        {
            reason = "路径为空";
            return false;
        }

        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
        {
            reason = "拒绝 UNC / 设备路径（\\\\server、\\\\?\\、\\\\.\\）";
            return false;
        }

        if (!Path.IsPathFullyQualified(path))
        {
            reason = "必须是完全限定路径";
            return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            reason = $"路径无法规范化：{ex.Message}";
            return false;
        }

        // B5：解链接与展开 8.3 会互相"制造新工作"——展开出的长名上可能挂着 junction，
        // 而解出的目标里又可能含短名。一轮顺序处理会留下后者未处理（8.3 在解链接之前跑），
        // 于是"同一个文件两种写法"仍然存在。这里反复做到不动点，且必须**显式收敛**：
        // 不收敛（每轮都在变）说明路径在规范化期间被改，按拒绝处理。
        var current = full;
        var converged = false;

        for (var round = 0; round < MaxNormalizeRounds; round++)
        {
            if (!TryResolveReparsePoints(current, out var linked, out reason))
            {
                return false;
            }

            if (!TryExpandShortNames(linked, out var expanded, out reason))
            {
                return false;
            }

            if (string.Equals(expanded, current, StringComparison.OrdinalIgnoreCase))
            {
                current = expanded;
                converged = true;
                break;
            }

            current = expanded;
        }

        if (!converged)
        {
            reason = $"路径规范化在 {MaxNormalizeRounds} 轮内未收敛（规范化期间被改动？）";
            return false;
        }

        normalized = Path.TrimEndingDirectorySeparator(current);
        reason = null;
        return true;
    }

    /// <summary>
    /// 把路径里的重解析点<b>逐级</b>解析到最终目标。不存在 → 原样返回（没有进程能从不存在的位置加载镜像）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不能只解析最后一段：</b>攻击者可以在安装目录里放一个 junction
    /// （<c>AOOSTARController\link → ..\Outside</c>），路径字符串看起来在根之下，真实文件却在根之外。
    /// 只对整条路径做一次 <c>ResolveLinkTarget</c> 恰好会漏掉这种"中间目录是链接"的形态，
    /// 而它不需要管理员权限（junction 不是符号链接）。
    /// </para>
    /// <para>
    /// 算法：从根开始逐段拼接，遇到第一个"存在且是重解析点"的前缀就解析它、
    /// 把剩余段接到目标后面，然后<b>从根重来一遍</b>（目标自身的父目录里可能还有链接）。
    /// 每一轮至少消除一个链接，因此必然收敛；层数上限只用于兜住环。
    /// </para>
    /// </remarks>
    private static bool TryResolveReparsePoints(string path, out string resolved, out string? reason)
    {
        resolved = path;

        for (var depth = 0; depth < MaxReparseDepth; depth++)
        {
            if (!TryResolveFirstLink(resolved, out var next, out reason))
            {
                return false;
            }

            if (next is null)
            {
                return true;
            }

            resolved = next;
        }

        reason = $"重解析点层数超过 {MaxReparseDepth}（疑似环）";
        return false;
    }

    /// <summary>
    /// 找到路径中<b>从根数起第一个</b>"存在且是重解析点"的前缀并解析它；没有则 <paramref name="next"/> 为 <c>null</c>。
    /// </summary>
    private static bool TryResolveFirstLink(string path, out string? next, out string? reason)
    {
        next = null;
        reason = null;

        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root) || root.Length >= path.Length)
        {
            return true;
        }

        var segments = path[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        var current = root;

        for (var i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);

            FileSystemInfo info;
            try
            {
                if (Directory.Exists(current))
                {
                    info = new DirectoryInfo(current);
                }
                else if (File.Exists(current))
                {
                    info = new FileInfo(current);
                }
                else
                {
                    // 这一级不存在：后续都不存在，没有可解析的链接（无法承载运行中的进程）。
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                reason = $"路径探测失败：{ex.Message}";
                return false;
            }

            FileSystemInfo? target;
            try
            {
                target = info.ResolveLinkTarget(returnFinalTarget: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 解析不出来就不知道它到底指向哪里 ⇒ 拒绝。失败方向必须是"不进安装目录"。
                reason = $"重解析点解析失败：{ex.Message}";
                return false;
            }

            if (target is null)
            {
                continue;
            }

            string targetPath;
            try
            {
                targetPath = Path.GetFullPath(target.FullName);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                reason = $"重解析点目标无法规范化：{ex.Message}";
                return false;
            }

            next = i + 1 >= segments.Length
                ? targetPath
                : Path.Combine([targetPath, .. segments[(i + 1)..]]);

            return true;
        }

        return true;
    }

    /// <summary>
    /// 逐段展开 8.3 短名（<c>PROGRA~1</c> → <c>Program Files</c>）。
    /// </summary>
    /// <remarks>
    /// 用目录枚举而不是 <c>GetLongPathName</c>：后者要 P/Invoke。
    /// 枚举的匹配由文件系统完成（<c>FindFirstFile</c> 会解析短名），返回项的文件名是长名。
    /// 段里没有 <c>~</c> + 数字时不触盘，因此普通路径没有额外 IO。
    /// </remarks>
    private static bool TryExpandShortNames(string path, out string expanded, out string? reason)
    {
        expanded = path;
        reason = null;

        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root) || root.Length >= path.Length)
        {
            return true;
        }

        var current = root;

        foreach (var segment in path[root.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (!LooksLikeShortName(segment))
            {
                current = Path.Combine(current, segment);
                continue;
            }

            string? longName = null;
            try
            {
                if (Directory.Exists(current))
                {
                    foreach (var entry in Directory.EnumerateFileSystemEntries(current, segment))
                    {
                        longName = Path.GetFileName(entry);
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                reason = $"8.3 短名展开失败：{ex.Message}";
                return false;
            }

            if (longName is null)
            {
                // 找不到对应的长名 ⇒ 不知道它指向谁 ⇒ 拒绝（不做猜测）。
                reason = $"无法展开 8.3 短名 \"{segment}\"";
                return false;
            }

            current = Path.Combine(current, longName);
        }

        expanded = current;
        return true;
    }

    private static bool LooksLikeShortName(string segment)
    {
        var tilde = segment.IndexOf('~');
        if (tilde < 0 || tilde == segment.Length - 1)
        {
            return false;
        }

        for (var i = tilde + 1; i < segment.Length; i++)
        {
            if (char.IsAsciiDigit(segment[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static string[] SplitSegments(string path) =>
        path.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

    private static IReadOnlySet<string> ToNormalizedSet(IEnumerable<string> values) =>
        TrustAnchorSet.Create(values);

    private static string NormalizeHex(string value) => TrustAnchorSet.Normalize(value);
}
