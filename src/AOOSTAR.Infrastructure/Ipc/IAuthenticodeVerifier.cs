using Microsoft.Win32.SafeHandles;

namespace AOOSTAR.Infrastructure.Ipc;

/// <summary>
/// Authenticode 验签失败的<b>可区分</b>原因。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么必须区分</b>（SDS §4.4.2 第 4 步）：<see cref="NoSignature"/> 与
/// <see cref="UntrustedRoot"/> 指向完全不同的现实问题——
/// </para>
/// <list type="bullet">
/// <item><see cref="NoSignature"/>：有人拿了一个<b>未签名</b>的程序连我们。
/// 正常客户端的产物一定是签名的，所以这大概率是攻击（或者构建流程漏签名）。
/// 处置是告警。</item>
/// <item><see cref="UntrustedRoot"/>：程序<b>签了名</b>，但签它的证书不在信任根里。
/// 最常见的原因是"安装器没把公钥导进 Root/TrustedPublisher"（在 SAC enforce 的机器上，
/// 自签名证书必须先导入才能通过，见 review-log 的 M3 真机记录）。
/// 处置是"重跑安装器"而不是"怀疑攻击"。</item>
/// </list>
/// <para>
/// 两者混成一个"验签失败"，现场就只能看到"连不上"，既不知道该重装也不知道该报警。
/// </para>
/// </remarks>
public enum AuthenticodeFailure
{
    /// <summary>验签通过（或未尝试）。</summary>
    None = 0,

    /// <summary><c>TRUST_E_NOSIGNATURE</c>：文件没有内嵌签名。</summary>
    NoSignature = 1,

    /// <summary><c>CERT_E_UNTRUSTEDROOT</c>：签名有效但链到不受信任的根。</summary>
    UntrustedRoot = 2,

    /// <summary><c>TRUST_E_EXPLICIT_DISTRUST</c>：证书被显式列为不信任。</summary>
    ExplicitDistrust = 3,

    /// <summary><c>TRUST_E_BAD_DIGEST</c>：文件被改过（签名与内容不符）。</summary>
    BadDigest = 4,

    /// <summary><c>CERT_E_REVOKED</c>：证书已吊销。</summary>
    Revoked = 5,

    /// <summary><c>CERT_E_EXPIRED</c>：证书过期。</summary>
    Expired = 6,

    /// <summary>其它失败（含链构建失败、策略拒绝）。</summary>
    Other = 7,
}

/// <summary>
/// 一次 Authenticode 验签的结果。
/// </summary>
/// <param name="Verified">是否通过。</param>
/// <param name="SignerThumbprint">签名证书指纹（SHA-1 十六进制大写）；读不到为 <c>null</c>。</param>
/// <param name="Failure">失败原因类别（通过时为 <see cref="AuthenticodeFailure.None"/>）。</param>
/// <param name="Win32Error">
/// 原始状态码（<c>WinVerifyTrust</c> 的返回值）。<b>进审计</b>：
/// 类别是给人看的，状态码是给"查文档/搜报错"用的，两者缺一现场就卡住。
/// </param>
public sealed record AuthenticodeResult(bool Verified, string? SignerThumbprint, AuthenticodeFailure Failure, int Win32Error)
{
    /// <summary>构造成功结果。</summary>
    public static AuthenticodeResult Trusted(string? thumbprint) =>
        new(true, thumbprint, AuthenticodeFailure.None, 0);

    /// <summary>构造失败结果。</summary>
    public static AuthenticodeResult Failed(AuthenticodeFailure failure, int win32Error, string? thumbprint = null) =>
        new(false, thumbprint, failure, win32Error);

    /// <summary>生成一句可进日志/审计的描述（不含路径：路径由调用方带 <c>LogSanitizer</c> 处理）。</summary>
    public string Describe() =>
        Verified
            ? "authenticode-verified"
            : $"authenticode-failed:{Failure}:0x{Win32Error:X8}";
}

/// <summary>
/// Authenticode 验签（SDS §4.4.2 第 4 步）。
/// </summary>
/// <remarks>
/// 抽象成接口是为了让七步校验链的其余六步能在<b>没有签名产物</b>的环境里被测试
/// （测试宿主的 <c>testhost.exe</c> 没有签名，也不可能为每次 CI 运行去签一次）。
/// 生产实现只有 <see cref="WinVerifyTrustVerifier"/>。
/// </remarks>
public interface IAuthenticodeVerifier : IClientImageVerifier { }

/// <summary>Application-specific or Windows image verification selected at build time.</summary>
public interface IClientImageVerifier
{
    /// <summary>校验一个 PE 文件的嵌入签名。</summary>
    /// <param name="imagePath">镜像路径（必须是已存在的文件）。</param>
    /// <param name="fileHandle">
    /// 已打开的<b>只读</b>文件句柄（M4-B 修订 B6）。给了句柄时 <c>WinVerifyTrust</c> 按句柄验签，
    /// 随后的哈希也从同一句柄算——两步之间不再有"换个文件"的窗口。
    /// <c>null</c> 表示只能按路径验签（开发通道即此路径：它只需要"这是微软签的 dotnet.exe"）。
    /// </param>
    /// <returns>永远返回结果对象，<b>不抛异常</b>：验签失败是正常业务结果。</returns>
    AuthenticodeResult Verify(string imagePath, SafeFileHandle? fileHandle);
}
