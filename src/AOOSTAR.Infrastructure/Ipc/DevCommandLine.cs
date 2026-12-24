#if GLFIP_DEVCONNECT
using AOOSTAR.Infrastructure.Security;

namespace AOOSTAR.Infrastructure.Ipc;

/// <summary>
/// 开发通道的命令行判定（SDS §4.4.6 / M4-B 修订 C1）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么必须判命令行</b>：开发通道放宽了"镜像必须在安装根下 + 指纹/哈希 ∈ 锚"这两条，
/// 只要求"镜像是 <c>dotnet.exe</c> + 验签通过 + 一次性令牌 + 会话一致"。缺命令行这一环时，
/// 拿到令牌的人可以用 <c>dotnet.exe</c> 跑<b>任意</b>自己写的托管程序，就能拿到完整 IPC 权限——
/// 既不需要 <c>AOOSTAR.UI.dll</c>，程序也不需要落在 <c>InstallRoot</c> 里。
/// 令牌是"一次性的"，但它保护的是"谁在用这条通道"，不是"跑的是什么代码"。
/// </para>
/// <para>
/// <b>为什么只接受白名单里的程序集名</b>：判定分两步——①文件名在白名单里（<c>AOOSTAR.UI.dll</c> /
/// <c>AOOSTAR.HwVerify.dll</c>），②<b>规范化后</b>的完整路径在 <c>InstallRoot</c> 之下。
/// 只判文件名时，攻击者把 <c>AOOSTAR.UI.dll</c> 放在 <c>%TEMP%</c> 就能通过；只判目录时，
/// 任何放进安装目录的 dll 都能通过。两条一起才等价于"跑的是我们自己部署的那一份"。
/// </para>
/// <para>
/// <b>为什么解析失败一律拒绝</b>：fail-closed。取不到命令行（<c>NtQueryInformationProcess</c>
/// 失败、权限不足、空串）时无法证明"跑的是白名单程序集"，而开发通道本来就是一个
/// <b>刻意放宽</b>的入口——放宽的入口必须比严格链更保守，不能有"证明不了就放行"。
/// </para>
/// </remarks>
public static class DevCommandLine
{
    /// <summary>UI 的托管程序集名（白名单，逐字比较、忽略大小写）。</summary>
    public const string UiAssembly = "AOOSTAR.UI.dll";

    /// <summary>硬件自检工具的托管程序集名（白名单）。</summary>
    public const string HwVerifyAssembly = "AOOSTAR.HwVerify.dll";

    /// <summary>允许通过开发通道启动的托管程序集（显式列出，不做通配）。</summary>
    public static IReadOnlyList<string> AllowedAssemblies { get; } = [UiAssembly, HwVerifyAssembly];

    /// <summary>
    /// 判定一条命令行是否"用 <c>dotnet</c> 跑了安装根下的白名单托管程序集"。
    /// </summary>
    /// <param name="commandLine">客户端的完整命令行；<c>null</c>/空 → 拒绝。</param>
    /// <param name="policy">信任锚（用它的 <see cref="TrustPolicy.InstallRoot"/> 与规范化逻辑）。</param>
    /// <param name="reason">失败原因（结构化短串，仅进审计；<b>不回显</b>）。</param>
    /// <returns>通过 → <see langword="true"/>。</returns>
    public static bool IsTrusted(string? commandLine, TrustPolicy policy, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(policy);

        if (string.IsNullOrWhiteSpace(commandLine))
        {
            reason = "commandline-empty";
            return false;
        }

        // host 本身必须是 dotnet（第一步已判镜像路径，这里判命令行里的 argv[0]，
        // 两者不一致说明命令行是伪造的/拼出来的）。
        var argv = Split(commandLine);
        if (argv.Count < 2)
        {
            reason = "commandline-no-args";
            return false;
        }

        if (!string.Equals(Path.GetFileName(argv[0]), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            reason = "commandline-host-not-dotnet";
            return false;
        }

        if (!TryGetManagedAssembly(argv, out var assembly, out var parseReason))
        {
            reason = parseReason;
            return false;
        }

        // ① 文件名白名单。
        var fileName = Path.GetFileName(assembly);
        if (!AllowedAssemblies.Any(allowed => string.Equals(allowed, fileName, StringComparison.OrdinalIgnoreCase)))
        {
            reason = "commandline-assembly-not-allowed:" + fileName;
            return false;
        }

        // ② 规范化后必须落在安装根下（复用严格链的规范化：UNC / 8.3 / 重解析点都按同一套规则处理）。
        if (!TrustPolicy.TryNormalize(assembly, out var normalized, out var pathReason))
        {
            reason = "commandline-assembly-normalize:" + pathReason;
            return false;
        }

        if (!policy.IsUnderInstallRoot(normalized))
        {
            reason = "commandline-assembly-outside-root:" + normalized;
            return false;
        }

        reason = null;
        return true;
    }

    /// <summary>
    /// 从 argv 里找出被 <c>dotnet</c> 执行的托管程序集。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 规则（够用且保守）：跳过以 <c>-</c>/<c>/</c> 开头的选项（以及它们可能的取值——
    /// 不猜，直接取"第一个非选项参数"），第一个非选项参数就是程序集。
    /// <c>dotnet run</c>/<c>dotnet exec</c> 这类子命令会让第一个非选项参数变成子命令名，
    /// 它不以 <c>.dll</c> 结尾，于是判定失败——开发通道只支持
    /// <c>dotnet AOOSTAR.UI.dll</c> 这一种形态，多一种形态就多一条要审计的放行路径。
    /// </para>
    /// <para>
    /// 已经出现 <c>--</c>（后续全是程序自身的参数）时停止扫描。
    /// </para>
    /// </remarks>
    public static bool TryGetManagedAssembly(IReadOnlyList<string> argv, out string assembly, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(argv);

        assembly = string.Empty;

        for (var i = 1; i < argv.Count; i++)
        {
            var token = argv[i];

            if (token.Length == 0)
            {
                continue;
            }

            if (token == "--")
            {
                break;
            }

            if (token[0] is '-' or '/')
            {
                continue;
            }

            if (!token.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                reason = "commandline-first-arg-not-dll:" + token;
                return false;
            }

            assembly = token;
            reason = null;
            return true;
        }

        reason = "commandline-no-assembly";
        return false;
    }

    /// <summary>
    /// 按 Windows 的命令行规则切分 argv。
    /// </summary>
    /// <remarks>
    /// 只实现"生产环境会出现的形态"：空白分隔、双引号成组、引号内 <c>\"</c> 是字面引号、
    /// 反斜杠只有在引号前才有转义含义（与 <c>CommandLineToArgvW</c> 一致）。
    /// 解析出的<b>意外</b>结果只会让判定更严（拿不到白名单路径 → 拒绝），
    /// 因此这里不追求 100% 兼容病态输入。
    /// </remarks>
    public static IReadOnlyList<string> Split(string commandLine)
    {
        ArgumentNullException.ThrowIfNull(commandLine);

        var args = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        var hasToken = false;

        for (var i = 0; i < commandLine.Length; i++)
        {
            var ch = commandLine[i];

            if (ch == '\\')
            {
                // 数一数连续多少个反斜杠：只有在引号前才需要转义判断。
                var slashes = 0;
                while (i < commandLine.Length && commandLine[i] == '\\')
                {
                    slashes++;
                    i++;
                }

                var followedByQuote = i < commandLine.Length && commandLine[i] == '"';

                if (followedByQuote && inQuotes)
                {
                    // 2n 个反斜杠 + 引号 → n 个反斜杠 + 结束/开始引号；2n+1 → n 个反斜杠 + 字面引号。
                    current.Append('\\', slashes / 2);
                    if (slashes % 2 == 1)
                    {
                        current.Append('"');
                        hasToken = true;
                        continue;
                    }

                    // 偶数个：引号本身由外层处理（把 i 退回引号处）。
                    i--;
                    continue;
                }

                current.Append('\\', slashes);
                hasToken = true;
                i--; // 外层循环会再 +1
                continue;
            }

            if (ch == '"')
            {
                inQuotes = !inQuotes;
                hasToken = true;
                continue;
            }

            if (!inQuotes && char.IsWhiteSpace(ch))
            {
                if (hasToken)
                {
                    args.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }

                continue;
            }

            current.Append(ch);
            hasToken = true;
        }

        if (hasToken)
        {
            args.Add(current.ToString());
        }

        return args;
    }
}
#endif
