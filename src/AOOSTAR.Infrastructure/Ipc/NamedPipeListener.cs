using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Infrastructure.Ipc.Native;
using Microsoft.Win32.SafeHandles;
using static AOOSTAR.Infrastructure.Ipc.Native.NativeMethods;

namespace AOOSTAR.Infrastructure.Ipc;

/// <summary>
/// 管道名已被别人占用（SDS §4.4.1 的抢占场景）。<b>调用方必须拒绝启动并审计，不得降级重试</b>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是专用异常而不是 <see cref="Win32Exception"/></b>：抢占是"有人正在冒充我们"的
/// 安全事件，处置与"句柄用完了/参数错了"完全不同（前者要拒绝启动 + 告警，
/// 后者要修配置）。混成一个异常类型，上层就只能按错误码再分一次，而那一步一定有人漏写。
/// </para>
/// <para>
/// <b>"不得降级重试"的含义</b>：不许换一个管道名、不许去掉
/// <c>FILE_FLAG_FIRST_PIPE_INSTANCE</c> 再试一次、不许"先连上去看看对面是谁"。
/// 抢占者想要的正是"让你接受一个已经被他占住的名字"——任何重试都是在帮他完成这件事。
/// </para>
/// </remarks>
public sealed class PipeNameSquattedException : Exception
{
    /// <summary>按管道名与 Win32 错误码创建。</summary>
    /// <param name="pipeName">完整管道名。</param>
    /// <param name="win32Error">Win32 错误码（5 = 拒绝访问；231 = 实例已被占满）。</param>
    public PipeNameSquattedException(string pipeName, int win32Error)
        : base($"管道名已被占用，拒绝启动：\"{pipeName}\"（Win32 错误 {win32Error}：" +
               $"{new Win32Exception(win32Error).Message}）")
    {
        PipeName = pipeName;
        Win32Error = win32Error;
    }

    /// <summary>被占用的管道名。</summary>
    public string PipeName { get; }

    /// <summary>Win32 错误码（进审计：现场只有这个能查）。</summary>
    public int Win32Error { get; }
}

/// <summary>
/// 一个已创建（尚未连接）的服务端管道实例。
/// </summary>
/// <remarks>
/// 存在的唯一理由是<b>让监听器知道实例什么时候被释放</b>：<c>FILE_FLAG_FIRST_PIPE_INSTANCE</c>
/// 只在"创建时确实一个实例都不存在"的情况下才成立（见 <see cref="NamedPipeListener"/>），
/// 而"现在还有没有实例"必须由释放动作驱动，不能靠猜。
/// </remarks>
public sealed class NamedPipeInstance : IDisposable
{
    private readonly Action _onDisposed;
    private int _disposed;

    internal NamedPipeInstance(NamedPipeServerStream stream, Action onDisposed)
    {
        Stream = stream;
        _onDisposed = onDisposed;
    }

    /// <summary>底层流（连接后由会话独占）。</summary>
    public NamedPipeServerStream Stream { get; }

    /// <summary>是否已释放。</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            Stream.Dispose();
        }
        finally
        {
            // 即使 Stream.Dispose 抛了也必须记账：少记一次会让监听器以为"实例还在"，
            // 于是下一次创建不带 FIRST_PIPE_INSTANCE 标志——正好给抢占者留门。
            _onDisposed();
        }
    }
}

/// <summary>
/// 管道实例的来源（<see cref="NamedPipeListener"/> 是唯一的生产实现）。
/// </summary>
/// <remarks>
/// <b>为什么需要这个接口</b>：<see cref="PipeServer"/> 的补实例失败路径（Fault）在生产环境里只能由
/// "零实例瞬间被抢名"触发，无法在测试里稳定复现；而那条路径的处置（不再接受连接、且<b>必须</b>
/// 释放已经排队的实例）恰恰是"客户端连上却没人读"的事故来源。
/// 一个只有两个成员的可替换点让这条路径变成确定性用例，代价是零（生产装配就是 <see cref="NamedPipeListener"/>）。
/// </remarks>
public interface IPipeInstanceFactory
{
    /// <summary>完整管道名。</summary>
    string PipeName { get; }

    /// <summary>创建一个尚未连接的实例。</summary>
    /// <exception cref="PipeNameSquattedException">管道名已被别人占用。</exception>
    NamedPipeInstance CreateInstance();
}

/// <summary>
/// 命名管道创建器（SDS §4.4.1）：<b>唯一</b>能创建 <c>AOOSTAR.Agent.v1</c> 实例的地方。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不能用 <see cref="NamedPipeServerStream"/> 的字符串构造函数</b>：
/// 它没有 <c>FILE_FLAG_FIRST_PIPE_INSTANCE</c> 参数（<c>NamedPipeServerStreamAcl.Create</c> 也没有），
/// 而"管道名被抢占"恰恰是必须挡住的第一类攻击。因此走 P/Invoke
/// <c>CreateNamedPipeW</c> 拿到原生句柄，再用
/// <see cref="NamedPipeServerStream"/> 的句柄构造函数（<c>PipeDirection, isAsync, isConnected, SafePipeHandle</c>）
/// 把它接进 BCL。这条路径保住了三件东西：抢占标志、SDDL、异步 IO。
/// </para>
/// <para>
/// <b><c>FILE_FLAG_FIRST_PIPE_INSTANCE</c> 只能给"第一个实例"</b>：
/// 2026-10-29 在 395 上实测——名字已存在时，带该标志的创建返回
/// <c>ERROR_ACCESS_DENIED</c>(5)（若对方实例上限已满则是 <c>ERROR_PIPE_BUSY</c>(231)）。
/// 因此本类内部维护"当前活着的实例数"，只有在<b>确实一个都不存在</b>时才带标志。
/// 这不是优化：带上它去创建第二个实例会让服务在第一个连接建立后就再也创建不出实例。
/// </para>
/// <para>
/// <b>为什么"活实例数 == 0 时必须带标志"是安全要求而不是习惯</b>：连接处理完毕时我们会
/// 销毁旧实例、创建新实例。如果那一刻监听器手里一个实例都没有，名字在几微秒内是"空"的；
/// 抢占者只要在这段时间里创建一个同名管道，我们<b>不带标志</b>的创建就会安静地
/// 加入他创建的管道对象——之后客户端连上来可能被他接走。带标志时同一场景会得到
/// <see cref="PipeNameSquattedException"/>，也就是"大声失败"。
/// </para>
/// <para>
/// <b>线程模型（M4-B 修订 A1，这一条原先写错了）</b>：<see cref="CreateInstance"/> <b>不是</b>
/// 只由单个接受循环调用——<see cref="PipeServer"/> 在<b>每条连接</b>的收尾里补实例，
/// 4 条连接同时断开就会有 4 个线程同时进来。原先"不需要锁"的说法导致：
/// T1/T2 同时读到 <c>_live == 0</c> → 两个都带 <c>FILE_FLAG_FIRST_PIPE_INSTANCE</c> →
/// 第二个拿到 5/231 → 被当成"管道名被抢占"→ 服务自己停掉接受循环，
/// 而已经排队的实例还在监听（客户端能连上但没人读，UI 卡在"连接中"）。
/// 现在「读 <c>_live</c> → <c>CreateNamedPipe</c> → 递增」整段被 <c>_createGate</c> 串行化，
/// <b>并且递减也在同一把锁里</b>——否则"创建前读到 1、创建时另一个线程刚释放到 0"
/// 会让这一次创建漏掉抢占标志（安全方向的问题，不是计数误差）。
/// </para>
/// <para>
/// <b>为什么还留一次"自竞争重试"</b>：锁已经把自竞争压到零，但"本应是第一个实例却失败"这条
/// 判定本身仍需要一个兜底——一旦将来有人把锁改坏（或引入第二个创建点），
/// 唯一正确的处置是"<b>只在 <c>_live &gt; 0</c> 时</b>重试一次（那时名字一定是我们自己的），
/// 而不是把自家的竞争报成攻击"。锁正常工作时这条分支永不触发，用例用
/// <see cref="CreateRetries"/> 断言它恒为 0。
/// </para>
/// </remarks>
public sealed class NamedPipeListener : IPipeInstanceFactory
{
    private readonly int _maxInstances;
    private readonly int _bufferBytes;
    private readonly string _sddl;

    /// <summary>创建与释放的串行闸：保证"实例计数"与"内核里的实例集合"永远是同一件事。</summary>
    private readonly object _createGate = new();

    private int _live;
    private int _createRetries;


    /// <summary>创建监听器。</summary>
    /// <param name="pipeName">完整管道名，默认 <see cref="ProtocolConstants.PipeName"/>。</param>
    /// <param name="maxInstances">实例上限，必须 1–254（0 在 Windows 上等于 255，属"无上限"，禁用）。</param>
    /// <param name="bufferBytes">in/out 缓冲字节数。</param>
    /// <param name="sddl">安全描述符（SDDL），默认 SDS §4.4.1 的原串。</param>
    /// <exception cref="ArgumentOutOfRangeException">实例数或缓冲大小越界。</exception>
    public NamedPipeListener(
        string? pipeName = null,
        int maxInstances = ProtocolConstants.MaxInstances,
        int bufferBytes = ProtocolConstants.BufferBytes,
        string? sddl = null)
    {
        PipeName = pipeName ?? ProtocolConstants.PipeName;

        if (!PipeName.StartsWith(@"\\.\pipe\", StringComparison.OrdinalIgnoreCase))
        {
            // 不带前缀的名字会被内核解析成"当前会话的 \\.\pipe\ 下"，与客户端看到的不是同一个东西。
            // 与其让 CreateNamedPipeW 成功而客户端连不上，不如在这里拒绝。
            throw new ArgumentException($"管道名必须是完整路径（{@"\\.\pipe\…"}）：\"{PipeName}\"", nameof(pipeName));
        }

        if (maxInstances is < 1 or > 254)
        {
            throw new ArgumentOutOfRangeException(nameof(maxInstances), maxInstances, "实例数必须在 1–254。");
        }

        if (bufferBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bufferBytes), bufferBytes, "缓冲区必须为正。");
        }

        if (string.IsNullOrWhiteSpace(sddl ?? ProtocolConstants.Sddl))
        {
            throw new ArgumentException("SDDL 不得为空：缺省 DACL 会给 Everyone 开实例创建权限。", nameof(sddl));
        }

        _maxInstances = maxInstances;
        _bufferBytes = bufferBytes;

        // null = 用 SDS §4.4.1 的原串。这一步必须显式写出来：若把 null 直接存进字段，
        // 调用方省掉 sddl 参数时会在上面那条校验里被拒——而文档承诺的是"有默认值"。
        _sddl = sddl ?? ProtocolConstants.Sddl;
    }

    /// <summary>管道名。</summary>
    public string PipeName { get; }

    /// <summary>当前活着的实例数（诊断与测试用）。</summary>
    public int LiveInstances
    {
        get
        {
            lock (_createGate)
            {
                return _live;
            }
        }
    }

    /// <summary>
    /// 「本应是第一个实例却失败」后按自竞争重试的次数（诊断用）。
    /// </summary>
    /// <remarks>
    /// <b>正常情况下必须是 0</b>：<see cref="CreateInstance"/> 的创建段在锁内，自竞争不可能发生。
    /// 这个计数器存在是为了让"锁失效"这件事有一个可观测的产物——否则自竞争会被重试悄悄抹平，
    /// 而"抹平"与"没有竞争"在外部看起来完全一样。
    /// </remarks>
    public int CreateRetries => Volatile.Read(ref _createRetries);

    /// <summary>创建一个尚未连接的实例。</summary>
    /// <exception cref="PipeNameSquattedException">管道名已被别人占用（仅当本次创建"本应是第一个实例"时）。</exception>
    /// <exception cref="Win32Exception">创建失败（非抢占原因），消息带 Win32 错误码。</exception>
    public NamedPipeInstance CreateInstance()
    {
        try
        {
            return CreateLocked();
        }
        catch (PipeNameSquattedException) when (Volatile.Read(ref _live) > 0)
        {
            // 走到这里说明"本应是第一个实例却失败"，但此刻我们手里<b>还有</b>活着的实例——
            // 那名字就一定属于我们自己的管道对象，失败来自并发创建（自竞争），不是抢占。
            // 重试一次且<b>不带</b> FIRST 标志：加入自己的对象是安全的。
            // 反之若 LiveInstances == 0，名字在别人手里，异常必须穿出去（绝不重试）。
            Interlocked.Increment(ref _createRetries);
            return CreateLocked(forceFirst: false);
        }
    }

    private NamedPipeInstance CreateLocked(bool? forceFirst = null)
    {
        NamedPipeServerStream stream;

        // 「读 _live → CreateNamedPipe → 递增」必须是一个原子段（见类型注释的 A1）。
        lock (_createGate)
        {
            // 只有"一个实例都不剩"时才带 FIRST_PIPE_INSTANCE：
            // 带它去创建第二实例必定 ACCESS_DENIED（实测），不带它去创建第一实例则放弃防抢占。
            var isFirst = forceFirst ?? _live == 0;
            stream = CreateServerStream(isFirst);
            _live++;
        }

        return new NamedPipeInstance(stream, OnInstanceDisposed);
    }

    private void OnInstanceDisposed()
    {
        // 递减也必须在同一把锁里：否则"创建方读到 1、紧接着这一条放到 0"会让创建方漏掉抢占标志。
        lock (_createGate)
        {
            _live--;
        }
    }

    private NamedPipeServerStream CreateServerStream(bool firstInstance)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(_sddl, SddlRevision1, out var descriptor, out _))
        {
            var error = Marshal.GetLastPInvokeError();
            throw new Win32Exception(error, $"SDDL 无法转换（Win32 {error}）：\"{_sddl}\"");
        }

        var attributes = Marshal.AllocHGlobal(Marshal.SizeOf<SecurityAttributes>());
        SafePipeHandle? handle = null;

        try
        {
            Marshal.StructureToPtr(
                new SecurityAttributes
                {
                    Length = (uint)Marshal.SizeOf<SecurityAttributes>(),
                    SecurityDescriptor = descriptor,
                    InheritHandle = 0,
                },
                attributes,
                fDeleteOld: false);

            var openMode = PipeAccessDuplex | FileFlagOverlapped | (firstInstance ? FileFlagFirstPipeInstance : 0u);
            var pipeMode = PipeTypeMessage | PipeReadmodeMessage | PipeRejectRemoteClients;

            var raw = CreateNamedPipe(
                PipeName,
                openMode,
                pipeMode,
                (uint)_maxInstances,
                (uint)_bufferBytes,
                (uint)_bufferBytes,
                nDefaultTimeOut: 0,
                attributes);

            var error = Marshal.GetLastPInvokeError();

            if (raw == -1)
            {
                // 抢占判据：本次"本应是第一个实例"却创建不出来 —— 名字在别人手里。
                // 两种码都要认：对方用满实例上限时内核先返回 231，而不是 5（395 实测）。
                if (firstInstance && error is ErrorAccessDenied or ErrorPipeBusy)
                {
                    throw new PipeNameSquattedException(PipeName, error);
                }

                throw new Win32Exception(error, $"创建管道实例失败（Win32 {error}）：\"{PipeName}\"");
            }

            handle = new SafePipeHandle(raw, ownsHandle: true);

            // isAsync: true —— 句柄是用 FILE_FLAG_OVERLAPPED 创建的，这里必须对应；
            // 否则 BCL 会退化成"用线程池线程做同步 ReadFile"，4 个连接就能占满几个线程，
            // 而且读超时无法真正取消（阻塞中的 ReadFile 不响应 CancellationToken）。
            return new NamedPipeServerStream(
                PipeDirection.InOut,
                isAsync: true,
                isConnected: false,
                handle);
        }
        catch
        {
            // 失败路径必须自己回收句柄：SafePipeHandle 只有在交给 NamedPipeServerStream
            // 之后才归它所有，中间任何一步抛出都会让原生句柄悬空。
            handle?.Dispose();
            throw;
        }
        finally
        {
            Marshal.FreeHGlobal(attributes);
            _ = LocalFree(descriptor);
        }
    }
}
