namespace AOOSTAR.Domain.Ports;

/// <summary>
/// 厂商工具互斥锁端口（SDS §8.4，A-7：<b>不共存，改为互斥</b>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>它保护什么</b>：AOOSTAR-X（厂商工具）与我们写的是<b>同一颗 SMU</b>。两边同时写不是一个"覆盖"问题，
/// 而是两个进程各自"写 → 读回 → 判定生效"的闭环互相拆台：我读到的是对方刚写的值，
/// 会把它当成"固件回写"而触发回退；对方同理。互斥锁把"同时写"从概率问题变成结构上不可能。
/// </para>
/// <para>
/// <b>为什么是端口而不是直接用某种 OS 原语</b>：应用层（<c>PowerLimitService</c>）必须能被单测覆盖
/// "拿不到锁"这一刻，而真实的跨进程互斥需要权限、且真跨进程的用例在 CI 上不可控。
/// 端口让"锁在不在"成为可注入的事实，实现留在 Infrastructure。
/// </para>
/// <para>
/// <b>语义约定</b>：
/// <list type="bullet">
/// <item><see cref="TryAcquire"/> 返回 false 是<b>正常结果</b>，不是异常——调用方据此只读降级
/// （「不自动杀进程」是 SDS §8.4 的硬规定，因为杀厂商工具会连带中断它对 EC 风扇的接管）。</item>
/// <item>成功获取后必须 <see cref="TryRelease"/>；<see cref="IDisposable.Dispose"/> 只作兜底。
/// 实现不得对释放线程作任何要求（Windows Mutex 有线程亲和性，而 async 续体会换线程）。</item>
/// <item><see cref="WasAbandoned"/>：<b>仅供旧实现遗留的诊断接口</b>。M7 的实现是文件锁，
/// OS 在进程死亡时自动释放，"前持有者崩溃"既不需要也不可观测，因此恒为 false。</item>
/// <item><see cref="UnavailableReason"/> 非空表示锁<b>根本建立不起来</b>（目录/ACL 问题），
/// 与"被厂商工具占用"是两件事：前者重试无用，后者等对方退出即可恢复。</item>
/// </list>
/// </para>
/// </remarks>
public interface IVendorToolLock : IDisposable
{
    /// <summary>锁的对象名（审计与日志用；文件锁实现为锁文件路径）。</summary>
    string Name { get; }

    /// <summary>最近一次成功获取是否来自「前持有者异常退出」（持有者崩溃）。文件锁实现恒为 <c>false</c>。</summary>
    bool WasAbandoned { get; }

    /// <summary>锁无法建立的原因（固定词表，不含路径/用户输入）；正常为 <c>null</c>。</summary>
    string? UnavailableReason { get; }

    /// <summary>
    /// 在 <paramref name="timeout"/> 内尝试获取；超时返回 false（失败是正常路径，不抛异常）。
    /// </summary>
    /// <param name="timeout">等待上限；<see cref="TimeSpan.Zero"/> 表示只试一次。</param>
    bool TryAcquire(TimeSpan timeout);

    /// <summary>释放一次持有。未持有时返回 false（幂等安全，不抛异常）。<b>不要求与获取在同一线程。</b></summary>
    bool TryRelease();

    /// <summary>
    /// 释放失败后重建锁句柄。默认无操作，真实现覆盖。
    /// </summary>
    /// <remarks>
    /// <b>为什么要有这一条</b>：文件锁的释放就是关句柄，关不掉时句柄仍属于本进程，
    /// 此后每一次 <see cref="TryAcquire"/> 都会被自己的旧句柄挡在门外——表现为"功耗页突然只读"，
    /// 且只有重启进程才恢复。重建把这条不可恢复路径变成可恢复。
    /// <b>默认实现返回 false</b>：八个既有假件不必为一个新能力写空实现，也不会有假件"假装重建成功"。
    /// </remarks>
    bool TryRecreate() => false;
}
