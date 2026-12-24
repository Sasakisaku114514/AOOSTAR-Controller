using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Infrastructure.Devices;

/// <summary>
/// 与厂商工具（AOOSTAR-X）互斥的<b>独占文件锁</b>（SDS §8.4）。
/// 锁文件固定为 <c>%ProgramData%\AOOSTARController\vendor-tool.lock</c>，与既有 <c>Global\AOOSTAR.DeviceAccess</c> <b>并列</b>，不替代它。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么锁这个而不是"检测进程名/端口"</b>：进程名与 5123 监听都只是<b>启发式</b>——
/// 厂商工具改名、改端口、或只是启动但没写硬件，都会误判。锁是<b>意图声明</b>：
/// 谁要写 SMU 谁先拿锁，拿不到就不写。SDS §8.4 保留进程/端口检测，但只作为
/// "未接入本锁的旧版本"的兜底，不是长期方案。
/// </para>
/// <para>
/// <b>为什么放弃 Mutex 换文件锁（M7 首版审核 P0-1）</b>：Windows 互斥体的属主是<b>线程</b>，
/// 而 <c>await ... ConfigureAwait(false)</c> 之后的续体会换到线程池的另一条线程上——
/// 于是在 <see cref="TryAcquire"/> 所在线程上取得的锁，无法在 <c>finally</c> 的线程上释放，
/// <c>ReleaseMutex</c> 抛 <see cref="ApplicationException"/>、被当作"释放失败"吞掉，
/// 锁就被那条线程池线程一直持有到它自己退出为止（进程活多久，只读就多久）。
/// 文件锁没有属主概念，句柄可以被任意线程关闭，这正是 async/await 形态需要的语义。
/// </para>
/// <para>
/// <b>崩溃自动释放</b>：<see cref="FileOptions.DeleteOnClose"/> 让句柄关闭时（包括进程被强杀时
/// 由内核关闭句柄）文件被删除，锁随之释放。因此"前持有者崩溃"这一形态<b>不需要</b>、也<b>不可观测</b>——
/// 它和正常退出在文件系统上留下的痕迹完全相同。这就是 <see cref="WasAbandoned"/> 恒为 <c>false</c>、
/// <see cref="AbandonedAcquisitionCount"/> 恒为 <c>0</c> 的原因：不是为了兼容而编造语义，
/// 而是文件锁把这一类异常状态<b>消除</b>了。
/// </para>
/// <para>
/// <b>跨用户可达性</b>：<c>%ProgramData%</c> 默认只给 <c>Users</c> 读权限，服务（可能是 SYSTEM）
/// 建出来的目录若沿用该 ACL，普通用户就永远拿不到锁——表现为"只有管理员能用功耗页"。
/// 因此创建目录后必须把 <c>Users</c> 提升到 <c>Modify</c>（容器+对象继承）。这一步失败时
/// <b>本实例直接判为不可用</b>（fail-closed）：宁可整机只读，也不接受"我这用户拿到了、
/// 别的用户拿不到"这种看起来能用、实际互斥失效的形态。
/// </para>
/// <para>
/// <b>获取顺序固定为「先 VendorTool.Exclusive，再 DeviceAccess」</b>：两把锁若被不同组件以相反顺序获取，
/// 就是经典的锁序死锁。本类只管自己这一把；顺序纪律写在服务/Guardian 的调用点。
/// </para>
/// <para>
/// <b>为什么用 50 ms 轮询而不是阻塞打开</b>：文件打开没有"带超时的等待"原语。短睡眠轮询让
/// "等待上限"变成精确可控的量，也不会把 UI 线程卡在不可中断的内核等待里
/// （与 <see cref="DeviceAccessMutex"/> 的轮询策略一致）。
/// </para>
/// </remarks>
public sealed class VendorToolLock : IVendorToolLock
{
    /// <summary>
    /// SDS §8.4 规定的锁标识（审计与日志用）。M7 起它的<b>实现载体</b>是
    /// <see cref="LockFilePath"/> 指向的文件锁，不再创建同名内核互斥体（原因见类注释）。
    /// </summary>
    public const string GlobalName = @"Global\AOOSTAR.VendorTool.Exclusive";

    /// <summary>锁文件名（位于 <c>%ProgramData%\AOOSTARController</c>）。</summary>
    public const string LockFileName = "vendor-tool.lock";

    /// <summary>程序数据目录下的产品子目录名。</summary>
    public const string ProgramDataSubdirectory = "AOOSTARController";

    /// <summary>非阻塞轮询间隔。</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>重建失败的原因前缀：<see cref="TryAcquire"/> 据此判断"值得再试一次"。</summary>
    private const string RecreateFailurePrefix = "recreate:";

    private readonly string _lockFilePath;
    private readonly IVendorLockFile _file;
    private readonly object _sync = new();

    private string? _unavailableReason;
    private int _holdCount;
    private bool _disposed;

    /// <summary>使用 <c>%ProgramData%\AOOSTARController\vendor-tool.lock</c>，并负责建目录与放宽 ACL。</summary>
    /// <remarks>
    /// 这个无参构造是<b>跨程序集</b>的装配入口（<c>ServiceComposition</c>），必须保持 public。
    /// </remarks>
    public VendorToolLock()
        : this(DefaultLockFilePath(), provisionMachineWide: true)
    {
    }

    /// <summary>
    /// 测试接缝：注入锁文件实现（不建目录、不放宽 ACL）。
    /// </summary>
    /// <param name="file">锁文件实现；<c>null</c> = 真实文件句柄。</param>
    internal VendorToolLock(IVendorLockFile? file = null)
        : this(DefaultLockFilePath(), provisionMachineWide: false, file)
    {
    }

    /// <summary>
    /// 使用自定义锁文件路径。<b>目录由调用方负责存在与权限</b>（单元测试用它指向临时目录，
    /// 避免单测要求管理员权限去写 <c>%ProgramData%</c>）。
    /// </summary>
    /// <param name="lockFilePath">锁文件的完整路径。</param>
    /// <exception cref="ArgumentException">路径为空。</exception>
    public VendorToolLock(string lockFilePath)
        : this(lockFilePath, provisionMachineWide: false)
    {
    }

    /// <summary>
    /// 内部构造：让单测能在临时目录上验证"建目录 + 放宽 ACL"这条分支（真正的
    /// <c>%ProgramData%</c> 需要管理员权限，单测不该要求它），生产只用上面两个公开构造器。
    /// </summary>
    /// <param name="lockFilePath">锁文件的完整路径。</param>
    /// <param name="provisionMachineWide">是否由本实例建目录并放宽 ACL。</param>
    /// <param name="file">锁文件实现；<c>null</c> = <see cref="Win32LockFile"/>。</param>
    internal VendorToolLock(string lockFilePath, bool provisionMachineWide, IVendorLockFile? file = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lockFilePath);

        _lockFilePath = lockFilePath;
        _file = file ?? new Win32LockFile();

        if (provisionMachineWide)
        {
            _unavailableReason = TryProvisionMachineWideDirectory(Path.GetDirectoryName(lockFilePath));
        }
    }

    /// <summary>默认锁文件路径（<c>%ProgramData%\AOOSTARController\vendor-tool.lock</c>）。</summary>
    public static string LockFilePath => DefaultLockFilePath();

    /// <inheritdoc />
    /// <remarks>返回锁文件路径：文件锁的真正身份是文件，不是内核对象名。</remarks>
    public string Name => _lockFilePath;

    /// <summary>本实例当前是否持有锁（含重入计数 &gt; 0）。</summary>
    public bool IsHeld => Volatile.Read(ref _holdCount) > 0;

    /// <summary>
    /// 本实例是否<b>无法建立互斥</b>（建目录 / 设 ACL 失败），以及失败原因（固定词表，不含路径与用户输入）。
    /// <c>null</c> = 正常工作。非空时 <see cref="TryAcquire"/> 恒返回 false（fail-closed）。
    /// </summary>
    public string? UnavailableReason => _unavailableReason;

    /// <summary>
    /// <b>恒为 <see langword="false"/>。</b>文件锁由 OS 在进程死亡时自动释放，
    /// "前持有者崩溃"与正常退出在文件系统上不可区分，因此本形态既不需要也不可观测（见类注释）。
    /// </summary>
    public bool WasAbandoned => false;

    /// <summary>
    /// <b>恒为 <c>0</c>。</b>理由同 <see cref="WasAbandoned"/>：文件锁没有"崩溃遗留"这种可计数的状态。
    /// </summary>
    public int AbandonedAcquisitionCount => 0;

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">已释放。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> 为负。</exception>
    public bool TryAcquire(TimeSpan timeout)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "timeout 不得为负。");
        }

        // 同实例重入：文件锁在同一句柄上无法"再拿一次"（FileShare.None 会与自己的句柄冲突），
        // 因此用计数表达重入，只在计数归零时真正关流。
        if (Volatile.Read(ref _holdCount) > 0)
        {
            Interlocked.Increment(ref _holdCount);
            return true;
        }

        // 目录/ACL 没建好：重试也不会变好，直接不可用（fail-closed）。
        if (_unavailableReason is not null
            && !_unavailableReason.StartsWith(RecreateFailurePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        // "重建失败"的恢复尝试——每次写都给一次机会，但**零等待**：
        // 失败时句柄仍漏着，等 writeWait/fallbackWait 也开不上，只会把一次失败拖成 200 ms/1 s。
        // 原因只在真正关掉句柄后才清；关不掉就保持 recreate:（这是我们自己的缺陷，不能报成"厂商工具在跑"）。
        if (_unavailableReason is not null)
        {
            lock (_sync)
            {
                // 进锁后重读：另一条线程可能已经恢复过（原因是 null），那就直接走正常获取，
                // 绝不能在这里再关一次——那会把它刚建好的句柄关掉。
                if (_unavailableReason is not null && !CloseResidualHandleCore())
                {
                    return false;
                }
            }
        }

        var stopwatch = Stopwatch.StartNew();

        while (true)
        {
            if (TryOpenLockFile())
            {
                Interlocked.Increment(ref _holdCount);
                return true;
            }

            var remaining = timeout - stopwatch.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                return false;
            }

            Thread.Sleep(remaining < PollInterval ? remaining : PollInterval);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <b>可以在任意线程上调用</b>（文件锁没有属主）——这正是相对 Mutex 的关键差别。
    /// 关流失败时返回 false 而不是抛：业务动作已经做完，调用方留审计即可（见 <c>vendor-lock-release-failed</c>）。
    /// </remarks>
    public bool TryRelease()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (Volatile.Read(ref _holdCount) == 0)
        {
            return false;
        }

        // 还有外层持有：只减计数，不关流（关早了等于提前把锁让给厂商工具）。
        if (Interlocked.Decrement(ref _holdCount) > 0)
        {
            return true;
        }

        return CloseLockFile();
    }

    /// <summary>
    /// 释放失败后重建锁句柄（N0）：关掉残留句柄，让下一次 <see cref="TryAcquire"/> 能重新开文件。
    /// </summary>
    /// <remarks>
    /// <b>为什么必须显式重建而不是"下次获取时自己会好"</b>：释放失败时句柄仍在<b>本进程</b>手里，
    /// 而文件锁是 <c>FileShare.None</c>——包括自己。于是此后每一次获取都被自己挡住，
    /// 直到进程退出（<c>DeleteOnClose</c> 句柄随进程回收）。这条路径的现场表现是"功耗页突然只读"，
    /// 日志里只有一条 release-failed，看不出根因。
    /// </remarks>
    /// <returns>关闭成功（或本就没有残留句柄）返回 true；关闭抛异常返回 false 并记录原因。</returns>
    public bool TryRecreate()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return TryCloseResidualHandle();
    }

    /// <summary>
    /// 关掉释放失败留下的残留句柄（N0 的恢复动作）。成功才清原因，失败把原因写回。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>整个"检查原因 → 关句柄 → 改原因"必须在 <see cref="_sync"/> 内完成</b>：两个线程同时
    /// 恢复时，慢的那个若在快的那个重新开锁之后再关，会把对方刚建好的句柄关掉——锁还"持有着"，
    /// 句柄却没了，比不恢复更糟。这里用"进锁后重读原因"做二次判定：别人已经恢复过就直接放行。
    /// </para>
    /// <para>
    /// <b>还持有时不能关</b>：那会把锁从正在写硬件的那段事务底下抽走（对方以为互斥还在）。
    /// 释放失败的形态必然是 holdCount 已归零、句柄却没关掉，所以这条守卫不挡正常恢复。
    /// </para>
    /// </remarks>
    private bool TryCloseResidualHandle()
    {
        lock (_sync)
        {
            return CloseResidualHandleCore();
        }
    }

    /// <summary>关句柄并把结果记进 <see cref="_unavailableReason"/>。<b>调用方必须持有 <see cref="_sync"/>。</b></summary>
    private bool CloseResidualHandleCore()
    {
        // 还持有时不能关：那会把锁从正在写硬件的那段事务底下抽走（对方以为互斥还在）。
        if (Volatile.Read(ref _holdCount) > 0)
        {
            return false;
        }

        try
        {
            _file.Close();
            _unavailableReason = null;
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 只记类型不记 message：message 里可能带路径（含用户名），审计纪律要求固定词表。
            _unavailableReason = RecreateFailurePrefix + ex.GetType().Name;
            return false;
        }
    }

    /// <summary>全部释放并关闭句柄（兜底；正常路径应显式 <see cref="TryRelease"/>）。</summary>
    /// <remarks>
    /// 关流失败不在这里抛：<see cref="IDisposable.Dispose"/> 没有返回值，而句柄最终会被进程回收
    /// （内核在进程退出时关闭所有句柄并删除 DeleteOnClose 文件）。可观测的失败路径在 <see cref="TryRelease"/>。
    /// </remarks>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Interlocked.Exchange(ref _holdCount, 0);
        CloseLockFile();
    }

    /// <summary>默认锁文件路径；<c>ProgramData</c> 解析不出来时返回空串（构造期判为不可用）。</summary>
    private static string DefaultLockFilePath()
    {
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        return programData.Length == 0
            ? string.Empty
            : Path.Combine(programData, ProgramDataSubdirectory, LockFileName);
    }

    /// <summary>
    /// 建目录并把 <c>Users</c> 提到 <c>Modify</c>（容器 + 对象继承）。
    /// </summary>
    /// <returns><c>null</c> = 成功；否则为不可用原因（固定词表：阶段 + 异常类型）。</returns>
    private static string? TryProvisionMachineWideDirectory(string? directory)
    {
        if (string.IsNullOrEmpty(directory))
        {
            // 取不到 ProgramData：不能退化成"当前目录"，那会让锁的互斥范围随工作目录漂移。
            return "programdata-unresolved";
        }

        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return "directory-create:" + ex.GetType().Name;
        }

        try
        {
            var info = new DirectoryInfo(directory);
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var rule = new FileSystemAccessRule(
                users,
                FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow);

            var security = info.GetAccessControl();

            // 先删同 SID 的显式规则再加：每次启动都 Add 会在 DACL 里堆同名 ACE，
            // 权限不变但授权表会无限增长，越到后面越难人工核对。
            foreach (var existing in security.GetAccessRules(true, includeInherited: false, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>())
            {
                if (existing.IdentityReference.Equals(users))
                {
                    security.RemoveAccessRuleSpecific(existing);
                }
            }

            security.AddAccessRule(rule);
            info.SetAccessControl(security);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PrivilegeNotHeldException or InvalidOperationException or NotSupportedException)
        {
            // 只记异常类型，不记 message：message 里带路径（可能含用户名），审计纪律要求文案不含用户输入。
            return "directory-acl:" + ex.GetType().Name;
        }
    }

    /// <summary>试开一次锁文件；被占用/不可达都返回 false（失败是正常业务路径，不抛）。</summary>
    private bool TryOpenLockFile()
    {
        if (!_file.TryOpen(_lockFilePath))
        {
            return false;
        }

        lock (_sync)
        {
            if (!_disposed)
            {
                return true;
            }
        }

        // Dispose 与本调用并发：刚开出来的句柄必须立刻关掉，否则它会活到进程结束。
        try
        {
            _file.Close();
        }
        catch (IOException ex)
        {
            // 收敛理由：这条路径只发生在"已释放"的竞态窗口里，实例本身已不可用；
            // 关不掉时句柄由进程退出兜底（DeleteOnClose），不需要也不该让调用方看见。
            Debug.WriteLine("vendor-lock:close-race:" + ex.GetType().Name);
        }

        return false;
    }

    /// <summary>关流即释放（幂等）。返回 false 表示关流失败，调用方必须留审计。</summary>
    private bool CloseLockFile()
    {
        try
        {
            _file.Close();
            return true;
        }
        catch (IOException)
        {
            // 句柄可能仍被我们占着（删除挂起被拒）：不能当成"已释放"，必须让调用方看见。
            return false;
        }
    }
}
