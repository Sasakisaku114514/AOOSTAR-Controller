namespace AOOSTAR.Domain;

/// <summary>
/// 安全策略参数（SDS §3.3）。<b>纯数据 + 纯判定</b>，不含 IO、不读时钟、不抛安全异常。
/// </summary>
/// <param name="CriticalSensors">关键传感器集合；首发只有 <c>cpu.temperature.package</c>。</param>
/// <param name="StaleTimeout">读数陈旧阈值（5 s，与 1 s 采样解耦）。</param>
/// <param name="WriteFailureThreshold">滑窗内写失败次数达到该值即锁定（3）。</param>
/// <param name="WriteFailureWindow">写失败滑窗（5 min）。</param>
/// <param name="ReadbackTolerancePercent">读回容差（百分点），见 <see cref="DefaultReadbackTolerancePercent"/>。</param>
/// <param name="ReentryValidDuration">Auto → Manual 所需的连续有效时长（30 s）。</param>
/// <param name="ManualUnlockValidDuration">Locked → Manual 解锁所需的连续有效时长（30 s）。</param>
public sealed record SafetyPolicy(
    IReadOnlyList<SensorId> CriticalSensors,
    TimeSpan StaleTimeout,
    int WriteFailureThreshold,
    TimeSpan WriteFailureWindow,
    double ReadbackTolerancePercent,
    TimeSpan ReentryValidDuration,
    TimeSpan ManualUnlockValidDuration)
{
    /// <summary>首发唯一关键传感器。</summary>
    public static SensorId DefaultCriticalSensor { get; } = new("cpu.temperature.package");

    /// <summary>占空比量化位数（IT8613E：8 位）。</summary>
    public const int DutyQuantizationBits = 8;

    /// <summary>容差下限（百分点）。低于它会把量化噪声当成写失败。</summary>
    public const double MinReadbackTolerancePercent = 2.0;

    /// <summary>
    /// <c>max(2.0, 100 / 255)</c> ≈ 2.0 个百分点。
    /// 8 位量化下请求 37 % 读回 37.25 % 属正常，按严格相等判会把安全机制变成故障源（SDS §3.3 规则 2）。
    /// </summary>
    public static double DefaultReadbackTolerancePercent { get; } =
        Math.Max(MinReadbackTolerancePercent, 100.0 / ((1 << DutyQuantizationBits) - 1));

    /// <summary>首发写死的策略。</summary>
    public static SafetyPolicy Default { get; } = new(
        CriticalSensors: new[] { DefaultCriticalSensor },
        StaleTimeout: TimeSpan.FromSeconds(5),
        WriteFailureThreshold: 3,
        WriteFailureWindow: TimeSpan.FromMinutes(5),
        ReadbackTolerancePercent: DefaultReadbackTolerancePercent,
        ReentryValidDuration: TimeSpan.FromSeconds(30),
        ManualUnlockValidDuration: TimeSpan.FromSeconds(30));

    /// <summary>该传感器是否在关键集合内。</summary>
    public bool IsCritical(SensorId id) => CriticalSensors.Contains(id);

    /// <summary>
    /// 规则 2：写成功判定。<c>readback == null</c> → 失败；
    /// <c>|readback - target| &lt;= 容差</c> → 成功。
    /// </summary>
    public bool IsWriteSuccessful(double target, double? readback) =>
        IsWithinTolerance(target, readback, ReadbackTolerancePercent);

    /// <summary>容差判定的纯函数形态（容差由调用方给出，便于测试不同量化位宽）。</summary>
    public static bool IsWithinTolerance(double target, double? readback, double tolerancePercent)
    {
        if (readback is null)
        {
            return false;
        }

        // NaN 参与比较恒为 false，因此 NaN 读回会被判失败——这是我们要的保守方向。
        return Math.Abs(readback.Value - target) <= tolerancePercent;
    }

    /// <summary>单个关键传感器的可用性判定：非关键传感器恒为可用。</summary>
    public bool IsCriticalSensorUsable(SensorId id, CapabilityState state) =>
        !IsCritical(id) || state == CapabilityState.Supported;

    /// <summary>
    /// 规则 1：关键传感器中任一能力 != <see cref="CapabilityState.Supported"/> → 不可用。
    /// 缺失（字典里没有）等价于不可用——不能把「没检测到」当成「可用」。
    /// </summary>
    public bool IsCriticalSensorUsable(IReadOnlyDictionary<SensorId, CapabilityState> capabilities)
    {
        foreach (var id in CriticalSensors)
        {
            if (!capabilities.TryGetValue(id, out var state) || state != CapabilityState.Supported)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 规则 1 + 规则 4：是否必须把 <c>FR-06.fan.manual</c> 强制降级为
    /// <see cref="CapabilityState.Unsupported"/>（不等 G0）。
    /// </summary>
    /// <param name="capabilities">关键传感器能力快照。</param>
    /// <param name="fanChannelCount">探测到的风扇通道数。</param>
    /// <param name="tachReadableChannelCount">其中 <c>TachIndex != null</c> 的通道数。</param>
    public bool MustDowngradeManual(
        IReadOnlyDictionary<SensorId, CapabilityState> capabilities,
        int fanChannelCount,
        int tachReadableChannelCount)
    {
        if (!IsCriticalSensorUsable(capabilities))
        {
            return true;
        }

        // 有通道但全部 TachIndex == null（当前实测形态）→ 可用通道集合为空。
        return fanChannelCount > 0 && tachReadableChannelCount == 0;
    }

    /// <summary>
    /// 规则 3：首次启动 / 回退后 / 唤醒后必须先 <c>ReadDutyAsync</c> 建立基线，否则限斜率没有起点。
    /// </summary>
    public static bool MustEstablishBaseline(bool firstStart, bool afterFallback, bool afterResume) =>
        firstStart || afterFallback || afterResume;

    /// <summary>
    /// 写失败是否已越阈值。<b>滑窗计时由调用方负责</b>（与温度 30 s 计时同理，
    /// 领域层不持时钟），调用方只把窗内失败次数传进来。
    /// </summary>
    public bool ExceedsWriteFailureThreshold(int failuresInWindow) =>
        failuresInWindow >= WriteFailureThreshold;
}
