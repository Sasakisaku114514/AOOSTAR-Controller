using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AOOSTAR.Infrastructure.Ipc.Native;

/// <summary>
/// `AOOSTAR.Infrastructure.Ipc` 用到的全部 P/Invoke。<b>只申明用到的</b>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么全部用 <see cref="LibraryImportAttribute"/></b>：源生成的封送在编译期生成
/// 与签名逐字对应的调用桩，参数类型/方向写错会变成编译错误；<c>DllImport</c> 的封送是运行期
/// 反射决定的，一次错误的 <c>ref</c>/<c>out</c> 只会在目标机上表现为
/// "句柄莫名其妙是 0"。另外 <c>LibraryImport</c> 不会为被裁剪的程序集静默丢掉 P/Invoke。
/// </para>
/// <para>
/// <b>全部带 <c>SetLastError = true</c></b>：本层所有失败路径都要能报出 Win32 错误码
/// （SDS §10：现场只有这个能查）。取错误码<b>必须</b>紧跟调用、用
/// <see cref="Marshal.GetLastPInvokeError"/>——它读的是本线程最后一次 <c>SetLastError=true</c>
/// 调用留下的值，中间插一句托管调用就可能被别的 P/Invoke 覆盖。
/// </para>
/// <para>
/// <b>为什么没有 <c>ConnectNamedPipe</c> / <c>DisconnectNamedPipe</c></b>：连接与断开由
/// <see cref="System.IO.Pipes.NamedPipeServerStream"/> 在我们交出去的原生句柄上驱动
/// （<see cref="System.IO.Pipes.NamedPipeServerStream.WaitForConnectionAsync"/> /
/// <c>Dispose</c>），这两个函数我们<b>一次都不会直接调用</b>。
/// 申明未使用的 P/Invoke 等于留一段"看起来在做安全检查、实际没有任何调用者"的死代码，
/// 而本文件的注释声称"只申明用到的"——两者不能同时为真。判据是"有没有调用点"，不是"规格里提没提"。
/// 附带说明 <c>ERROR_PIPE_CONNECTED</c>（535，客户端在我们调用 <c>ConnectNamedPipe</c> 之前就已连上）
/// 的边界由 BCL 在 <c>WaitForConnectionAsync</c> 内部按"视为已连接"处理，见本里程碑报告的残余风险表。
/// </para>
/// </remarks>
internal static partial class NativeMethods
{
    /// <summary><c>PIPE_ACCESS_DUPLEX</c>（SDS §4.4.1）。</summary>
    internal const uint PipeAccessDuplex = 0x0000_0003;

    /// <summary><c>FILE_FLAG_FIRST_PIPE_INSTANCE</c>（SDS §4.4.1 的防抢占第一道）。</summary>
    internal const uint FileFlagFirstPipeInstance = 0x0008_0000;

    /// <summary><c>FILE_FLAG_OVERLAPPED</c>（SDS §4.4.1：必须异步，否则 4 个实例会被同步读拖死）。</summary>
    internal const uint FileFlagOverlapped = 0x4000_0000;

    /// <summary><c>PIPE_TYPE_MESSAGE</c>。</summary>
    internal const uint PipeTypeMessage = 0x0000_0004;

    /// <summary><c>PIPE_READMODE_MESSAGE</c>。</summary>
    internal const uint PipeReadmodeMessage = 0x0000_0002;

    /// <summary><c>PIPE_REJECT_REMOTE_CLIENTS</c>（禁远程连接）。</summary>
    internal const uint PipeRejectRemoteClients = 0x0000_0008;

    /// <summary><c>SDDL_REVISION_1</c>。</summary>
    internal const uint SddlRevision1 = 1;

    /// <summary><c>PROCESS_QUERY_LIMITED_INFORMATION</c>：查镜像路径/创建时间/会话所需的最小权限。</summary>
    internal const uint ProcessQueryLimitedInformation = 0x1000;

    /// <summary><c>ERROR_ACCESS_DENIED</c>。抢占（含"同名管道已被别人以 FIRST_PIPE_INSTANCE 创建"）走它。</summary>
    internal const int ErrorAccessDenied = 5;

    /// <summary>
    /// <c>ERROR_PIPE_BUSY</c>。语义有二，取决于<paramref name="nMaxInstances"/>的归属：
    /// 我们自己的管道实例数用尽，或<b>同名管道是别人的、且它的实例上限已满</b>。
    /// 2026-10-29 在 395 上实测：用 BCL 以 <c>maxInstances=1</c> 抢占短名后，
    /// 我们带 <c>FILE_FLAG_FIRST_PIPE_INSTANCE</c> 创建得到的就是 231 而不是 5。
    /// </summary>
    internal const int ErrorPipeBusy = 231;

    /// <summary>
    /// <c>CreateNamedPipeW</c>。成功也可能带回 <c>ERROR_ALREADY_EXISTS</c>(183)，
    /// <b>判断成功只看句柄是否等于 <c>-1</c></b>，不能看错误码。
    /// </summary>
    /// <param name="lpName">完整管道名（<c>\\.\pipe\…</c>）。</param>
    /// <param name="dwOpenMode">访问模式 + 标志位。</param>
    /// <param name="dwPipeMode">类型 + 读模式 + 远程客户端策略。</param>
    /// <param name="nMaxInstances">实例上限（1–254）。</param>
    /// <param name="nOutBufferSize">出缓冲。</param>
    /// <param name="nInBufferSize">入缓冲。</param>
    /// <param name="nDefaultTimeOut">默认超时（0 = 50 ms，客户端自己会覆盖）。</param>
    /// <param name="lpSecurityAttributes">指向 <c>SECURITY_ATTRIBUTES</c> 的非托管内存；<c>0</c> = 用调用者默认 DACL。</param>
    [LibraryImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint CreateNamedPipe(
        string lpName,
        uint dwOpenMode,
        uint dwPipeMode,
        uint nMaxInstances,
        uint nOutBufferSize,
        uint nInBufferSize,
        uint nDefaultTimeOut,
        nint lpSecurityAttributes);

    /// <summary>
    /// SDDL → 安全描述符（自释放）。返回的指针必须用 <see cref="LocalFree"/> 释放，
    /// 否则每创建一次实例泄漏一个安全描述符（服务长期运行会积累到几十万个）。
    /// </summary>
    [LibraryImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool ConvertStringSecurityDescriptorToSecurityDescriptor(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out nint securityDescriptor,
        out uint securityDescriptorSize);

    /// <summary>释放 <see cref="ConvertStringSecurityDescriptorToSecurityDescriptor"/> 的产物。</summary>
    [LibraryImport("kernel32.dll", EntryPoint = "LocalFree", SetLastError = true)]
    internal static partial nint LocalFree(nint hMem);

    /// <summary>
    /// 取管道<b>客户端</b>进程号（<c>hello</c> 七步的第 1 步）。
    /// </summary>
    /// <remarks>
    /// 这是"我是谁"的唯一可信来源：请求体里的任何自我声明都不可信，
    /// 内核知道连接另一端是谁。必须在<b>服务端句柄</b>上调用（客户端句柄调它得到的是自己）。
    /// </remarks>
    [LibraryImport("kernel32.dll", EntryPoint = "GetNamedPipeClientProcessId", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    /// <summary>
    /// 取管道<b>服务端</b>进程号（SDS §4.4.5 客户端认证服务端用；M4-B 只提供原语，调用方是 M6）。
    /// </summary>
    [LibraryImport("kernel32.dll", EntryPoint = "GetNamedPipeServerProcessId", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    /// <summary>
    /// 打开进程句柄。<c>PROCESS_QUERY_LIMITED_INFORMATION</c> 是能在低权账户下查询
    /// 镜像路径与创建时间的最小权限集（<c>PROCESS_QUERY_INFORMATION</c> 会在受保护进程上被拒，
    /// 且它给得更多，没必要）。
    /// </summary>
    /// <returns>失败返回 <c>0</c>（不是 <c>-1</c>）。</returns>
    [LibraryImport("kernel32.dll", EntryPoint = "OpenProcess", SetLastError = true)]
    internal static partial nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    /// <summary>
    /// 取完整镜像路径（<c>PROCESS_NAME_WIN32</c> 形式，例如 <c>C:\Program Files\AOOSTARController\X.exe</c>）。
    /// </summary>
    /// <remarks>
    /// <b>不能用 <c>System.Diagnostics.Process.MainModule</c> 代替</b>：它内部自己 <c>OpenProcess</c>，
    /// 于是"打开一次句柄、后续全部基于同一句柄"这条 TOCTOU 防线就断了（见 <see cref="Ipc.ClientIdentityResolver"/>）。
    /// </remarks>
    /// <param name="hProcess">进程句柄（同一句柄贯穿 3/4/5 步）。</param>
    /// <param name="dwFlags"><c>0</c> = Win32 路径格式。</param>
    /// <param name="lpExeName">缓冲区。</param>
    /// <param name="lpdwSize">缓冲区字符数（含结尾 0）；太小会以 <c>ERROR_INSUFFICIENT_BUFFER</c> 失败。</param>
    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool QueryFullProcessImageName(
        SafeProcessHandle hProcess,
        uint dwFlags,
        char* lpExeName,
        ref uint lpdwSize);

    /// <summary>
    /// 打开进程令牌（2026-12-04，S1：写硬件 IPC 必须校验调用方是否提权）。
    /// </summary>
    /// <param name="hProcess">进程句柄（与身份校验同一句柄）。</param>
    /// <param name="desiredAccess"><c>TOKEN_QUERY</c> = 0x0008。</param>
    /// <param name="hToken">输出令牌句柄。</param>
    [LibraryImport("advapi32.dll", EntryPoint = "OpenProcessToken", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool OpenProcessToken(nint hProcess, uint desiredAccess, out nint hToken);

    /// <summary>
    /// 取令牌信息（2026-12-04，S1）。<c>TokenElevation</c> = 20，返回 <c>TOKEN_ELEVATION</c>（4 字节）。
    /// </summary>
    [LibraryImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool GetTokenInformation(
        nint hToken,
        int tokenInformationClass,
        void* tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);

    /// <summary>关闭内核句柄（<c>CloseHandle</c>）。</summary>
    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CloseHandle(nint hObject);

    /// <summary>取进程创建时间（防 PID 复用：PID 会回收，PID+创建时间不会撞）。</summary>
    [LibraryImport("kernel32.dll", EntryPoint = "GetProcessTimes", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetProcessTimes(
        SafeProcessHandle hProcess,
        out FileTime creationTime,
        out FileTime exitTime,
        out FileTime kernelTime,
        out FileTime userTime);

    /// <summary>
    /// 取管道<b>客户端</b>所在的终端服务会话号（<c>hello</c> 第 7 步，M4-B 修订 A6）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么必须是它而不是 <c>ProcessIdToSessionId</c></b>：后者按 <b>PID</b> 反查，
    /// 而 PID 会回收——旧句柄仍指向老进程对象，<c>ProcessIdToSessionId</c> 查到的却可能是
    /// 另一个进程。第 7 步是"会话 A 不能冒充会话 B"的<b>唯一</b>判据，它必须与第 1 步
    /// （<c>GetNamedPipeClientProcessId</c>）一样由<b>内核针对这条管道</b>给出答案。
    /// </para>
    /// <para>
    /// <b>可用性</b>：Windows 10 1607 / Server 2016 起提供；旧系统上调用会失败并返回
    /// <c>ERROR_INVALID_FUNCTION</c>，此时整条链<b>拒绝</b>（fail-closed）。
    /// 目标平台（net10.0-windows）的最低 OS 就是 1607，故不提供降级路径：
    /// 降级回 PID 反查等于把这条判据重新交还给竞态。
    /// </para>
    /// </remarks>
    [LibraryImport("kernel32.dll", EntryPoint = "GetNamedPipeClientSessionId", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint clientSessionId);

    /// <summary>
    /// <c>NtQueryInformationProcess(ProcessCommandLineInformation)</c>（类 60）：
    /// 用<b>已有的进程句柄</b>读命令行（M4-B 修订 C1 / SDS §4.4.6）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么必须是类 60 而不是"读 PEB"</b>：读 PEB 需要 <c>PROCESS_VM_READ</c>（比本层使用的
    /// <c>PROCESS_QUERY_LIMITED_INFORMATION</c> 权限大得多，且会被受保护进程拒绝），
    /// 而类 60 是同一权限下的公开语义（Win8.1+），返回值是 <c>UNICODE_STRING</c> 而不是裸内存。
    /// </para>
    /// <para>
    /// <b>为什么用 <see cref="SafeProcessHandle"/></b>：命令行必须来自第 2 步打开的那<b>同一个</b>
    /// 句柄，否则"查命令行时是 A、查路径时是 B"的 TOCTOU 又回来了。
    /// </para>
    /// <para>返回 NTSTATUS（<c>&gt;= 0</c> 成功），不是 Win32 错误码。</para>
    /// </remarks>
    [LibraryImport("ntdll.dll")]
    internal static partial int NtQueryInformationProcess(
        SafeProcessHandle processHandle,
        uint processInformationClass,
        nint processInformation,
        uint processInformationLength,
        out uint returnLength);

    /// <summary><c>ProcessCommandLineInformation</c> 的信息类编号（Win8.1+）。</summary>
    internal const uint ProcessCommandLineInformationClass = 60;

    /// <summary><c>UNICODE_STRING</c>（与 winternl.h 逐字段对应）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct UnicodeString
    {
        /// <summary>字节数，<b>不含</b>结尾的 0。</summary>
        internal ushort Length;

        /// <summary>缓冲字节容量（含结尾 0）。</summary>
        internal ushort MaximumLength;

        /// <summary>指向字符缓冲（在 <c>NtQueryInformationProcess</c> 的输出缓冲内部）。</summary>
        internal nint Buffer;
    }

    /// <summary><c>FILETIME</c>（UTC，100 ns 为单位，起点 1601-01-01）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct FileTime
    {
        /// <summary>低 32 位。</summary>
        internal uint LowDateTime;

        /// <summary>高 32 位。</summary>
        internal uint HighDateTime;

        /// <summary>转成 <see cref="DateTimeOffset"/>（UTC）。</summary>
        internal readonly DateTimeOffset ToDateTimeOffset() =>
            new(DateTime.FromFileTimeUtc(((long)HighDateTime << 32) | LowDateTime));
    }

    /// <summary><c>SECURITY_ATTRIBUTES</c>（只用于把 SDDL 交给 <c>CreateNamedPipeW</c>）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct SecurityAttributes
    {
        /// <summary>结构体大小。</summary>
        internal uint Length;

        /// <summary>安全描述符指针（由 <see cref="LocalFree"/> 释放）。</summary>
        internal nint SecurityDescriptor;

        /// <summary>句柄是否可继承。必须 0：管道句柄不该泄漏给子进程。</summary>
        internal int InheritHandle;
    }
}
