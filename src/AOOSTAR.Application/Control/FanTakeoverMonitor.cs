using System.Threading.Channels;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Application.Control;

/// <summary>
/// 固件接管检测器（F-4，SDS #107）：1 Hz 只读探测通道模式，
/// 连续 <see cref="ConsecutiveDefaultThreshold"/> 拍同时满足
/// 「模式报显式 <see cref="FanControlModes.Default"/>」与「读回偏离我们最后下发的值」
/// 才向控制环投递一次 <see cref="FirmwareTakeoverEvent"/>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么只认 <see cref="FanControlModes.Default"/></b>：370（IT8613E）实测——
/// 写 manual 占空比成功后 <see cref="FanControlInfo.ControlMode"/> 报 <b>Unknown</b>（从不报 Software），
/// 且 manual 期间连续 40 s 探测<b>恒</b> Unknown；只有 <c>SetDefaultAsync</c>（交还固件）之后才报 Default。
/// 三态聚合规则（<see cref="FanControlInfo.ControlMode"/> 注释）本身也钉死了这一点：
/// Unknown 的语义是「一个通道都没判定出来」，把「不知道」当成「已交还固件」，
/// 等于让判据恒真。若按旧判据「非 Software」计数，manual 期间每一拍都算接管：
/// 控制环被反复误会成固件接管 → 持续误停，风扇控制形同虚设。
/// 这与 SDS §99「不得把未知聚合进 Default」是同一个理由的同一次复述。
/// </para>
/// <para>
/// <b>为什么模式还不够——必须联合证据</b>：<see cref="FanControlInfo.ControlMode"/> 是<b>全通道聚合</b>
/// （任一通道 Software 报 Software，否则全 Default 报 Default）。多通道机器上「受控通道 Unknown +
/// 未受控通道 Default」会让聚合恒报 Default，而我们在那个通道上其实控制得好好的。
/// 误报的代价不对称：<see cref="FirmwareTakeoverEvent"/> 走 Manual → Auto，<c>RequiresFallback=false</c>，
/// 不写 <c>SetDefaultAsync</c>；而 manual 写入是<b>锁存稳定</b>的（实测 15 %×40 s 仍 311 rpm）——
/// 于是状态宣称「固件已控制」、硬件仍停在最后一个下发值，曲线泵又被状态闸挡住不再重写，
/// 结果是「状态说谎 + 长期低转速」。因此计数条件改成两半：
/// ① 模式显式 Default（排除 Unknown 常态）；② <c>ReadDutyAsync</c> 读回与我们
/// <see cref="ControlWorker.LastAppliedPercent"/> 记录的实发值偏离超过容差
/// （容差与适配器读回判据同源 <see cref="SafetyPolicy.DefaultReadbackTolerancePercent"/>，
/// 免得「适配器认为写成功、检测器认为被覆盖」两套阈值互相矛盾）。读回仍等于实发值 = 我们还在控制，
/// 这一拍的 Default 不可信，计数清零。
/// </para>
/// <para>
/// <b>说不出「我们最后下发了什么」时不判</b>：<see cref="ControlWorker.LastAppliedPercent"/>
/// 或 <see cref="ControlWorker.ManualChannel"/> 为 <c>null</c>（本轮手动还没下发过值 / 通道已作废）
/// 时无法断定读回偏离意味着接管——那可能只是我们从未写过。此时不计数，只留一行
/// <c>fan-takeover:evidence-missing</c>（按状态变化去重，不逐拍刷）。
/// </para>
/// <para>
/// <b>为什么 5 拍连续</b>：1 Hz 拍 → 5 s 容忍。实测 manual 期间模式<b>恒</b> Unknown
/// （不跳变），出现 Default 只可能是固件真的把控制权拿回去了（换会话 / 驱动重载 / 外部工具接管）；
/// 而真实发生接管时的跳变是<b>逐拍</b>的（某一拍起就一直是 Default，直到我们重新写 manual），
/// 所以「连续」比「滑窗累计」更能区分「真接管」与「偶发一拍异常」。
/// 单拍阈值会把一次探测抖动升级成整条控制链停摆，代价远高于多等 4 s。
/// </para>
/// <para>
/// <b>为什么是外部监视器而不是改 <see cref="ControlWorker"/></b>：控制环是冻结核心
/// （状态机、回退、写滑窗全部在其内），F-4 只需要「看见了就投一个既有事件」——
/// <see cref="ControlWorker.PostAsync"/> 本来就是公开投递口，<see cref="ControlWorker.State"/>
/// 也已经是 Manual/非 Manual 的事实源；联合证据需要的实发值与通道则是
/// <see cref="ControlWorker.LastAppliedPercent"/> 与 <see cref="ControlWorker.ManualChannel"/>
/// 两个<b>只读</b>成员（本批唯一的核心扩展，零行为变化）。在外部做检测，冻结核心零改动，
/// 也<b>不新增写入口</b>（本类只调 <see cref="IFanControlProvider.ProbeAsync"/> 与
/// <see cref="IFanControlProvider.ReadDutyAsync"/> 两个读接口，不碰 <c>SetDutyAsync</c>/<c>SetDefaultAsync</c>，
/// 与 FanCurvePump 的唯一写入口护栏一致）。
/// </para>
/// <para>
/// <b>只在 Manual 计数</b>：非 Manual 时「固件接管」已由状态机表达（Auto 就是固件在控制），
/// 再投一次事件只是给同一条事实加第二个投递者。多投还会污染审计链。
/// </para>
/// <para>
/// <b>为什么不逐拍写审计</b>：每拍都落一行会把哈希链灌成心跳（SDS §3.6 同款教训）。
/// 本类只写这些行：<c>fan-takeover:detected:*</c>（投递成功）、
/// <c>fan-takeover:detected-undelivered:*</c>（判定成立但没进队）、
/// <c>fan-takeover:evidence-missing</c>（证据缺失，按状态变化去重）、
/// <c>fan-takeover:probe-error:*</c> / <c>fan-takeover:readback-error:*</c>（读失败）；
/// 「这一拍没命中」不是需要追溯的事实。
/// </para>
/// </remarks>

public sealed class FanTakeoverMonitor : IAsyncDisposable
{
    /// <summary>连续 Default 的触发阈值（5 拍 = 5 s；理由见类型注释）。</summary>
    /// <remarks>阈值只在 <see cref="TickOnceAsync"/> 里比较，审计串里的 <c>count=</c> 也取自它——两者不会漂移。</remarks>
    public const int ConsecutiveDefaultThreshold = 5;

    /// <summary>投递后的冷却拍数：期间不探测、不投递、计数保持清零。</summary>
    /// <remarks>
    /// 投递成功后状态机通常立刻离开 Manual（Manual → Auto），此时状态闸已经会让后续拍停住；
    /// 冷却真正防的是「投递被队列拒绝 / 状态没迁成功」那一类情形——没有冷却的话，
    /// 下一拍起的 5 拍又会满足阈值，形成对同一次接管事实的重复投递。
    /// </remarks>
    public const int CooldownTicks = 5;

    /// <summary>探测节拍（1 Hz，与控制环/曲线泵同频）。</summary>
    public static readonly TimeSpan DefaultPeriod = TimeSpan.FromSeconds(1);

    /// <summary><see cref="StopAsync"/> 等待循环退出的上界（用注入的时钟计时）。</summary>
    public static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private readonly IFanControlProvider _fan;
    private readonly ControlWorker _worker;
    private readonly Func<bool> _capabilitySupported;
    private readonly TimeProvider _time;
    private readonly TimeSpan _period;
    private readonly Action<string>? _audit;

    private readonly Channel<byte> _ticks;

    // 计数与冷却只归节拍线程（与 FanCurvePump 的 evaluator 同款线程模型）：
    // 生产上唯一的调用者是 RunAsync，测试直驱 TickOnceAsync 时也没有第二个线程并发。
    private int _consecutiveDefault;
    private int _cooldown;

    // 「这一轮证据是否缺失」的去重位：缺失是持续状态（例如本轮手动还没下发过值），
    // 逐拍写审计会把哈希链灌成心跳；只在 false → true 的那一拍写一行。
    private bool _evidenceMissing;

    private CancellationTokenSource? _cts;
    private ITimer? _timer;
    private Task? _loop;
    private int _running;
    private bool _disposed;

    /// <summary>创建检测器。</summary>
    /// <param name="fan">
    /// 风扇端口——<b>只用于</b> <see cref="IFanControlProvider.ProbeAsync"/>（读模式）与
    /// <see cref="IFanControlProvider.ReadDutyAsync"/>（读回，联合证据的第二半）。
    /// </param>
    /// <param name="worker">
    /// 控制编排者：状态事实源（<see cref="ControlWorker.State"/>）、事件投递口
    /// （<see cref="ControlWorker.PostAsync"/>），以及联合证据的另外两个只读事实
    /// （<see cref="ControlWorker.LastAppliedPercent"/> / <see cref="ControlWorker.ManualChannel"/>）。
    /// </param>
    /// <param name="capabilitySupported"><c>FR-06.fan.manual</c> 是否 Supported（与 ControlWorker 同源事实）。</param>
    /// <param name="time">时钟；必须与其余组件同源（测试用假时钟）。</param>
    /// <param name="period">探测周期，默认 1 s。</param>
    /// <param name="audit">审计钩子：只写固定串（detected / detected-undelivered / evidence-missing / 读失败）。</param>
    public FanTakeoverMonitor(
        IFanControlProvider fan,
        ControlWorker worker,
        Func<bool> capabilitySupported,
        TimeProvider time,
        TimeSpan? period = null,
        Action<string>? audit = null)
    {
        ArgumentNullException.ThrowIfNull(fan);
        ArgumentNullException.ThrowIfNull(worker);
        ArgumentNullException.ThrowIfNull(capabilitySupported);
        ArgumentNullException.ThrowIfNull(time);

        _period = period ?? DefaultPeriod;
        if (_period <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(period), _period, "接管探测周期必须为正。");
        }

        _fan = fan;
        _worker = worker;
        _capabilitySupported = capabilitySupported;
        _time = time;
        _audit = audit;

        // 与 FanCurvePump 的节拍通道同款：定时器回调只投记号、绝不做 IO；
        // DropOldest 让 TryWrite 恒成功（回调线程绝不阻塞），慢拍恢复后不补采。
        _ticks = Channel.CreateBounded<byte>(new BoundedChannelOptions(2)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
            AllowSynchronousContinuations = false,
        });
    }

    /// <summary>节拍是否在运行（诊断用）。</summary>
    public bool IsRunning => Volatile.Read(ref _running) == 1;

    /// <summary>当前连续 Default 计数（诊断用；冷却期恒为 0）。</summary>
    public int ConsecutiveDefault => Volatile.Read(ref _consecutiveDefault);

    /// <summary>剩余冷却拍数（诊断用）。</summary>
    public int RemainingCooldown => Volatile.Read(ref _cooldown);

    /// <summary>启动 1 Hz 探测。幂等；<see cref="DisposeAsync"/> 之后调用抛 <see cref="ObjectDisposedException"/>。</summary>
    /// <remarks>
    /// <b>已取消的令牌不启动</b>：<see cref="CancellationTokenSource.CreateLinkedTokenSource"/>
    /// 会继承"已取消"状态，循环随即退出，而 <see cref="IsRunning"/> 会永远停在 <see langword="true"/>——
    /// 一个自称在运行、实际什么都没做的检测器比"没启动"更难查（调用方不会再来 Start 一次）。
    /// 这里直接返回并保持未运行，后续用新令牌 Start 仍然有效。
    /// </remarks>
    public Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (ct.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        if (Interlocked.Exchange(ref _running, 1) == 1)
        {
            return Task.CompletedTask;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _cts = cts;

        // 重启即新的一轮观测：上一轮残留的计数/冷却不对应任何硬件事实
        // （停机期间窗口里发生过什么我们不知道），清零比沿用更诚实。
        Volatile.Write(ref _consecutiveDefault, 0);
        Volatile.Write(ref _cooldown, 0);
        while (_ticks.Reader.TryRead(out _))
        {
        }

        _timer = _time.CreateTimer(OnTick, state: null, _period, _period);

        // 令牌必须在这里捕获：闭包里读 _cts.Token 会在「StopAsync 已置空、线程池才跑 lambda」
        // 的窗口里抛 NRE（Start/Stop 幂等语义允许快速启停）。
        _loop = Task.Run(() => RunAsync(cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>停止探测。幂等；未启动时原样返回。</summary>
    public async Task StopAsync()
    {
        var cts = _cts;
        if (cts is null)
        {
            return;
        }

        _cts = null;
        Volatile.Write(ref _running, 0);

        await cts.CancelAsync().ConfigureAwait(false);

        if (_timer is not null)
        {
            await _timer.DisposeAsync().ConfigureAwait(false);
            _timer = null;
        }

        var loop = _loop;
        _loop = null;
        if (loop is not null)
        {
            try
            {
                await loop.WaitAsync(StopTimeout, _time).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 收敛理由：这是本类自己发起的取消，属 StopAsync 的正常出口。
            }
            catch (TimeoutException)
            {
                // 收敛理由：循环卡死属缺陷，但停机路径不能因此挂死（与 FanCurvePump 的 B7④ 同口径）；
                // 留一行审计让「服务停得慢」可查，线程本身由进程退出回收。
                Audit("fan-takeover:stop-timeout");
            }
        }

        cts.Dispose();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 执行一拍（公开给测试与诊断直驱；生产由内部 1 Hz 节拍调用）。
    /// </summary>
    /// <remarks>
    /// 顺序：① capability → ② 状态必须 Manual → ③ 冷却 → ④ 探测模式 → ⑤ 联合证据（实发值 + 通道
    /// + 读回偏离）→ ⑥ 计数 / 投递（投递前复查状态）。
    /// ①② 不通过只清零计数（冷却保留：它对应的是「同一次接管事实」而不是「本轮手动会话」，见
    /// <see cref="CooldownTicks"/>）；③ 期间不探测也不投递。
    /// </remarks>
    public async Task TickOnceAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // ① capability：能力不是 Supported 时我们根本没在控制风扇，「模式不是 Software」无意义。
        if (!_capabilitySupported())
        {
            Volatile.Write(ref _consecutiveDefault, 0);
            _evidenceMissing = false;
            return;
        }

        // ② 只在 Manual 监控接管：非 Manual 时「固件在控制」已由状态机表达，再投是同一事实的第二投递者。
        if (_worker.State != ControlState.Manual)
        {
            Volatile.Write(ref _consecutiveDefault, 0);
            _evidenceMissing = false;
            return;
        }

        // ③ 冷却：不探测（省一次硬件访问）、不投递、计数保持清零。
        if (Volatile.Read(ref _cooldown) > 0)
        {
            Volatile.Write(ref _consecutiveDefault, 0);
            Interlocked.Decrement(ref _cooldown);
            return;
        }

        FanControlInfo probe;
        try
        {
            probe = await _fan.ProbeAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 停机取消必须穿透：把它当成「探测失败」会让循环在取消后继续空转一拍。
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：探测失败是设备侧的运行期事实（驱动被占、会话失效），不是缺陷；
            // 让异常穿透会终止整个检测线程——那恰好是「检测器静默死亡、接管永远发现不了」
            // 这种最糟的失效形态。计数清零（本次没有可用的模式事实），下一拍照常探测。
            Volatile.Write(ref _consecutiveDefault, 0);
            Audit("fan-takeover:probe-error:" + ex.GetType().Name);
            return;
        }

        // ④ 只有显式 Default 计入（见类型注释：Unknown 是 370 manual 期间的常态）。
        // 这里<b>不</b>复位 _evidenceMissing：缺证据是「本轮手动没有下发过值」这种持续状态，
        // 而模式会逐拍跳变（Default/Unknown 交替）——按模式复位去重位会让缺证据的机器
        // 每隔一拍写一行审计，正好是 SDS §3.6 说的那种「把哈希链灌成心跳」。
        if (!string.Equals(probe.ControlMode, FanControlModes.Default, StringComparison.Ordinal))
        {
            Volatile.Write(ref _consecutiveDefault, 0);
            return;
        }

        // ⑤ 联合证据之一：我们最后下发了什么、写在哪个通道。任一为 null 时说不出「读回偏离意味着
        // 我们的值被覆盖了」——那也可能只是本轮还没写过。不计数，只在状态变化时留一行审计。
        var applied = _worker.LastAppliedPercent;
        var channel = _worker.ManualChannel;
        if (applied is not { } appliedPercent || channel is not { } controlIndex)
        {
            Volatile.Write(ref _consecutiveDefault, 0);
            if (!_evidenceMissing)
            {
                _evidenceMissing = true;
                Audit("fan-takeover:evidence-missing");
            }

            return;
        }

        _evidenceMissing = false;

        double? readback;
        try
        {
            readback = await _fan.ReadDutyAsync(controlIndex, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：读回失败是设备侧运行期事实（通道刚消失、驱动被占），与探测失败同口径——
            // 本拍没有可用的证据事实，计数清零，下一拍再试；不得让检测线程因此死掉。
            Volatile.Write(ref _consecutiveDefault, 0);
            Audit("fan-takeover:readback-error:" + ex.GetType().Name);
            return;
        }

        if (readback is not { } readbackPercent)
        {
            // 读不出值更可能是探测器抖动（固件刷新窗口里寄存器读不到），不是接管证据：
            // 不计数，也不必为抖动留一行审计。
            Volatile.Write(ref _consecutiveDefault, 0);
            return;
        }

        // ⑤ 联合证据之二：读回必须偏离实发值。容差与适配器写回判据同源，避免两套阈值互相矛盾。
        if (Math.Abs(readbackPercent - appliedPercent) <= SafetyPolicy.DefaultReadbackTolerancePercent)
        {
            // 我们写的值还在硬件上：这一拍的 Default 不可信（多通道聚合 / 寄存器抖动）。
            Volatile.Write(ref _consecutiveDefault, 0);
            return;
        }

        var count = Interlocked.Increment(ref _consecutiveDefault);
        if (count < ConsecutiveDefaultThreshold)
        {
            return;
        }

        // ⑥ 投递前复查状态：④–⑤ 之间有一次 await（读回），Manual → Locked/Auto 可以插在中间。
        // 状态已经离开手动还投一次接管事件，等于用一个过期的观测驱动一次状态迁移。
        if (_worker.State != ControlState.Manual)
        {
            Volatile.Write(ref _consecutiveDefault, 0);
            return;
        }

        // ⑥ 达阈值：清零计数 + 进入冷却，然后投递既有事件（不新增写入口、不改状态机）。
        Interlocked.Exchange(ref _consecutiveDefault, 0);
        Volatile.Write(ref _cooldown, CooldownTicks);

        var post = await _worker
            .PostAsync(new FirmwareTakeoverEvent(_time.GetUtcNow()), ct)
            .ConfigureAwait(false);

        // 投递结果必须判定：Stopped（控制环已停 / 调用方已取消）意味着这条事实根本没进队，
        // 此时写 detected 审计就是「审计链声称发生过一次没人收到、也不会被处理的接管」。
        var evidence = FormattableString.Invariant(
            $"mode={FanControlModes.Default}:count={ConsecutiveDefaultThreshold}:applied={appliedPercent}:readback={readbackPercent}");

        Audit(post == ControlPostResult.Accepted
            ? "fan-takeover:detected:" + evidence
            : "fan-takeover:detected-undelivered:" + evidence + ":post=" + post);
    }

    /// <summary>1 Hz 节拍的定时器回调：只投记号，绝不做 IO（回调线程是定时器线程）。</summary>
    private void OnTick(object? state) => _ticks.Writer.TryWrite(0);

    private async Task RunAsync(CancellationToken ct)
    {
        while (await _ticks.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            while (_ticks.Reader.TryRead(out _))
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    await TickOnceAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 外部取消（停机）才允许穿透：循环本该结束。
                    throw;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // 收敛理由：单拍异常不得让检测线程停摆——停摆意味着「接管永远发现不了」，
                    // 而这不是一个会自己暴露的失效（硬件照旧被固件控制，只是没人报）。
                    // 探针异常已在 TickOnceAsync 内单独收敛并留审计，这里兜的是其余意外。
                    Audit("fan-takeover:tick-fault:" + ex.GetType().Name);
                }
            }
        }
    }

    /// <summary>调审计钩子；失败被收敛（一条审计失败不该改变检测结论）。</summary>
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
            // 收敛理由：钩子是宿主代码，抛异常属于宿主缺陷；检测节拍不能因此停摆，
            // 也不能把异常抛回定时器线程（那会让整个检测线程死掉）。
        }
    }
}
