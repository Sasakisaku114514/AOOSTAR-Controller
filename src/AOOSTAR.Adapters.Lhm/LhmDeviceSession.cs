using System.Globalization;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Devices;
using LibreHardwareMonitor.Hardware;

namespace AOOSTAR.Adapters.Lhm;

/// <summary>LHM 设备会话：<b>本适配器唯一触碰 LibreHardwareMonitor / PawnIO 的地方</b>。</summary>
/// <remarks>
/// <para>
/// 存在的意义是把「句柄生命周期」与「映射规则」隔开：<see cref="SensorMap"/> 一行 LHM 代码都没有，
/// 因此可以在没有驱动、没有硬件的 CI 机上被逐条断言；而这里的所有调用都能被设备访问门统一审计
/// （M3 退出判据：「<c>Update()</c> 全程经设备门，无直接调用」）。
/// </para>
/// <para>
/// <b>优先级的选择</b>：<see cref="OpenAsync"/> / <see cref="CloseAsync"/> 走
/// <see cref="DeviceOpPriority.Fallback"/>——初始化和关闭是阻塞且不可与采样并发的，
/// 用最高优先级并清空队列；启动/停止时确实应该让路给它们。采样走
/// <see cref="DeviceOpPriority.Sample"/>，因为一次采样的价值就是「下一秒再来一次」，
/// 被回退抢占时丢掉它是正确行为。
/// </para>
/// </remarks>
public interface ILhmDeviceSession : IDisposable
{
    /// <summary>当前是否持有可用句柄。</summary>
    bool IsOpen { get; }

    /// <summary>
    /// 最近一次失败的简短描述（成功路径会清空）。<b>不抛异常</b>是刻意的：
    /// 设备故障通过 <c>LhmSensorProvider.Health</c> 对外表达，异常只用于「代码写错了」。
    /// </summary>
    string? LastError { get; }

    /// <summary>
    /// 当前硬件树里<b>顶层</b>硬件对象的数量（未打开时为 0）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 它是"树建起来了吗"的旁证：适配器 0 张时，<c>HardwareCount &gt; 0</c> 说明树在、只是没有 GPU 对象；
    /// <c>HardwareCount == 0</c> 说明树根本没建起来（驱动不可用）。两者对排障是完全不同的结论。
    /// </para>
    /// <para>
    /// <b>计数只在门线程上取</b>（<see cref="OpenAsync"/> / <see cref="RescanAsync"/> 内部），
    /// 属性本身只读一个已发布的整数——LHM 的 <c>Hardware</c> 列表不是线程安全的，任何"顺手读一下"
    /// 都可能撞上关闭中的树。
    /// </para>
    /// </remarks>
    int HardwareCount { get; }

    /// <summary>打开设备（六类开关全开）。已打开时幂等返回。</summary>
    /// <exception cref="OperationCanceledException">取消。</exception>
    /// <exception cref="ObjectDisposedException">已释放。</exception>
    Task OpenAsync(CancellationToken ct);

    /// <summary>关闭句柄。<b>失败不抛</b>（关闭失败时最不应该做的是让调用方再处理一个异常）。</summary>
    /// <exception cref="OperationCanceledException">取消。</exception>
    /// <exception cref="ObjectDisposedException">已释放。</exception>
    Task CloseAsync(CancellationToken ct);

    /// <summary>
    /// 重开硬件树：门线程上 <c>Close()</c> + <c>Open()</c>，让 LHM 重新枚举一遍硬件。
    /// </summary>
    /// <param name="ct">取消。</param>
    /// <returns>重新打开是否成功（失败时 <see cref="LastError"/> 给出原因）。</returns>
    /// <remarks>
    /// <para>
    /// <b>为什么必须是"关掉再开"而不是 <c>Update()</c></b>：LHM 的硬件树在 <c>Computer.Open()</c>
    /// 时就固定了（55 个对象一次性枚举）。热插的卡在系统层立刻可见，但树里没有这个对象，
    /// <c>Update()</c> 只会刷新已存在的硬件——重扫是唯一能把它纳入枚举的动作（370 真机实测）。
    /// </para>
    /// <para>
    /// <b>幂等</b>：未打开时 <c>Close</c> 是空操作，本方法等价于一次 <see cref="OpenAsync"/>；
    /// 已打开时按"关 → 开"执行。
    /// </para>
    /// <para>
    /// <b>失败语义与 <see cref="OpenAsync"/> 同口径</b>：超预算/驱动异常一律 <see cref="SetError"/>
    /// 并返回 <see langword="false"/>，<b>不抛</b>（重扫是用户动作，失败必须能用一句话回答，
    /// 而不是把 IPC 连接打成 fault）；取消与"已释放"仍穿透（那是调用方/对象状态问题，不是驱动问题）。
    /// 重开失败时句柄保持关闭（<c>CloseCore</c> 已还回），下一次采样返回空帧，
    /// <c>SamplingBridge</c> 的连续失败计数会接手重建。
    /// </para>
    /// </remarks>
    /// <exception cref="OperationCanceledException">取消。</exception>
    /// <exception cref="ObjectDisposedException">已释放。</exception>
    Task<bool> RescanAsync(CancellationToken ct);

    /// <summary>
    /// 取走"最近一帧出现过原生 AV"的信号（读过即清零）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么由采样循环消费而不是会话自己重扫</b>：信号在门回调（采样）里产生，
    /// 而 <see cref="RescanAsync"/> 也要占用门——在门回调里调它会同线程重入死锁。
    /// 会话只负责"举起牌子"，由门外的 <c>LhmSensorProvider.ReadAsync</c> 取走并触发重扫。
    /// </para>
    /// <para>
    /// 370 实测（2026-11-11）：eGPU 热拔后 <c>nvml.dll</c> 对失效句柄 AV，进程死亡；
    /// 只有重建硬件树才能让 NVML 的设备句柄重新解析。
    /// </para>
    /// </remarks>
    /// <returns>本帧（或上一帧）出现过原生 AV 为 <c>true</c>；取走后复位为 <c>false</c>。</returns>
    bool TryConsumeNativeFaultSignal();

    /// <summary>
    /// 经设备门做一次 <c>Update()</c> 并拍平成快照。失败返回空列表 + <see cref="LastError"/>，<b>不抛</b>
    /// （<see cref="OperationCanceledException"/> 与 <see cref="ObjectDisposedException"/> 除外）。
    /// </summary>
    /// <remarks>
    /// <b>空列表只代表「整棵树都读不到」</b>：单个硬件 <c>Update()</c> 失败时，该硬件（含子树）被跳过，
    /// 其余硬件照常产出——整帧空会让 CPU 温度连同全部读数一起消失若干秒（M9.1 批 A 的真机根因）。
    /// 跳过了谁见 <see cref="ILhmCaptureDiagnostics"/>。
    /// </remarks>
    Task<IReadOnlyList<LhmSensorSnapshot>> SnapshotAsync(CancellationToken ct);

    /// <summary>
    /// 在设备门内对控制硬件执行 <paramref name="op"/>。设备未打开 / 找不到控制硬件 →
    /// 抛 <see cref="ControlHardwareUnavailableException"/>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么是「在门内执行 op」而不是「先返回硬件树，调用方再自己进门」</b>：
    /// LHM 的 <c>IHardware</c> / <c>IControl</c> 是活句柄，跨门使用会把「写」和「读回」拆到两次门占用上，
    /// 中间可能插进一次回退或另一条写命令。控制写入与它自己的读回必须在<b>同一次门占用</b>内完成，
    /// 才能保证读回的是「本次写之后」的值（SDS §3.3 规则 2 / §5.1 义务 2）。
    /// </para>
    /// <para>
    /// <b>异常语义是刻意分层的</b>：设备未打开 / 找不到硬件 → <see cref="ControlHardwareUnavailableException"/>
    /// （上层映射 <c>ControlUnavailable</c>）；<paramref name="op"/> 抛出的异常<b>原样穿透</b>；
    /// <see cref="OperationCanceledException"/> / <see cref="ObjectDisposedException"/> 穿透；
    /// 门忙 / 被抢占（<c>DeviceAccessException</c> 家族）也穿透。
    /// 这里<b>不</b>把异常收敛成 <c>LastError</c> + 默认值——那是读路径（<see cref="SnapshotAsync"/>）的策略；
    /// 写路径若也这样收敛，上层就分不清「写进去了但读不到」「根本没写」「设备忙」，
    /// 只能一律报 Ok，写失败滑窗永远不会触发。
    /// </para>
    /// </remarks>
    /// <param name="op">在门线程上执行的操作；形参是已定位的控制硬件，只在本次调用内有效。</param>
    /// <param name="priority">
    /// 门优先级：写用 <c>Write</c>、读回用 <c>Sample</c>、回退用 <c>Fallback</c>。
    /// 由调用方指定而不是这里猜，因为同一条 op 在不同语义下的抢占行为不同。
    /// </param>
    /// <param name="ct">调用方取消令牌。</param>
    Task<T> RunOnControlHardwareAsync<T>(Func<LhmHardwareTree, T> op, DeviceOpPriority priority, CancellationToken ct);
}

/// <summary>一个可写控制通道（LHM <c>IControl</c>）的只读描述。</summary>
/// <param name="Control">LHM 控制接口。<b>只能在设备门内使用</b>。</param>
/// <param name="ControlIndex">LHM 控制通道序号（= Control 传感器的 <c>ISensor.Index</c>）。</param>
/// <param name="ControlName">控制通道名，例如 <c>Fan #1</c>。</param>
/// <param name="MinSoftwareValue">LHM 的原始下限（<b>非 nullable</b>，8 位量化）。</param>
/// <param name="MaxSoftwareValue">LHM 的原始上限（<b>非 nullable</b>）。</param>
/// <param name="Sensor">
/// 承载该控制的 Control 传感器（<b>引用本身恒非 null</b>：没有传感器的 Control 不会出现在
/// <see cref="LhmHardwareTree.Controls"/> 里）。<b>写后读回只能用它</b>：
/// <see cref="IControl.SoftwareValue"/> 是 LHM 自己的缓存值（写多少记多少），拿它做校验等于「写完就报 Ok」；
/// 真正的硬件读回是 <see cref="ISensor.Value"/>，且必须先 <c>IHardware.Update()</c> 刷新。
/// 可能为 <c>null</c> 的是 <see cref="ISensor.Value"/>：它为 <c>null</c> 表示该 PWM 寄存器 bit7=1
/// （固件自动模式）——正常路径，不是异常。
/// </param>
public sealed record LhmControlChannel(
    IControl Control,
    int ControlIndex,
    string ControlName,
    float MinSoftwareValue,
    float MaxSoftwareValue,
    ISensor Sensor);

/// <summary>
/// 承载 <c>IControl</c> 的硬件对象（实测为 ITE IT8613E 的 SuperIO）。
/// </summary>
/// <remarks>
/// <b><c>IControl</c> 在传感器上，不在硬件对象上</b>（LHM 0.9.6 反射实测）：<c>Sensor</c> 只实现
/// <c>ISensor</c>/<c>IElement</c>，真正的 <c>IControl</c> 实现是 <c>SuperIOHardware</c> 的
/// <c>CreateControlSensors</c> 里 <c>new Control(sensor, settings, 0, 100)</c> 造出的内部类，
/// 挂在 <c>ISensor.Control</c> 上。因此「找控制硬件」= 找<b>含 Control 传感器且该传感器带 Control</b>
/// 的硬件对象；早期按 <c>hardware is IControl</c> 判定在真机上恒为 false（这也是 M3 修掉的缺陷）。
/// <para>
/// <b>使用约束</b>：<see cref="Hardware"/> 与 <see cref="Controls"/> 里的 LHM 对象是活句柄，
/// 调用方（M3c 的 SuperIO 适配器）必须经设备访问门使用它们；本类型只负责「找到并描述」，
/// 不做任何跨门缓存之外的保证。<see cref="Hardware"/> 必须是<b>承载 Control 传感器的那个对象本身</b>
/// （实测是 SuperIO 子硬件），<c>Update()</c> 只刷新它自己，不会向上传到父硬件。
/// </para>
/// </remarks>
public sealed class LhmHardwareTree
{
    /// <summary>按硬件对象与其控制通道创建。</summary>
    public LhmHardwareTree(IHardware hardware, IReadOnlyList<LhmControlChannel> controls)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        ArgumentNullException.ThrowIfNull(controls);

        Hardware = hardware;
        Controls = controls;
    }

    /// <summary>承载控制通道的 LHM 硬件对象。</summary>
    public IHardware Hardware { get; }

    /// <summary>硬件类型名，例如 <c>SuperIO</c>。</summary>
    public string HardwareKind => Hardware.HardwareType.ToString();

    /// <summary>硬件名，例如 <c>ITE IT8613E</c>（进日志/审计时用，不进 ID）。</summary>
    public string HardwareName => Hardware.Name;

    /// <summary>该硬件上的全部控制通道（按 <see cref="LhmControlChannel.ControlIndex"/> 升序）。</summary>
    public IReadOnlyList<LhmControlChannel> Controls { get; }
}

/// <summary><see cref="ILhmDeviceSession"/> 的真实实现：六类开关全开、每次访问经设备门、异常不外抛。</summary>
/// <remarks>
/// <para>
/// <b>为什么必须六类开关全开</b>（SDS §4.1 实测）：只开 Motherboard + Controller 时，
/// SuperIO 的温度与 Control 传感器根本不出现——不是读到 0，是整个硬件对象不建。
/// 因此这里把 CPU/GPU/Memory/Motherboard/Controller/Storage/Network 七个开关全部打开
/// （SDS 说「六类」但列了七项；全开是超集，代价只是 <c>Update()</c> 稍慢）。
/// </para>
/// <para>
/// <b>初始化/关闭走无预算通道，采样走 200 ms 预算</b>：<c>Computer.Open()</c> 首次加载 PawnIO、
/// 枚举 55 个硬件对象，实测可以跑到 10 s 量级，远超 Fallback 的 500 ms 执行预算。用带预算的入口会让
/// 调用方在句柄其实已经开好的情况下收到 <see cref="ErrorCode.DeviceBusy"/>，
/// 把「初始化慢」误报成「驱动不可用」——服务直接转只读降级，等于把安全机制变成故障源。
/// 因此 Open/Close 走 <see cref="IDeviceAccessGate.RunUnbudgetedAsync{T}"/>（同队列、不挂硬超时），
/// 由 <see cref="OpenBudget"/> 这一个<b>显式</b>预算兜底。
/// 这条路径不再需要"事后观察在飞 op 是否收尾"之类的隐式状态——超时语义只有一个来源。
/// </para>
/// <para>
/// <b>热插拔必须重开树</b>（<see cref="RescanAsync"/>）：硬件对象在 <c>Open()</c> 那一刻就固定了，
/// 之后热插的卡<b>不会</b>出现在 <c>Computer.Hardware</c> 里（系统层的 <c>Win32_VideoController</c>
/// 却有它）。这是"GPU 页少了刚插的卡、重启服务才认到"的唯一根因，所以会话提供一次
/// "关掉再开"的重扫入口，而不是指望采样发现新硬件。
/// </para>
/// </remarks>
public sealed class LhmDeviceSession : ILhmDeviceSession, ILhmCaptureDiagnostics
{
    /// <summary><c>Computer.Open()</c> 的显式预算。超时后按「驱动不可用」收敛。</summary>
    /// <remarks>
    /// <para>
    /// <b>60 s 的依据是实测，不是估算</b>：目标机（G-FLIP / IT8613E）上全开关 <c>Open()</c>
    /// <b>9805 ms</b>（含 PawnIO 首次加载 + ADL/存储/内存枚举），同进程第二次（只留
    /// Motherboard+Controller）<b>60 ms</b>。此前写 5 s 的版本在真机上必然把「慢」判成「不可用」——
    /// 探针实测证实了这一点（<c>Open()</c> 未在 5 s 内完成 → 会话报驱动不可用 → 整机只读降级）。
    /// </para>
    /// <para>
    /// 为什么不是更长：60 s 已经是一个数量级的余量；真正卡死的驱动不会因为等 5 min 而恢复，
    /// 而宿主启动路径必须有上界（SDS §6.1「不阻塞启动」）。慢启动由 M4 的「初始化中」状态承担，
    /// 不是靠把预算调小来表现。
    /// </para>
    /// </remarks>
    private static readonly TimeSpan OpenBudget = TimeSpan.FromSeconds(60);

    /// <summary>
    /// <c>Computer.Close()</c> 的显式预算。关闭是卸载内核驱动，通常远快于 Open，但同样不能无界等待。
    /// </summary>
    private static readonly TimeSpan CloseBudget = TimeSpan.FromSeconds(10);


    private readonly IDeviceAccessGate _gate;

    private readonly FixedStorageSampler _disks = new();
    private Computer? _computer;
    private string? _lastError;
    private bool _disposed;

    /// <summary>顶层硬件对象数（只在门线程上写，见 <see cref="HardwareCount"/>）。</summary>
    private int _hardwareCount;

    /// <summary>采样帧里出现过原生 AV（供采样循环触发整树重建）。1 = 有信号待消费。</summary>
    /// <remarks>
    /// 用 <see cref="Volatile"/> + int 而不是 bool：消费方用 <see cref="Interlocked.Exchange"/> 取走，
    /// "读过就清零"的语义让同一帧的多次询问不会重复触发重扫。
    /// </remarks>
    private int _nativeFaultSignal;


    private int _skippedHardwareCount;
    private string? _lastSkippedHardware;
    private string? _lastSkipReason;

    /// <summary>按设备访问门创建会话。门由调用方持有（本类不释放它）。</summary>
    public LhmDeviceSession(IDeviceAccessGate gate, MachineModel fanModel = MachineModel.Auto, bool primaryOnly = false)
    {
        ArgumentNullException.ThrowIfNull(gate);
        _gate = gate;
        _fanModel = fanModel;
        _primaryOnly = primaryOnly;
    }

    private readonly MachineModel _fanModel;
    private readonly bool _primaryOnly;

    // LHM 0.9.6 switches mode before setting a new duty. Seed only the cached
    // IT8613E duty, never the mode, so the first takeover cannot pulse at 0%.
    private sealed class FanSettings(bool linked) : ISettings
    {
        public bool Contains(string name) =>
            name.Contains("/it8613e/", StringComparison.OrdinalIgnoreCase) &&
            (name.EndsWith("/control/1/control/value", StringComparison.OrdinalIgnoreCase) ||
             linked && name.EndsWith("/control/2/control/value", StringComparison.OrdinalIgnoreCase));
        public string GetValue(string name, string value) => Contains(name) ? "55" : value;
        public void SetValue(string name, string value) { }
        public void Remove(string name) { }
    }

    /// <inheritdoc />
    public bool IsOpen => !_disposed && Volatile.Read(ref _computer) is not null;

    /// <inheritdoc />
    public string? LastError => _lastError;

    /// <inheritdoc />
    public int HardwareCount => Volatile.Read(ref _hardwareCount);

    /// <inheritdoc />
    public int SkippedHardwareCount => Volatile.Read(ref _skippedHardwareCount);

    /// <inheritdoc />
    public string? LastSkippedHardware => Volatile.Read(ref _lastSkippedHardware);

    /// <inheritdoc />
    public string? LastSkipReason => Volatile.Read(ref _lastSkipReason);

    /// <inheritdoc />
    public async Task OpenAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        if (IsOpen)
        {
            return;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(OpenBudget);

        try
        {
            await _gate
                .RunUnbudgetedAsync(token => OpenCore(token), budget.Token)
                .ConfigureAwait(false);

            ClearError();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 10 s 内没开起来 = 真的不可用。这是本类唯一允许把"慢"判成"没有"的地方，
            // 且它有确定的来源（OpenBudget），不是靠观察别人的状态猜出来的。
            SetError($"Computer.Open() 超过 {OpenBudget.TotalSeconds:0} s 预算仍未就绪，按驱动不可用收敛。");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            // 门被释放属于对象状态错误，不能被折叠成「驱动不可用」（SDS §4.1 契约）。
            throw;
        }
        catch (Exception ex)
        {
            SetError(Describe(ex));
        }
    }

    /// <inheritdoc />
    public async Task CloseAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        if (Volatile.Read(ref _computer) is null)
        {
            return;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(CloseBudget);

        try
        {
            await _gate
                .RunUnbudgetedAsync(
                    _ =>
                    {
                        CloseCore();
                        return true;
                    },
                    budget.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 关闭超时同样不抛（SDS §5.6）。op 仍在门线程上收尾，句柄最终会被关掉。
            SetError($"Computer.Close() 超过 {CloseBudget.TotalSeconds:0} s 预算。");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 关闭失败不抛（SDS §5.6）。门超时时 op 仍会在门线程上把句柄关掉，
            // 因此这里不重复关闭——那会把「已关闭」与「正在关闭」变成竞态。
            SetError(Describe(ex));
        }
    }

    /// <inheritdoc />
    public async Task<bool> RescanAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        // 一次重扫 = 一次关 + 一次开，必须<b>同一次门占用</b>：拆成两次调用的话，中间那一拍采样
        // 会撞上一个"已关未开"的会话（返回空帧 → 连续失败计数被无谓推进）。
        // 预算只用 Open 的那一个（关闭是卸载驱动，通常远快于枚举，且 CloseBudget 比 OpenBudget 小）。
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(OpenBudget);

        try
        {
            var reopened = await _gate
                .RunUnbudgetedAsync(
                    token =>
                    {
                        CloseCore();
                        return OpenCore(token);
                    },
                    budget.Token)
                .ConfigureAwait(false);

            if (reopened)
            {
                // 与 OpenAsync 同一义务：成功路径清空 LastError（否则上一轮留下的
                // "设备未打开：没有可采样的硬件树。" 会继续对外报错到下一次采样成功——
                // 自愈但期间诊断说谎）。失败时保留错误原因，由调用方取走。
                ClearError();
            }

            return reopened;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 与 OpenAsync 同口径：超预算按"驱动不可用"收敛，不留半开的句柄（CloseCore 已还回）。
            SetError($"Computer.Open() 超过 {OpenBudget.TotalSeconds:0} s 预算仍未就绪（重扫）。");
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            // 门被释放属于对象状态错误（SDS §4.1 契约），不得折叠成"驱动不可用"。
            throw;
        }
        catch (Exception ex)
        {
            SetError(Describe(ex));
            return false;
        }
    }

    /// <inheritdoc />
    public bool TryConsumeNativeFaultSignal()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        return Interlocked.Exchange(ref _nativeFaultSignal, 0) == 1;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LhmSensorSnapshot>> SnapshotAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        var computer = Volatile.Read(ref _computer);
        if (computer is null)
        {
            SetError("设备未打开：没有可采样的硬件树。");
            return Array.Empty<LhmSensorSnapshot>();
        }

        try
        {
            var result = await _gate
                .RunAsync(DeviceOpPriority.Sample, token => CaptureTree(computer.Hardware, token), ct)
                .ConfigureAwait(false);

            PublishCaptureDiagnostics(result);

            if (result.NativeFaultCount > 0)
            {
                // 采样循环（LhmSensorProvider）在下一拍消费这个信号并触发一次 RescanAsync：
                // 这里不能直接调——我们在门回调里，RescanAsync 也要占用门，同线程重入会死锁。
                Volatile.Write(ref _nativeFaultSignal, 1);
            }

            ClearError();
            return result.Snapshots.Concat(_disks.Latest()).ToArray();
        }
        catch (OperationCanceledException)
        {
            // 取消必须穿透（SDS §5.1：不响应令牌的 op 会让软抢占失效）。
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 采样异常收敛为「这一帧没有数据」：SDS §10 要求单次异常只记录并继续。
            var reason = Describe(ex);
            SetError(reason);

            // 失败帧也要覆盖一份留痕：诊断的语义是「<b>最近一帧</b>还坏不坏」，
            // 只在上一次成功帧写过、这次失败却不更新，读到的就是一条过期的「全树正常」。
            // 整帧失败按一条帧级跳过记（硬件名未知：异常可能发生在门/树本身，不在某个节点上）。
            PublishFrameFailure("SnapshotAsync: " + reason);
            return Array.Empty<LhmSensorSnapshot>();
        }
    }

    /// <summary>Try one CPU-only update through the normal sampling gate.</summary>
    public async Task<SensorReading?> ReadCpuPackageOnlyAsync(TimeProvider time, CancellationToken ct)
    {
        var computer = Volatile.Read(ref _computer);
        if (computer is null) return null;
        var at = time.GetUtcNow();
        var result = await _gate.RunAsync(DeviceOpPriority.Sample, token =>
        {
            if (!ReferenceEquals(computer, Volatile.Read(ref _computer))) return null;
            return CaptureTree(computer.Hardware.Where(h => h.HardwareType == HardwareType.Cpu), token);
        }, ct).ConfigureAwait(false);
        if (result is null) return null;
        if (result.NativeFaultCount > 0)
        {
            Volatile.Write(ref _nativeFaultSignal, 1);
            return null;
        }
        return new SensorMap().Map(result.Snapshots, at).FirstOrDefault(r => r.Id == SafetyPolicy.DefaultCriticalSensor);
    }

    public async Task<T> RunOnControlHardwareAsync<T>(
        Func<LhmHardwareTree, T> op,
        DeviceOpPriority priority,
        CancellationToken ct)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(op);
        ct.ThrowIfCancellationRequested();

        var computer = Volatile.Read(ref _computer);
        if (computer is null)
        {
            throw new ControlHardwareUnavailableException("设备未打开：没有可供风扇控制的硬件树。");
        }

        // 刻意一个 catch 都不写：写路径需要把「门忙 / 被抢占 / 硬件异常 / op 自己抛的异常」
        // 分别映射成 ErrorCode（SDS §3.3 规则 5 的写失败滑窗靠这个计数）。
        // 在这里收敛成 LastError + 默认值，等于把「没写成功」伪装成「这一帧没数据」，
        // 上层只能报 Ok——那正是规则 2 明令禁止的「写完就报 Ok」。
        return await _gate
            .RunAsync(
                priority,
                token =>
                {
                    // 门内<b>重新取一次</b>：上面那次读取只为"没打开就别占用门"的快速拒绝。
                    // 重扫（gpu.rescan，Fallback 优先级）会插到已排队的 Write 之前并换掉 Computer，
                    // 于是门前拿到的引用可能是已经关掉的那一棵——对着它写会变成一次莫名其妙
                    // 的写失败。门内读与本次 op 同一临界区，重扫不可能在中间换实例。
                    var current = Volatile.Read(ref _computer)
                        ?? throw new ControlHardwareUnavailableException(
                            "设备在执行前被关闭（重扫/停机）：没有可供风扇控制的硬件树。");

                    return RunOnControl(current, op, token);
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>释放会话（幂等）。不释放注入的设备访问门。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (Volatile.Read(ref _computer) is null)
        {
            return;
        }

        try
        {
            // 关闭同样走无预算通道：Computer.Close() 要卸载内核驱动，也可能超过 500 ms 的 Fallback 预算。
            // 唯一的界仍是显式的 CloseBudget（这里直接用它建令牌，因为 Dispose 没有调用方令牌可链）。
            using var budget = new CancellationTokenSource(CloseBudget);

            _gate
                .RunUnbudgetedAsync(
                    _ =>
                    {
                        CloseCore();
                        return true;
                    },
                    budget.Token)
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception ex)
        {
            // 门已释放 / 卡在别的 op 上 / 超过 CloseBudget：宁可就地关闭，也不把驱动句柄留着不还。
            // 这是唯一绕过门的路径，且只发生在宿主已经决定销毁本对象的时刻。
            SetError(Describe(ex));
            CloseCore();
        }
    }

    // ── 设备门内执行的部分 ─────────────────────────────────────────────────────────────────

    /// <summary>在门线程上打开 Computer（六类开关全开）。</summary>
    /// <param name="token">
    /// 门内链接令牌。<c>Computer.Open()</c> 本身不可取消（非托管驱动加载），所以这里只能
    /// 「开跑前检查一次、开完之后不假装能中途退出」——预算耗尽由调用方按不可用收敛。
    /// </param>
    private bool OpenCore(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        if (Volatile.Read(ref _computer) is not null)
        {
            return true;
        }

        var computer = new Computer(_fanModel switch
        {
            MachineModel.Nex395 => new FanSettings(linked: true),
            _ when _primaryOnly => new FanSettings(linked: false),
            _ => null,
        })
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMemoryEnabled = true,
            IsMotherboardEnabled = true,
            IsControllerEnabled = true,
            IsStorageEnabled = false, // FixedStorageSampler owns short-lived fixed-disk I/O.
            IsNetworkEnabled = true,
        };

        try
        {
            computer.Open();

            // 顶层硬件对象数在发布句柄<b>之前</b>取：读不出来就按"打开失败"处理（在 catch 里归还句柄），
            // 而不是发布一个"能用但说不出树里有几个对象"的会话。
            Volatile.Write(ref _hardwareCount, computer.Hardware.Count);
        }
        catch
        {
            // 半开的 Computer 必须还回去，否则 PawnIO 句柄会随着重试次数一路泄漏。
            try
            {
                computer.Close();
            }
            catch
            {
                // 已经在失败路径上：再抛一个异常只会盖掉真正的失败原因。
            }

            throw;
        }

        Volatile.Write(ref _computer, computer);
        return true;
    }

    /// <summary>在门线程上关闭 Computer（幂等）。</summary>
    private void CloseCore()
    {
        var computer = Interlocked.Exchange(ref _computer, null);

        // 树已经不在了：计数必须跟着归零，否则重扫失败后 <c>HardwareCount</c> 会继续报上一棵树的数量，
        // 排障时会被读成"树还在，只是没有卡"（与真相正好相反）。
        Volatile.Write(ref _hardwareCount, 0);

        if (computer is null)
        {
            return;
        }

        try
        {
            computer.Close();
        }
        catch (Exception ex)
        {
            // 关闭失败不抛（SDS §5.6）：此时能做的只有记录。
            SetError(Describe(ex));
        }
    }

    /// <summary>在门线程上 Update 整棵树并拍平。<c>ct</c> 在每层检查，软抢占才能生效。</summary>
    /// <remarks>
    /// <para>
    /// <b>逐硬件容错是这一帧唯一的目的</b>（M9.1 批 A 的真机根因）：55 个硬件对象里只要有一个
    /// 驱动的 <c>Update()</c> 抛异常，旧实现会让整帧变成空数组——CPU 温度连同全部读数一起消失
    /// 5-9 秒，UI 全卡片 <c>--</c>、<c>fan.takeover</c> 因 <c>missing:temps</c> 超时。
    /// 「一个坏硬件」不该等于「整机看不见」。
    /// </para>
    /// <para>
    /// <b>刻意不做「重试」</b>：坏硬件在同一个采样周期里重试只会再抛一次并拖长门占用，
    /// 而下一秒本来就会再采一次。丢弃本帧该子树交给上层保留层处理，是唯一不会把故障扩散出去的做法。
    /// </para>
    /// </remarks>
    internal static LhmCaptureResult CaptureTree(IEnumerable<IHardware> roots, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        // Computer.Hardware 的运行时类型是 List<IHardware>，这里不会真的复制。
        var list = roots as IReadOnlyList<IHardware> ?? roots.ToList();
        var failed = new HashSet<IHardware>(ReferenceEqualityComparer.Instance);
        var skips = new CaptureSkips();

        foreach (var hardware in list)
        {
            UpdateTree(hardware, token, failed, skips);
        }

        token.ThrowIfCancellationRequested();

        var sink = new List<LhmSensorSnapshot>(128);
        foreach (var hardware in list)
        {
            Flatten(hardware, parent: null, sink, token, failed, skips);
        }

        return LhmCaptureResult.From(sink, skips);
    }

    /// <summary>
    /// 递归 <c>Update()</c>：每个硬件<b>独立</b> try/catch，失败的记入 <paramref name="failed"/> 并跳过整棵子树。
    /// </summary>
    /// <remarks>
    /// 失败节点不再往下递归：它的子硬件与它共享同一段驱动/寄存器通路，父对象都读不了的时候，
    /// 子节点「读到了」与「沿用上一帧缓存」在 LHM 里无法区分——既然 <see cref="Flatten"/> 要跳过整棵子树，
    /// 就没必要再去碰可能已经坏掉的驱动。
    /// </remarks>
    private static void UpdateTree(
        IHardware hardware,
        CancellationToken token,
        HashSet<IHardware> failed,
        CaptureSkips skips)
    {
        token.ThrowIfCancellationRequested();

        try
        {
            hardware.Update();
        }
        catch (OperationCanceledException)
        {
            // 取消必须穿透（SDS §5.1）：吞掉它，门线程就不会在下一次采样前让路，软抢占直接失效。
            throw;
        }
        catch (ObjectDisposedException)
        {
            // 已释放同理：它是对象状态错误，不是「这个硬件读不到」，折叠成跳过会掩盖真正的契约破坏。
            throw;
        }
        catch (AccessViolationException ex)
        {
            // 原生 AV 单独一档（2026-11-11 370 实测：eGPU 热拔瞬间 nvml.dll 的
            // NvmlDeviceGetPowerUsage 对失效设备句柄解引用 → 0xc0000005 → 服务进程死亡，
            // Guardian 重启期间风扇/读数全断）。
            // 它是 Corrupted State Exception：runtimeconfig 打开
            // System.Runtime.LegacyCorruptedStateExceptionsPolicy 后才会被送到这里，
            // 所以这一档必须在 catch (Exception) 之前——后者永远接不住它。
            // 处置除了跳过该子树，还必须发"整树重建"信号（RecordNativeFault）：
            // AV 意味着树上的句柄可能整体过期，旧句柄只有 RescanAsync 的 Close/Open 才作废。
            failed.Add(hardware);
            skips.RecordNativeFault(SafeName(hardware), $"Update(): native-av: {Describe(ex)}");
            return;
        }
        catch (Exception ex)
        {
            failed.Add(hardware);
            skips.RecordHardware(SafeName(hardware), $"Update(): {Describe(ex)}");
            return;
        }

        IHardware[] subHardware;
        try
        {
            subHardware = hardware.SubHardware;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            failed.Add(hardware);
            skips.RecordHardware(SafeName(hardware), $"SubHardware: {Describe(ex)}");
            return;
        }

        // SuperIO 在子硬件里：只 Update 顶层会让板载温度与风扇停在上一帧。
        foreach (var sub in subHardware)
        {
            UpdateTree(sub, token, failed, skips);
        }
    }

    /// <summary>拍平一棵子树。<b>跳过失败硬件，且跳过它的整棵子树</b>。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么必须跳过子树，而不是「沿用旧值先顶上」</b>（审核红线）：LHM 的 <c>ISensor.Value</c>
    /// 只在 <c>Update()</c> 时刷新，失败硬件上的值仍然停在上一帧，看起来完全正常。
    /// 把它当本帧读数交出去，等于用「假的新鲜数据」掩盖真正的采样中断——
    /// 保留层（CriticalTemperatureRetentionProvider）会以为温度仍在更新，UI 也不会显示 <c>--</c>，
    /// 而风扇曲线与接管判定会按一个可能已经过时几十秒的温度继续动作。缺一条远好于给一条假数据。
    /// </para>
    /// <para>
    /// 节点内部再逐层容错：硬件元数据、<see cref="IHardware.Sensors"/>、单个传感器的
    /// <c>Control</c>/<c>Value</c> 各自 try——单个传感器坏掉只丢那一条，兄弟传感器与本帧其余硬件不受影响。
    /// </para>
    /// </remarks>
    private static void Flatten(
        IHardware hardware,
        IHardware? parent,
        List<LhmSensorSnapshot> sink,
        CancellationToken token,
        HashSet<IHardware> failed,
        CaptureSkips skips)
    {
        token.ThrowIfCancellationRequested();

        if (failed.Contains(hardware))
        {
            return;
        }

        string hardwareKind;
        string hardwareName;
        string? parentKind;
        try
        {
            hardwareKind = hardware.HardwareType.ToString();
            hardwareName = hardware.Name;
            parentKind = parent?.HardwareType.ToString();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            skips.RecordHardware(SafeName(hardware), $"Hardware: {Describe(ex)}");
            return;
        }

        string? hardwareInstanceId;
        try
        {
            hardwareInstanceId = hardware.Identifier.ToString();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            skips.RecordHardware(hardwareName, $"Identifier: {Describe(ex)}");
            hardwareInstanceId = null;
        }

        ISensor[] sensors;
        try
        {
            sensors = hardware.Sensors;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            skips.RecordHardware(hardwareName, $"Sensors: {Describe(ex)}");
            return;
        }

        for (var i = 0; i < sensors.Length; i++)
        {
            token.ThrowIfCancellationRequested();

            var sensor = sensors[i];

            // 诊断标签必须在进 try 之前算好，且只用<b>已经读成功</b>的值（父节点名 + 下标）：
            // 接下来要防的就是「传感器自己的访问器会抛」，catch 里再去读 sensor.Name 等于把
            // 同一个失败再触发一次——它会逃出 Flatten，被 SnapshotAsync 兜底吞成整帧空，
            // 正是本轮要消灭的形态（一个坏传感器 = 整机所有读数消失）。
            var sensorLabel = hardwareName + "#" + i.ToString(CultureInfo.InvariantCulture);

            try
            {
                var control = sensor.Control;

                sink.Add(new LhmSensorSnapshot(
                    hardwareKind,
                    hardwareName,
                    parentKind,
                    sensor.SensorType.ToString(),
                    sensor.Name,
                    sensor.Index,
                    sensor.Value is float value ? value : null,
                    control is not null,
                    control is null ? null : sensor.Index,
                    hardwareInstanceId));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ObjectDisposedException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 单条传感器读失败只丢这一条；计数仍记在硬件名下，真机据此定位板卡。
                // 这里<b>只</b>用 sensorLabel（父节点名 + 下标），不碰任何传感器访问器。
                skips.RecordSensor(hardwareName, $"Sensor[{sensorLabel}]: {Describe(ex)}");
            }
        }

        IHardware[] subHardware;
        try
        {
            subHardware = hardware.SubHardware;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            skips.RecordHardware(hardwareName, $"SubHardware: {Describe(ex)}");
            return;
        }

        foreach (var sub in subHardware)
        {
            Flatten(sub, parent: hardware, sink, token, failed, skips);
        }
    }

    /// <summary>取硬件名用于诊断；名字本身都读不出来时给占位符，绝不让诊断路径再抛一次。</summary>
    private static string SafeName(IHardware hardware)
    {
        try
        {
            return hardware.Name;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception)
        {
            return "<unknown>";
        }
    }

    /// <summary>把本帧的跳过情况发布到会话字段（供 <see cref="ILhmCaptureDiagnostics"/> 读取）。</summary>
    private void PublishCaptureDiagnostics(LhmCaptureResult result)
    {
        Volatile.Write(ref _skippedHardwareCount, result.SkippedHardwareCount);
        Volatile.Write(ref _lastSkippedHardware, result.LastSkippedHardware);
        Volatile.Write(ref _lastSkipReason, result.LastSkipReason);
    }

    /// <summary>
    /// 发布一次「整帧失败」：计数按 1 条帧级跳过记，硬件名为 <c>null</c>（异常不一定属于某个节点）。
    /// </summary>
    /// <remarks>
    /// 计 1 而不是 0 是为了让上层同一个判据（<c>SkippedHardwareCount &gt; 0</c>）既能看见
    /// 「某个硬件坏了」，也能看见「这一帧根本没采成」——两者对用户是同一件事：
    /// 这一秒的读数是空的，而原因必须能查到。
    /// </remarks>
    private void PublishFrameFailure(string reason)
    {
        Volatile.Write(ref _skippedHardwareCount, 1);
        Volatile.Write(ref _lastSkippedHardware, null);
        Volatile.Write(ref _lastSkipReason, reason);
    }

    /// <summary>在门线程上定位控制硬件（<b>不</b>做整树 <c>Update()</c>）。</summary>
    /// <remarks>
    /// 写路径刻意不在这里刷新：一次写只有 200 ms 预算，而整树刷新要挨个
    /// <c>Update()</c> 55 个硬件对象；调用方只需要在<b>写完之后</b>刷新承载 Control 的那一个对象
    /// （<see cref="LhmFanControlHardwareSession"/> 的 <c>Refresh</c>）。控制传感器的存在性与
    /// <c>ISensor.Control</c> 在 <c>Computer.Open()</c> 激活时就已确定，不需要先 Update 才能枚举。
    /// </remarks>
    private static LhmHardwareTree? TryLocateControl(Computer computer, CancellationToken token)
    {
        LhmHardwareTree? fallback = null;
        foreach (var hardware in computer.Hardware)
        {
            var hit = FindControlInTree(hardware, token, preferSuperIo: true);
            if (hit is not null)
            {
                return hit;
            }

            // 只有「顶级硬件」这一层做兜底：SuperIO 缺席时才接受其它带 Control 传感器的硬件，
            // 避免同一批通道被两个父节点各算一遍（SDS §4.1 双源规则）。
            fallback ??= FindControlInTree(hardware, token, preferSuperIo: false);
        }

        return fallback;
    }

    /// <summary>在门线程上对控制硬件执行 <paramref name="op"/>；找不到 → <see cref="ControlHardwareUnavailableException"/>。</summary>
    private static T RunOnControl<T>(Computer computer, Func<LhmHardwareTree, T> op, CancellationToken token)
    {
        var tree = TryLocateControl(computer, token)
            ?? throw new ControlHardwareUnavailableException(
                "未找到承载 IControl 的硬件对象：没有 Control 传感器，或该传感器不提供 IControl。");

        return op(tree);
    }

    /// <summary>
    /// 深度优先找一个「自身带 Control 传感器且传感器上挂着 <c>IControl</c>」的硬件对象。
    /// </summary>
    /// <param name="preferSuperIo">
    /// <c>true</c> 时只接受 <see cref="HardwareType.SuperIO"/>；<c>false</c> 时接受任意硬件类型。
    /// 两趟搜索实现「SuperIO 优先、其余实现兜底」，而不是在一趟里给 SuperIO 加分——
    /// 顺序必须是「先决定有没有 SuperIO 源」，否则遇到父子都带 Control 时结果依赖枚举顺序。
    /// </param>
    private static LhmHardwareTree? FindControlInTree(IHardware hardware, CancellationToken token, bool preferSuperIo)
    {
        token.ThrowIfCancellationRequested();

        // LHM 0.9.6 反射实测：Sensor 不实现 IControl；IControl 的实例挂在 ISensor.Control 上。
        // 因此候选判定只能看「这个硬件自己的传感器里有没有带 Control 的 Control 传感器」。
        var isPreferred = !preferSuperIo || hardware.HardwareType == HardwareType.SuperIO;
        if (isPreferred)
        {
            var controls = hardware.Sensors
                .Where(s => s.SensorType == SensorType.Control && s.Control is not null)
                .OrderBy(s => s.Index)
                .Select(s => new LhmControlChannel(
                    s.Control!,
                    s.Index,
                    s.Name,
                    s.Control!.MinSoftwareValue,
                    s.Control!.MaxSoftwareValue,
                    s))
                .ToList();

            if (controls.Count > 0)
            {
                return new LhmHardwareTree(hardware, controls);
            }
        }

        foreach (var sub in hardware.SubHardware)
        {
            var hit = FindControlInTree(sub, token, preferSuperIo);
            if (hit is not null)
            {
                return hit;
            }
        }

        return null;
    }

    private void SetError(string message) => Volatile.Write(ref _lastError, message);

    private void ClearError() => Volatile.Write(ref _lastError, null);

    private static string Describe(Exception exception) =>
        $"{exception.GetType().Name}: {exception.Message}";

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
