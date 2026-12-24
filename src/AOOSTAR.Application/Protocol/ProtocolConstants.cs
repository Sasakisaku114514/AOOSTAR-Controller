namespace AOOSTAR.Application.Protocol;

/// <summary>
/// IPC 协议的常量（SDS §4.4）。
/// </summary>
/// <remarks>
/// <para>
/// <b>这里的每个值都是线路契约</b>，不是可调参数：管道名决定"谁能连上我们"，
/// 实例数与缓冲区大小决定"一个恶意客户端能占多少资源"，SDDL 决定"谁能创建同名管道"。
/// 因此它们放在应用层（被协议层与宿主共同引用），而不是散落在 P/Invoke 调用点。
/// </para>
/// <para>
/// <b>为什么 <see cref="MaxMessageBytes"/> 是 256 KB 而不是"不限"</b>：
/// 单条请求最大的是 <c>sense.read</c> 的响应（几十个读数，几 KB），
/// 256 KB 已经留了三倍余量；而不设上限时，一个客户端只要在长度前缀里写 <c>0x7FFFFFFF</c>
/// 就能让服务端去 <c>new byte[2GB]</c>——那是"用一条消息打死服务"的最短路径。
/// 上限的意义不在"够用"，在"超了必须立刻断连"，见 <c>PipeServer</c> 的读取循环。
/// </para>
/// </remarks>
public static class ProtocolConstants
{
    /// <summary>协议版本（SDS §4.4.2 的 <c>v</c>）。不匹配 → <c>ProtocolMismatch</c>，不静默丢弃。</summary>
    public const int Version = 1;

    /// <summary>管道名（SDS §4.4.1，逐字）。</summary>
    public const string PipeName = @"\\.\pipe\AOOSTAR.Agent.v1";

    /// <summary>最大实例数（SDS §4.4.1）。同时是并发连接上限：第 5 个连接必须立刻失败，不得挂着。</summary>
    public const int MaxInstances = 4;

    /// <summary>in/out 缓冲区（SDS §4.4.1 的 64 KB）。</summary>
    public const int BufferBytes = 64 * 1024;

    /// <summary>单条消息（长度前缀之后的正文）上限。超限立即断连并审计，<b>不读进内存再判</b>。</summary>
    public const int MaxMessageBytes = 256 * 1024;

    /// <summary>长度前缀的字节数（小端 <c>int32</c>）。</summary>
    public const int FrameHeaderBytes = 4;

    /// <summary>
    /// 管道安全描述符（SDS §4.4.1，逐字）：
    /// <c>SYSTEM</c> 全权、<c>Administrators</c> 全权、<c>Authenticated Users</c> 读写。
    /// <b>刻意不出现</b> <c>Everyone</c>（WD）与 <c>ANONYMOUS</c>（AN）。
    /// </summary>
    public const string Sddl = "D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;AU)";

    /// <summary>
    /// 反序列化深度上限（防"深嵌套拖死解析"）。
    /// </summary>
    /// <remarks>
    /// 8 层对真实报文绰绰有余（最深的 <c>state.get</c> 是 <c>{lease:{...}}</c>，两层）。
    /// 不设上限时，一个几千层的 <c>[[[[…]]]]</c> 会让解析递归吃掉栈，
    /// 而它是 256 KB 上限<b>完全挡不住</b>的——小消息也能造成深递归。
    /// </remarks>
    public const int MaxDepth = 8;

    /// <summary><c>hello</c> 发放的会话令牌字节数（SDS §4.4.2 的 base64(16B)）。</summary>
    public const int SessionTokenBytes = 16;

    /// <summary><c>hello.args.clientNonce</c> 的字节数（SDS §4.4.2 的 base64(16B)）。</summary>
    public const int ClientNonceBytes = 16;
}
