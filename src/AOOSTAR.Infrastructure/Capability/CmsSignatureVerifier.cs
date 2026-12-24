using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using AOOSTAR.Infrastructure.Security;

namespace AOOSTAR.Infrastructure.Capability;

/// <summary>
/// 生产验签器：detached CMS（<c>capability.json.p7s</c>）+ 证书指纹白名单（SDS §4.5 规则 7、
/// §12「<c>signtool sign /p7</c>」）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是指纹白名单而不是"链可信即可"：</b>链可信只能说明"某张被公共 CA 签发的证书签了它"，
/// 任何开发者都能买到一张；只有"这张证书属于本项目"才能挡住伪造。指纹来自安装包自带的信任锚
/// （<c>CapabilityTrustAnchors</c>），因此指纹本身是安装器完整性的一部分。
/// </para>
/// <para>
/// <b>只验签名不验链</b>（<c>verifySignatureOnly: true</c>）：链验证要联网/AIA 回源，服务启动路径上不可接受，
/// 而且链验证对"白名单内的证书"没有额外价值——指纹已经钉死了身份。
/// </para>
/// <para>
/// <b>有效期单独校验</b>：<c>verifySignatureOnly</c> 会跳过 <c>NotBefore/NotAfter</c>，
/// 而"用过期证书签的配置"必须拒绝（否则 3 年前的旧配置可被无限期重放）。时钟经
/// <see cref="TimeProvider"/> 注入，测试无需依赖真实时间。
/// </para>
/// <para>
/// <b>空白名单 = 拒绝一切</b>：没有信任锚时不存在"默认信任"。
/// </para>
/// </remarks>
public sealed class CmsSignatureVerifier : ISignatureVerifier
{
    private readonly HashSet<string> _thumbprints;
    private readonly TimeProvider _timeProvider;

    /// <summary>按允许的证书指纹建立验签器。</summary>
    /// <param name="allowedThumbprints">
    /// 允许的签名证书指纹（SHA-1 或 SHA-256 十六进制均可，忽略大小写与分隔符）。
    /// </param>
    /// <param name="timeProvider">时钟；<c>null</c> → <see cref="TimeProvider.System"/>。</param>
    public CmsSignatureVerifier(IEnumerable<string> allowedThumbprints, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(allowedThumbprints);

        // 允许集合必须是"规范化后的集合"，比较才不会被 AB:CD 与 ABCD 的写法差异打败。
        _thumbprints = new HashSet<string>(
            TrustAnchorSet.Create(allowedThumbprints),
            StringComparer.OrdinalIgnoreCase);

        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// 由<b>安装器锚</b>建立验签器。
    /// </summary>
    /// <remarks>
    /// <b>internal 是刻意的</b>：公开它等于允许"拿某个配置片段当信任根"，
    /// 而 <c>capability.json</c> 自己的 <c>trust</c> 段正是被验证对象。
    /// 生产路径必须经 <see cref="ITrustAnchorSource"/>（HKLM），只允许本程序集内的
    /// <see cref="CapabilityCatalog.Load(string, MatchContext, ITrustAnchorSource, Func{IReadOnlySet{string}, ISignatureVerifier}?, string?)"/>
    /// 调用。测试若需要构造验签器，用公开构造函数 + 自己生成的证书指纹。
    /// </remarks>
    internal static CmsSignatureVerifier FromTrustAnchors(
        IEnumerable<string> allowedThumbprints,
        TimeProvider? timeProvider = null) =>
        new(allowedThumbprints, timeProvider);

    /// <inheritdoc />
    public SignatureVerificationResult Verify(string contentPath, string? signaturePath = null)
    {
        if (string.IsNullOrWhiteSpace(contentPath))
        {
            return SignatureVerificationResult.Rejected("未指定待验文件路径。");
        }

        var signatureFile = string.IsNullOrWhiteSpace(signaturePath) ? contentPath + ".p7s" : signaturePath;

        if (_thumbprints.Count == 0)
        {
            return SignatureVerificationResult.Rejected("信任锚为空（没有允许的证书指纹），拒绝一切配置。");
        }

        byte[] content;
        byte[] signature;

        try
        {
            if (!File.Exists(contentPath))
            {
                return SignatureVerificationResult.Rejected($"待验文件不存在：{contentPath}");
            }

            if (!File.Exists(signatureFile))
            {
                return SignatureVerificationResult.Rejected($"缺少 detached 签名文件：{signatureFile}");
            }

            content = File.ReadAllBytes(contentPath);
            signature = File.ReadAllBytes(signatureFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return SignatureVerificationResult.Rejected($"读取待验文件或签名失败：{ex.Message}");
        }

        if (content.Length == 0)
        {
            return SignatureVerificationResult.Rejected("待验文件为空。");
        }

        if (signature.Length == 0)
        {
            return SignatureVerificationResult.Rejected("签名文件为空。");
        }

        var contentHash = Convert.ToHexStringLower(SHA256.HashData(content));

        try
        {
            var cms = new SignedCms(new ContentInfo(content), detached: true);
            cms.Decode(signature);
            cms.CheckSignature(verifySignatureOnly: true);

            var signers = cms.SignerInfos;
            if (signers.Count != 1)
            {
                return SignatureVerificationResult.Rejected(
                    $"签名者数量必须为 1，实际 {signers.Count}。");
            }

            var certificate = signers[0].Certificate;
            if (certificate is null)
            {
                return SignatureVerificationResult.Rejected("签名中不含签名者证书。");
            }

            var thumbprint = Normalize(certificate.Thumbprint);
            var sha256Thumbprint = Normalize(certificate.GetCertHashString(HashAlgorithmName.SHA256));

            if (!_thumbprints.Contains(thumbprint) && !_thumbprints.Contains(sha256Thumbprint))
            {
                return SignatureVerificationResult.Rejected(
                    $"签名证书不在信任锚内（SHA-1 {thumbprint}）。");
            }

            var now = _timeProvider.GetUtcNow();
            if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
            {
                return SignatureVerificationResult.Rejected(
                    $"签名证书不在有效期内（NotBefore={certificate.NotBefore:o}，NotAfter={certificate.NotAfter:o}）。");
            }

            return SignatureVerificationResult.Trusted(
                $"签名有效，签名者 {certificate.Subject}",
                contentHash);
        }
        catch (CryptographicException ex)
        {
            return SignatureVerificationResult.Rejected($"CMS 验签失败：{ex.Message}");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
        {
            return SignatureVerificationResult.Rejected($"CMS 签名格式非法：{ex.Message}");
        }
    }

    private static string Normalize(string? thumbprint) => TrustAnchorSet.Normalize(thumbprint);
}
