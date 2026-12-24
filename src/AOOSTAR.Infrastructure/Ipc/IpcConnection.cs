using System.Security.Cryptography;
using System.Text;
using AOOSTAR.Application.Lease;
using AOOSTAR.Application.Protocol;
using Microsoft.Win32.SafeHandles;

namespace AOOSTAR.Infrastructure.Ipc;

/// <summary>
/// 一条已建立（或正在握手）的客户端连接（SDS §4.4.2 / §4.4.3）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么把会话状态放在连接对象里而不是放在 <c>RequestDispatcher</c> 的字典里</b>：
/// 会话状态的宿主是"连接"，连接消失状态就该消失。放到分派器的字典里就必须有人负责删条目，
/// 而漏删的形态是"内存缓慢增长 + 旧 token 仍然有效"，两种都很难在被发现之前察觉。
/// </para>
/// <para>
/// <b>线程模型</b>：一个连接的处理是串行的（读一条、处理、写一条），
/// 因此这些属性没有加锁。唯一跨线程的读取来自"服务停止时的清理"，
/// 它读的是 <see cref="LeaseToken"/>。
/// </para>
/// </remarks>
public sealed class IpcConnection
{
    private byte[]? _sessionTokenBytes;
    private int _preAuthRejections;

    /// <summary>建立连接对象。</summary>
    /// <param name="id">连接标识（进审计；不是安全凭据）。</param>
    /// <param name="pipeHandle">
    /// 服务端管道句柄（<c>hello</c> 用它取客户端 PID）。
    /// 允许 <c>null</c>：分派器的单元测试可以不带真实管道（此时也不该走真实的身份校验链）。
    /// </param>
    /// <param name="connectedAt">连接建立时刻。</param>
    public IpcConnection(string id, SafePipeHandle? pipeHandle, DateTimeOffset connectedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        Id = id;
        PipeHandle = pipeHandle;
        ConnectedAt = connectedAt;
        Sequence = new SeqValidator();
    }

    /// <summary>连接标识（诊断用）。</summary>
    public string Id { get; }

    /// <summary>服务端管道句柄；测试构造的连接为 <c>null</c>。</summary>
    public SafePipeHandle? PipeHandle { get; }

    /// <summary>连接建立时刻。</summary>
    public DateTimeOffset ConnectedAt { get; }

    /// <summary>本连接的 <c>seq</c> 校验器（每连接一个）。</summary>
    public SeqValidator Sequence { get; }

    /// <summary>
    /// 握手完成之前被拒绝的次数（M4-B 修订 A3：预认证阶段的审计限速）。
    /// </summary>
    /// <remarks>
    /// <b>为什么要计数</b>：拒绝本身要留痕，但未认证的连接可以按"每条消息一次"的频率
    /// 往审计链里灌记录——审计是<b>防篡改链</b>，它被灌满之后真正有用的事件就被淹没了。
    /// 因此预认证阶段只记第一条与连接结束时的汇总计数；认证之后的拒绝照旧逐条记
    /// （那时的对端已经证明过身份，无法匿名刷）。
    /// </remarks>
    public int PreAuthRejections => Volatile.Read(ref _preAuthRejections);

    /// <summary>记一次预认证拒绝并返回累计次数。</summary>
    public int RecordPreAuthRejection() => Interlocked.Increment(ref _preAuthRejections);

    /// <summary><c>hello</c> 是否已完成。</summary>
    public bool HelloCompleted { get; private set; }

    /// <summary>内核/验签确认的客户端身份。</summary>
    public ClientIdentity? Identity { get; private set; }

    /// <summary>
    /// 握手确认的会话号（来自内核，不是请求体自报）。
    /// 写命令的"是不是我"判定与 <c>state.get</c> 的租约投影都用它。
    /// </summary>
    public int SessionId { get; private set; }

    /// <summary>
    /// 本连接持有的租约凭证。<b>只活在服务端内存里，<c>ToString</c> 会打码</b>。
    /// 断连时用它立刻释放（SDS §4.6：不等 TTL）。
    /// </summary>
    public LeaseToken? LeaseToken { get; set; }

    /// <summary>
    /// 会话令牌（<c>hello</c> 发放，后续请求的 <c>auth</c>）。
    /// <b>不得写进日志/审计/异常消息</b>：它是"这条连接的身份"，泄漏等于连接被接管。
    /// </summary>
    public string? SessionToken { get; private set; }

    /// <summary>完成握手：绑定会话号、身份与会话令牌。</summary>
    /// <param name="sessionToken">新发放的令牌（base64 16 B）。</param>
    /// <param name="sessionId">内核确认的会话号。</param>
    /// <param name="identity">客户端身份；开发通道下为 <c>null</c>。</param>
    /// <exception cref="InvalidOperationException">已经握过手（二次 <c>hello</c> 必须被拒绝）。</exception>
    public void CompleteHello(string sessionToken, int sessionId, ClientIdentity? identity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionToken);

        if (HelloCompleted)
        {
            // 二次 hello 会在握手之上再叠一次握手，而"验签只做一次"是 SDS §4.4.2 的
            // 性能与语义前提。抛异常是为了让任何遗漏的分派检查变成显式失败。
            throw new InvalidOperationException("该连接已完成 hello。");
        }

        SessionToken = sessionToken;
        _sessionTokenBytes = Encoding.UTF8.GetBytes(sessionToken);
        SessionId = sessionId;
        Identity = identity;
        HelloCompleted = true;
    }

    /// <summary>
    /// 校验请求里的 <c>auth</c> 是否与本连接的会话令牌一致（<b>定长时间比较</b>）。
    /// </summary>
    /// <param name="auth">请求里的 <c>auth</c> 字段。</param>
    /// <remarks>
    /// 用 <see cref="CryptographicOperations.FixedTimeEquals(ReadOnlySpan{byte}, ReadOnlySpan{byte})"/>
    /// 而不是 <c>string.Equals</c>：后者在第一个不同的字节就返回，
    /// 于是"前 15 字节正确"与"全错"的响应时间不同，攻击者可以逐字节爆破。
    /// 16 字节的令牌空间在逐字节爆破下只有 16×256 次尝试。
    /// </remarks>
    public bool MatchesToken(string? auth)
    {
        if (!HelloCompleted || _sessionTokenBytes is null || string.IsNullOrEmpty(auth))
        {
            return false;
        }

        // 长度不同的比较会抛（FixedTimeEquals 要求等长），必须先挡掉。
        // 这一步按长度短路不泄漏信息：令牌长度是公开的 16 B。
        if (auth.Length != SessionToken!.Length)
        {
            return false;
        }

        var submitted = Encoding.UTF8.GetBytes(auth);
        try
        {
            return CryptographicOperations.FixedTimeEquals(submitted, _sessionTokenBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(submitted);
        }
    }
}
