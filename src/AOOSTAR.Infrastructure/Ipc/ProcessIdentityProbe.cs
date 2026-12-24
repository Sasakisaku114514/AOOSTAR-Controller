using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static AOOSTAR.Infrastructure.Ipc.Native.NativeMethods;

namespace AOOSTAR.Infrastructure.Ipc;

/// <summary>
/// 一个进程的身份快照（<c>hello</c> 第 2–3 步的产物，绑定在<b>同一个</b>进程句柄上）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是一个"快照对象"而不是三个独立的查询方法</b>：镜像路径、创建时间、命令行三者必须
/// 来自同一个句柄、同一时刻。分三次按 PID 打开，中间的任意一拍 PID 都可能被回收给另一个进程，
/// 于是"路径是 A 的、创建时间是 B 的、命令行是 C 的"——三项各自都"查到了"，组合起来却谁都不是。
/// </para>
/// <para>
/// <b>会话号为什么<b>不在</b>这里（M4-B 修订 A6）</b>：它原本是
/// <c>SessionId = ProcessIdToSessionId(processId)</c>——<b>按 PID 反查</b>，不是按句柄。
/// 那句"三个属性在构造时一次读完"因此是错的：PID 被回收后旧句柄仍指向老对象，
/// 而 <c>ProcessIdToSessionId</c> 查到的是<b>另一个进程</b>的会话。会话号改由
/// <see cref="IProcessIdentityProbe.GetClientSessionId"/> 从<b>管道句柄</b>上取
/// （<c>GetNamedPipeClientSessionId</c>），比进程句柄更强：它回答的是"这条管道的对端在哪个会话"。
/// 把它继续留在本接口上会让"按 PID 反查"随时可以重新长回来，因此删掉。
/// </para>
/// </remarks>
public interface IProcessDescriptor : IDisposable
{
    /// <summary>进程号。</summary>
    int ProcessId { get; }

    /// <summary>完整镜像路径（Win32 形式，未规范化）。</summary>
    string ImagePath { get; }

    /// <summary>进程创建时刻（UTC）。与 PID 一起构成"这是同一个进程"的判据。</summary>
    DateTimeOffset StartTimeUtc { get; }

    /// <summary>
    /// 完整命令行（含 argv[0]）；<b>取不到时返回 <c>null</c></b>（调用方必须按拒绝处理）。
    /// </summary>
    /// <remarks>
    /// 用方法而不是属性是有意的：属性读起来像"白送的事实"，而它可能失败、
    /// 且是"只能来自这个句柄"的一次查询。开发通道的 C1 判定依赖它。
    /// </remarks>
    string? ReadCommandLine();

    /// <summary>
    /// 该进程的令牌是否为"已提权"（UAC 提升后的管理员、或 SYSTEM）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>2026-12-04（S1）为什么加到身份链上</b>：写硬件（<c>power.apply</c> / <c>fan.set</c> 等）
    /// 的 IPC 命令此前只校验"镜像身份"，不校验"发起者是否有权写硬件"。管道 ACL 允许
    /// Authenticated Users 连接，因此任意标准用户运行已签名的 UI 就能让 SYSTEM 服务代写功耗墙。
    /// </para>
    /// <para>
    /// <b>取不到按未提权处理（fail-closed）</b>：令牌查询失败时不能假设"大概是管理员"。
    /// </para>
    /// </remarks>
    bool IsElevated { get; }
}

/// <summary>
/// 进程身份探测（七步校验链里所有需要内核答案的动作）。
/// </summary>
/// <remarks>
/// 抽成接口不是"为将来预留"：<b>失败路径</b>（PID 被拒、路径是 UNC、句柄拿不到、会话不符）
/// 在生产环境里几乎无法构造（要真的有一个攻击进程），只能靠注入假实现来测。
/// 生产实现只有 <see cref="Win32ProcessIdentityProbe"/>。
/// </remarks>
public interface IProcessIdentityProbe
{
    /// <summary>取管道客户端的进程号（<c>GetNamedPipeClientProcessId</c>）。</summary>
    /// <exception cref="Win32Exception">管道句柄无效或对端已断开。</exception>
    int GetClientProcessId(SafePipeHandle pipe);

    /// <summary>
    /// 取管道客户端所在的会话号（<c>GetNamedPipeClientSessionId</c>，M4-B 修订 A6）。
    /// </summary>
    /// <param name="pipe">服务端一侧的管道句柄。</param>
    /// <exception cref="Win32Exception">句柄无效、对端已断开，或平台不支持该 API（fail-closed）。</exception>
    int GetClientSessionId(SafePipeHandle pipe);

    /// <summary>以 <c>PROCESS_QUERY_LIMITED_INFORMATION</c> 打开进程并读取身份快照。</summary>
    /// <exception cref="Win32Exception">进程不存在或权限不足。</exception>
    IProcessDescriptor OpenProcess(int processId);
}

/// <summary>
/// <see cref="IProcessIdentityProbe"/> 的 Windows 实现。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么要一直握着进程句柄</b>（SDS §4.4.2 的隐含要求）：<c>OpenProcess</c> 拿到的是
/// "这个进程对象"的引用，PID 回收后旧句柄仍然指向原来那个（已终止的）对象。
/// 因此句柄在手期间读到的路径/创建时间/会话号一定属于同一个进程。
/// 反向做法（每次按 PID 重新打开）在 4 个实例、数秒的握手窗口里就可能被 PID 复用打穿。
/// </para>
/// <para>
/// <b><c>PROCESS_QUERY_LIMITED_INFORMATION</c></b> 是能查路径与创建时间的最小权限；
/// 用 <c>PROCESS_QUERY_INFORMATION</c> 会在部分受保护进程（如带 PPL 的安全产品）上被拒，
/// 而拒绝的后果是"合法客户端也连不上"。
/// </para>
/// </remarks>
public sealed class Win32ProcessIdentityProbe : IProcessIdentityProbe
{
    /// <summary>镜像路径缓冲（<c>MAX_PATH</c> 早已不够：长路径上限是 32 767）。</summary>
    private const int MaxImagePathChars = 32 * 1024;

    /// <inheritdoc />
    public int GetClientProcessId(SafePipeHandle pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);

        if (!GetNamedPipeClientProcessId(pipe, out var processId))
        {
            var error = Marshal.GetLastPInvokeError();
            throw new Win32Exception(error, $"GetNamedPipeClientProcessId 失败（Win32 {error}）");
        }

        if (processId == 0)
        {
            // 对端已断开时内核会给出 0。按失败处理而不是"当它是个进程"。
            throw new Win32Exception(0, "GetNamedPipeClientProcessId 返回 0（对端已断开）");
        }

        return checked((int)processId);
    }

    /// <inheritdoc />
    public int GetClientSessionId(SafePipeHandle pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);

        if (!GetNamedPipeClientSessionId(pipe, out var sessionId))
        {
            var error = Marshal.GetLastPInvokeError();
            throw new Win32Exception(error, $"GetNamedPipeClientSessionId 失败（Win32 {error}）");
        }

        return checked((int)sessionId);
    }

    /// <inheritdoc />
    public IProcessDescriptor OpenProcess(int processId)
    {
        if (processId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(processId), processId, "进程号必须为正。");
        }

        // 必须限定类型名：本类自己就有一个 OpenProcess 方法，无限定调用会解析到自己（无限递归）。
        var raw = Native.NativeMethods.OpenProcess(ProcessQueryLimitedInformation, bInheritHandle: false, (uint)processId);
        if (raw == 0)
        {
            var error = Marshal.GetLastPInvokeError();
            throw new Win32Exception(error, $"OpenProcess({processId}) 失败（Win32 {error}）");
        }

        var handle = new SafeProcessHandle(raw, ownsHandle: true);
        try
        {
            return new Win32ProcessDescriptor(processId, handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>句柄级快照：三个属性在构造时一次读完，之后只读。</summary>
    private sealed class Win32ProcessDescriptor : IProcessDescriptor
    {
        private readonly SafeProcessHandle _handle;

        internal Win32ProcessDescriptor(int processId, SafeProcessHandle handle)
        {
            _handle = handle;
            ProcessId = processId;
            ImagePath = ReadImagePath(handle);
            StartTimeUtc = ReadStartTime(handle);
            IsElevated = ReadIsElevated(handle);
        }

        public int ProcessId { get; }

        public string ImagePath { get; }

        public DateTimeOffset StartTimeUtc { get; }

        /// <inheritdoc />
        public bool IsElevated { get; }

        public void Dispose() => _handle.Dispose();

        /// <inheritdoc />
        public string? ReadCommandLine()
        {
            // 缓冲区按"最坏情况"一次给足：命令行上限 32767 字符（≈ 64 KB UTF-16），
            // 外加 UNICODE_STRING 结构体与两条命令的总长。取不到就返回 null 由调用方拒绝，
            // 不做"猜一个缓冲区大小再重试"——那会在失败路径上引入一个无界重试点。
            const int capacity = 192 * 1024;

            var buffer = Marshal.AllocHGlobal(capacity);
            try
            {
                var status = NtQueryInformationProcess(
                    _handle,
                    ProcessCommandLineInformationClass,
                    buffer,
                    (uint)capacity,
                    out _);

                // NTSTATUS：>= 0 成功。STATUS_INFO_LENGTH_MISMATCH / STATUS_ACCESS_DENIED 等一律当"取不到"。
                if (status < 0)
                {
                    return null;
                }

                var text = Marshal.PtrToStructure<UnicodeString>(buffer);
                if (text.Length == 0 || text.Buffer == 0)
                {
                    return null;
                }

                // 长度是字节数（不含结尾 0）；按 ushort 计字符数。
                return Marshal.PtrToStringUni(text.Buffer, text.Length / sizeof(char));
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static unsafe string ReadImagePath(SafeProcessHandle handle)
        {
            var buffer = new char[MaxImagePathChars];
            fixed (char* p = buffer)
            {
                var size = (uint)buffer.Length;
                if (!QueryFullProcessImageName(handle, dwFlags: 0, p, ref size))
                {
                    var error = Marshal.GetLastPInvokeError();
                    throw new Win32Exception(error, $"QueryFullProcessImageName 失败（Win32 {error}）");
                }

                return new string(p, 0, (int)size);
            }
        }

        private static DateTimeOffset ReadStartTime(SafeProcessHandle handle)
        {
            if (!GetProcessTimes(handle, out var creation, out _, out _, out _))
            {
                var error = Marshal.GetLastPInvokeError();
                throw new Win32Exception(error, $"GetProcessTimes 失败（Win32 {error}）");
            }

            return creation.ToDateTimeOffset();
        }

        /// <summary>
        /// 读令牌的提权状态（2026-12-04，S1）。<b>任何失败都返回 false</b>（fail-closed）：
        /// 令牌查不到时不能假设"大概是管理员"，否则这条判定等于没做。
        /// </summary>
        private static unsafe bool ReadIsElevated(SafeProcessHandle handle)
        {
            const uint tokenQuery = 0x0008;
            const int tokenElevationClass = 20; // TOKEN_INFORMATION_CLASS.TokenElevation

            if (!OpenProcessToken(handle.DangerousGetHandle(), tokenQuery, out var token) || token == 0)
            {
                return false;
            }

            try
            {
                uint elevated = 0;
                if (!GetTokenInformation(token, tokenElevationClass, &elevated, sizeof(uint), out _))
                {
                    return false;
                }

                return elevated != 0;
            }
            finally
            {
                _ = CloseHandle(token);
            }
        }
    }
}

/// <summary>
/// 计算镜像 SHA-256（<c>hello</c> 第 6 步）。
/// </summary>
/// <remarks>
/// 抽成接口的唯一理由是<b>性能与失败路径都能测</b>：生产实现要读盘（几 MB），
/// 而"哈希不在白名单"这条否定路径只需要一个固定的假哈希。
/// </remarks>
public interface IImageHashProvider
{
    /// <summary>返回大写十六进制 SHA-256（无分隔符）。</summary>
    /// <exception cref="IOException">文件读不到（已被删除/被独占）。</exception>
    string ComputeSha256(string imagePath);

    /// <summary>
    /// 从<b>已经打开的文件句柄</b>算哈希（M4-B 修订 B6）：与验签用同一个句柄，
    /// 于是"验签读了 A、算哈希读了 B"的换文件窗口不存在。
    /// </summary>
    /// <param name="handle">只读文件句柄（位置无关：实现自己按偏移读，不依赖文件指针）。</param>
    /// <exception cref="IOException">读失败。</exception>
    string ComputeSha256(SafeFileHandle handle);
}

/// <summary>
/// 读盘计算的 <see cref="IImageHashProvider"/>（每次调用都真读，缓存由调用方负责）。
/// </summary>
public sealed class FileImageHashProvider : IImageHashProvider
{
    /// <inheritdoc />
    public string ComputeSha256(string imagePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imagePath);

        // FileShare.ReadWrite | Delete：镜像正在被加载/更新时也能算哈希。
        // 用 FileShare.None 会让"服务正好在写 audit 日志、UI 正在被替换"这类场景变成
        // "无法握手"，而哈希的作用是识别版本，不是独占文件。
        using var stream = new FileStream(
            imagePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 64 * 1024,
            FileOptions.SequentialScan);

        var hash = System.Security.Cryptography.SHA256.HashData(stream);
        return Convert.ToHexString(hash);
    }

    /// <inheritdoc />
    /// <remarks>
    /// 用 <see cref="RandomAccess"/> 按偏移读，<b>不</b>把句柄包进 <see cref="FileStream"/>：
    /// 后者会接管句柄所有权，于是"验签要用它、算哈希又要用它"就变成一场 Dispose 顺序的博弈。
    /// 句柄由调用方管理，这里只读。
    /// </remarks>
    public string ComputeSha256(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);

        using var hasher = System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256);

        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long offset = 0;
            while (true)
            {
                var read = RandomAccess.Read(handle, buffer, offset);
                if (read <= 0)
                {
                    break;
                }

                hasher.AppendData(buffer, 0, read);
                offset += read;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }

        return Convert.ToHexString(hasher.GetHashAndReset());
    }
}
