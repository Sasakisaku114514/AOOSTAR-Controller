using AOOSTAR.Application.Control;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Infrastructure.Security;
using Microsoft.Win32.SafeHandles;

namespace AOOSTAR.Infrastructure.Ipc;

/// <summary>
/// <see cref="IManualTargetSink"/> 的生产实现：把协议层的窄接口接到 <see cref="ControlWorker"/>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要这一层适配</b>：协议层的测试不该为了验证"租约/版本/参数校验的顺序"
/// 而构造一整个控制栈（九个依赖 + 一个消费循环）。适配类只有三行转发，
/// 却让"校验顺序"这条安全属性可以被单独钉死；生产装配时它等价于直接调用。
/// </para>
/// <para>
/// <b>不做任何加工</b>：这里不重复校验会话号、不重复夹取范围——那些是
/// <see cref="ControlWorker.SetManualTargetAsync"/> 的职责（M4-A 已经实现且被测试覆盖）。
/// 在适配层再判一次会让"到底谁在判"变成两个可能不一致的答案。
/// </para>
/// </remarks>
public sealed class ControlWorkerManualTarget : IManualTargetSink
{
    private readonly ControlWorker _worker;

    /// <summary>包装一个控制编排者。</summary>
    public ControlWorkerManualTarget(ControlWorker worker)
    {
        ArgumentNullException.ThrowIfNull(worker);
        _worker = worker;
    }

    /// <inheritdoc />
    public bool IsFallingBack => _worker.IsFallingBack;

    /// <inheritdoc />
    public int? ManualChannel => _worker.ManualChannel;

    /// <inheritdoc />
    public Task<ManualTargetResult> SetManualTargetAsync(int callerSessionId, double percent, CancellationToken ct) =>
        _worker.SetManualTargetAsync(callerSessionId, percent, ct);
}

#if GLFIP_DEVCONNECT
/// <summary>
/// 开发通道的实现（SDS §4.4.6，<b>只在开发构建存在</b>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要这条通道</b>：<c>dotnet.exe AOOSTAR.UI.dll</c> 的镜像路径是
/// <c>C:\Program Files\dotnet\dotnet.exe</c>、签名主体是 Microsoft，会被"必须在安装根下 +
/// 指纹属于我们的锚"这条规则拒掉。开发期每次都要重新签名部署不现实，于是单开一条
/// <b>令牌化</b>的通道。
/// </para>
/// <para>
/// <b>为什么令牌不是"文件存在即放行"</b>：那样任何能在安装目录写文件的人（安装目录 ACL 只给
/// SYSTEM/Administrators，但开发机常常是管理员在跑）都能永久通过。因此要求
/// ①客户端提交 base64(32 B)；②服务端定长时间比较；③<b>通过后立即删除</b>（一次性）；
/// ④文件 ACL 必须只给 SYSTEM/Administrators。四条缺一，通道就退化成后门。
/// </para>
/// <para>
/// <b>命令行校验（C1，SDS §4.4.6 明文要求）</b>：光有"镜像必须是 dotnet.exe"是不够的——
/// 拿到令牌的人可以用 <c>dotnet.exe</c> 跑任意自己写的托管程序，从而获得完整 IPC 权限。
/// 因此还要读<b>同一个进程句柄</b>上的命令行（<c>NtQueryInformationProcess</c> 的
/// <c>ProcessCommandLineInformation</c>，类 60），要求
/// ①host 是 <c>dotnet.exe</c>；②第一个非选项参数是 <c>.dll</c>；
/// ③文件名 ∈ {<c>AOOSTAR.UI.dll</c>, <c>AOOSTAR.HwVerify.dll</c>}；④规范化路径在 <c>InstallRoot</c> 下。
/// 取不到命令行 → <b>拒绝</b>（fail-closed）：证明不了就不放行。
/// </para>
/// <para>
/// <b>信任锚是令牌文件，不是证书锚（B13，必须写明）</b>：本通道<b>不</b>校验签名指纹是否 ∈
/// <c>TrustPolicy.CertThumbprints</c>，也不校验镜像哈希 ∈ <c>TrustPolicy.ImageSha256</c>——
/// 它验的是 <c>dotnet.exe</c> 的微软签名（"这个 host 不是被替换过的"），而"允许谁进来"由
/// <b>一次性令牌 + 文件 ACL</b> 决定。这与严格链的信任模型不同，且是刻意的：
/// 开发构建的产物根本没有我们的签名，把证书锚套上去只会让通道永远打不开。
/// 将来若有人以为"它也继承了锚"，就会把令牌文件当成一个无足轻重的开关——
/// 实际上它是这条通道<b>唯一</b>的准入凭据。
/// </para>
/// </remarks>
public sealed class DevConnectGate : IDevConnectGate
{
    private readonly DevToken _token;
    private readonly TrustPolicy _policy;
    private readonly IProcessIdentityProbe _probe;
    private readonly IAuthenticodeVerifier _verifier;

    private DevConnectGate(DevToken token, TrustPolicy policy, IProcessIdentityProbe probe, IAuthenticodeVerifier verifier)
    {
        _token = token;
        _policy = policy;
        _probe = probe;
        _verifier = verifier;
    }

    /// <summary>创建闸门（令牌文件路径 = <c>{InstallRoot}\AOOSTAR.devtoken</c>）。</summary>
    public static DevConnectGate Create(TrustPolicy policy, IDevTokenAclChecker? aclChecker = null, IProcessIdentityProbe? probe = null, IAuthenticodeVerifier? verifier = null)
    {
        ArgumentNullException.ThrowIfNull(policy);

        var path = Path.Combine(policy.InstallRoot, DevToken.DefaultFileName);
        var token = DevToken.Open(path, aclChecker ?? new WindowsDevTokenAclChecker());

        return new DevConnectGate(
            token,
            policy,
            probe ?? new Win32ProcessIdentityProbe(),
            verifier ?? new WinVerifyTrustVerifier());
    }

    /// <inheritdoc />
    public bool TryRedeem(
        SafePipeHandle pipe,
        string? submittedToken,
        int expectedSessionId,
        out ClientIdentity? identity,
        out string? reason)
    {
        identity = null;

        // ① 令牌（一次性 + 定长比较 + ACL 检查都在 TryConsume 里）。
        if (!_token.TryConsume(submittedToken, out var tokenError))
        {
            // 区分"没交令牌"与"令牌不对"只进审计，不回显给客户端（否则等于给爆破反馈）。
            reason = "devtoken:" + tokenError;
            return false;
        }

        // ② 进程身份（这里不要求落在安装根下：dotnet.exe 就在 Program Files\dotnet）。
        int processId;
        IProcessDescriptor descriptor;
        try
        {
            processId = _probe.GetClientProcessId(pipe);
            descriptor = _probe.OpenProcess(processId);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            reason = $"dev-process:win32={ex.NativeErrorCode}";
            return false;
        }

        using (descriptor)
        {
            var imagePath = descriptor.ImagePath;

            // ③ 必须是 dotnet.exe（开发期客户端形态）。
            if (!string.Equals(Path.GetFileName(imagePath), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            {
                reason = "dev-image-not-dotnet";
                return false;
            }

            // ④ 必须验签通过：SAC enforce 的机器上未签名入口本来就跑不起来，
            // 这里再确认一次，避免"关掉 SAC 的开发机上形成免签通道"。
            // 注意这里<b>不</b>比指纹/哈希锚：本通道的信任锚是令牌文件（见类型注释的 B13）。
            var authenticode = _verifier.Verify(imagePath, fileHandle: null);
            if (!authenticode.Verified)
            {
                reason = "dev-authenticode:" + authenticode.Describe();
                return false;
            }

            // ⑤ 会话一致（与严格链同一条判据，且同源：都从管道句柄取）。
            int sessionId;
            try
            {
                sessionId = _probe.GetClientSessionId(pipe);
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                reason = $"dev-session:win32={ex.NativeErrorCode}";
                return false;
            }

            if (sessionId != expectedSessionId)
            {
                reason = $"dev-session-mismatch:claimed={expectedSessionId}:actual={sessionId}";
                return false;
            }

            // ⑥ 命令行必须指向安装根下的白名单托管程序集（C1，SDS §4.4.6 明文要求）。
            // 用第 2 步拿到的**同一个**进程句柄读（descriptor 内部持有它），
            // 且取不到就拒绝——见 DevCommandLine 的注释。
            var commandLine = descriptor.ReadCommandLine();
            if (!DevCommandLine.IsTrusted(commandLine, _policy, out var lineReason))
            {
                reason = "dev-commandline:" + lineReason;
                return false;
            }

            identity = new ClientIdentity(
                processId,
                imagePath,
                descriptor.StartTimeUtc,
                sessionId,
                authenticode.SignerThumbprint,
                ImageSha256: null,
                AuthenticodeVerified: true);

            reason = null;
            return true;
        }
    }
}
#endif
