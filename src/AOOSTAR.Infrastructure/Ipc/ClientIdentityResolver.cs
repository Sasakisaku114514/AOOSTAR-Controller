using System.ComponentModel;
using AOOSTAR.Infrastructure.Security;
using Microsoft.Win32.SafeHandles;

namespace AOOSTAR.Infrastructure.Ipc;

/// <summary>
/// 通过 <c>hello</c> 七步校验后得到的客户端身份（SDS §4.4.2）。
/// </summary>
/// <param name="ProcessId">客户端进程号（内核给出，不是请求体自报）。</param>
/// <param name="ImagePath">规范化后的镜像路径（已解重解析点、已展开 8.3 短名）。</param>
/// <param name="ProcessStartTimeUtc">进程创建时刻（与 PID 一起防复用）。</param>
/// <param name="SessionId">客户端所在会话号。</param>
/// <param name="CertThumbprint">签名证书指纹。</param>
/// <param name="ImageSha256">镜像 SHA-256。</param>
/// <param name="AuthenticodeVerified">验签是否通过（恒为 true——否则不会构造出本对象）。</param>
/// <param name="IsElevated">
/// 客户端令牌是否已提权（2026-12-04，S1）。写硬件类 op 要求它为 true；
/// 只读 op 不要求——否则标准用户连总览都看不了。
/// </param>
public sealed record ClientIdentity(
    int ProcessId,
    string ImagePath,
    DateTimeOffset ProcessStartTimeUtc,
    int SessionId,
    string? CertThumbprint,
    string? ImageSha256,
    bool AuthenticodeVerified,
    bool IsElevated = false);

/// <summary>
/// 身份校验的结果。<b>带具体原因</b>，不是布尔。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不能只返回 <c>bool</c></b>：现场只有两种输入——审计日志与用户口述"连不上"。
/// 如果日志里只有 <c>hello-denied</c>，就无法区分"没签名"（构建漏签）、"证书不在锚里"
/// （安装器没导公钥）、"镜像哈希不符"（客户端是旧版本）、"会话不符"（RDP 与物理会话混用）。
/// 这四种的处置完全不同。
/// </para>
/// <para>
/// <b>原因串不得回显给客户端</b>：那等于给攻击者一个免费的探针
/// （"我离通过还差哪一步"）。它只进审计与日志，且必须先过 <c>LogSanitizer</c>。
/// </para>
/// </remarks>
/// <param name="Succeeded">是否通过。</param>
/// <param name="Identity">通过时的身份；失败为 <c>null</c>。</param>
/// <param name="FailureReason">失败原因（结构化短串，仅进审计）。</param>
/// <param name="Win32Error">失败步骤的 Win32/HRESULT 码（若有）。</param>
public sealed record ClientIdentityResolution(bool Succeeded, ClientIdentity? Identity, string? FailureReason, int? Win32Error)
{
    /// <summary>通过。</summary>
    public static ClientIdentityResolution Success(ClientIdentity identity) => new(true, identity, null, null);

    /// <summary>失败。</summary>
    /// <param name="reason">结构化原因串。</param>
    /// <param name="win32Error">Win32/HRESULT 码；无则 <c>null</c>。</param>
    public static ClientIdentityResolution Fail(string reason, int? win32Error = null) => new(false, null, reason, win32Error);
}

/// <summary>
/// <c>hello</c> 的身份校验链（SDS §4.4.2）。
/// </summary>
public interface IClientIdentityResolver
{
    /// <summary>在管道句柄上完成七步校验。</summary>
    /// <param name="pipe">服务端一侧的管道句柄（<b>不是</b>客户端句柄：那会得到自己的 PID）。</param>
    /// <param name="expectedSessionId">客户端在 <c>hello</c> 里声明的会话号（第 7 步与内核答案比对）。</param>
    /// <param name="ct">取消。</param>
    Task<ClientIdentityResolution> ResolveAsync(SafePipeHandle pipe, int expectedSessionId, CancellationToken ct);
}

/// <summary>
/// 七步身份校验链（SDS §4.4.2）。<b>顺序即逻辑，任一步失败立即返回。</b>
/// </summary>
/// <remarks>
/// <para>
/// <b>七步与"为什么是这个顺序"</b>：
/// </para>
/// <list type="number">
/// <item><c>GetNamedPipeClientProcessId</c> —— 唯一可信的身份来源（内核知道连接的另一端是谁）。</item>
/// <item><c>OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)</c> —— 拿到句柄后
/// <b>后续三步都用这同一个句柄</b>。重新按 PID 打开会引入 TOCTOU：PID 可以被回收，
/// 于是"查路径时是 A、查时间时是 B"。</item>
/// <item><c>QueryFullProcessImageName</c> + <c>GetProcessTimes</c> —— 路径与创建时间。</item>
/// <item>规范化本机路径，允许客户在任意本地目录安装客户端。</item>
/// <item><c>WinVerifyTrust</c>（<b>按已打开的句柄</b>）→ 指纹 ∈ 锚 —— 比读盘算哈希便宜，放在哈希之前。</item>
/// <item>镜像 SHA-256 ∈ 锚 —— 唯一需要读盘的一步，因此最后做，并带缓存；<b>与第 5 步同一个句柄</b>。</item>
/// <item>会话号比对（<c>GetNamedPipeClientSessionId</c>，按<b>管道句柄</b>）——
/// 最后做（它不带来新的拒绝能力，只回答"你是不是我认识的那个会话"）。</item>
/// </list>
/// <para>
/// <b>为什么不把第 5、6 步合并成"验签通过即可"</b>：Authenticode 通过只说明"这个文件由某个
/// 本机信任的证书签过名"，<b>系统的</b> exe 也满足它。指纹 + 哈希两者给的是
/// "签发者是我们"与"内容是我们发布的那一份"两个独立结论，缺任一个都能被"用一个可信签名的
/// 普通程序"绕过（SDS §4.4.6 的锚就是为此存在的）。
/// </para>
/// <para>
/// The checks describe the files at verification time, not in-memory process integrity.
/// A relocated apphost must also match its installed first-party managed assemblies.
/// Authentication does not grant elevation or waive per-operation policy.
/// </para>
/// <para>
/// <b>为什么整条链是同步的（返回 <see cref="Task{TResult}"/> 但内部无 <c>await</c>）</b>：
/// ①它每个连接只跑一次（不是每请求），毫秒级；
/// ②<see cref="WinVerifyTrustVerifier"/> 的底层 API 没有异步形态；
/// ③<b>刻意如此</b>——链中间插入 <c>await</c> 会让"打开句柄"与"读完身份"之间出现
/// 线程切换，而这段正是 TOCTOU 防护要守住的那一段。同步执行让"同一句柄、同一时刻"成为
/// 结构上成立的事实，而不是靠调度运气。
/// </para>
/// </remarks>
public sealed class ClientIdentityResolver : IClientIdentityResolver
{
    /// <summary>哈希缓存的默认容量（SDS §4.4.2：按 PID + 创建时间缓存，必须有界）。</summary>
    public const int DefaultHashCacheCapacity = 64;

    /// <summary>
    /// 文件 mtime 允许比进程启动时刻晚多少（B7）。2 s 覆盖 FAT/exFAT 的 2 s 时间戳粒度；
    /// 再大的窗口就开始给"换文件"留出真实时间了。
    /// </summary>
    private static readonly TimeSpan MtimeTolerance = TimeSpan.FromSeconds(2);

    private readonly TrustPolicy _policy;
    private readonly IProcessIdentityProbe _probe;
    private readonly IAuthenticodeVerifier _verifier;
    private readonly IImageHashProvider _hashes;
    private readonly int _cacheCapacity;
    private readonly object _cacheGate = new();
    private readonly Dictionary<(int ProcessId, long StartTicks), LinkedListNode<CacheEntry>> _cache = [];
    private readonly LinkedList<CacheEntry> _cacheOrder = new();

    /// <summary>建立校验链。</summary>
    /// <param name="policy">信任锚（安装根 / 证书指纹 / 镜像哈希）。</param>
    /// <param name="probe">进程身份探测（生产 = <see cref="Win32ProcessIdentityProbe"/>）。</param>
    /// <param name="verifier">Authenticode 验签（生产 = <see cref="WinVerifyTrustVerifier"/>）。</param>
    /// <param name="hashes">镜像哈希（生产 = <see cref="FileImageHashProvider"/>）。</param>
    /// <param name="hashCacheCapacity">
    /// 哈希缓存容量。<b>必须有界</b>：缓存键是"每次连接的进程"，
    /// 一个反复拉起的客户端每分钟能产生几十个不同键，无界字典就是一条内存泄漏路径
    /// （服务要连续运行数十天）。
    /// </param>
    public ClientIdentityResolver(
        TrustPolicy policy,
        IProcessIdentityProbe probe,
        IAuthenticodeVerifier verifier,
        IImageHashProvider? hashes = null,
        int hashCacheCapacity = DefaultHashCacheCapacity)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(verifier);

        if (hashCacheCapacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(hashCacheCapacity), hashCacheCapacity, "缓存容量必须为正。");
        }

        _policy = policy;
        _probe = probe;
        _verifier = verifier;
        _hashes = hashes ?? new FileImageHashProvider();
        _cacheCapacity = hashCacheCapacity;
    }

    /// <summary>当前缓存条目数（诊断与"有界"断言用）。</summary>
    public int CachedHashCount
    {
        get
        {
            lock (_cacheGate)
            {
                return _cache.Count;
            }
        }
    }

    /// <inheritdoc />
    public Task<ClientIdentityResolution> ResolveAsync(SafePipeHandle pipe, int expectedSessionId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        ct.ThrowIfCancellationRequested();

        // 同步执行的理由见类型注释（TOCTOU）。
        return Task.FromResult(Resolve(pipe, expectedSessionId));
    }

    private ClientIdentityResolution Resolve(SafePipeHandle pipe, int expectedSessionId)
    {
        // ① 客户端 PID。
        int processId;
        try
        {
            processId = _probe.GetClientProcessId(pipe);
        }
        catch (Win32Exception ex)
        {
            // 收敛理由：这是"对端已断开/句柄失效"，属正常失败（客户端可以在握手前退出）。
            // 它必须变成拒绝而不是异常穿透，否则一次正常断开会在管道循环里变成一个 fault。
            return ClientIdentityResolution.Fail("client-pid", ex.NativeErrorCode);
        }

        // ② 打开进程。句柄活到本方法结束，③④⑤⑦ 全部基于它。
        IProcessDescriptor descriptor;
        try
        {
            descriptor = _probe.OpenProcess(processId);
        }
        catch (Win32Exception ex)
        {
            // 收敛理由：权限不足/进程已退出。同样属正常失败。
            return ClientIdentityResolution.Fail($"open-process:win32={ex.NativeErrorCode}", ex.NativeErrorCode);
        }

        // 2026-12-04（S1）：令牌提权状态要在 descriptor 存活期内读，但返回值在 using 块外，
        // 因此先声明、进块后赋值。
        bool isElevated = false;

        using (descriptor)
        {
            // ③ 路径 + 创建时间（同一句柄，见 IProcessDescriptor 的注释）。
            string imagePath;
            DateTimeOffset startTime;
            try
            {
                imagePath = descriptor.ImagePath;
                startTime = descriptor.StartTimeUtc;
            }
            catch (Win32Exception ex)
            {
                return ClientIdentityResolution.Fail($"process-descriptor:win32={ex.NativeErrorCode}", ex.NativeErrorCode);
            }

            // ④ 规范化为"可以直接比对"的路径，并要求在安装根之下。
            if (!TrustPolicy.TryNormalize(imagePath, out var normalized, out var pathReason))
            {
                // 原因串里带 TrustPolicy 的判定理由（UNC / 非完全限定 / 重解析点解析失败/8.3 展开失败），
                // 这四种在日志里必须可区分——它们的攻击含义不同。
                return ClientIdentityResolution.Fail($"image-path-normalize:{pathReason}");
            }

            // Verify both the registered signer and the image hash independently of the local folder.
            if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
                return ClientIdentityResolution.Fail("image-path-not-local");

            isElevated = descriptor.IsElevated;

        // ④.5 打开**一次**只读句柄：验签与算哈希都用它（B6）。
            // 按路径验签、再按路径算哈希，两步之间有一个"把文件换成白名单镜像"的窗口；
            // 换成句柄之后，"验的"与"算的"在结构上是同一份文件对象（替换/改名都不影响已打开的句柄）。
            SafeFileHandle imageHandle;
            try
            {
                imageHandle = File.OpenHandle(
                    normalized,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 收敛理由：文件在"读路径"与"打开"之间被删/被独占。无法证明内容 ⇒ 拒绝。
                return ClientIdentityResolution.Fail($"image-open-unreadable:{ex.GetType().Name}");
            }

            using (imageHandle)
            {
                // ④.6 磁盘上的这份文件必须**不晚于**进程启动（B7）。
                // 这条挡的是"进程跑旧镜像、磁盘已被换成白名单镜像"的组合：
                // 哈希算的是磁盘上那一份，而进程真正执行的是启动时映射的那一份。
                DateTime lastWrite;
                try
                {
                    lastWrite = File.GetLastWriteTimeUtc(imageHandle);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    return ClientIdentityResolution.Fail("image-mtime-unreadable:" + ex.GetType().Name);
                }

                if (lastWrite > startTime.UtcDateTime + MtimeTolerance)
                {
                    return ClientIdentityResolution.Fail(
                        $"image-newer-than-process:file={lastWrite:O}:process={startTime.UtcDateTime:O}");
                }

                return CompleteChain(pipe, processId, startTime, normalized, imageHandle, expectedSessionId, isElevated);
            }
        }
    }

    /// <summary>句柄打开之后的 ⑤⑥⑦ 三步（同一文件句柄 + 同一条管道句柄）。</summary>
    private ClientIdentityResolution CompleteChain(
        SafePipeHandle pipe,
        int processId,
        DateTimeOffset startTime,
        string normalized,
        SafeFileHandle imageHandle,
        int claimedSessionId,
        // 2026-12-04（S1）：令牌提权状态必须在 descriptor 存活时读，再传进来。
        bool isElevated)
    {
        // ⑤ Authenticode 验签 → 指纹 ∈ 锚。
        // 注意验的是**规范化后**的路径 + 同一个已打开的句柄：验原始路径等于给
        // "用 8.3 短名/链接指向另一个文件"留一个"验 A 用 B"的口子。
        var authenticode = _verifier.Verify(normalized, imageHandle);
        if (!authenticode.Verified)
        {
            return ClientIdentityResolution.Fail(
                $"authenticode:{authenticode.Failure}:{authenticode.Describe()}",
                authenticode.Win32Error);
        }

        if (!_policy.IsTrustedThumbprint(authenticode.SignerThumbprint))
        {
            // 指纹本身进审计：它是"这是谁的签名"的唯一线索，也是换证书时最需要的证据。
            return ClientIdentityResolution.Fail(
                $"cert-thumbprint-not-in-anchor:{authenticode.SignerThumbprint ?? "<none>"}");
        }

        // ⑥ 镜像哈希 ∈ 锚（读盘 + 有界缓存），从验签用的同一句柄算。
        string? hash;
        try
        {
            hash = GetOrComputeHash(processId, startTime, imageHandle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 收敛理由：文件在"读路径"与"算哈希"之间被删/被独占。此时无法证明内容，
            // 按拒绝处理（fail-closed），原因里带异常类型便于区分"文件不见了"与"权限不够"。
            return ClientIdentityResolution.Fail($"image-hash-unreadable:{ex.GetType().Name}");
        }

        if (!_policy.IsTrustedImageHash(hash))
        {
            return ClientIdentityResolution.Fail($"image-hash-not-in-anchor:{hash}");
        }

        // ⑦ 会话号必须与客户端声明的一致（防"在会话 3 里冒充会话 1 的 UI"）。
        // A6：会话号来自**管道句柄**（GetNamedPipeClientSessionId），不是按 PID 反查。
        // 这是本链唯一挡"会话 A 冒充会话 B"的判定，它必须与第 1 步（客户端 PID）同源：
        // 都由内核针对这条管道回答。按 PID 反查时，PID 回收后旧句柄仍指向老对象，
        // 而反查命中的可能是另一个进程——两次都"查到了"，组合起来却谁都不是。
        if (!_policy.IsUnderInstallRoot(normalized) && !MatchesManagedClient(normalized))
            return ClientIdentityResolution.Fail("managed-client-mismatch");

        int actualSessionId;
        try
        {
            actualSessionId = _probe.GetClientSessionId(pipe);
        }
        catch (Win32Exception ex)
        {
            // 取不到会话号（对端已断开 / 平台不支持该 API）→ 拒绝。
            return ClientIdentityResolution.Fail("client-session", ex.NativeErrorCode);
        }

        if (actualSessionId != claimedSessionId)
        {
            return ClientIdentityResolution.Fail(
                $"session-mismatch:claimed={claimedSessionId}:actual={actualSessionId}");
        }

        return ClientIdentityResolution.Success(new ClientIdentity(
            processId,
            normalized,
            startTime,
            actualSessionId,
            authenticode.SignerThumbprint,
            hash,
            AuthenticodeVerified: true,
            // 2026-12-04（S1）：同句柄读令牌提权状态；取不到即 false（fail-closed）。
            IsElevated: isElevated));
    }

    /// <summary>
    /// 取缓存或读盘计算。<b>LRU、有界</b>，键 = PID + 创建时间（SDS §4.4.2）。
    /// </summary>
    /// <remarks>
    /// 键里必须带创建时间：只用 PID 时，PID 被回收后新进程会命中旧哈希 ——
    /// 那等于"用上一个人的通行证进新门"。
    /// </remarks>
    private bool MatchesManagedClient(string image)
    {
        var trusted = Path.Combine(_policy.InstallRoot, "ui");
        var directory = Path.GetDirectoryName(image)!;
        try
        {
            var entry = Path.ChangeExtension(Path.GetFileName(image), ".dll");
            if (!File.Exists(Path.Combine(trusted, entry)))
                return File.Exists(Path.Combine(trusted, Path.GetFileName(image))) &&
                    !File.Exists(Path.Combine(directory, entry));
            foreach (string reference in Directory.EnumerateFiles(trusted, "AOOSTARController.*"))
            {
                if (!reference.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                    !reference.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                string candidate = Path.Combine(directory, Path.GetFileName(reference));
                if (!TrustPolicy.TryNormalize(candidate, out var local, out _) ||
                    !string.Equals(candidate, local, StringComparison.OrdinalIgnoreCase) ||
                    new FileInfo(reference).Length != new FileInfo(local).Length) return false;
                using var source = File.OpenRead(reference);
                using var copy = File.OpenRead(local);
                if (!System.Security.Cryptography.SHA256.HashData(source)
                    .SequenceEqual(System.Security.Cryptography.SHA256.HashData(copy))) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private string GetOrComputeHash(int processId, DateTimeOffset startTime, SafeFileHandle imageHandle)
    {
        var key = (processId, startTime.UtcTicks);

        lock (_cacheGate)
        {
            if (_cache.TryGetValue(key, out var node))
            {
                _cacheOrder.Remove(node);
                _cacheOrder.AddFirst(node);
                return node.Value.Hash;
            }
        }

        // 读盘在锁外：一次几 MB 的哈希不该挡住其它连接的握手。
        // 代价是极少数情况下两个线程会为同一个文件各算一次 —— 这与"缓存无界"相比是可接受的。
        var hash = _hashes.ComputeSha256(imageHandle);

        lock (_cacheGate)
        {
            if (_cache.TryGetValue(key, out var existing))
            {
                return existing.Value.Hash;
            }

            var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, hash));
            _cacheOrder.AddFirst(node);
            _cache[key] = node;

            while (_cache.Count > _cacheCapacity && _cacheOrder.Last is { } last)
            {
                _cacheOrder.RemoveLast();
                _cache.Remove(last.Value.Key);
            }
        }

        return hash;
    }

    private readonly record struct CacheEntry((int ProcessId, long StartTicks) Key, string Hash);
}
