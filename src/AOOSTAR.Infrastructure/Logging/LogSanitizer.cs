using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace AOOSTAR.Infrastructure.Logging;

/// <summary>
/// 脱敏上下文：当前会话里"已知的敏感值"（SDS §8 日志一行、§10 日志分级）。
/// </summary>
/// <param name="UserNames">要打掉的用户名（可多个：当前用户、服务账户、域账号短名）。</param>
/// <param name="MachineNames">要打掉的机器名（NetBIOS 名、FQDN 主机段）。</param>
/// <param name="Ssids">要打掉的 WiFi SSID。</param>
/// <remarks>
/// 传入实际值而不是靠猜，是"grep 命中 0"能成立的前提：正则只认形态（IP/MAC），
/// 用户名与 SSID 没有任何可识别的形态，只能按值匹配。
/// </remarks>
public sealed record SanitizerContext(
    IReadOnlyList<string> UserNames,
    IReadOnlyList<string> MachineNames,
    IReadOnlyList<string> Ssids)
{
    /// <summary>空上下文（只做形态脱敏）。</summary>
    public static SanitizerContext Empty { get; } =
        new(Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());

    /// <summary>
    /// 从当前进程环境取用户与机器名（SSID 需调用方补，本层不读 WLAN API）。
    /// </summary>
    public static SanitizerContext FromCurrentProcess(string? ssid = null)
    {
        var users = new List<string>();
        var machines = new List<string>();

        if (Environment.UserName is { Length: > 0 } userName)
        {
            users.Add(userName);
        }

        if (Environment.MachineName is { Length: > 0 } machineName)
        {
            machines.Add(machineName);

            // 机器名常以 FQDN 形式出现（DESKTOP-A.corp.example.com），主机段要单独打掉。
            var dot = machineName.IndexOf('.');
            if (dot > 0)
            {
                machines.Add(machineName[..dot]);
            }
        }

        var ssids = string.IsNullOrWhiteSpace(ssid) ? Array.Empty<string>() : new[] { ssid };

        return new SanitizerContext(users, machines, ssids);
    }
}

/// <summary>
/// 日志脱敏（SDS §8「日志：脱敏用户名/机器名/IP/SSID」、§10）。
/// </summary>
/// <remarks>
/// <para>
/// <b>纯函数</b>：不读时钟、不读文件、不读环境——同样的（message, ctx）永远得到同样的输出，
/// 因此可以对它写"注入敏感值 → 输出 grep 命中 0"这种断言。
/// </para>
/// <para>
/// <b>IPv4 一律打掉（包括形如 <c>1.2.3.4</c> 的版本号）——取舍如下：</b>
/// </para>
/// <list type="bullet">
/// <item>脱敏的目标是"日志里不残留可定位到人和网络的信息"，<b>漏一个的代价是永久泄漏，误打一个的代价只是少一条线索</b>；</item>
/// <item>要区分"这是 IP 还是版本号"必须看上下文语义，而日志是自由文本，任何启发式都会被构造文本绕过
/// （例如 <c>firmware=1.2.3.4</c> 也可以是某台机器的地址）；</item>
/// <item>唯一保留的形态判断是<b>字节范围</b>：每段必须是 0–255。因此 <c>10.0.26300.1</c>、
/// <c>2026.10.29</c> 这类非 IP 数字串不会被误伤——这不是"看上下文"，是"不是 IPv4 语法"。</item>
/// </list>
/// <para>
/// <b>占位符固定</b>：<c>&lt;user&gt;</c> <c>&lt;host&gt;</c> <c>&lt;ip&gt;</c> <c>&lt;ip6&gt;</c>
/// <c>&lt;mac&gt;</c> <c>&lt;ssid&gt;</c>。同一值多次出现用同一个占位符（不编号）：
/// 编号会让"同一个 IP 出现两次"变成可关联的结构信息，也会让日志差异对比失效。
/// </para>
/// <para>
/// <b>字面值匹配带边界</b>：用户名 <c>alice</c> 不会把 <c>latest</c> 打成 <c>la&lt;user&gt;st</c>
/// （前后必须是"非标识符字符"）。边界字符<b>只认 ASCII</b>：汉字是分隔符，
/// 否则 <c>用户张三登录失败</c> 里的用户名永远打不掉（中文日志最常见的形态）。
/// 单字符值只在 <c>user=</c> / <c>\Users\</c> / 引号内这类已知上下文替换——全局替换单字会把整篇日志搅碎。
/// </para>
/// </remarks>
public static partial class LogSanitizer
{
    /// <summary>用户名占位符。</summary>
    public const string UserPlaceholder = "<user>";

    /// <summary>机器名占位符。</summary>
    public const string HostPlaceholder = "<host>";

    /// <summary>IPv4 占位符。</summary>
    public const string Ipv4Placeholder = "<ip>";

    /// <summary>IPv6 占位符。</summary>
    public const string Ipv6Placeholder = "<ip6>";

    /// <summary>MAC 占位符。</summary>
    public const string MacPlaceholder = "<mac>";

    /// <summary>SSID 占位符。</summary>
    public const string SsidPlaceholder = "<ssid>";

    /// <summary>低于该长度的字面值只在已知上下文里替换（避免把日志搅碎）。</summary>
    private const int MinLiteralLength = 2;

    /// <summary>
    /// 单字符值的"已知上下文"标记：只有跟在这些片段后面的单字才当作敏感值。
    /// </summary>
    /// <remarks>
    /// 单字符全局替换等于随机破坏日志（<c>"李"</c> 会命中"里程""电池"里的一切）。
    /// 这些标记来自本产品真实日志形态：IPC 参数、用户目录、SSID 字段。
    /// </remarks>
    private static readonly string[] ShortValueMarkers =
    [
        "user=", "user:", "username=", "username:",
        "name=", "name:", "host=", "host:", "ssid=", "ssid:",
        @"\Users\", "/Users/",
    ];

    /// <summary>
    /// 脱敏一条日志文本。
    /// </summary>
    /// <param name="message">原始文本。</param>
    /// <param name="context">已知敏感值。</param>
    /// <returns>脱敏后的文本；<paramref name="message"/> 为 <c>null</c> 时返回空串。</returns>
    public static string Sanitize(string? message, SanitizerContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrEmpty(message))
        {
            return string.Empty;
        }

        var text = message;

        // 1) 字面值：先打用户名/机器名/SSID（它们可能出现在路径、账号名、SSID 这类自由文本里）。
        text = ReplaceLiterals(text, context.Ssids, SsidPlaceholder);
        text = ReplaceLiterals(text, context.MachineNames, HostPlaceholder);
        text = ReplaceLiterals(text, context.UserNames, UserPlaceholder);

        // 2) 形态：MAC 先于 IPv6（AA:BB:CC:DD:EE:FF 是 6 组，不是合法 IPv6，但先打掉更省事且无歧义）。
        text = MacRegex().Replace(text, MacPlaceholder);
        text = ReplaceIpv6(text);
        text = Ipv4Regex().Replace(text, Ipv4Placeholder);

        return text;
    }

    /// <summary>
    /// IPv4：四段 0–255。段值范围校验让 <c>10.0.26300.1</c> 这类版本号不被误伤。
    /// </summary>
    /// <remarks>
    /// <c>\b</c> 边界让 <c>v1.2.3.4</c> 这种"黏在标识符上"的串不被当作地址——日志里
    /// <c>v1.2.3.4</c> 几乎总是版本号；而真正需要打掉的地址两侧通常是 <c>=</c>、空格、<c>:</c>。
    /// </remarks>
    [GeneratedRegex(
        @"\b(?:25[0-5]|2[0-4]\d|1\d{2}|[1-9]?\d)(?:\.(?:25[0-5]|2[0-4]\d|1\d{2}|[1-9]?\d)){3}\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex Ipv4Regex();

    /// <summary>MAC：六组两位十六进制，冒号或短横分隔。</summary>
    [GeneratedRegex(
        @"\b(?:[0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex MacRegex();

    /// <summary>
    /// IPv6 候选：一段连续的十六进制/冒号/点/百分号字符。
    /// 形态判定交给 <see cref="IPAddress.TryParse(string, out IPAddress)"/>，正则只负责切候选。
    /// </summary>
    /// <remarks>
    /// 纯正则会写出 30 行的 IPv6 语法，且仍会漏掉带 zone id、IPv4-mapped 等形态；
    /// "切候选 + 用解析器判定"更短也更准。<c>12:30:45</c> 这类时间串解析不成 IPv6，因此不会被误伤。
    /// </remarks>
    [GeneratedRegex(@"[0-9A-Fa-f:.%]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv6CandidateRegex();

    private static string ReplaceIpv6(string text)
    {
        if (!text.Contains(':'))
        {
            return text;
        }

        return Ipv6CandidateRegex().Replace(text, static match =>
        {
            var candidate = match.Value;

            // 去掉句读尾巴（"addr is fe80::1."），只替换真正的地址部分。
            var end = candidate.Length;
            while (end > 0 && (candidate[end - 1] == '.' || candidate[end - 1] == ':'))
            {
                end--;
            }

            if (end < 2)
            {
                return candidate;
            }

            var address = candidate[..end];
            if (address.AsSpan().Count(':') < 2)
            {
                return candidate;
            }

            if (!IPAddress.TryParse(address, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetworkV6)
            {
                return candidate;
            }

            return Ipv6Placeholder + candidate[end..];
        });
    }

    private static string ReplaceLiterals(string text, IReadOnlyList<string> values, string placeholder)
    {
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            // 单字符值也处理，但只在已知上下文里命中（见 ReplaceLiteral / IsKnownShortValueContext）。
            text = ReplaceLiteral(text, value, placeholder);
        }

        return text;
    }

    private static string ReplaceLiteral(string text, string value, string placeholder)
    {
        // searchFrom：下一次查找的起点，命中与否都前移（否则会在同一个位置死循环）。
        // copyFrom：还没被写进 builder 的文本起点，只有真正替换时才前移。
        var searchFrom = 0;
        var copyFrom = 0;
        StringBuilder? builder = null;
        var isShortValue = value.Length < MinLiteralLength;

        while (searchFrom <= text.Length - value.Length)
        {
            var index = text.IndexOf(value, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                break;
            }

            var afterIndex = index + value.Length;

            var before = index == 0 ? '\0' : text[index - 1];
            var after = afterIndex >= text.Length ? '\0' : text[afterIndex];

            // 长值：前后不是标识符字符即可（"bobby" 里的 "bob" 不算）。
            // 短值：还要求落在已知上下文里（user= / \Users\ / 引号内），否则不动。
            var bounded = !IsIdentifierChar(after)
                && (isShortValue
                    ? IsKnownShortValueContext(text, index, value.Length)
                    : !IsIdentifierChar(before));

            if (bounded)
            {
                builder ??= new StringBuilder(text.Length);
                builder.Append(text, copyFrom, index - copyFrom);
                builder.Append(placeholder);
                copyFrom = afterIndex;
            }

            searchFrom = afterIndex;
        }

        if (builder is null)
        {
            return text;
        }

        builder.Append(text, copyFrom, text.Length - copyFrom);
        return builder.ToString();
    }

    /// <summary>
    /// 单字符值的上下文白名单：引号包裹，或紧跟 <c>user=</c> / <c>\Users\</c> 这类字段前缀。
    /// </summary>
    private static bool IsKnownShortValueContext(string text, int index, int length)
    {
        if (index > 0 && index + length < text.Length)
        {
            var quote = text[index - 1];
            if ((quote == '"' || quote == '\'') && text[index + length] == quote)
            {
                return true;
            }
        }

        var prefix = text.AsSpan(0, index);
        foreach (var marker in ShortValueMarkers)
        {
            if (prefix.EndsWith(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 标识符字符<b>只认 ASCII</b>（字母、数字、下划线）。
    /// </summary>
    /// <remarks>
    /// 中文日志里用户名常紧贴正文（<c>用户张三登录失败</c>）。若把汉字也算标识符，
    /// 边界判定会把整句连成一个 token，用户名永远打不掉——这是最可能的泄漏形态。
    /// 把汉字当分隔符的代价是"可能多打掉几个字"，方向正确。
    /// </remarks>
    private static bool IsIdentifierChar(char ch) =>
        ch < 128 && (ch == '_' || char.IsAsciiLetterOrDigit(ch));
}
