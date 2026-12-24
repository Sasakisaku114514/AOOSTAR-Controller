using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32.SafeHandles;

namespace AOOSTAR.Infrastructure.Ipc;

/// <summary>
/// <c>WinVerifyTrust</c> 实现的 Authenticode 验签（SDS §4.4.2 第 4 步）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不用 <c>X509Chain</c> 自己拼</b>：Authenticode 的签名不在证书链里，
/// 它在 PE 的 <c>WIN_CERTIFICATE</c> 段；"这段签名是否覆盖了当前文件内容"必须由
/// <c>WinVerifyTrust</c> 判定（<see cref="X509Chain"/> 只能证明"这张证书是可信的"，
/// 完全无法发现"exe 被替换过、签名是从别处搬来的"）。手写 PE 解析 + PKCS#7 摘要校验
/// 等于自己实现一遍信任策略，且必然漏掉 SIP 里的细节（目录签名、页面哈希、时间戳）。
/// </para>
/// <para>
/// <b>信任锚的来源不是这里</b>：<c>WinVerifyTrust</c> 只回答"这张证书链到本机受信任的根了吗"。
/// 本机根里有什么（自签名证书被 SAC 要求导入 <c>LocalMachine\Root</c> +
/// <c>TrustedPublisher</c>）是安装器决定的。真正的判定是
/// "<b>证书指纹 ∈ 注册表锚</b>"，那一步在 <c>ClientIdentityResolver</c> 里
/// （SDS §4.4.6：锚 = 安装器写入的 HKLM，不是"链到微软根"）。
/// 这两步缺一不可：只验链 ⇒ 任何可信签名的程序都能连（例如系统的 <c>notepad.exe</c>）；
/// 只查指纹 ⇒ 无法发现签名与内容不符（<c>TRUST_E_BAD_DIGEST</c>）。
/// </para>
/// <para>
/// <b>不联网</b>：<c>WTD_CACHE_ONLY_URL_RETRIEVAL</c> + <c>WTD_REVOKE_NONE</c>，
/// 吊销状态只查本机缓存。这是 SDS §8「零遥测、无出站连接」的直接后果，
/// 代价是"私钥泄漏后吊销无效"，已记录在 M2 的已知限制里（换证书 = 换锚 = 重跑安装器）。
/// </para>
/// <para>
/// <b>x86/x64 差异</b>：<see cref="WinTrustData"/> 里的联合体用 <see cref="IntPtr"/> 表示，
/// 结构体按 <see cref="LayoutKind.Sequential"/> 自动对齐，在 32/64 位下都与 C 的头文件一致
/// （指针宽度变化由 CLR 处理，字段偏移随之变化）。<c>cbStruct</c> 必须写
/// <see cref="Marshal.SizeOf{T}()"/> 而不是写死 40/48——这是这类 P/Invoke 最常见的错误。
/// </para>
/// </remarks>
public sealed partial class WinVerifyTrustVerifier : IAuthenticodeVerifier
{
    /// <summary><c>WINTRUST_ACTION_GENERIC_VERIFY_V2</c>：验签 PE 用的策略 GUID。</summary>
    private static readonly Guid ActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    private const uint WtdUiNone = 2;
    private const uint WtdRevokeNone = 0;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionVerify = 1;
    private const uint WtdStateActionClose = 2;

    /// <summary>只查本机缓存、禁用 MD2/MD4（后者是已被攻破的哈希，不该再被任何签名接受）。</summary>
    private const uint WtdCacheOnlyUrlRetrieval = 0x0000_1000;

    private const uint WtdDisableMd2Md4 = 0x0000_2000;

    private const int TrustENosignature = unchecked((int)0x800B0100);
    private const int CertEUntrustedRoot = unchecked((int)0x800B0109);
    private const int TrustEExplicitDistrust = unchecked((int)0x800B0111);
    private const int TrustEBadDigest = unchecked((int)0x80096010);
    private const int CertERevoked = unchecked((int)0x800B010C);
    private const int CertEExpired = unchecked((int)0x800B0101);

    /// <summary>一条 <c>WINTRUST_FILE_INFO</c> 的长度上限保护（路径最长 32 767 字符）。</summary>
    private const int MaxImagePathChars = 32 * 1024;

    /// <inheritdoc />
    public AuthenticodeResult Verify(string imagePath, SafeFileHandle? fileHandle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imagePath);

        if (imagePath.Length >= MaxImagePathChars)
        {
            // 超长路径可能是构造出来的（GetFullPath 已展开，但防御仍在边界处做）。
            return AuthenticodeResult.Failed(AuthenticodeFailure.Other, unchecked((int)0x80070057));
        }

        if (fileHandle is null && !File.Exists(imagePath))
        {
            // 路径不存在 → 无法验签。归到 Other（不是 NoSignature）：把它当"未签名"会掩盖
            // "文件在解析后、验签前消失了"这种 TOCTOU 迹象。
            return AuthenticodeResult.Failed(AuthenticodeFailure.Other, unchecked((int)0x80070002));
        }

        var fileInfoSize = (uint)Marshal.SizeOf<WinTrustFileInfo>();
        var pathPointer = Marshal.StringToHGlobalUni(imagePath);
        var fileInfoPointer = Marshal.AllocHGlobal((int)fileInfoSize);
        var dataPointer = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustData>());

        try
        {
            Marshal.StructureToPtr(
                new WinTrustFileInfo
                {
                    Size = fileInfoSize,
                    FilePath = pathPointer,

                    // B6：有句柄就按句柄验签。句柄是我们自己打开的只读句柄，且哈希随后也从它算，
                    // 因此"验签看的文件"与"算哈希的文件"在结构上是同一份。
                    FileHandle = fileHandle?.DangerousGetHandle() ?? 0,
                    KnownSubject = 0,
                },
                fileInfoPointer,
                fDeleteOld: false);

            var data = new WinTrustData
            {
                Size = (uint)Marshal.SizeOf<WinTrustData>(),
                PolicyCallbackData = 0,
                SipClientData = 0,
                UiChoice = WtdUiNone,
                RevocationChecks = WtdRevokeNone,
                UnionChoice = WtdChoiceFile,
                File = fileInfoPointer,
                StateAction = WtdStateActionVerify,
                StateData = 0,
                UrlReference = 0,
                ProvFlags = WtdCacheOnlyUrlRetrieval | WtdDisableMd2Md4,
                UiContext = 0,
                SignatureSettings = 0,
            };

            Marshal.StructureToPtr(data, dataPointer, fDeleteOld: false);

            var action = ActionGenericVerifyV2;
            var status = WinVerifyTrust(0, ref action, dataPointer);

            // A7：StateData 是 provider 分配的状态句柄，WinVerifyTrust 把它写回**非托管块**。
            // 必须从非托管块读回来再 Close——用托管副本（其中 StateData 恒为 0）去 Close
            // 关的是空句柄，等于每次验签泄漏一份 provider 上下文。
            CloseState(dataPointer, ref action);

            if (status == 0)
            {
                return AuthenticodeResult.Trusted(ReadSignerThumbprint(imagePath));
            }

            return AuthenticodeResult.Failed(Classify(status), status, TryReadSignerThumbprint(imagePath));
        }
        finally
        {
            Marshal.FreeHGlobal(dataPointer);
            Marshal.FreeHGlobal(fileInfoPointer);
            Marshal.FreeHGlobal(pathPointer);
        }
    }

    /// <summary>
    /// 用<b>非托管块里的那份</b> <see cref="WinTrustData"/> 发一次 <c>WTD_STATEACTION_CLOSE</c>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不能直接用托管副本</b>：<c>WTD_STATEACTION_VERIFY</c> 会往
    /// <c>pWVTData-&gt;hWVTStateData</c> 里写一个 provider 句柄，而写的是<b>非托管内存</b>。
    /// 托管副本的 <c>StateData</c> 从头到尾都是 0，拿它去 Close 只会关掉一个空句柄
    /// （返回成功、什么也没释放），于是每次验签泄漏一份 provider 状态。
    /// </para>
    /// <para>
    /// <b>同时必须保留其余字段</b>（<c>dwUIChoice</c> / <c>fdwRevocationChecks</c> /
    /// <c>UnionChoice</c> / <c>pFile</c>）：Close 走的是同一个 provider 上下文，
    /// 结构体被改动会让 provider 找不到自己刚建的那份状态。
    /// </para>
    /// </remarks>
    private static void CloseState(nint dataPointer, ref Guid action)
    {
        var written = Marshal.PtrToStructure<WinTrustData>(dataPointer);
        if (written.StateAction == WtdStateActionClose)
        {
            return;
        }

        written.StateAction = WtdStateActionClose;
        Marshal.StructureToPtr(written, dataPointer, fDeleteOld: false);
        _ = WinVerifyTrust(0, ref action, dataPointer);
    }

    /// <summary>
    /// 把 <c>WinVerifyTrust</c> 的返回值归类。<b>纯函数</b>，因此两种关键失败可以在没有
    /// 真实签名产物的环境里被确定性地验证（见 <c>WinVerifyTrustVerifierTests</c>）。
    /// </summary>
    /// <param name="status">返回值（0 表示成功，非 0 是 HRESULT）。</param>
    public static AuthenticodeFailure Classify(int status) => status switch
    {
        0 => AuthenticodeFailure.None,
        TrustENosignature => AuthenticodeFailure.NoSignature,
        CertEUntrustedRoot => AuthenticodeFailure.UntrustedRoot,
        TrustEExplicitDistrust => AuthenticodeFailure.ExplicitDistrust,
        TrustEBadDigest => AuthenticodeFailure.BadDigest,
        CertERevoked => AuthenticodeFailure.Revoked,
        CertEExpired => AuthenticodeFailure.Expired,
        _ => AuthenticodeFailure.Other,
    };

    /// <summary>
    /// 读签名证书指纹。<b>验签通过后</b>才调用：此时一定能从 PE 的安全目录里解析出签名者。
    /// </summary>
    private static string? ReadSignerThumbprint(string imagePath) => TryReadSignerThumbprint(imagePath);

    /// <summary>
    /// 从 PE 的嵌入签名（<c>WIN_CERTIFICATE</c> 里的 PKCS#7）里读出签名者证书的指纹。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么用 <c>CryptQueryObject</c> 而不是 <c>X509Certificate.CreateFromSignedFile</c></b>：
    /// 后者在 .NET 9 起标记为过时（SYSLIB0057，本仓库 <c>TreatWarningsAsErrors=true</c>，
    /// 又不允许 <c>#pragma warning disable</c>）。<c>CryptQueryObject</c> 正是它内部调用的东西
    /// （<c>CERT_QUERY_OBJECT_FILE</c> + <c>CERT_QUERY_CONTENT_FLAG_PKCS7_SIGNED_EMBED</c>），
    /// 只是这里直接拿证书存储里的第一张证书（= 签名者叶子证书）。
    /// </para>
    /// <para>
    /// <b>指纹的用途是"比对锚"，不是"判断可信"</b>：可信性已经由 <c>WinVerifyTrust</c> 判过。
    /// 这里只回答"是谁签的"，因此解析失败时返回 <c>null</c>，由调用方按
    /// "指纹不在锚里" 拒绝——方向仍然是 fail-closed。
    /// </para>
    /// </remarks>
    private static string? TryReadSignerThumbprint(string imagePath)
    {
        if (!CryptQueryObject(
                CertQueryObjectFile,
                imagePath,
                CertQueryContentFlagPkcs7SignedEmbed,
                CertQueryFormatFlagBinary,
                dwFlags: 0,
                out _,
                out _,
                out _,
                out var store,
                out var message,
                out _))
        {
            // 无签名 / 不是 PE / 结构损坏：此时没有签名者可言。
            return null;
        }

        try
        {
            // 按 **SignerInfo 的 CertInfo**（Issuer + SerialNumber）精确查找签名者证书。
            //
            // 为什么不能用"存储里第一张证书"或"跳过带时间戳 EKU 的证书"（2026-11-05 370 实测）：
            // 签名带 RFC3161 时间戳后，PKCS#7 的 certificate 集合里会混入 TSA 证书与 TSA 的根，
            // 而 CertEnumCertificatesInStore 的顺序不保证签名者在最前。实测依次拿到
            // 51D9ABDA（TSA 证书）与 A99D5B79（TSA 根，无 EKU → 启发式认不出），
            // 与 capability 锚（发布证书 5A9EF7E4…）比对必然失败，表现为
            // hello → denied:cert-thumbprint-not-in-anchor，UI 侧只看到"握手被拒绝：未授权"。
            //
            // 精确做法：向签名消息要"签名者的 CERT_INFO"，再让 crypt32 在证书存储里按
            // Issuer+Serial 匹配（CERT_FIND_SUBJECT_CERT）。这条路与证书集合顺序、EKU 内容无关。
            uint infoSize = 0;
            if (!CryptMsgGetParam(message, CmsgSignerCertInfoParam, 0, 0, ref infoSize) || infoSize == 0)
            {
                return null;
            }

            nint certInfo = Marshal.AllocHGlobal((int)infoSize);
            nint context = 0;
            try
            {
                if (!CryptMsgGetParam(message, CmsgSignerCertInfoParam, 0, certInfo, ref infoSize))
                {
                    return null;
                }

                context = CertFindCertificateInStore(
                    store, X509AsnEncoding | Pkcs7AsnEncoding, 0, CertFindSubjectCert, certInfo, 0);
                if (context == 0)
                {
                    return null;
                }

                var certContext = Marshal.PtrToStructure<CertContext>(context);
                if (certContext.CertEncoded == 0 || certContext.CertEncodedSize == 0)
                {
                    return null;
                }

                var bytes = new byte[certContext.CertEncodedSize];
                Marshal.Copy(certContext.CertEncoded, bytes, 0, bytes.Length);
                var certificate = X509CertificateLoader.LoadCertificate(bytes);
                try
                {
                    return certificate.Thumbprint;
                }
                finally
                {
                    certificate.Dispose();
                }
            }
            finally
            {
                if (context != 0)
                {
                    _ = CertFreeCertificateContext(context);
                }

                Marshal.FreeHGlobal(certInfo);
            }
        }
        finally
        {
            if (message != 0)
            {
                // **message 是 HCRYPTMSG（加密消息句柄），不是证书上下文**。
                // CryptQueryObject 的 phMsg 输出必须用 CryptMsgClose 释放；
                // 之前误传给 CertFreeCertificateContext，native 层把消息句柄当
                // CERT_CONTEXT 解引用 → 访问违例 → 进程终止（.NET 10 对 stub 里的
                // 硬件异常不做 catch，直接 fail-fast）。
                // 之所以 1768 个测试都没抓到：这条路径只在"验签通过后读签名者指纹"
                // 时走到，单测全部用假 verifier，真机第一次有客户端验签通过才首次执行。
                // （370 真机 2026-11-02：UI 连接 → AgentService 进程死亡 → Guardian
                // 拉起 → 再次崩，形成循环，且预认证阶段审计被抑制，日志毫无痕迹。）
                _ = CryptMsgClose(message);
            }

            if (store != 0)
            {
                _ = CertCloseStore(store, dwFlags: 0);
            }
        }
    }

    /// <summary>
    /// 是否时间戳服务（TSA）证书。判据是扩展密钥用法里的 timeStamping（RFC 3161 常用）
    /// 与 Microsoft 时间戳服务 OID——代码签名证书两者都不含。
    /// </summary>
    /// <remarks>
    /// 只看 EKU 而不看 Subject：TSA 证书的 Subject 由公共时间源决定（DigiCert/Sectigo…），
    /// 按名字匹配必然脆。EKU 是用途声明，是这类判断的稳定依据。
    /// </remarks>
    private static bool IsTimestampingCertificate(X509Certificate2 certificate)
    {
        foreach (var extension in certificate.Extensions)
        {
            if (extension is not X509EnhancedKeyUsageExtension eku)
            {
                continue;
            }

            foreach (var oid in eku.EnhancedKeyUsages)
            {
                if (oid.Value is "1.3.6.1.5.5.7.3.8" or "1.3.6.1.4.1.311.3.3.1")
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>CMSG_SIGNER_CERT_INFO_PARAM：向签名消息要签名者的 CERT_INFO。</summary>
    private const uint CmsgSignerCertInfoParam = 7;

    private const uint X509AsnEncoding = 0x0000_0001;
    private const uint Pkcs7AsnEncoding = 0x0001_0000;

    /// <summary>CERT_FIND_SUBJECT_CERT = CERT_COMPARE_MASK(0xFFFF0000) | CERT_COMPARE_SUBJECT_CERT(0x000B)。</summary>
    private const uint CertFindSubjectCert = 0x000B_000B;

    [LibraryImport("crypt32.dll", EntryPoint = "CryptMsgGetParam", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptMsgGetParam(nint hCryptMsg, uint dwParamType, uint dwIndex, nint pvData, ref uint pcbData);

    [LibraryImport("crypt32.dll", EntryPoint = "CertFindCertificateInStore", SetLastError = true)]
    private static partial nint CertFindCertificateInStore(
        nint hCertStore, uint dwCertEncodingType, uint dwFindFlags, uint dwFindType, nint pvFindPara, nint pPrevCertContext);

    private const uint CertQueryObjectFile = 1;
    private const uint CertQueryContentFlagPkcs7SignedEmbed = 0x0000_0400;
    private const uint CertQueryFormatFlagBinary = 0x0000_0002;

    [LibraryImport("crypt32.dll", EntryPoint = "CryptQueryObject", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptQueryObject(
        uint dwObjectType,
        string pvObject,
        uint dwExpectedContentTypeFlags,
        uint dwExpectedFormatTypeFlags,
        uint dwFlags,
        out uint pdwMsgAndCertEncodingType,
        out uint pdwContentType,
        out uint pdwFormatType,
        out nint phCertStore,
        out nint phMsg,
        out nint ppvContext);

    [LibraryImport("crypt32.dll", EntryPoint = "CertEnumCertificatesInStore", SetLastError = true)]
    private static partial nint CertEnumCertificatesInStore(nint hCertStore, nint pPrevCertContext);

    [LibraryImport("crypt32.dll", EntryPoint = "CertFreeCertificateContext")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CertFreeCertificateContext(nint pCertContext);

    [LibraryImport("crypt32.dll", EntryPoint = "CryptMsgClose")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptMsgClose(nint hCryptMsg);

    [LibraryImport("crypt32.dll", EntryPoint = "CertCloseStore")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CertCloseStore(nint hCertStore, uint dwFlags);

    /// <summary><c>CERT_CONTEXT</c>（与 wincrypt.h 逐字段对应）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct CertContext
    {
        internal uint CertEncodingType;
        internal nint CertEncoded;
        internal uint CertEncodedSize;
        internal nint CertInfo;
        internal nint CertStore;
    }

    [LibraryImport("wintrust.dll", EntryPoint = "WinVerifyTrust", SetLastError = true)]
    private static partial int WinVerifyTrust(nint hwnd, ref Guid actionId, nint winTrustData);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustFileInfo
    {
        internal uint Size;
        internal nint FilePath;
        internal nint FileHandle;
        internal nint KnownSubject;
    }

    /// <summary>
    /// <c>WINTRUST_DATA</c>。联合体被压成单个 <see cref="nint"/>（<c>WTD_CHOICE_FILE</c> 时是
    /// <c>WINTRUST_FILE_INFO*</c>）。<b>字段顺序与 winnt.h 逐字对应</b>，不得重排/合并。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        internal uint Size;
        internal nint PolicyCallbackData;
        internal nint SipClientData;
        internal uint UiChoice;
        internal uint RevocationChecks;
        internal uint UnionChoice;
        internal nint File;
        internal uint StateAction;
        internal nint StateData;
        internal nint UrlReference;
        internal uint ProvFlags;
        internal uint UiContext;
        internal nint SignatureSettings;
    }
}
