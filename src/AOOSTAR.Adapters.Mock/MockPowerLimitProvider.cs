using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Adapters.Mock;

/// <summary>
/// 功耗限制 Mock：先在「可写 / 不可写」两种形态下验证 FR-05 的上层链路，
/// 等 P0-R3 通过后由真实 SMU 实现替换（SDS §4.3 的分期约定）。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="IsWritable"/> 可配置，是因为它同时承载两个完全不同的场景：
/// ①「门禁未过」——不可写，UI 不该画范围条；②「门禁已过」——可写，需要验证应用/回读/恢复链路。
/// 用一个开关切换，比另建一个假的 SMU 实现更不容易让两条路径跑偏。
/// </para>
/// <para>
/// 不可写时 <see cref="ReadAsync"/> 三个分量必须为 <c>null</c>：从没写通过的通道读出来的数字
/// 只可能是伪造的，而伪造的功耗读数比「没有读数」危险得多。
/// </para>
/// </remarks>
public sealed class MockPowerLimitProvider : IPowerLimitProvider
{
    private readonly TimeProvider _time;

    /// <summary>创建 Mock 功耗通道（默认可写）。</summary>
    /// <param name="timeProvider">时钟，默认系统时钟。</param>
    public MockPowerLimitProvider(TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>是否可写。置 <c>false</c> 即模拟「P0-R3 未过」。</summary>
    public bool IsWritable { get; set; } = true;

    /// <summary>可写窗口下界（W）。</summary>
    public double? MinW { get; set; } = 5;

    /// <summary>可写窗口上界（W）。</summary>
    public double? MaxW { get; set; } = 80;

    /// <summary>通道标识，写进审计与诊断。</summary>
    public string ChannelKind { get; set; } = "mock-smu";

    /// <summary>当前 STAPM（W）。</summary>
    public double? StapmW { get; private set; } = 35;

    /// <summary>当前 PPT fast（W）。</summary>
    public double? PptFastW { get; private set; } = 65;

    /// <summary>当前 PPT slow（W）。</summary>
    public double? PptSlowW { get; private set; } = 54;

    /// <summary>稳态整包功耗（W）。</summary>
    public double? SteadyPackagePowerW { get; set; } = 28.5;

    /// <summary>注入写入失败（例如 SMU 邮箱无响应）。</summary>
    public bool ApplyFails { get; set; }

    /// <summary>写入失败时返回的码。</summary>
    public ErrorCode ApplyFailureCode { get; set; } = ErrorCode.DriverUnavailable;

    /// <inheritdoc />
    public Task<PowerLimitInfo> ProbeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // 不可写时不报范围：UI 会据此画范围条，报了就用不了（SDS §4.3）。
        var info = IsWritable
            ? new PowerLimitInfo(true, MinW, MaxW, ChannelKind)
            : new PowerLimitInfo(false, null, null, ChannelKind);

        return Task.FromResult(info);
    }

    /// <inheritdoc />
    public Task<PowerApplyResult> ApplyAsync(PowerLimitTarget target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(target);

        var now = _time.GetUtcNow();

        if (!IsWritable)
        {
            return Task.FromResult(Fail(ErrorCode.NotSupported, now));
        }

        if (ApplyFails)
        {
            return Task.FromResult(Fail(ApplyFailureCode, now));
        }

        if (target.StapmW is null && target.PptFastW is null && target.PptSlowW is null)
        {
            // 全空目标不是合法请求：返回 Ok 会让 UI 报「已生效」，而硬件什么都没变。
            return Task.FromResult(Fail(ErrorCode.OutOfRange, now));
        }

        if (OutOfWindow(target.StapmW) || OutOfWindow(target.PptFastW) || OutOfWindow(target.PptSlowW))
        {
            return Task.FromResult(Fail(ErrorCode.OutOfRange, now));
        }

        StapmW = target.StapmW ?? StapmW;
        PptFastW = target.PptFastW ?? PptFastW;
        PptSlowW = target.PptSlowW ?? PptSlowW;

        return Task.FromResult(new PowerApplyResult(
            ErrorCode.Ok,
            StapmW,
            PptFastW,
            PptSlowW,
            SteadyPackagePowerW,
            now));
    }

    /// <inheritdoc />
    public Task<PowerLimitSnapshot> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        return Task.FromResult(IsWritable
            ? new PowerLimitSnapshot(StapmW, PptFastW, PptSlowW, _time.GetUtcNow())
            : new PowerLimitSnapshot(null, null, null, _time.GetUtcNow()));
    }

    /// <inheritdoc />
    public Task<ErrorCode> RestoreAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        StapmW = 35;
        PptFastW = 65;
        PptSlowW = 54;
        return Task.FromResult(ErrorCode.Ok);
    }

    private bool OutOfWindow(double? value) =>
        value is { } w && ((MinW is { } min && w < min) || (MaxW is { } max && w > max));

    private static PowerApplyResult Fail(ErrorCode code, DateTimeOffset at) =>
        new(code, null, null, null, null, at);
}
