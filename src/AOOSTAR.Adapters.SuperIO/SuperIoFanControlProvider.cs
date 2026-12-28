using AOOSTAR.Adapters.Lhm;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Infrastructure.Devices;

namespace AOOSTAR.Adapters.SuperIO;

/// <summary>基于 SuperIO（ITE IT8613E）的 <see cref="IFanControlProvider"/> 实现。</summary>
/// <remarks>
/// <para>
/// <b>职责边界</b>：本类只做「校验范围 → 限斜率兜底 → 写 → 立即读回 → 按容差判定」。
/// 租约、能力判定、曲线与时间累积都在应用层/领域层；这里再算一遍时间只会双重限速
/// （SDS §3.4：控制环 1 Hz 固定节拍，一次调用等价 1 s）。
/// </para>
/// <para>
/// <b>三层分工</b>：<see cref="IFanControlHardware"/> 是<b>不含 LHM 类型</b>的抽象（CI 上无驱动也能测全部逻辑）；
/// <c>LhmFanControlHardwareSession</c> 是唯一触碰 LHM 的桥接；本类只依赖抽象。
/// <b>映射表只在桥接层注入</b>（<c>SuperIoFanChannelMap</c> → <c>LhmFanControlHardwareSession</c>）：
/// 本类只消费 <see cref="IFanControlChannel.TachIndex"/>/<see cref="IFanControlChannel.TachName"/>，
/// 因此不存在「两处必须注入同一张表」的隐形不变量。
/// </para>
/// <para>
/// <b>可写性来自桥接层给出的转速反馈，不来自编号</b>：目标机 control 侧有 4 路、tach 侧只有 #2/#3 两路。
/// 桥接层没有拿到已验证映射（或表未带证据）时所有通道 <c>TachIndex == null</c> →
/// <see cref="FanControlInfo.IsWritable"/> 为 false → 上层把 <c>FR-06.fan.manual</c> 判 <c>Unsupported</c>。
/// 这是 SDS §3.3 规则 4 的正确结论，不是「实现没做完」。
/// </para>
/// <para>
/// <b>量程口径</b>：SuperIO 路径上 LHM 用 <c>new Control(sensor, settings, 0, 100)</c> 构造控制对象，
/// 因此 <c>MinSoftwareValue</c>/<c>MaxSoftwareValue</c> <b>恒为百分比</b>；<c>_hasExtReg</c> 只影响
/// 「百分比 → 寄存器原始值」的映射精度（进而影响读回的最小分辨率），<b>不改变上报量程</b>。
/// 本实现按百分比解释窗口，不做静默换算。
/// </para>
/// </remarks>
public sealed class SuperIoFanControlProvider : IFanControlProvider
{
    /// <summary>探测失败时对外表达「这一帧没有通道」的固定结果（SDS §4.2：探测失败不抛）。</summary>
    private static readonly FanControlInfo Unavailable = new(
        IsWritable: false,
        ControlMode: FanControlModes.Unknown,
        MinPercent: FanLimits.MinAllowedPercent,
        MaxPercent: 100,
        Channels: Array.Empty<FanChannel>());

    private readonly IFanControlHardwareSession _session;
    private readonly FanLimits _limits;
    private readonly double _readbackTolerancePercent;

    /// <summary>一个 8 位量化步长（百分点）＝ 100 / 255 ≈ 0.392。</summary>
    private readonly double _quantum;

    /// <summary>
    /// 限斜率在<b>量化域</b>里的步长：<c>floor(MaxStep / quantum) × quantum</c>。
    /// </summary>
    /// <remarks>
    /// 先向下取整到一个量化步的整数倍，是为了让「夹完斜率」的结果天然是硬件可表示的值：
    /// 若直接夹到 <c>baseline ± MaxStep</c> 再量化，量化可能把结果推出步长上界
    /// （0.196 个百分点的溢出，单拍看不出来，连续爬升时会被读回校验记成「斜率越界」）。
    /// 配置的步长小于一个量化步时这里是 0：那是「硬件分辨率下无法调档」，不是可以悄悄放大步长的理由。
    /// </remarks>
    private readonly double _stepQuantum;

    /// <summary>创建适配器并校验配置期不变量。</summary>
    /// <param name="session">设备门内的硬件会话（唯一触碰 LHM 的路径）。</param>
    /// <param name="limits">只取 <see cref="FanLimits.MaxStepPerSecond"/>：占空比上下限由硬件窗口决定，不二次夹取。</param>
    /// <param name="readbackTolerancePercent">
    /// 读回容差（百分点）。<c>null</c> = <see cref="SafetyPolicy.DefaultReadbackTolerancePercent"/>
    /// （≈ 2.0，覆盖 8 位量化的 0.392 % 步长）。用可空类型而不是直接写属性默认值，是因为
    /// 静态属性不是编译期常量，不能当默认参数；语义与「默认取 SafetyPolicy」完全一致。
    /// </param>
    /// <exception cref="ArgumentException">容差非有限值或 &lt;= 0（配置期错误，快速失败）。</exception>
    public SuperIoFanControlProvider(
        IFanControlHardwareSession session,
        FanLimits limits,
        double? readbackTolerancePercent = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(limits);

        var tolerance = readbackTolerancePercent ?? SafetyPolicy.DefaultReadbackTolerancePercent;
        if (!double.IsFinite(tolerance) || !(tolerance > 0.0))
        {
            throw new ArgumentException(
                $"读回容差必须是有限正数（百分点），实际 {tolerance}。",
                nameof(readbackTolerancePercent));
        }

        _session = session;
        _limits = limits;
        _readbackTolerancePercent = tolerance;
        _quantum = 100.0 / ((1 << SafetyPolicy.DutyQuantizationBits) - 1);
        _stepQuantum = Math.Floor(limits.MaxStepPerSecond / _quantum) * _quantum;
    }

    /// <summary>读回容差（百分点），用于诊断与测试断言。</summary>
    public bool MaintainCooling { get; init; }

    public double ReadbackTolerancePercent => _readbackTolerancePercent;

    /// <inheritdoc />
    /// <remarks>
    /// <b>为什么探测失败只返回空通道而不抛</b>：驱动不可用是<b>部署形态</b>（未装 PawnIO / 被 HVCI 拒绝），
    /// 不是实现错误。抛异常会让宿主把「这台机器没有风扇控制」当成崩溃；返回空通道则由调用方把
    /// <c>FR-06.fan.read</c> 降级、<c>FR-06.fan.manual</c> 判 <c>Unsupported</c>。
    /// 取消与对象释放必须穿透——把它们吞成「没有风扇」会让软抢占与卸载路径失去信号。
    /// <para>
    /// <b>每次调用都重新读硬件</b>：固件可能在任意时刻接管控制权，缓存探测结果会让能力清单停在过期状态。
    /// </para>
    /// </remarks>
    public async Task<FanControlInfo> ProbeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            return await _session
                .ExecuteAsync(BuildInfo, DeviceOpPriority.Sample, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 取消必须穿透：吞掉它会让软抢占（SDS §5.1）与唤醒重建（§6.4）失去信号。
            throw;
        }
        catch (ObjectDisposedException)
        {
            // 对象已释放是调用顺序错误，不能被折叠成「这台机器没有风扇」。
            throw;
        }
        catch (ControlHardwareUnavailableException)
        {
            // 「没有控制硬件」= 这一帧没有通道；能力层据此降级，属于正常部署形态。
            return Unavailable;
        }
        catch (DeviceAccessException)
        {
            // 门忙 / 被回退抢占（Preempted 是其子类）：探测是可丢的 Sample，这一帧没有数据即可。
            return Unavailable;
        }
        catch (Exception)
        {
            // 驱动在枚举途中抛异常（句柄失效等）：与「驱动不可用」同义，按空通道收敛而不是让宿主崩。
            return Unavailable;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <b>校验顺序是契约的一部分</b>（SDS §4.2 / §3.3 规则 4）：
    /// ①通道存在 → ②参数合法（NaN/±Infinity/窗口）→ ③是否可写 → ④限斜率 → ⑤写 → 读回。
    /// 范围校验先于可写性，是为了让调用方的 bug 暴露成 <c>OutOfRange</c>，而不是伪装成「硬件不允许写」。
    /// <para>
    /// <b>不可写必须明确拒绝</b>：该通道没有转速反馈时返回 <c>ControlUnavailable</c>，绝不静默成功——
    /// 没有转速反馈的写入无法验证，放行等于把「没验证」伪装成「已验证」。
    /// </para>
    /// <para>
    /// <b>读回只认硬件值</b>：比对对象是经限斜率与 8 位量化后的实际下发值，不是原始请求，
    /// 也不是 LHM 的 <c>IControl.SoftwareValue</c>（那是 LHM 自己的缓存，拿它校验就是「写完就报 Ok」）。
    /// </para>
    /// </remarks>
    public async Task<DutyWriteResult> SetDutyAsync(int controlIndex, double percent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            return await _session
                .ExecuteAsync(hardware => WriteDuty(hardware, controlIndex, percent), DeviceOpPriority.Write, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (ControlHardwareUnavailableException)
        {
            // 找不到控制硬件 = 这路不存在（不是「忙一下再来」），与通道不存在同一个码。
            return Failed(ErrorCode.ControlUnavailable);
        }
        catch (DeviceAccessException ex)
        {
            // 门超时 = 设备忙（稍后重试有意义）；被回退抢占 = 控制通道此刻不属于你（重试没有意义）。
            // 两者对上层是**相反**的动作，因此这里保留异常自带的码，不能一律折叠成 DeviceBusy。
            var code = ex.Code == ErrorCode.ControlUnavailable
                ? ErrorCode.ControlUnavailable
                : ErrorCode.DeviceBusy;
            return Failed(code);
        }
        catch (Exception)
        {
            // 写在硬件上抛异常时不能报成功：保守收敛为 WriteVerifyFailed，让写失败滑窗能计数。
            // 写路径上任何未预期异常都意味着「无法证明写生效」，把它当成功才是危险方向。
            return Failed(ErrorCode.WriteVerifyFailed);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <b>失败语义是「这一帧没有」而不是「坏掉了」</b>：读路径的每次失败都返回 <c>null</c>
    /// （SDS §4.2：不得用 0 兜底——0 是合法的全速关断值，会把「读不到」伪装成「风扇停了」）。
    /// 读回 <c>null</c> 在 IT8613E 上是正常路径：PWM 寄存器 bit7=1 时值不可读，写入后 bit7 清零才可读。
    /// </remarks>
    public async Task<double?> ReadDutyAsync(int controlIndex, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            return await _session
                .ExecuteAsync(hardware => ReadChannel(hardware, controlIndex), DeviceOpPriority.Sample, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (ControlHardwareUnavailableException)
        {
            return null;
        }
        catch (DeviceAccessException)
        {
            return null;
        }
        catch (Exception)
        {
            // 读路径上任何异常都只意味着「这一帧没有值」，重试由 1 Hz 采样节拍自然完成（SDS §10）。
            return null;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <b>必须幂等</b>：回退会被重复执行（<c>Locked → Auto</c> 且锁存位为真时会补写一次），
    /// 重复调用返回 <c>Ok</c>，不因「本来就在 Default」报错——否则正常关机/解锁流程会凭空多一条告警。
    /// 幂等是「又写了一遍、结果相同」，不是「提前 return」：跳过写入会让「被抢占的写留下的残留值」
    /// 永远盖不掉（SDS §5.1 义务 1）。
    /// <para>
    /// <b>不限斜率</b>：限斜率约束的是本产品的主动调档；交还固件是安全方向，走限斜率会让
    /// 「温度失效 → 30 s 内回退」在低占空比时被拖成分钟级。
    /// </para>
    /// <para>
    /// <b>单通道失败不中断其余通道</b>：能多交还一路是一路，最终返回第一个非 Ok 码。
    /// </para>
    /// </remarks>
    public async Task<ErrorCode> SetDefaultAsync(int? controlIndex, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            return await _session
                .ExecuteAsync(hardware => RestoreChannels(hardware, controlIndex), DeviceOpPriority.Fallback, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (ControlHardwareUnavailableException)
        {
            return ErrorCode.ControlUnavailable;
        }
        catch (DeviceAccessException ex)
        {
            // 回退本身也走设备门；门拿不到设备时如实上报，让「回退失败 → ManualEntryBlocked」路径可走。
            // 同样保留异常自带的码：被回退抢占（ControlUnavailable）与门超时（DeviceBusy）不是同一件事。
            return ex.Code == ErrorCode.ControlUnavailable
                ? ErrorCode.ControlUnavailable
                : ErrorCode.DeviceBusy;
        }
        catch (Exception)
        {
            // 回退写失败同样是失败（SDS §6.3）：不得假装 Ok，否则残留值会被留在硬件上。
            return ErrorCode.WriteVerifyFailed;
        }
    }

    /// <inheritdoc />
    /// <remarks>等价于 <see cref="SetDefaultAsync"/>(<c>null</c>)；幂等是卸载/关机路径的硬要求。</remarks>
    public Task<ErrorCode> RestoreAllAsync(CancellationToken ct) => SetDefaultAsync(controlIndex: null, ct);

    // ── 门内执行的部分 ─────────────────────────────────────────────────────────────────

    /// <summary>门内探测：刷新 → 拼通道 → 汇总模式与可写性。</summary>
    private static FanControlInfo BuildInfo(IFanControlHardware hardware)
    {
        hardware.Refresh();

        var channels = new List<FanChannel>(hardware.Channels.Count);
        var anySoftware = false;
        var anyDefault = false;

        foreach (var channel in hardware.Channels.OrderBy(c => c.ControlIndex))
        {
            channels.Add(new FanChannel(
                channel.ControlIndex,
                channel.ControlName,
                channel.TachIndex,
                channel.TachIndex is null ? string.Empty : channel.TachName,
                RawLower(channel),
                RawUpper(channel)));

            anySoftware |= channel.Mode == FanChannelMode.Software;
            anyDefault |= channel.Mode == FanChannelMode.Default;
        }

        if (channels.Count == 0)
        {
            // 没有任何 Control 传感器：无法判定模式，如实报 Unknown（不得猜成 Default）。
            return new FanControlInfo(
                false,
                FanControlModes.Unknown,
                FanLimits.MinAllowedPercent,
                100,
                channels);
        }

        var (min, max) = Window(hardware.Channels);

        // 可写性只由「是否存在转速反馈」决定（SDS §3.3 规则 4），与 ControlMode 无关。
        var isWritable = channels.Any(c => c.TachIndex is not null);

        // 三态汇总，缺一不可：把「判不了」汇总成 Default 等于把「不知道」判成「已安全交还固件」——
        // §6.3 的回退读回校验正是用 ControlMode != Software 判成功，这个误判会让它永远通过。
        var mode = anySoftware
            ? FanControlModes.Software
            : anyDefault
                ? FanControlModes.Default
                : FanControlModes.Unknown;

        return new FanControlInfo(isWritable, mode, min, max, channels);
    }

    /// <summary>门内写：严格按「存在 → 合法 → 可写 → 限斜率 → 写 → 刷新 → 读回」。</summary>
    private DutyWriteResult WriteDuty(IFanControlHardware hardware, int controlIndex, double percent)
    {
        var (windowMin, windowMax) = Window(hardware.Channels);

        // ① 通道是否存在。不存在 → ControlUnavailable（端口文档第一条）。
        var channel = FindChannel(hardware, controlIndex);
        if (channel is null)
        {
            return Failed(ErrorCode.ControlUnavailable, windowMin);
        }

        // ② 参数是否合法。NaN/±Infinity 必须在范围校验里显式拦下：它们参与比较恒为 false，
        //    放任会经 Math.Clamp 原样直达硬件（SDS §3.3 规则 4）。
        //
        //    这里同时检查「全局窗口」与「该通道窗口」：两者取交集，谁更窄以谁为准。
        //    取舍理由：全局窗口是上层（UI / 曲线）看到的可下发范围，通道窗口是硬件自己认的范围；
        //    交集是唯一同时满足双方的值域，任一单独使用都会造出「上层允许、硬件拒绝」或反之。
        var lower = Math.Max(windowMin, channel.MinSoftwareValue);
        var upper = Math.Min(windowMax, channel.MaxSoftwareValue);

        if (!FanLimits.IsValidInput(percent) || percent < lower || percent > upper)
        {
            return Failed(ErrorCode.OutOfRange, lower);
        }

        // ③ 是否可写。没有转速反馈 → 明确拒绝，绝不静默成功。
        if (channel.TachIndex is null)
        {
            if (!MaintainCooling && channel.RollbackOnFailure && channel.Mode == FanChannelMode.Software)
            {
                channel.SetDefault();
                return Failed(ErrorCode.WriteVerifyFailed, lower);
            }
            return Failed(ErrorCode.ControlUnavailable, lower);
        }

        if (MaintainCooling || !channel.RollbackOnFailure)
            return ApplyAndVerify(hardware, channel, percent, lower, upper);

        // The pair is a single write transaction. Roll back inside the same
        // device gate on any partial write, refresh failure or bad readback.
        var verified = false;
        try
        {
            var result = ApplyAndVerify(hardware, channel, percent, lower, upper);
            verified = result.Code == ErrorCode.Ok;
            return result;
        }
        finally
        {
            if (!verified) channel.SetDefault();
        }
    }

    private DutyWriteResult ApplyAndVerify(
        IFanControlHardware hardware, IFanControlChannel channel, double percent, double lower, double upper)
    {

        // ④ 限斜率兜底（SDS §3.4）。基线必须是刚刷新的硬件读数；被夹住不是失败：
        //    如实回报夹后的值，调用方拿它当下一拍基线。
        hardware.Refresh();
        var applied = MaintainCooling && percent == 100 && upper >= 100
            ? 100 : ApplySlope(percent, channel, lower, upper);

        // ⑤ 写 → 立即刷新 → 读回。写和读回在同一次门占用内完成，中间不会插进回退（SDS §5.1）。
        //    applied 已经在量化域里算好，因此这里下发的就是「已量化」的值。
        channel.SetSoftware((float)applied);
        hardware.Refresh();

        var readback = ReadPercent(channel);

        ErrorCode code;
        if (readback is null)
        {
            // 写后仍读不到 = 无法证明写生效（SDS §3.3 规则 2）。不得「写完就报 Ok」。
            code = ErrorCode.WriteVerifyFailed;
        }
        else if (SafetyPolicy.IsWithinTolerance(applied, readback, _readbackTolerancePercent))
        {
            code = ErrorCode.Ok;
        }
        else
        {
            code = ErrorCode.ReadbackMismatch;
        }

        return new DutyWriteResult(code, applied, readback);
    }

    /// <summary>门内读：通道不存在或硬件此刻不报值 → <c>null</c>（不用 0 兜底）。</summary>
    private static double? ReadChannel(IFanControlHardware hardware, int controlIndex)
    {
        var channel = FindChannel(hardware, controlIndex);
        if (channel is null)
        {
            return null;
        }

        hardware.Refresh();
        return ReadPercent(channel);
    }

    /// <summary>门内回退：逐个通道交还固件，单通道失败不中断其余通道。</summary>
    private static ErrorCode RestoreChannels(IFanControlHardware hardware, int? controlIndex)
    {
        var targets = controlIndex is { } index
            ? hardware.Channels.Where(c => c.ControlIndex == index).ToArray()
            : hardware.Channels.ToArray();

        if (targets.Length == 0)
        {
            return ErrorCode.ControlUnavailable;
        }

        var firstFailure = ErrorCode.Ok;
        foreach (var channel in targets)
        {
            try
            {
                channel.SetDefault();
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ObjectDisposedException)
            {
                // 单个通道写失败不中断其余通道：回退是安全方向，能多交还一路是一路（SDS §6.3）。
                // 取消/释放例外——会话已经不成立，继续写其余通道没有意义，必须穿透。
                if (firstFailure == ErrorCode.Ok)
                {
                    firstFailure = ErrorCode.WriteVerifyFailed;
                }
            }
        }

        return firstFailure;
    }

    // ── 纯函数部分 ─────────────────────────────────────────────────────────────────────

    private static IFanControlChannel? FindChannel(IFanControlHardware hardware, int controlIndex)
    {
        foreach (var channel in hardware.Channels)
        {
            if (channel.ControlIndex == controlIndex)
            {
                return channel;
            }
        }

        return null;
    }

    /// <summary>
    /// 全局占空比窗口：<b>所有通道窗口的交集</b>，再与
    /// <c>[<see cref="FanLimits.MinAllowedPercent"/>, 100]</c> 取交集。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 下限不得低于 <see cref="FanLimits.MinAllowedPercent"/>（1 %）：0 % 是<b>停转</b>，
    /// 即散热系统失效态，不是「一个合法的占空比」。这是绝对安全下界，不是可配置策略，
    /// 因此即便硬件自己说「我能接受 0」，也不把它当成可下发范围对外上报。
    /// </para>
    /// <para>
    /// <b>预期设计（370 实测，2026-11-01）</b>：本机型（G-FLIP / IT8613E）设计不含停转功能。
    /// **实测（`tools/AOOSTAR.FanGate hold --no-rewrite`）**：1–15 % 占空比同进程单次写、
    /// 不重写 25–40 s 仍稳定在 ≈311–314 rpm（写入锁存有效）；跨进程重建 LHM 会话会触发
    /// 固件接管（回到 ≈1500 rpm，即早期"1 % 读数"的来源）。故 ≈314 rpm 是转速地板而非夺回结果。
    /// 因此「低 duty 转速不降/不归零」<b>不是故障</b>，不得据此判 stall 或降级；
    /// 本层对该行为不做任何告警。
    /// </para>
    /// <para>
    /// 取交集而不是取第一个通道：多通道窗口不一致时，报一个「某些通道会拒绝」的窗口
    /// 会让上层把合法写入当成随机失败。
    /// </para>
    /// </remarks>
    private static (double Min, double Max) Window(IReadOnlyList<IFanControlChannel> channels)
    {
        var min = FanLimits.MinAllowedPercent;
        var max = 100.0;

        foreach (var channel in channels)
        {
            min = Math.Max(min, channel.MinSoftwareValue);
            max = Math.Min(max, channel.MaxSoftwareValue);
        }

        return (min, max);
    }

    /// <summary>上报用的通道下界：通道自身窗口向上取整（宁窄不宽）。</summary>
    /// <remarks>
    /// <para>
    /// <c>(int)</c> 截断会把 <c>[0.5, 99.5]</c> 报成 <c>[0, 99]</c>：99.5 被上层判越界，
    /// 而 0 / 0.4 反而被判合法——两个方向都错，且只在非整数窗口的机型上出现。
    /// </para>
    /// <para>
    /// <b>这里不夹到 [1, 100]</b>：<see cref="FanChannel.RawMin"/> 的语义是「硬件自己的窗口」
    /// （LHM <c>MinSoftwareValue</c>/<c>MaxSoftwareValue</c>，见 SDS §4.2）。「0 % 不是合法占空比」
    /// 这条绝对下界由 <see cref="FanControlInfo.MinPercent"/> 与写入校验执行——两个口径各司其职：
    /// Raw* 描述硬件，MinPercent/MaxPercent 描述「本产品允许多少」。
    /// </para>
    /// </remarks>
    private static int RawLower(IFanControlChannel channel) =>
        (int)Math.Ceiling(channel.MinSoftwareValue);

    /// <summary>上报用的通道上界：通道自身窗口向下取整（宁窄不宽，理由同 <see cref="RawLower"/>）。</summary>
    private static int RawUpper(IFanControlChannel channel) =>
        (int)Math.Floor(channel.MaxSoftwareValue);

    /// <summary>
    /// 限斜率——<b>全程在量化域里算</b>：以当前硬件读回值为基线，
    /// 本拍最多前进 <see cref="FanLimits.MaxStepPerSecond"/> 个百分点。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>处理顺序</b>：请求值 → 量化 → 夹到窗口 → 用 <c>baselineQ ± stepQ</c> 夹取。
    /// 三步的边界都是量化步的整数倍，因此「量化后的结果」同时满足「不越步长」与「不越窗口」
    /// 两条不变量；反过来（先夹再量化）会再引入一次舍入，可能把结果推出步长上界 0.196 pp。
    /// </para>
    /// <para>
    /// <b>基线取硬件读回值而不是上一次的请求值</b>：固件可能已经改了占空比，拿请求值当基线会在
    /// 固件接管后算出一个偏小的步长，控制环就再也爬不上去了。
    /// </para>
    /// <para>
    /// <b>没有基线时按请求值下发，不猜任何替代值</b>（既不是窗口上限，也不是中间值）。
    /// 三条理由，缺一不可：
    /// </para>
    /// <list type="number">
    /// <item><b>请求值本身就是「热需求」的表达</b>：调用方要走到这里，已通过 SDS §6.2 的前置校验
    /// （用户显式进入手动、关键温度有效），此时「45 %」是这台机器在当下应当得到的占空比。
    /// 把它改写成窗口上限，等于凭空造出一个用户没要求的全速。</item>
    /// <item><b>读不到值 ⇔ PWM 寄存器 bit7=1（固件自动模式）</b>，此刻确实无法限斜率——
    /// 基线不存在，就没有「上一拍的值」可夹。此时编一个基线（无论上下限还是中间值）比不编更糟：
    /// 它会把「无法限斜率」伪装成「已经限过斜率」，而真实下发值与调用方的预期完全脱钩。</item>
    /// <item><b>这一拍是「基线建立拍」</b>：写下去之后寄存器 bit7 清零、值立刻可读，
    /// 从下一拍起基线存在，升降两个方向都按限斜率约束。</item>
    /// </list>
    /// <para>
    /// <b>为什么推翻了「首写取上限」</b>（2026-10-29 真机证据）：目标机上可写的那两路
    /// （<c>Control#1</c>/<c>Control#2</c>）在接管前恰好读不到值（bit7=1 自动模式）。于是
    /// 「用户手动设 45 %」会被下成 <b>100 %</b> 再按 5 %/s 爬回来——风扇先嚎一声再降，
    /// 与 SDS §6.2「首值按限斜率爬升（不阶跃）」正好相反，且是用户没要求的全速。
    /// </para>
    /// </remarks>
    private double ApplySlope(double requested, IFanControlChannel channel, double lower, double upper)
    {
        var requestQ = Math.Round(requested / _quantum, MidpointRounding.AwayFromZero) * _quantum;

        // 窗口在量化域里的可用边界：向上取整下界、向下取整上界，保证结果一定落在窗口内。
        var lowQ = Math.Ceiling(lower / _quantum) * _quantum;
        var highQ = Math.Floor(upper / _quantum) * _quantum;

        if (highQ < lowQ)
        {
            // 窗口窄于一个 8 位量化步（硬件上报的是 0.5 % 量级的分辨率）：没有任何可表示的值落在窗口内。
            // 此时抬到合法下界——宁高勿低（散热优先），并且与「越界一律拒绝」并不冲突（请求已经过校验）。
            highQ = lowQ;
        }

        var target = Clamp(requestQ, lowQ, highQ);

        if (ReadPercent(channel) is not { } baseline)
        {
            // 无基线：按请求值下发，不猜上限（理由见 remarks：请求值即热需求、
            // 读不到值就无法限斜率、这一拍是基线建立拍）。
            return target;
        }

        var baselineQ = Math.Round(baseline / _quantum, MidpointRounding.AwayFromZero) * _quantum;
        var lowestQ = Math.Max(lowQ, baselineQ - _stepQuantum);
        var highestQ = Math.Min(highQ, baselineQ + _stepQuantum);

        // 基线落在合法窗口之外（例如固件给的是 0 %）且一步跨不进窗口时，下界会高于上界：
        // 只能先落到合法下界。这是「窗口外 → 窗口内」的一次性跳变，不是常规调档。
        return lowestQ > highestQ ? lowestQ : Clamp(target, lowestQ, highestQ);
    }

    /// <summary>
    /// 不抛异常的夹取（<see cref="Math.Clamp(double, double, double)"/> 在 <c>min &gt; max</c> 时会抛，
    /// 且对 NaN 原样返回 NaN——两个行为在安全路径上都不能接受）。
    /// </summary>
    private static double Clamp(double value, double lower, double upper)
    {
        if (value < lower)
        {
            return lower;
        }

        return value > upper ? upper : value;
    }

    /// <summary>取硬件当前占空比；NaN 等同于不可读（SDS §3.3 规则 4），不得让它进入运算。</summary>
    private static double? ReadPercent(IFanControlChannel channel) =>
        channel.CurrentPercent is { } value && float.IsFinite(value) ? value : null;

    /// <summary>
    /// 失败结果的构造：<see cref="DutyWriteResult.AppliedPercent"/> 必须是<b>有限值</b>。
    /// </summary>
    /// <remarks>
    /// 把请求值原样塞进失败结果会让一次 <c>NaN</c> 请求顺着 <see cref="DutyWriteResult"/> 流到上层，
    /// 而 <c>System.Text.Json</c> 默认<b>拒写</b> NaN/±Infinity——一条非法请求会在某个无关的
    /// JSON 序列化点炸掉，故障现象与根因完全脱钩。这里统一用窗口下界当占位：
    /// 它一定有限、一定在合法区间内，且因为 <c>Code != Ok</c>，不会被误读成一次真实下发。
    /// </remarks>
    private static DutyWriteResult Failed(ErrorCode code, double appliedPlaceholder = FanLimits.MinAllowedPercent) =>
        new(code, appliedPlaceholder, ReadbackPercent: null);
}
