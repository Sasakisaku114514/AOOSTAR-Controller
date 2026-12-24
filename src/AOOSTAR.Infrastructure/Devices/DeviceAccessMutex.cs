using System.Diagnostics;

namespace AOOSTAR.Infrastructure.Devices;

/// <summary>
/// 跨进程设备互斥体（SDS §5.1 / §5.4）：服务持有 <c>Global\AOOSTAR.DeviceAccess</c>，
/// Guardian 仅在判定服务死亡后才抢（超时 2 s）。
/// </summary>
/// <remarks>
/// <para>
/// <b>设计依赖：进程崩溃时操作系统自动释放。</b>这不是容错补丁，而是选命名内核互斥体
/// （而非 pid 文件 / 文件锁）的唯一理由——文件锁在进程被强杀后可能残留，而
/// <c>Mutex</c> 的属主是内核对象，句柄随进程销毁，内核对下一个 <c>WaitOne</c> 返回
/// <see cref="AbandonedMutexException"/> 并把所有权移交。
/// </para>
/// <para>
/// <b>前一持有者崩溃 = 成功获取</b>：<see cref="AbandonedMutexException"/> 的语言里带
/// 「Exception」但语义是「你拿到了锁，只是上一个主人没打招呼就走了」。把它当失败会让
/// Guardian 在服务崩溃后<b>永远抢不到锁</b>——恰好是最需要回退的场景。
/// 因此这里视为成功，并置 <see cref="LastAcquireWasAbandoned"/> 供调用方写审计。
/// </para>
/// <para>
/// <b>本类不决定策略</b>：<see cref="TryAcquire"/> 返回 false 时，服务只读降级、Guardian 跳过写回退，
/// 都是调用方的事；本类只回答「锁在不在我手里」。
/// </para>
/// <para>
/// <b>线程亲和</b>：Windows 互斥体的属主是线程，不是对象。同一线程重复 <see cref="TryAcquire"/>
/// 可重入（返回 true，计数 +1）；<see cref="Dispose"/> 必须在该线程上调用才能全部释放。
/// </para>
/// </remarks>
public sealed class DeviceAccessMutex : IDisposable
{
    /// <summary>SDS 规定的全局对象名。</summary>
    public const string GlobalMutexName = @"Global\AOOSTAR.DeviceAccess";

    /// <summary>非阻塞轮询间隔。<c>WaitOne(0)</c> 不阻塞，靠它把「等」变成可取消的短睡眠。</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    private readonly Mutex _mutex;

    private int _holdCount;
    private bool _disposed;

    /// <summary>使用 SDS 规定的 <see cref="GlobalName"/> 打开。</summary>
    public DeviceAccessMutex()
        : this(GlobalMutexName)
    {
    }

    /// <summary>
    /// 使用自定义名称打开。生产只用 <see cref="GlobalName"/>；
    /// 带名称的构造器存在是为了让测试用本地名（<c>Global\</c> 需要 SeCreateGlobalPrivilege，
    /// 单元测试不该要求管理员权限）。
    /// </summary>
    public DeviceAccessMutex(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        _mutex = new Mutex(initiallyOwned: false, name);
    }

    /// <summary>全局对象名（SDS §5.1）。</summary>
    public static string GlobalName => GlobalMutexName;

    /// <summary>实际使用的互斥体名称。</summary>
    public string Name { get; }

    /// <summary>本实例当前是否持有锁（含重入计数 &gt; 0）。</summary>
    public bool IsHeld => Volatile.Read(ref _holdCount) > 0;

    /// <summary>最近一次成功获取是否来自「前持有者异常退出」（供审计 / 告警使用）。</summary>
    public bool LastAcquireWasAbandoned { get; private set; }

    /// <summary>累计观测到的「前持有者异常退出」次数。</summary>
    public int AbandonedAcquisitionCount { get; private set; }

    /// <summary>
    /// 在 <paramref name="timeout"/> 内轮询尝试获取；超时返回 false（不抛异常，失败是正常路径）。
    /// </summary>
    /// <param name="timeout">等待上限。<see cref="TimeSpan.Zero"/> 表示只试一次。</param>
    public bool TryAcquire(TimeSpan timeout)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "timeout 不得为负。");
        }

        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                if (_mutex.WaitOne(0))
                {
                    Interlocked.Increment(ref _holdCount);
                    LastAcquireWasAbandoned = false;
                    return true;
                }
            }
            catch (AbandonedMutexException)
            {
                // 前一持有者（服务进程）崩溃：内核已把所有权移交本线程 → 视为成功获取。
                Interlocked.Increment(ref _holdCount);
                LastAcquireWasAbandoned = true;
                AbandonedAcquisitionCount++;
                return true;
            }

            var remaining = timeout - elapsed.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                return false;
            }

            Thread.Sleep(remaining < PollInterval ? remaining : PollInterval);
        }
    }

    /// <summary>
    /// 释放一次持有（<see cref="TryAcquire"/> 成功次数的配对操作）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么 M5 批次 2 才有这个方法</b>：服务的形态是「启动即持有、进程退出才释放」，
    /// <see cref="Dispose"/> 一次释放全部持有就够；Guardian（M5 计划 §2.2 交付物 7）的形态是
    /// 「每次回退抢一次、做完立即释放」，必须能在不丢弃互斥体对象的情况下归还锁，
    /// 否则第二次回退永远抢不到（所有权还在自己手里，别人 <c>WaitOne</c> 会一直失败）。
    /// </para>
    /// <para>
    /// <b>线程亲和</b>：与 <see cref="TryAcquire"/> 必须在同一线程上配对（Windows 互斥体属主是线程）；
    /// 跨线程释放会被内核拒绝（<see cref="ApplicationException"/>），此时返回 false 而不是抛——
    /// 释放失败不影响「回退已经做完」这一事实，调用方留诊断即可。未持有时调用同样返回 false（幂等安全）。
    /// </para>
    /// </remarks>
    /// <returns>true = 释放了一层持有；false = 本线程不持有（或已全部释放）。</returns>
    public bool TryRelease()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (Volatile.Read(ref _holdCount) == 0)
        {
            return false;
        }

        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // 非属主线程：内核拒绝释放，锁仍由原线程持有。这不是可恢复状态，
            // 返回 false 让调用方留诊断（Dispose 时仍会按剩余计数兜底释放）。
            return false;
        }

        Interlocked.Decrement(ref _holdCount);
        return true;
    }

    /// <summary>
    /// 全部释放并关闭句柄。必须在获取锁的同一线程上调用（Windows 互斥体属主是线程）。
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        var holds = Interlocked.Exchange(ref _holdCount, 0);
        for (var i = 0; i < holds; i++)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // 非属主线程调用 Dispose：内核拒绝释放，句柄关闭后锁由内核回收（不会永久泄漏）。
                break;
            }
        }

        _mutex.Dispose();
    }
}
