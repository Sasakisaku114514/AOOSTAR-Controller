using AOOSTAR.UI.Services.Ipc;

using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.ViewModels;

/// <summary>自动接管的最终结论。</summary>
/// <param name="Succeeded">是否成功（成功 = takeover + preset(balanced) 都完成）。</param>
/// <param name="Reason">失败原因（已映射为人话；成功时为空串）。</param>
/// <param name="RawReason">失败原因的服务端原文（词表键，如 <c>missing:temps</c>）。
/// 保留原文是为了让调用方按"原因种类"决策（就绪类静默重试 vs 硬失败报红），
/// 而不是去匹配已经本地化过的人话。</param>
public sealed record FanAutoTakeoverResult(bool Succeeded, string Reason, string RawReason = "")
{
    /// <summary>成功结论。</summary>
    public static FanAutoTakeoverResult Success { get; } = new(true, string.Empty);

    /// <summary>失败结论。</summary>
    public static FanAutoTakeoverResult Fail(string reason, string rawReason = "") => new(false, reason, rawReason);
}

/// <summary>
/// 风扇自动接管编排（U8）：连接成功后 <c>fan.takeover → fan.preset(balanced)</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>编排顺序就是服务端契约</b>：租约申请在 <c>TakeoverAsync</c> 内部完成（先租约再接管），
/// 预设必须在 Manual 之后（<c>fan.preset</c> 的前提是"已 Manual"）。
/// </para>
/// <para>
/// <b>重试（U8）</b>：失败后 2 s 退避，最多 3 次（<see cref="MaxAttempts"/>）。
/// 最终失败把<b>最后一次</b>原因交出去——前几次失败的原因已经过时，只有最后一次代表现状。
/// </para>
/// <para>
/// <b>延迟可注入</b>：单测不真等 2 s；生产传 <see cref="Task.Delay"/> 包装。
/// </para>
/// <para>
/// <b>最终失败必须还租约</b>：takeover 成功即持租约（服务端已进 Manual），preset 持续失败耗尽
/// 重试后若不释放，续租循环会把租约握到关窗，且风扇页 1 s 刷新显示"手动+滑块"与失败提示同屏矛盾。
/// 释放后服务端因 LeaseLost 自动回固件，这是预期。重试中间态不释放——还要继续试，
/// 中途释放会把服务端打回 Auto 再重新接管，纯抖动。takeover 自身的失败路径由
/// <see cref="IFanControlSource.TakeoverAsync"/> 内部还租约，编排不重复负责。
/// </para>
/// </remarks>
public sealed class FanAutoTakeover
{
    /// <summary>
    /// 自动接管固定下发的档位（<c>fan.preset</c> 的协议词）。
    /// </summary>
    /// <remarks>
    /// 公开成常量是为了让界面那边引用同一个值：回调要回答"刚刚下发的是哪一档"，
    /// 若两边各写一份字面量，编排换了档位而界面没换时，策略行会理直气壮地报错档名。
    /// </remarks>
    public const string PresetLevel = "balanced";

    /// <summary>最大尝试次数（含第一次）。</summary>
    public const int MaxAttempts = 3;

    /// <summary>两次尝试之间的退避（毫秒）。</summary>
    public const int RetryDelayMs = 2000;

    private readonly IFanControlSource _fan;
    private readonly Func<int, CancellationToken, Task> _delay;

    /// <summary>构造。</summary>
    /// <param name="fan">风扇控制数据源。</param>
    /// <param name="delay">退避等待（毫秒, ct → Task）；<c>null</c> = <see cref="Task.Delay"/>。</param>
    public FanAutoTakeover(
        IFanControlSource fan,
        Func<int, CancellationToken, Task>? delay = null,
        ILocalizer? localizer = null)
    {
        _fan = fan ?? throw new ArgumentNullException(nameof(fan));
        _delay = delay ?? ((ms, ct) => Task.Delay(ms, ct));

        // 语言服务必须一路传进来：`FanReasonText.Describe` 在不带 localizer 时会去看
        // "进程里有没有 Application"——没有就返回**键名**（界面上会出现 `S.Fan.Reason.QueueFull`）。
        // 自动接管这条链在用例与将来的无头场景里都可能没有 Application，所以这里不能靠宿主兜底。
        _localizer = localizer;
    }

    /// <summary>文案来源；<c>null</c> = 由宿主/键名兜底（仅测试或非 UI 进程会出现）。</summary>
    private readonly ILocalizer? _localizer;

    /// <summary>执行编排；取消时抛 <see cref="OperationCanceledException"/>。</summary>
    public async Task<FanAutoTakeoverResult> RunAsync(CancellationToken ct = default)
    {
        // 初值留空，而不是"未知原因"：每次失败都会在下面两支里被覆盖（审核实测不可达），
        // 留着只是给 i18n 凑一条账。真正的"说不出原因"由调用方按 `S.Fan.Reason.Unknown` 补，
        // 因为那里才知道该用哪句人话（见 FanControlViewModel.OnAutoTakeover）。
        string lastReason = string.Empty;
        string lastRawReason = string.Empty;

        // 本地跟踪"现在是否还持有租约"：takeover 成功即持有；takeover 失败时源内部已释放。
        // 不依赖 _fan.IsLeaseHeld，是让编排对"没建模租约的替身"也行为确定。
        var leaseHeld = false;

        try
        {
            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();

                var takeover = await _fan.TakeoverAsync(channel: null, ct).ConfigureAwait(false);
                if (!takeover.IsOk)
                {
                    leaseHeld = false;
                    lastRawReason = takeover.Failure.Value;
                    lastReason = takeover.Failure.Render(_localizer);
                    if (lastRawReason is "S.Error.Unauthorized" or "S.Error.NotSupported" or "missing:confirm") break;
                    if (attempt < MaxAttempts)
                    {
                        await _delay(RetryDelayMs, ct).ConfigureAwait(false);
                    }

                    continue;
                }

                leaseHeld = true;

                var preset = await _fan.SetPresetAsync(PresetLevel, ct).ConfigureAwait(false);
                if (preset.IsOk)
                {
                    leaseHeld = false;
                    return FanAutoTakeoverResult.Success;
                }

                lastRawReason = preset.Failure.Value;
                lastReason = preset.Failure.Render(_localizer);
                if (lastRawReason is "S.Error.Unauthorized" or "S.Error.NotSupported" or "missing:confirm") break;
                if (attempt < MaxAttempts)
                {
                    await _delay(RetryDelayMs, ct).ConfigureAwait(false);
                }
            }
            return FanAutoTakeoverResult.Fail(lastReason, lastRawReason);
        }
        finally
        {
            if (leaseHeld)
            {
                try { await _fan.ReturnToFirmwareAsync(null, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.GetType().Name); }
                try { await _fan.ReleaseLeaseAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.GetType().Name); }
            }
        }
    }

    /// <summary>这条失败原因是否属于"硬件还没准备好"（而不是真的做不成）。</summary>
    /// <param name="rawReason">服务端原文（词表键）。</param>
    /// <remarks>
    /// <b>目前只有温度一项</b>：服务刚起时 LHM 传感器要几秒到几十秒才出数，
    /// 这期间 <c>fan.takeover</c> 会回 <c>missing:temps</c>。对用户来说这不是"失败"——
    /// 他什么都没做，看到的却是一条常驻红条（370 真机实测：每次开机都有）。
    /// 判据用服务端原文而不是人话：人话会随语言变，而这张词表是跨进程契约。
    /// </remarks>
    public static bool IsReadinessReason(string? rawReason) =>
        string.Equals(rawReason, "missing:temps", StringComparison.Ordinal);
}
