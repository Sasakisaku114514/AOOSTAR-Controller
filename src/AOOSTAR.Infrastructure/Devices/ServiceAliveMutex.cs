namespace AOOSTAR.Infrastructure.Devices;

/// <summary>
/// 服务侧 Alive 互斥体（M5 计划 §2.1 交付物 1）：服务启动即持有 <c>Global\AOOSTAR.AgentService.Alive</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么用命名内核互斥体表达「进程存在」</b>：与 <see cref="DeviceAccessMutex"/> 同一理由——
/// 服务进程被强杀（kill -9、崩溃、断电）时句柄随进程销毁，内核对象自动消失；
/// pid 文件/文件锁做不到这一点，会把「上次崩溃的残骸」误判成「服务还活着」。
/// </para>
/// <para>
/// <b>弱信号语义</b>（M5 计划 §4 决策 4）：互斥体存在只表达「进程存在」，不表达「服务健康」
/// （挂起/死锁时互斥体仍在）。强信号由 Guardian 侧用心跳 + seq 严格合取补齐——本类不掺合。
/// </para>
/// <para>
/// <b>为什么构造即持有</b>：Alive 的语义是「进程从第一行代码起就存在」，
/// 若延迟到某个 StartAsync 才创建，会出现「进程活着但互斥体缺席」的窗口，
/// Guardian 会在那个窗口里误判死。
/// </para>
/// </remarks>
public sealed class ServiceAliveMutex : IDisposable
{
    /// <summary>SDS 规定的全局对象名。</summary>
    public const string GlobalMutexName = @"Global\AOOSTAR.AgentService.Alive";

    private readonly Mutex _mutex;
    private bool _disposed;

    /// <summary>使用 SDS 规定的 <see cref="GlobalName"/> 创建并立即持有。</summary>
    public ServiceAliveMutex()
        : this(GlobalMutexName)
    {
    }

    /// <summary>
    /// 使用自定义名称创建并立即持有。生产只用 <see cref="GlobalName"/>；
    /// 带名称的构造器存在是为了让测试用本地名（<c>Global\</c> 需要 SeCreateGlobalPrivilege，
    /// 单元测试不该要求管理员权限），与 <see cref="DeviceAccessMutex"/> 的处理一致。
    /// </summary>
    public ServiceAliveMutex(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;

        // 用 out createdNew 验证所有权，而不是构造后 WaitOne(0)（M5 批次 1 审核修订 4）：
        // new Mutex(initiallyOwned: true, name) 在同名互斥体已存在时不抛、initiallyOwned 被静默忽略，
        // 双实例会以「无所有权」状态继续跑、双写心跳。WaitOne(0) 在本线程已持有同名互斥体时
        // 是可重入成功（所有权计数 +1），同线程的双重创建测不出「未持有」；out createdNew
        // 是内核给出的「对象是否新建」判定，与线程无关。已存在 = 没有所有权 = 部署错误：
        // 直接抛 InvalidOperationException，服务入口 FailFast 进熔断计数（正确语义）。
        _mutex = new Mutex(initiallyOwned: true, name, out var createdNew);

        if (!createdNew)
        {
            _mutex.Dispose();
            throw new InvalidOperationException(
                "已有服务实例在运行（命名互斥体 " + name + " 已存在）：双实例是部署错误，拒绝以无所有权状态继续。");
        }
    }

    /// <summary>全局对象名。</summary>
    public static string GlobalName => GlobalMutexName;

    /// <summary>实际使用的互斥体名称。</summary>
    public string Name { get; }

    /// <summary>
    /// 释放所有权并关闭句柄。必须在创建（持有）线程上调用（Windows 互斥体属主是线程）；
    /// 进程死亡时内核对象自动消失，正常停机路径的 Dispose 只是提前释放的礼貌形式。
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // 非属主线程调用 Dispose：内核拒绝释放，但句柄关闭后锁由内核回收（不会永久泄漏）。
            // 这是调用方的线程纪律问题，不是需要修复的状态——吞掉即可（与 DeviceAccessMutex 同策略）。
        }

        _mutex.Dispose();
    }
}

/// <summary>
/// Guardian 侧 Alive 互斥体（M5 计划 §2.1 交付物 4）：与 <see cref="ServiceAliveMutex"/> 对称，
/// Guardian 启动创建并持有 <c>Global\AOOSTAR.Guardian.Alive</c>，服务每拍探测其存在。
/// </summary>
/// <remarks>
/// <para>
/// <b>本批次（批次 1）只建类</b>：Guardian 进程在批次 2 才存在，这里先固化对象名与语义，
/// 让服务的探测代码（<c>HostTick</c>）能按最终契约实现并被单测覆盖。
/// </para>
/// <para>
/// <b>服务不得拉起 Guardian</b>（单向性，M5 计划 §4 决策 7）：缺席只告警 +
/// 更新 <c>GuardianPresent</c> 信号，绝不触发任何拉起动作——那是 Guardian 自身故障域之外的事。
/// </para>
/// </remarks>
public sealed class GuardianAliveMutex : IDisposable
{
    /// <summary>SDS 规定的全局对象名。</summary>
    public const string GlobalMutexName = @"Global\AOOSTAR.Guardian.Alive";

    private readonly Mutex _mutex;
    private bool _disposed;

    /// <summary>使用 SDS 规定的 <see cref="GlobalName"/> 创建并立即持有（Guardian 进程用）。</summary>
    public GuardianAliveMutex()
        : this(GlobalMutexName)
    {
    }

    /// <summary>使用自定义名称创建并立即持有（测试用本地名，理由同 <see cref="ServiceAliveMutex"/>）。</summary>
    /// <exception cref="InvalidOperationException">同名互斥体已存在（已有 Guardian 实例在运行，双实例是部署错误）。</exception>
    public GuardianAliveMutex(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;

        // 与 ServiceAliveMutex 同理（M5 批次 1 审核修订 4）：createdNew = false 说明
        // initiallyOwned 被静默忽略，本实例没有所有权，绝不能带着「假在场」继续跑。
        _mutex = new Mutex(initiallyOwned: true, name, out var createdNew);

        if (!createdNew)
        {
            _mutex.Dispose();
            throw new InvalidOperationException(
                "已有 Guardian 实例在运行（命名互斥体 " + name + " 已存在）：双实例是部署错误，拒绝以无所有权状态继续。");
        }
    }

    /// <summary>全局对象名。</summary>
    public static string GlobalName => GlobalMutexName;

    /// <summary>实际使用的互斥体名称。</summary>
    public string Name { get; }

    /// <inheritdoc />
    public void Dispose() => DisposeCore();

    /// <summary>
    /// 探测指定名称的命名互斥体当前是否存在（不获取所有权）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么是 <c>OpenExisting</c> 而不是 <c>TryOpenExisting</c></b>：两者等价，
    /// 但 <c>TryOpenExisting</c> 的 bool 返回会把「存在但无权打开」与「不存在」折叠成同一个 false——
    /// 而「存在但无权打开」在 LocalSystem 服务探测低特权用户进程的对象时会真实发生，
    /// 此时对象<b>是</b>存在的（进程活着），按缺席处理会误报。
    /// </para>
    /// <para>
    /// 内核调用微秒级，按 1 Hz tick 探测无性能负担（SDS §5.5 #69）。
    /// </para>
    /// </remarks>
    public static bool Exists(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return ProbeExisting(name, static probeName => Mutex.OpenExisting(probeName));
    }

    /// <summary>
    /// <see cref="Exists"/> 的探测核心（M5 批次 1 审核修订 2 抽出；internal 供测试注入假件钉死三分支）。
    /// </summary>
    /// <remarks>
    /// 三个分支的语义（缺一不可，UAE 分支曾被变异杀死而无测试报警）：
    /// 打开成功 → 在场；<see cref="WaitHandleCannotBeOpenedException"/> → 缺席；
    /// <see cref="UnauthorizedAccessException"/> → 在场（ACL 拒绝打开恰恰证明对象存在，
    /// 折叠成「缺席」会把活着的进程误报成死）。其余异常（参数非法等）原样穿透。
    /// </remarks>
    internal static bool ProbeExisting(string name, Func<string, Mutex> openExisting)
    {
        try
        {
            using var _ = openExisting(name);
            return true;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            // 对象不存在：Guardian 缺席（或还没创建）。
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            // OpenExisting 对「存在但 ACL 拒绝」抛 UnauthorizedAccessException（MSDN 明载）：
            // 拒绝打开恰恰证明对象存在，按在场处理。
            return true;
        }
    }

    /// <summary>与 <see cref="ServiceAliveMutex.Dispose"/> 相同的线程纪律。</summary>
    private void DisposeCore()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // 非属主线程调用 Dispose：内核拒绝释放，句柄关闭后锁由内核回收（不会永久泄漏）。
        }

        _mutex.Dispose();
    }
}
