using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Domain.Power;

namespace AOOSTAR.Application.Power;

/// <summary>
/// IPC 侧的功耗写入口（SDS v1.1 §18.9 / #105）：<see cref="RequestDispatcher"/> 只允许经它写功耗。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么抽接口而不是让分派器直接依赖 <see cref="PowerLimitService"/></b>：
/// 组合根在"机型白名单解析失败"时必须能装一个<b>显式不可用</b>的实现，而不是传 <c>null</c>。
/// <c>null</c> 会让"忘接线"与"本机不支持"在分派器里无法区分；一个恒拒绝的实现把两者都表达成
/// <see cref="ErrorCode.NotSupported"/>，并留下明确的审计原因。
/// </para>
/// <para>
/// <b>为什么必须是这个接口而不是 <see cref="IPowerLimitProvider"/></b>：provider 是裸通道
/// （写前快照 + 事务），不含 capability、AC/DC、vendor-lock、区间四道门。分派器持有 provider
/// 就等于 P0-R3 上线后开了一条绕过全部门禁的写硬件通道。
/// </para>
/// </remarks>
public interface IPowerApplyGate
{
    /// <summary>下发一组目标（<c>null</c> = 该项不改动）。门禁拒绝时不得发生任何写入。</summary>
    Task<ApplyOutcome> ApplyAsync(PowerLimitTarget target, CancellationToken ct);

    /// <summary>
    /// 下发一组目标并表达"用户已确认"（SDS v1.2 §8.8）：<c>power.apply</c> 与 <c>power.preset</c>
    /// 都必须能表达确认，否则双闸下沉后手动升档永久不可用。
    /// </summary>
    Task<ApplyOutcome> ApplyAsync(PowerLimitTarget target, bool userConfirmed, CancellationToken ct);

    /// <summary>
    /// 下发一组目标，并声明"这次动作要不要落偏好"（设计 §3.5）。
    /// </summary>
    /// <remarks>
    /// <b>为什么用重载而不是可选参数</b>：接口上的默认参数会在实现方各自消失，调用点看不出
    /// "这里到底写不写盘"；重载把两种意图做成两个签名，漏写一个就编译不过。
    /// 旧签名一律等价于 <paramref name="persistPreference"/> = <c>true</c>（用户动作）。
    /// </remarks>
    /// <param name="target">目标三元组（<c>null</c> = 该项不改动）。</param>
    /// <param name="userConfirmed">用户是否已确认上浮（仅本次有效，不记忆）。</param>
    /// <param name="persistPreference"><c>false</c> = 本次调用不写偏好文件（开机恢复用）。</param>
    /// <param name="ct">取消。</param>
    Task<ApplyOutcome> ApplyAsync(PowerLimitTarget target, bool userConfirmed, bool persistPreference, CancellationToken ct);

    /// <summary>
    /// 按档位名下发 / 改偏好（SDS v1.2 §8.9 <c>power.preset</c> 的服务端语义）。
    /// </summary>
    /// <remarks>
    /// <paramref name="presetName"/> 省略 = 只写 <paramref name="autoApplyOnBoot"/> 偏好、不碰硬件
    /// （P1-4：安全偏好 fail-open，不能因为硬件写不进去就连"关自动恢复"都存不下）。
    /// 档位名 → 三元组的映射在实现内完成（服务端单一真相），未知名字以
    /// <see cref="PowerLimitService.ReasonUnknownPreset"/> 拒绝。
    /// </remarks>
    Task<ApplyOutcome> ApplyAsync(string? presetName, bool userConfirmed, bool? autoApplyOnBoot, CancellationToken ct);

    /// <summary>
    /// 按档位名下发，并声明"这次动作要不要落偏好"（设计 §3.5；开机恢复传 <c>false</c>）。
    /// </summary>
    /// <param name="presetName">档位名；<c>null</c> = 只改开关。</param>
    /// <param name="userConfirmed">用户是否已确认上浮（仅本次有效，不记忆）。</param>
    /// <param name="autoApplyOnBoot">开机自动恢复开关；<c>null</c> = 不改。</param>
    /// <param name="persistPreference"><c>false</c> = 本次调用不写偏好文件。</param>
    /// <param name="ct">取消。</param>
    Task<ApplyOutcome> ApplyAsync(string? presetName, bool userConfirmed, bool? autoApplyOnBoot, bool persistPreference, CancellationToken ct);

    /// <summary>
    /// 按原始三元组下发，并指定写后校验档（见 <see cref="PowerVerifyProfile"/>）。
    /// </summary>
    /// <remarks>
    /// <b>默认实现回落</b>到不带校验档的重载（= <see cref="PowerVerifyProfile.Full"/>）：
    /// 只有真正需要区分的实现（<see cref="PowerLimitService"/>）覆写它，
    /// 其它门（<see cref="UnavailablePowerApplyGate"/> / 测试假件）不必重复实现。
    /// </remarks>
    /// <param name="target">目标三元组。</param>
    /// <param name="userConfirmed">用户是否已确认上浮（仅本次有效，不记忆）。</param>
    /// <param name="persistPreference"><c>false</c> = 本次调用不写偏好文件。</param>
    /// <param name="verify">写后校验档。</param>
    /// <param name="ct">取消。</param>
    Task<ApplyOutcome> ApplyAsync(
        PowerLimitTarget target,
        bool userConfirmed,
        bool persistPreference,
        PowerVerifyProfile verify,
        CancellationToken ct)
        => ApplyAsync(target, userConfirmed, persistPreference, ct);

    /// <summary>
    /// 按档位名下发，并指定写后校验档（开机自动恢复走 <see cref="PowerVerifyProfile.Startup"/>）。
    /// </summary>
    /// <param name="presetName">档位名；<c>null</c> = 只改开关。</param>
    /// <param name="userConfirmed">用户是否已确认上浮（仅本次有效，不记忆）。</param>
    /// <param name="autoApplyOnBoot">开机自动恢复开关；<c>null</c> = 不改。</param>
    /// <param name="persistPreference"><c>false</c> = 本次调用不写偏好文件。</param>
    /// <param name="verify">写后校验档。</param>
    /// <param name="ct">取消。</param>
    Task<ApplyOutcome> ApplyAsync(
        string? presetName,
        bool userConfirmed,
        bool? autoApplyOnBoot,
        bool persistPreference,
        PowerVerifyProfile verify,
        CancellationToken ct)
        => ApplyAsync(presetName, userConfirmed, autoApplyOnBoot, persistPreference, ct);

    /// <summary>恢复固件基线；门禁拒绝时返回 <see cref="ErrorCode.NotSupported"/>。</summary>
    /// <remarks>恢复是唯一不过双闸的写路径（SDS v1.2 §8.7.4 例外：撤销用户改动不是"用户请求上浮"）。</remarks>
    Task<ErrorCode> RestoreAsync(CancellationToken ct);
}

/// <summary>
/// 功耗通道不可用时的门（机型白名单解析失败 / FR-05 判 No-Go）。
/// </summary>
/// <remarks>
/// 它永远不写硬件，也不读硬件；<see cref="RestoreAsync"/> 返回 <see cref="ErrorCode.Ok"/>
/// （从来没写过就没有需要恢复的东西，避免正常关机凭空多一条告警）。
/// </remarks>
public sealed class UnavailablePowerApplyGate : IPowerApplyGate
{
    /// <summary>门禁原因（审计/UI 文案映射共用）。</summary>
    public const string ReasonPowerUnavailable = "power-unavailable";

    private readonly TimeProvider _time;

    /// <summary>按时间源创建。</summary>
    /// <param name="time">时钟；<c>null</c> = 系统时钟。</param>
    public UnavailablePowerApplyGate(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <inheritdoc />
    public Task<ApplyOutcome> ApplyAsync(PowerLimitTarget target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(ApplyOutcome.Reject(
            ErrorCode.NotSupported,
            ReasonPowerUnavailable,
            _time.GetUtcNow()));
    }

    /// <inheritdoc />
    public Task<ApplyOutcome> ApplyAsync(PowerLimitTarget target, bool userConfirmed, CancellationToken ct) =>
        ApplyAsync(target, ct);

    /// <inheritdoc />
    /// <remarks>
    /// 本实现<b>永远不写盘</b>（它连硬件都不碰）：偏好是"上次真的写成功了什么"的记录，
    /// 在这里补一条只会让下次开机去恢复一个从未生效过的目标。
    /// </remarks>
    public Task<ApplyOutcome> ApplyAsync(PowerLimitTarget target, bool userConfirmed, bool persistPreference, CancellationToken ct) =>
        ApplyAsync(target, ct);

    /// <inheritdoc />
    public Task<ApplyOutcome> ApplyAsync(string? presetName, bool userConfirmed, bool? autoApplyOnBoot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(ApplyOutcome.Reject(
            ErrorCode.NotSupported,
            ReasonPowerUnavailable,
            _time.GetUtcNow()));
    }

    /// <inheritdoc />
    /// <remarks>同前：settings-only 也不写——"不可用"意味着这条偏好永远不会被兑现。</remarks>
    public Task<ApplyOutcome> ApplyAsync(
        string? presetName,
        bool userConfirmed,
        bool? autoApplyOnBoot,
        bool persistPreference,
        CancellationToken ct) =>
        ApplyAsync(presetName, userConfirmed, autoApplyOnBoot, ct);

    /// <inheritdoc />
    public Task<ErrorCode> RestoreAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(ErrorCode.Ok);
    }
}
