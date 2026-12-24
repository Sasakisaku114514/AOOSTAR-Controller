using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Application.Control;

/// <summary>
/// 给风扇控制端口套上「厂商工具互斥锁」的装饰器（SDS §8.4 / A-7：<b>不共存，改为互斥</b>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是装饰器而不是改 <c>ControlWorker</c> 或 <c>DeviceAccessGate</c></b>：那两个都在
/// 「安全核心冻结」名单里（SDS §5），且它们的职责已经很清楚——前者做租约/状态机/滑窗，
/// 后者做单线程串行。互斥是<b>另一维度</b>的约束（跨进程、跨组件），塞进任何一方都会让
/// 那两处的测试矩阵全部要重写，而收益只是省一层对象。装饰器让「有没有锁」对上层完全透明：
/// 控制环、回退执行器、IPC 读路径一行都不用改，写路径自动受管。
/// </para>
/// <para>
/// <b>为什么只锁写、不锁读</b>：互斥要防的是「两个写者各自的写→读回→判定闭环互相拆台」。
/// 读不构成拆台（读到对方刚写的值最多让本拍的判定保守一点，下一拍就修正）。
/// 而代价很实在：采样是 1 Hz 固定节拍，每拍都去抢文件锁会把「一次 200 ms 的门预算」
/// 变成「两次」，还会在厂商工具长时间运行时把采样拖成大面积超时——
/// 那会让 UI 显示「传感器失效」，而真实原因是「我们自己在排队」。
/// </para>
/// <para>
/// <b>为什么拿不到锁返回 <see cref="ErrorCode.NotSupported"/> 而不是 <see cref="ErrorCode.Ok"/></b>：
/// 本端口是「写进去并且读回验证」的契约。没写就说 Ok 等于把「没做」伪装成「做了」，
/// 会让写失败滑窗与回退判定同时失去意义（SDS §3.3 规则 2/5）。
/// </para>
/// <para>
/// <b>两档等待预算不同</b>：常规写等 200 ms（与 <c>DeviceAccessGate.WriteTimeout</c> 同量级，
/// 控制环 1 Hz 不能被一次抢锁拖一拍）；回退等 1 s——回退是安全路径，
/// 它失败会升级成 <c>FallbackFailedEvent</c> 并引来 Guardian，值得多等一会儿。
/// 两者都<b>不无限等</b>：排队到超时再失败，用户看到的是「点了没反应」，比立刻只读降级更糟。
/// </para>
/// </remarks>
public sealed class VendorLockedFanControlProvider : IFanControlProvider
{
    /// <summary>审计串：写路径因拿不到厂商工具锁而只读降级。</summary>
    public const string AuditVendorLockHeld = "vendor-lock-held";

    /// <summary>审计串：锁根本建立不起来（目录/ACL 失败），与「被厂商工具占用」是两件事。</summary>
    public const string AuditVendorLockUnavailable = "vendor-lock-unavailable";

    /// <summary>审计串：释放锁失败——不报错只会让此后每一次写都静默变成只读降级。</summary>
    public const string AuditVendorLockReleaseFailed = "vendor-lock-release-failed";

    private readonly IFanControlProvider _inner;
    private readonly IVendorToolLock _vendorLock;
    private readonly TimeSpan _writeWait;
    private readonly TimeSpan _fallbackWait;
    private readonly Action<string>? _audit;

    /// <summary>创建装饰器。</summary>
    /// <param name="inner">真实硬件通道（例如 <c>SuperIoFanControlProvider</c>）。</param>
    /// <param name="vendorLock">厂商工具互斥锁端口。</param>
    /// <param name="writeWait">常规写抢占锁的等待上限。</param>
    /// <param name="fallbackWait">回退（交还固件）抢占锁的等待上限。</param>
    /// <param name="audit">审计钩子（可选）；只写固定串，不含用户输入。</param>
    /// <exception cref="ArgumentNullException">依赖为 null。</exception>
    /// <exception cref="ArgumentOutOfRangeException">等待上限为负。</exception>
    public VendorLockedFanControlProvider(
        IFanControlProvider inner,
        IVendorToolLock vendorLock,
        TimeSpan writeWait,
        TimeSpan fallbackWait,
        Action<string>? audit = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(vendorLock);

        if (writeWait < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(writeWait), writeWait, "等待上限不得为负。");
        }

        if (fallbackWait < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(fallbackWait), fallbackWait, "等待上限不得为负。");
        }

        _inner = inner;
        _vendorLock = vendorLock;
        _writeWait = writeWait;
        _fallbackWait = fallbackWait;
        _audit = audit;
    }

    /// <summary>透传探测（只读，不加锁；理由见类注释）。</summary>
    public Task<FanControlInfo> ProbeAsync(CancellationToken ct) => _inner.ProbeAsync(ct);

    /// <summary>透传占空比读取（只读，不加锁）。</summary>
    public Task<double?> ReadDutyAsync(int controlIndex, CancellationToken ct) =>
        _inner.ReadDutyAsync(controlIndex, ct);

    /// <summary>写占空比：先拿锁，拿不到就只读降级（不写、不报 Ok）。</summary>
    public async Task<DutyWriteResult> SetDutyAsync(int controlIndex, double percent, CancellationToken ct)
    {
        if (!TryAcquire(_writeWait))
        {
            // AppliedPercent 传请求值：契约里 Code != Ok 时它就是「尝试下发的值」，不代表已生效。
            return new DutyWriteResult(ErrorCode.NotSupported, percent, null);
        }

        try
        {
            return await _inner.SetDutyAsync(controlIndex, percent, ct).ConfigureAwait(false);
        }
        finally
        {
            Release();
        }
    }

    /// <summary>交还固件（单通道或全部）：安全路径，抢锁预算放宽到 <c>fallbackWait</c>。</summary>
    public async Task<ErrorCode> SetDefaultAsync(int? controlIndex, CancellationToken ct)
    {
        if (!TryAcquire(_fallbackWait))
        {
            return ErrorCode.NotSupported;
        }

        try
        {
            return await _inner.SetDefaultAsync(controlIndex, ct).ConfigureAwait(false);
        }
        finally
        {
            Release();
        }
    }

    /// <summary>全部通道交还固件（停机 / 卸载路径）：同样按安全路径的预算抢锁。</summary>
    public async Task<ErrorCode> RestoreAllAsync(CancellationToken ct)
    {
        if (!TryAcquire(_fallbackWait))
        {
            return ErrorCode.NotSupported;
        }

        try
        {
            return await _inner.RestoreAllAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            Release();
        }
    }

    /// <summary>
    /// 抢锁并区分两种失败：<b>被占用</b>（等对方退出即可恢复）与<b>锁建立不起来</b>
    /// （目录/ACL 问题，重试无用）。混成一条会让排障方向跑偏（SDS §8.4）。
    /// </summary>
    private bool TryAcquire(TimeSpan timeout)
    {
        if (_vendorLock.TryAcquire(timeout))
        {
            return true;
        }

        if (_vendorLock.UnavailableReason is { } reason)
        {
            Audit(AuditVendorLockUnavailable + ":" + reason);
        }
        else
        {
            Audit(AuditVendorLockHeld);
        }

        return false;
    }

    /// <summary>释放锁；失败必须留痕（否则此后每一次写都会静默只读，日志里没有任何线索）。</summary>
    private void Release()
    {
        if (!_vendorLock.TryRelease())
        {
            Audit(AuditVendorLockReleaseFailed);
        }
    }

    /// <summary>写一条审计；钩子缺失或本身失败都不改变本次写入的结论。</summary>
    private void Audit(string message)
    {
        if (_audit is null)
        {
            return;
        }

        try
        {
            _audit(message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：审计器可能因磁盘/ACL 失败而抛，但「拿不到锁」这件事已经发生。
            // 让审计异常穿透会把「只读降级」升级成「控制环崩溃」，方向错误。
            System.Diagnostics.Debug.WriteLine("vendor-lock audit failed: " + ex.GetType().Name);
        }
    }
}
