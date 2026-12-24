namespace AOOSTAR.Infrastructure.Capability;

/// <summary>验签结论。</summary>
/// <param name="IsTrusted">是否可信。只有 <c>true</c> 才允许解析配置内容。</param>
/// <param name="Detail">人读说明（进审计，解释为什么拒）。</param>
/// <param name="ContentSha256">被签名内容的小写十六进制 SHA-256，用于钉住"验的字节"与"解析的字节"。</param>
public sealed record SignatureVerificationResult(
    bool IsTrusted,
    string Detail,
    string? ContentSha256 = null)
{
    /// <summary>可信，并附带内容哈希。</summary>
    public static SignatureVerificationResult Trusted(string detail, string? contentSha256 = null) =>
        new(true, detail, contentSha256);

    /// <summary>不可信（拒绝）。</summary>
    public static SignatureVerificationResult Rejected(string detail) => new(false, detail);
}

/// <summary>
/// 配置验签抽象（SDS §4.5 规则 7：detached CMS，因为 JSON 没有 Authenticode 内嵌签名概念）。
/// </summary>
/// <remarks>
/// 抽象出来的两个实际用途：
/// <list type="bullet">
/// <item>单元测试不能依赖"有没有一张能过链的代码签名证书"；</item>
/// <item>M7 的 CI 用同一个抽象跑"未签名 → 阻断"的门禁。</item>
/// </list>
/// <b>生产实现只能是 <see cref="CmsSignatureVerifier"/>。</b>
/// </remarks>
public interface ISignatureVerifier
{
    /// <summary>验证 <paramref name="contentPath"/> 的 detached 签名。</summary>
    /// <param name="contentPath">被签名文件路径（<c>capability.json</c>）。</param>
    /// <param name="signaturePath">签名文件路径；<c>null</c> → <c>{contentPath}.p7s</c>。</param>
    /// <remarks>实现不应抛异常；抛出也会被加载器当作"不可信"。</remarks>
    SignatureVerificationResult Verify(string contentPath, string? signaturePath = null);
}
