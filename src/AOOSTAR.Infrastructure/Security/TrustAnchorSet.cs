namespace AOOSTAR.Infrastructure.Security;

/// <summary>
/// 证书指纹集合的规范化与等价比较。
/// </summary>
/// <remarks>
/// <para>
/// 指纹在现实里有三种写法：<c>AB:CD:EF…</c>（<c>certutil</c> 默认）、<c>ABCDEF…</c>（
/// <see cref="System.Security.Cryptography.X509Certificates.X509Certificate2.Thumbprint"/>）、
/// 以及抄进配置时被人为加空格的形态。它们必须等价，否则"锚一致"的判定会因格式差异误拒。
/// </para>
/// <para>
/// 规范化 = 去掉空白与 <c>:</c>/<c>-</c> 分隔符 + 转大写（十六进制大小写无关）。
/// </para>
/// </remarks>
public static class TrustAnchorSet
{
    /// <summary>空集合（不信任任何证书）。</summary>
    public static IReadOnlySet<string> Empty { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>规范化单个指纹；无法识别时返回空串。</summary>
    public static string Normalize(string? thumbprint)
    {
        if (string.IsNullOrWhiteSpace(thumbprint))
        {
            return string.Empty;
        }

        Span<char> buffer = stackalloc char[thumbprint.Length];
        var length = 0;

        foreach (var ch in thumbprint)
        {
            if (char.IsWhiteSpace(ch) || ch is ':' or '-' or '.')
            {
                continue;
            }

            buffer[length++] = char.ToUpperInvariant(ch);
        }

        return new string(buffer[..length]);
    }

    /// <summary>把原始指纹枚举规范化为集合（忽略空项与重复项）。</summary>
    public static IReadOnlySet<string> Create(IEnumerable<string> thumbprints)
    {
        ArgumentNullException.ThrowIfNull(thumbprints);

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var thumbprint in thumbprints)
        {
            var normalized = Normalize(thumbprint);
            if (normalized.Length > 0)
            {
                set.Add(normalized);
            }
        }

        return set;
    }

    /// <summary>
    /// 两个指纹集合是否<b>完全相等</b>（不是"有交集"）。
    /// </summary>
    /// <remarks>
    /// 必须是集合相等：只要允许"锚是文档集合的超集"，攻击者就能在文档里塞进自己的证书，
    /// 再让验签器在白名单里找到它——那正是自证循环的变体。
    /// </remarks>
    public static bool AreEquivalent(IEnumerable<string> left, IEnumerable<string> right) =>
        Create(left).SetEquals(Create(right));
}
