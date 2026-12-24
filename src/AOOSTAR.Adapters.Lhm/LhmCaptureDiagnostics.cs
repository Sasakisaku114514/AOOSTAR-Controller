namespace AOOSTAR.Adapters.Lhm;

/// <summary>
/// 采样期「哪些硬件被打断」的只读留痕（M9.1 批 A4）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不写审计链</b>：本程序集没有引用 audit 接口（<c>Adapters.Lhm</c> 只依赖 Domain/Infrastructure），
/// 为一条诊断信息引入审计依赖会把「适配器可以脱离审计独立编译」这条边界打破。因此留痕退到进程内计数，
/// 由装配层（<c>DeviceStack</c>）或真机诊断脚本按需读取。
/// </para>
/// <para>
/// <b>语义是「最近一帧」，不是累计</b>：跳过计数逐帧覆盖，全树正常的帧自然归零。
/// 累计计数在间歇性故障上只会一路涨，看不出「现在还有没有在坏」——而真机排查要的正是后者。
/// </para>
/// </remarks>
public interface ILhmCaptureDiagnostics
{
    /// <summary>
    /// 最近一帧被<b>整节点</b>跳过的硬件数（传感器级丢弃不计入，见 <see cref="LastSkipReason"/>）。
    /// </summary>
    /// <remarks>
    /// 整帧采集中断（异常逃到 <c>SnapshotAsync</c>）按 <c>1</c> 记，硬件名为 <c>null</c>：
    /// 上层只需要一个判据（<c>&gt; 0</c>）来判断「这一秒是不是空的」，而不必区分
    /// 「某个硬件坏了」与「整帧没采成」——后者同样意味着读数缺失。
    /// </remarks>
    int SkippedHardwareCount { get; }

    /// <summary>最近一次跳过的硬件名（全树正常时为 <c>null</c>）。</summary>
    string? LastSkippedHardware { get; }

    /// <summary>最近一次跳过的原因（异常类型 + 消息，或失败发生的位置）。</summary>
    string? LastSkipReason { get; }
}

/// <summary>一帧采集的结果：<b>部分失败也是成功帧</b>——单硬件故障只影响它自己。</summary>
/// <param name="Snapshots">本帧拍平的传感器读数（已剔除失败子树）。</param>
/// <param name="SkippedHardwareCount">本帧被整节点跳过的硬件数。</param>
/// <param name="LastSkippedHardware">本帧最后一个被跳过的硬件名。</param>
/// <param name="LastSkipReason">本帧最后一次跳过的原因。</param>
internal sealed record LhmCaptureResult(
    IReadOnlyList<LhmSensorSnapshot> Snapshots,
    int SkippedHardwareCount,
    string? LastSkippedHardware,
    string? LastSkipReason,
    int NativeFaultCount)
{
    internal static LhmCaptureResult From(List<LhmSensorSnapshot> snapshots, CaptureSkips skips) =>
        new(
            snapshots,
            skips.SkippedHardwareCount,
            skips.LastSkippedHardware,
            skips.LastSkipReason,
            skips.NativeFaultCount);
}

/// <summary>
/// 一帧内的跳过累加器。<b>只在门线程上写</b>，帧结束后一次性发布到会话字段。
/// </summary>
internal sealed class CaptureSkips
{
    /// <summary>整节点跳过数（硬件不可读 = 该子树本帧作废）。</summary>
    internal int SkippedHardwareCount { get; private set; }

    internal string? LastSkippedHardware { get; private set; }

    internal string? LastSkipReason { get; private set; }

    /// <summary>
    /// 本帧发生的<b>原生损坏状态异常</b>（<see cref="AccessViolationException"/>）次数。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么单独计数</b>：普通托管异常只意味着"这个硬件这一帧读不了"，换掉句柄也未必有用；
    /// 而原生 AV（370 实测：eGPU 热拔瞬间 nvml.dll 的 <c>NvmlDeviceGetPowerUsage</c> 对失效句柄
    /// 解引用 → 0xc0000005）意味着<b>整棵硬件树上的句柄都可能过期</b>——唯一正确的反应是整树重建
    /// （<c>RescanAsync</c>），不是等下一帧。采样循环凭这个计数决定要不要触发重扫。
    /// </para>
    /// </remarks>
    internal int NativeFaultCount { get; private set; }

    /// <summary>记一次原生 AV 跳过（计入 <see cref="SkippedHardwareCount"/>：该子树同样本帧作废）。</summary>
    internal void RecordNativeFault(string? hardwareName, string reason)
    {
        NativeFaultCount++;
        SkippedHardwareCount++;
        LastSkippedHardware = hardwareName;
        LastSkipReason = reason;
    }

    /// <summary>记一次整节点跳过（<c>Update()</c> 失败、硬件元数据/传感器集合/子硬件集合不可读）。</summary>
    internal void RecordHardware(string? hardwareName, string reason)
    {
        SkippedHardwareCount++;
        LastSkippedHardware = hardwareName;
        LastSkipReason = reason;
    }

    /// <summary>
    /// 记一次<b>单条传感器</b>跳过：只丢这一条读数，<b>不动</b> <see cref="SkippedHardwareCount"/>。
    /// </summary>
    /// <remarks>
    /// <b>语义</b>：这个计数只回答「有几个硬件整块没了」，传感器级噪声不该混进去——
    /// 一个 SuperIO 上掉 3 条读数不等于 3 个硬件离线，混计会让「整节点跳过」这个信号失去含义。
    /// 单条丢弃仍写进 <see cref="LastSkippedHardware"/>/<see cref="LastSkipReason"/>：
    /// 真机排查要的是「最近一次丢了什么、为什么」，而不是「丢过几条」。
    /// </remarks>
    internal void RecordSensor(string? hardwareName, string reason)
    {
        LastSkippedHardware = hardwareName;
        LastSkipReason = reason;
    }
}
