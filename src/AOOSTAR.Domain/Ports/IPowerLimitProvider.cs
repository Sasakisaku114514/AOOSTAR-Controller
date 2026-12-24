using AOOSTAR.Domain.Power;

namespace AOOSTAR.Domain.Ports;

/// <summary>要下发的功耗上限（SDS §4.3）。<c>null</c> = 该项不改动。</summary>
public sealed record PowerLimitTarget(double? StapmW, double? PptFastW, double? PptSlowW);

/// <summary>
/// 功耗通道探测结果（SDS §4.3）。
/// </summary>
/// <param name="IsWritable">
/// 是否可写。P0-R3 门禁通过前恒为 <c>false</c>；<c>false</c> 时
/// <paramref name="MinW"/>/<paramref name="MaxW"/> 必须为 <c>null</c>——不可写却报范围，
/// UI 会画出一个用不了的范围条。
/// </param>
/// <param name="MinW">可写窗口下界（W）。</param>
/// <param name="MaxW">可写窗口上界（W）。</param>
/// <param name="ChannelKind">写入通道标识（例如 <c>smu-unverified</c>），用于审计与诊断。</param>
public sealed record PowerLimitInfo(bool IsWritable, double? MinW, double? MaxW, string ChannelKind)
{
    public double? SustainedMaxW { get; init; }
}

/// <summary>一次功耗快照（SDS §4.3）。</summary>
/// <param name="StapmW">STAPM 值；读不到为 <c>null</c>（不得用 0 兜底）。</param>
/// <param name="PptFastW">PPT fast 值。</param>
/// <param name="PptSlowW">PPT slow 值。</param>
/// <param name="At">采样时刻（UTC）。</param>
public sealed record PowerLimitSnapshot(double? StapmW, double? PptFastW, double? PptSlowW, DateTimeOffset At)
{
    public PowerVerification? Verification { get; init; }
}

public sealed record PowerVerification(Guid Id, string Status, string? Component = null,
    double? ExpectedW = null, double? ActualW = null)
{
    public const string Pending = "pending";
    public const string Matched = "matched";
    public const string Mismatch = "mismatch";
    public const string Unavailable = "unavailable";
}

/// <summary>
/// 一次功耗写入的结果（SDS §4.3）。
/// </summary>
/// <param name="Code">结果码。<see cref="ErrorCode.NotSupported"/> = 通道未验证，未发生任何写入。</param>
/// <param name="Readback1s">写入后约 1 s 的读回（<b>上限分量 PPT-fast</b>，与 UI/协议的单值口径一致）。</param>
/// <param name="Readback10s">写入后约 10 s 的读回（上限分量）。</param>
/// <param name="Readback60s">写入后约 60 s 的读回（上限分量，查固件回写）。</param>
/// <param name="SteadyPackagePowerW">稳态整包功耗（负载天花板对比用）。</param>
/// <param name="AppliedAt">发起写入的时刻。</param>
public sealed record PowerApplyResult(
    ErrorCode Code,
    double? Readback1s,
    double? Readback10s,
    double? Readback60s,
    double? SteadyPackagePowerW,
    DateTimeOffset AppliedAt)
{
    public Guid? VerificationId { get; init; }
}

/// <summary>
/// 功耗限制端口（SDS §4.3）。
/// </summary>
/// <remarks>
/// <para>
/// <b>分期约定</b>：G0 前 <see cref="ProbeAsync"/> 返回 <c>IsWritable=false</c>、
/// <see cref="ApplyAsync"/> 返回 <see cref="ErrorCode.NotSupported"/>。
/// P0-R3 通过后才填实现，<b>接口不变</b>；FR-05 判 No-Go 时也无需回改契约——
/// 一个永远不可写的实现就是对 No-Go 的正确表达。
/// </para>
/// <para>
/// <b>耗时量级</b>：<see cref="ApplyAsync"/> 整体可能持续约 61 s（1 s / 10 s / 60 s 三次读回），
/// 但每次占用设备访问门都 ≤200 ms，读回按 <c>Sample</c> 优先级独立调度、不持门等待（SDS §4.3）。
/// 调用方在等待期间必须照常续租。
/// </para>
/// <para>
/// <b>不可并发</b>：同一实现的 <see cref="ApplyAsync"/> 内部以单飞方式串行，且整体经设备访问门。
/// </para>
/// <para>
/// 错误传播与其它适配器端口一致：运行期失败用 <see cref="ErrorCode"/> 表达，不抛异常。
/// </para>
/// </remarks>
public interface IPowerLimitProvider
{
    /// <summary>
    /// 探测可写性。<b>不得</b>缓存：通道可用性会随 BIOS / 驱动 / 安全启动状态变化。
    /// </summary>
    /// <exception cref="OperationCanceledException">取消。</exception>
    Task<PowerLimitInfo> ProbeAsync(CancellationToken ct);

    /// <summary>
    /// 应用功耗上限：写前快照 → 范围校验 → 单消息 500 ms 超时写入 → 三次读回
    /// → 负载天花板对比 → 固件回写检测（SDS §4.3）。
    /// </summary>
    /// <remarks>
    /// 不可写时返回 <see cref="ErrorCode.NotSupported"/>，且三个读回与
    /// <see cref="PowerApplyResult.SteadyPackagePowerW"/> 全为 <c>null</c>——
    /// 「没写」不能返回任何像读回的数字，否则 UI 会显示一个假的生效值。
    /// </remarks>
    /// <exception cref="OperationCanceledException">取消。</exception>
    Task<PowerApplyResult> ApplyAsync(PowerLimitTarget target, CancellationToken ct);

    /// <summary>
    /// 应用功耗上限，并指定写后校验档（见 <see cref="PowerVerifyProfile"/>）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么是重载而不是可选参数</b>：本仓库接口层不用默认参数——默认参数在实现方各自消失，
    /// 调用点看不出"这次到底等不等 60 s"。重载把两种意图做成两个签名。
    /// </para>
    /// <para>
    /// <b>默认实现回落到 <see cref="ApplyAsync(PowerLimitTarget, CancellationToken)"/></b>：
    /// mock / 假件与被测无关的通道不必重复实现本方法；真实通道（SMU）覆写它来区分延迟表。
    /// 回落 = <see cref="PowerVerifyProfile.Full"/> 语义，不会让任何调用点意外变短。
    /// </para>
    /// </remarks>
    /// <param name="target">目标三元组。</param>
    /// <param name="verify">校验档。</param>
    /// <param name="ct">取消。</param>
    /// <exception cref="OperationCanceledException">取消。</exception>
    Task<PowerApplyResult> ApplyAsync(PowerLimitTarget target, PowerVerifyProfile verify, CancellationToken ct)
        => ApplyAsync(target, ct);

    /// <summary>读当前功耗限制快照。读不到的分量为 <c>null</c>，<see cref="PowerLimitSnapshot.At"/> 恒为有效时刻。</summary>
    /// <exception cref="OperationCanceledException">取消。</exception>
    Task<PowerLimitSnapshot> ReadAsync(CancellationToken ct);

    /// <summary>恢复固件默认功耗策略（关机 / 卸载路径）。必须幂等。</summary>
    /// <exception cref="OperationCanceledException">取消。</exception>
    Task<ErrorCode> RestoreAsync(CancellationToken ct);
}
