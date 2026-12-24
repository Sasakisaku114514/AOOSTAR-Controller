using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Adapters.Mock;

/// <summary>
/// 内存占空比的风扇控制 Mock（SDS §5.6）。默认实例复刻 G-FLIP 实测形态。
/// </summary>
/// <remarks>
/// <para>
/// <b>它不是「永远返回 Ok」的假货</b>：<see cref="SetDutyAsync"/> 走真实的
/// 「范围校验 → 量化 → 写 → 读回 → 按 <see cref="SafetyPolicy.ReadbackTolerancePercent"/> 判定」链路。
/// 若直接返回 Ok，M4 的写失败滑窗（3 次 / 5 min）与回退链路就永远测不出来，
/// 而这两条正是安全设计的全部意义。
/// </para>
/// <para>
/// <b>量化的方向要一致</b>：请求 37 % 时下发的是 <c>round(0.37 × 255) = 94/255 = 36.86 %</c>，
/// 读回同一个值，两者相差 0.14 个百分点——落在 2.0 的容差内。若这里按「原始百分比」记状态，
/// 读回就永远差 0.14，久而久之会把用户的随机波动算成写失败。
/// </para>
/// <para>
/// <b>默认形态（实测）</b>：4 个 control 通道，只有 #1 有值（50 %），2 路 tach 是 Fan#2 / Fan#3，
/// 编号与 control 不对称 → 没有任何 control 能映射到 tach → <c>IsWritable = false</c>。
/// 这条形态由 SDS §3.3 规则 4 判「首发可用通道集合为空 → FR-06.fan.manual 直接 Unsupported」。
/// </para>
/// <para>
/// <b>限斜率（SDS §3.4）</b>：本类实现了适配器层的最后一道限斜率——每次 <see cref="SetDutyAsync"/>
/// 最多前进 <see cref="FanLimits.MaxStepPerSecond"/> 个百分点。控制环是 1 Hz 固定节拍（SDS §5.2），
/// 因此「一次调用 = 1 s」，不做时间累积（累积由应用层按真实间隔做，适配器再算一遍只会双重限速）。
/// 被夹住的请求不报错，而是如实回报夹后的 <c>AppliedPercent</c>：这是「这拍只能走到这里」，
/// 不是失败——调用方拿它当新基线，下一拍继续逼近。把限斜率报成错误会让控制环每拍都触发写失败滑窗。
/// </para>
/// <para>
/// <b>不可写则不写</b>：<c>IsWritable == false</c>（没有任何 tach 对应）时 <see cref="SetDutyAsync"/>
/// 一律返回 <see cref="ErrorCode.ControlUnavailable"/>。没有转速反馈就无法验证写入是否生效，
/// 放行等于允许一次无法验证的写——这正是规则 4 要禁的事。但 <see cref="SetDefaultAsync"/> 照常可执行：
/// 交还固件永远是安全方向，且回退路径必须能在不可写形态下跑通（SDS §6.3）。
/// </para>
/// </remarks>
public sealed class MockFanControlProvider : IFanControlProvider
{
    private readonly MockFanOptions _options;
    private readonly Dictionary<int, double?> _duty = [];
    private readonly HashSet<int> _softwareMode = [];

    /// <summary>创建 Mock 风扇控制器。</summary>
    /// <param name="options">
    /// 形态与故障注入开关；<c>null</c> = <see cref="MockFanOptions.MeasuredShape"/>（实测形态）。
    /// 注入开关是可变属性，测试可以在构造后直接改（例如 <c>options.WriteFails = true</c>）。
    /// </param>
    public MockFanControlProvider(MockFanOptions? options = null)
    {
        _options = options ?? MockFanOptions.MeasuredShape();
        Validate(_options);

        foreach (var channel in _options.Channels)
        {
            _duty[channel.ControlIndex] = channel.FirmwareDutyPercent;
        }
    }

    /// <summary>实测形态（4 control / 仅 #1 有值 / 无 tach 对应 / 不可写）。</summary>
    public static MockFanControlProvider CreateMeasuredShape() => new(MockFanOptions.MeasuredShape());

    /// <summary>可写形态（通道与 tach 一一对应 / <c>IsWritable = true</c>）。</summary>
    public static MockFanControlProvider CreateWritable() => new(MockFanOptions.WritableShape());

    /// <summary>可注入的形态与故障开关。</summary>
    public MockFanOptions Options => _options;

    /// <summary>读回容差（百分点），默认取 <see cref="SafetyPolicy.DefaultReadbackTolerancePercent"/>。</summary>
    public double ReadbackTolerancePercent { get; set; } = SafetyPolicy.DefaultReadbackTolerancePercent;

    /// <summary>
    /// 限斜率参数。适配器只取 <see cref="FanLimits.MaxStepPerSecond"/>：占空比上下限由应用层按
    /// <see cref="FanLimits"/> 决定，适配器不再二次夹取——两处夹取会让曲线目标与实测值永久差一个常数，
    /// 而那个常数最后会被误读成「固件在跟我抢控制权」。
    /// </summary>
    /// <remarks>测试若要验证与限斜率无关的行为（量化、故障注入），把它换成一个足够大的单步值即可。</remarks>
    public FanLimits Limits { get; set; } = DefaultLimits;

    /// <summary>默认限斜率：单步 5 个百分点、占空比 1–100 %、限值快照 5 s 陈旧。</summary>
    public static FanLimits DefaultLimits { get; } = new(
        minPercent: 1,
        maxPercent: 100,
        maxStepPerSecond: 5,
        staleTimeout: TimeSpan.FromSeconds(5));

    /// <inheritdoc />
    public Task<FanControlInfo> ProbeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(BuildInfo());
    }

    /// <inheritdoc />
    public Task<DutyWriteResult> SetDutyAsync(int controlIndex, double percent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var channel = Find(controlIndex);
        if (channel is null)
        {
            return Result(ErrorCode.ControlUnavailable, percent, null);
        }

        // ① 范围校验先于一切（含 NaN）：入参错误必须报成入参错误，不能被「不可写」掩盖——
        //    否则调用方会以为是自己写错了通道，而真相是这台机器根本不该写。
        //    NaN 参加任何比较都是 false，放行会一路滑到写硬件（SDS §3.3 规则 4）。
        if (!double.IsFinite(percent) || percent < _options.MinPercent || percent > _options.MaxPercent)
        {
            return Result(ErrorCode.OutOfRange, percent, null);
        }

        // ② 没有任何转速反馈 → 不写。写了也验不了，验不了就等于没写（SDS §3.3 规则 4）。
        if (!BuildInfo().IsWritable || !channel.Writable)
        {
            return Result(ErrorCode.ControlUnavailable, percent, _duty[controlIndex]);
        }

        if (_options.WriteFails)
        {
            return Result(_options.WriteFailureCode, percent, _duty[controlIndex]);
        }

        // ③ 限斜率：本拍最多前进一个步长。被夹住不是失败，如实回报夹后的值（见类型注释）。
        var limited = LimitStep(percent, controlIndex);
        var applied = PercentOf(Quantize(limited, channel), channel);

        if (!_options.WritesIgnored)
        {
            _duty[controlIndex] = applied;
            if (_options.ControlModeOverride is null)
            {
                _softwareMode.Add(controlIndex);
            }
        }

        var readback = Readback(controlIndex, channel);

        // ④ 读回判定只认硬件值：null → 失败；超容差 → ReadbackMismatch（SDS §3.3 规则 2）。
        //    比对对象是 applied（实际下发值）而不是原始请求：请求被限斜率夹过时，
        //    本拍的正确结果就是夹后的值，拿原始请求去比会每拍都报读回不一致。
        ErrorCode code;
        if (readback is null)
        {
            code = ErrorCode.WriteVerifyFailed;
        }
        else if (SafetyPolicy.IsWithinTolerance(applied, readback, ReadbackTolerancePercent))
        {
            code = ErrorCode.Ok;
        }
        else
        {
            code = ErrorCode.ReadbackMismatch;
        }

        return Result(code, applied, readback);
    }

    /// <inheritdoc />
    public Task<double?> ReadDutyAsync(int controlIndex, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_duty.TryGetValue(controlIndex, out var value) ? value : null);
    }

    /// <inheritdoc />
    public Task<ErrorCode> SetDefaultAsync(int? controlIndex, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (_options.WriteFails)
        {
            // 回退也是写。写不进去就如实失败——否则「回退失败 → ManualEntryBlocked」这条
            // 安全路径在 Mock 上永远走不到。
            return Task.FromResult(_options.WriteFailureCode);
        }

        if (controlIndex is { } index)
        {
            var channel = Find(index);
            if (channel is null)
            {
                return Task.FromResult(ErrorCode.ControlUnavailable);
            }

            ApplyDefault(channel);
            return Task.FromResult(ErrorCode.Ok);
        }

        foreach (var channel in _options.Channels)
        {
            ApplyDefault(channel);
        }

        return Task.FromResult(ErrorCode.Ok);
    }

    /// <inheritdoc />
    public Task<ErrorCode> RestoreAllAsync(CancellationToken ct) => SetDefaultAsync(controlIndex: null, ct);

    private static Task<DutyWriteResult> Result(ErrorCode code, double applied, double? readback) =>
        Task.FromResult(new DutyWriteResult(code, applied, readback));

    /// <summary>
    /// 限斜率（SDS §3.4）：以<b>当前实际占空比</b>为基线，本拍最多前进
    /// <see cref="FanLimits.MaxStepPerSecond"/> 个百分点。
    /// </summary>
    /// <remarks>
    /// 基线取读回值而不是上一次的请求值：固件可能已经改了占空比（接管、温控曲线），
    /// 拿请求值当基线会在固件接管后算出一个偏小的步长，控制环就再也爬不上去了。
    /// 没有基线时（通道从未报值）不叠加额外约束——否则首帧永远写不进去，而 SDS §3.3
    /// 规则 3 已经把「先读基线」定为调用方的义务。
    /// </remarks>
    private double LimitStep(double requested, int controlIndex)
    {
        var current = _duty[controlIndex];
        if (current is null)
        {
            return requested;
        }

        var step = Limits.MaxStepPerSecond;
        return Math.Clamp(requested, current.Value - step, current.Value + step);
    }

    private static void Validate(MockFanOptions options)
    {
        if (options.Channels.Count == 0)
        {
            throw new ArgumentException("至少需要一个通道。", nameof(options));
        }

        if (options.Channels.Select(c => c.ControlIndex).Distinct().Count() != options.Channels.Count)
        {
            throw new ArgumentException("ControlIndex 不得重复。", nameof(options));
        }

        foreach (var channel in options.Channels)
        {
            if (channel.RawMax <= channel.RawMin)
            {
                throw new ArgumentException($"通道 {channel.ControlIndex} 的 RawMin 必须小于 RawMax。", nameof(options));
            }
        }

        if (options.MaxPercent <= options.MinPercent)
        {
            throw new ArgumentException("MaxPercent 必须大于 MinPercent。", nameof(options));
        }
    }

    private MockFanChannel? Find(int controlIndex) =>
        _options.Channels.FirstOrDefault(c => c.ControlIndex == controlIndex);

    private FanControlInfo BuildInfo()
    {
        var channels = _options.Channels.Select(c => c.ToFanChannel()).ToArray();

        // IsWritable 只由「有没有转速反馈」决定（SDS §3.3 规则 4），不是可选开关：
        // 没有 tach 就无法读回验证，开放手动等于允许一次无法验证的写入。
        var isWritable = channels.Any(c => c.TachIndex is not null);
        return new FanControlInfo(isWritable, CurrentControlMode(), _options.MinPercent, _options.MaxPercent, channels);
    }

    private string CurrentControlMode()
    {
        if (_options.ControlModeOverride is { } forced)
        {
            return forced;
        }

        return _softwareMode.Count > 0 ? FanControlModes.Software : FanControlModes.Default;
    }

    private double? Readback(int controlIndex, MockFanChannel channel)
    {
        var current = _duty[controlIndex];
        if (current is null)
        {
            // 硬件不报值的通道（实测形态的 #2..#4）：读回就是 null，不做 0 兜底。
            return null;
        }

        if (_options.ReadbackDriftPercent == 0)
        {
            return current;
        }

        return PercentOf(Quantize(current.Value + _options.ReadbackDriftPercent, channel), channel);
    }

    private static int Quantize(double percent, MockFanChannel channel)
    {
        var span = channel.RawMax - channel.RawMin;
        var raw = (int)Math.Round(channel.RawMin + (percent / 100.0 * span), MidpointRounding.AwayFromZero);
        return Math.Clamp(raw, channel.RawMin, channel.RawMax);
    }

    private static double PercentOf(int raw, MockFanChannel channel) =>
        (raw - channel.RawMin) * 100.0 / (channel.RawMax - channel.RawMin);

    private void ApplyDefault(MockFanChannel channel)
    {
        // 回退不受限斜率约束：限斜率约束的是本产品的主动调档；交还固件是安全方向，
        // 走限斜率会让「温度失效 → 30 s 内回退」（SDS §6.3）在低占空比时被拖成分钟级。
        _duty[channel.ControlIndex] = channel.FirmwareDutyPercent;
        _softwareMode.Remove(channel.ControlIndex);
    }
}
