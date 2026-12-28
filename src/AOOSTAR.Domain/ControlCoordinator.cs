using System.Diagnostics;

namespace AOOSTAR.Domain;

/// <summary>
/// 一次 <see cref="ControlCoordinator.Handle"/> 的决策结果。<b>状态不变时 <see cref="From"/> == <see cref="To"/>。</b>
/// </summary>
/// <param name="From">决策前的状态。</param>
/// <param name="To">决策后的状态。</param>
/// <param name="Trigger">
/// 本次决策的回退诱因。仅在「真的发生迁移」或「被记录为 <c>LastTrigger</c>」时非 null；
/// 被拒绝 / 无动作时由 <paramref name="Reason"/> 说明原因。
/// </param>
/// <param name="RequiresFallback">需执行 SetDefault + 读回（由 ControlWorker 调 <see cref="IFallbackExecutor"/>）。</param>
/// <param name="ManualEntryBlocked">手工入口是否关闭（回退失败后置位，仅重启自检可解）。</param>
/// <param name="RequiresAudit">状态未变但必须留痕（如 Auto 态收到回退失败），ControlWorker 必须写审计链。</param>
/// <param name="Version">
/// 版本号：<see cref="ControlState"/> 变化<b>或</b> <see cref="ManualEntryBlocked"/> 翻转时 +1，
/// 其余情况原样返回。原 v3 只在状态变化时 +1，会让 UI 用版本号判新鲜度时看不到
/// 「回退失败 → 封锁」这一安全关键事件。
/// </param>
/// <param name="Reason">机器可读的原因串（拒绝原因用 <c>missing:...</c> 标识）。</param>
public readonly record struct StateChange(
    ControlState From,
    ControlState To,
    FallbackTrigger? Trigger,
    bool RequiresFallback,
    bool ManualEntryBlocked,
    bool RequiresAudit,
    long Version,
    string Reason);

/// <summary>
/// 状态机准入判定所需的<b>不可变事实快照</b>，由 ControlWorker 在调用
/// <see cref="ControlCoordinator.Handle"/> 之前组装。
/// </summary>
/// <param name="CriticalTempsValid">
/// 关键温度「<b>已满足再入所需的连续有效时长</b>」——注意这不只是「此刻有效」。
/// <b>调用方必须按当前 <see cref="ControlState"/> 选择窗口</b>：
/// <see cref="ControlState.Locked"/> → <see cref="SafetyPolicy.ManualUnlockValidDuration"/>（30 s），
/// <see cref="ControlState.Auto"/> → <see cref="SafetyPolicy.ReentryValidDuration"/>（30 s）。
/// 状态机<b>不持时钟、不累计时间、不管时长</b>，只消费这个布尔结果，
/// 因此它是纯决策、可完全离线测试；重组窗口是 ControlWorker 的强制义务。
/// </param>
/// <param name="LeaseHeld">本进程当前持有控制租约。</param>
/// <param name="CapabilitySupported"><c>FR-06.fan.manual</c> 的能力状态为 Supported。</param>
public readonly record struct ControlContext(
    bool CriticalTempsValid,
    bool LeaseHeld,
    bool CapabilitySupported)
{
    /// <summary>三项全满足（便于测试与调用方构造常见快照）。</summary>
    public static ControlContext AllValid { get; } = new(true, true, true);
}

/// <summary>
/// 回退执行器。状态机<b>不做 IO</b>：它只返回 <see cref="StateChange.RequiresFallback"/>，
/// 由 ControlWorker 调用本接口，失败时再用 <see cref="FallbackFailedEvent"/> 回灌。
/// </summary>
public interface IFallbackExecutor
{
    /// <summary>写固件默认值并读回校验。</summary>
    Task<FallbackOutcome> SetFirmwareDefaultAsync(IReadOnlyList<SensorId> critical, CancellationToken ct);
}

/// <summary>回退执行结果。</summary>
/// <param name="Written">是否成功写入。</param>
/// <param name="Verified">写后读回是否在容差内。</param>
/// <param name="ReadbackPercent">读回的占空比；无读回为 null。</param>
/// <param name="Error">失败时的错误码。</param>
public sealed record FallbackOutcome(bool Written, bool Verified, double? ReadbackPercent, ErrorCode Error);

/// <summary>回退状态机：<b>纯决策 + 外部执行器 + 单线程入口</b>。</summary>
/// <remarks>
/// <para>
/// <see cref="Handle"/> 是<b>总函数</b>：对 <see cref="ControlState"/> × <see cref="ControlEvent"/>
/// 的全组合都有确定返回值，<b>永不抛异常</b>（包括 <c>e == null</c>）。
/// 「拒绝」通过 <see cref="StateChange.Reason"/> 表达，不通过异常表达——
/// 安全回退会在默认态 Auto 下被触发，若把「Auto 收到 TempInvalidated」当非法迁移抛异常，
/// 主安全通道在默认态就会炸。
/// </para>
/// <para>
/// 未实现的组合<b>不得</b>静默通过：三处 <c>switch</c> 的 default 分支会 <see cref="Debug.Fail(string)"/>
/// （Debug 期直接炸出来，Release 期被编译掉，保持总函数性），并返回固定串
/// <c>"unknown-event"</c> / <c>"unknown-state"</c> 供测试白名单拦截。
/// </para>
/// <para>线程约束：只允许 ControlWorker 单线程调用，因此内部无锁。</para>
/// </remarks>
public sealed class ControlCoordinator
{
    /// <summary>未实现的事件分支（新事件忘记落实现时出现，测试必须拦截）。</summary>
    public const string UnknownEventReason = "unknown-event";

    /// <summary>非法状态分支（正常不可达，测试必须拦截）。</summary>
    public const string UnknownStateReason = "unknown-state";

    /// <summary>当前状态。初始为 <see cref="ControlState.Auto"/>（固件控制）。</summary>
    public ControlState State { get; private set; } = ControlState.Auto;

    /// <summary>单调版本号，初值 0；状态变化或手工入口封锁位翻转时 +1。</summary>
    public long Version { get; private set; }

    /// <summary>手工入口是否被关闭（回退失败后置位，仅重启自检可解，因此本类不会清它）。</summary>
    public bool ManualEntryBlocked { get; private set; }

    /// <summary>最近一次被记录的回退诱因。</summary>
    public FallbackTrigger? LastTrigger { get; private set; }

    /// <summary>
    /// 处理一个事件。总函数：任何输入都有返回值，绝不抛异常。
    /// </summary>
    /// <param name="e">事件；允许 null（返回无变化，<c>Reason = "null-event"</c>）。</param>
    /// <param name="ctx">调用前组装的事实快照（见 <see cref="ControlContext"/> 的窗口选择义务）。</param>
    public StateChange Handle(ControlEvent e, in ControlContext ctx)
    {
        if (e is null)
        {
            return new StateChange(State, State, null, false, ManualEntryBlocked, false, Version, "null-event");
        }

        return State switch
        {
            ControlState.Auto => HandleAuto(e, ctx),
            ControlState.Manual => HandleManual(e),
            ControlState.Locked => HandleLocked(e, ctx),
            _ => UnknownState(),
        };
    }

    /// <summary>
    /// 计算 Manual 准入还缺哪几项，返回固定格式 <c>missing:temps,confirm,lease,capability,blocked</c>；
    /// 四项全满足时返回空串。标识顺序与 SDS §3.6 的 ①②③④ 一致，便于 UI 逐项提示与测试断言。
    /// </summary>
    /// <param name="userConfirmed">事件是否带用户确认。</param>
    /// <param name="ctx">事实快照。</param>
    /// <param name="manualEntryBlocked">手工入口是否被关闭。</param>
    public static string DescribeMissingAdmission(
        bool userConfirmed,
        in ControlContext ctx,
        bool manualEntryBlocked)
    {
        var missing = new List<string>(capacity: 4);
        if (!ctx.CriticalTempsValid)
        {
            missing.Add("temps");
        }

        if (!userConfirmed)
        {
            missing.Add("confirm");
        }

        if (!ctx.LeaseHeld)
        {
            missing.Add("lease");
        }

        if (!ctx.CapabilitySupported)
        {
            missing.Add("capability");
        }

        if (manualEntryBlocked)
        {
            missing.Add("blocked");
        }

        return missing.Count == 0 ? string.Empty : "missing:" + string.Join(",", missing);
    }

    private StateChange HandleAuto(ControlEvent e, in ControlContext ctx)
    {
        switch (e)
        {
            case TempInvalidatedEvent:
                // Auto 已由固件控制，无需回退；但要记诱因并留痕（状态未变也算安全事件）。
                LastTrigger = FallbackTrigger.TemperatureInvalid;
                return new StateChange(
                    State,
                    State,
                    FallbackTrigger.TemperatureInvalid,
                    RequiresFallback: false,
                    ManualEntryBlocked,
                    RequiresAudit: true,
                    Version,
                    "auto-temperature-invalidated-recorded");

            case EnterManualRequest request:
                return TryEnterManual(request.UserConfirmed, ctx, grantedReason: "manual-entry-granted");

            case UnlockRequest:
                return NoChange("not-locked");

            case SuspendResumeEvent:
                // Auto 态无状态可迁，但调用方必须重建 provider（唤醒后设备句柄可能失效）。
                return NoChange("auto-suspend-resume-provider-rebuild");

            case WriteFailedEvent:
                return NoChange("auto-write-failed-ignored");

            case WatchdogEvent:
                return NoChange("auto-watchdog-ignored");

            case LeaseLostEvent:
                return NoChange("auto-lease-lost-ignored");

            case FirmwareTakeoverEvent:
                return NoChange("auto-already-firmware-controlled");

            case FallbackFailedEvent:
                // Returning to Auto is provisional until the firmware handoff is verified.
                ManualEntryBlocked = true;
                return Transition(ControlState.Locked, false, FallbackTrigger.FallbackFailed, "manual-entry-blocked")
                    with { RequiresAudit = true };

            case ShutdownEvent:
                return NoChange("auto-shutdown-no-change");

            default:
                return UnknownEvent(e);
        }
    }

    private StateChange HandleManual(ControlEvent e)
    {
        switch (e)
        {
            case TempInvalidatedEvent:
            case WriteFailedEvent:
            case WatchdogEvent:
                // 手动写入不再可信 → 锁定并要求回退到固件默认。
                return Transition(ControlState.Locked, requiresFallback: true, TriggerOf(e), "fallback-required");

            case SuspendResumeEvent:
            case LeaseLostEvent:
            case ShutdownEvent:
                return Transition(ControlState.Auto, requiresFallback: true, TriggerOf(e), "fallback-required");

            case FirmwareTakeoverEvent:
                return Transition(ControlState.Auto, requiresFallback: false, TriggerOf(e), "firmware-takeover");

            case FallbackFailedEvent:
                // 防御性：Manual 下不应执行回退。不迁状态，但必须留痕（SDS 原文串）。
                return NoChange("unexpected-fallback-failed", requiresAudit: true);

            case EnterManualRequest:
            case UnlockRequest:
                return NoChange("already-manual");

            default:
                return UnknownEvent(e);
        }
    }

    private StateChange HandleLocked(ControlEvent e, in ControlContext ctx)
    {
        switch (e)
        {
            case TempInvalidatedEvent:
            case WriteFailedEvent:
            case WatchdogEvent:
                // 已锁定即已是安全态：幂等，保持 Locked。
                return NoChange("locked-idempotent");

            case SuspendResumeEvent:
            case LeaseLostEvent:
            case FirmwareTakeoverEvent:
            case ShutdownEvent:
                // RequiresFallback 由锁存位决定：若当前 Locked 是「回退失败」进入的
                // （ManualEntryBlocked=true），硬件很可能仍停在软件占空比上，而状态已宣称 Auto
                // ——这是「状态说谎」。SetDefault() 幂等，宁可多写一次（SDS v3.1 §3.6 注）。
                return Transition(
                    ControlState.Auto,
                    requiresFallback: ManualEntryBlocked,
                    TriggerOf(e),
                    "locked-exit");

            case FallbackFailedEvent:
            {
                var blockedFlipped = !ManualEntryBlocked;
                ManualEntryBlocked = true;
                if (blockedFlipped)
                {
                    Version++;
                }

                LastTrigger = FallbackTrigger.FallbackFailed;
                return new StateChange(
                    State,
                    State,
                    FallbackTrigger.FallbackFailed,
                    RequiresFallback: false,
                    ManualEntryBlocked: true,
                    RequiresAudit: true,
                    Version,
                    "manual-entry-blocked");
            }

            case EnterManualRequest:
                return NoChange("locked-reject-enter-manual");

            case UnlockRequest request:
                return TryEnterManual(request.UserConfirmed, ctx, grantedReason: "unlock-granted");

            default:
                return UnknownEvent(e);
        }
    }

    private StateChange TryEnterManual(bool userConfirmed, in ControlContext ctx, string grantedReason)
    {
        var missing = DescribeMissingAdmission(userConfirmed, ctx, ManualEntryBlocked);
        if (missing.Length != 0)
        {
            return NoChange(missing);
        }

        return Transition(ControlState.Manual, requiresFallback: false, trigger: null, grantedReason);
    }

    private StateChange Transition(
        ControlState to,
        bool requiresFallback,
        FallbackTrigger? trigger,
        string reason)
    {
        var from = State;
        State = to;
        Version++;

        if (trigger is not null)
        {
            LastTrigger = trigger;
        }

        return new StateChange(from, to, trigger, requiresFallback, ManualEntryBlocked, false, Version, reason);
    }

    private StateChange NoChange(string reason, bool requiresAudit = false) =>
        new(State, State, null, false, ManualEntryBlocked, requiresAudit, Version, reason);

    private StateChange UnknownEvent(ControlEvent e)
    {
        Debug.Fail($"未实现的状态/事件组合：state={State}, event={e.GetType().Name}");
        return NoChange(UnknownEventReason);
    }

    private StateChange UnknownState()
    {
        Debug.Fail($"非法状态：{State}");
        return NoChange(UnknownStateReason);
    }

    /// <summary>事件对应的回退诱因；用户请求类事件没有诱因。</summary>
    private static FallbackTrigger? TriggerOf(ControlEvent e) => e switch
    {
        TempInvalidatedEvent => FallbackTrigger.TemperatureInvalid,
        WriteFailedEvent => FallbackTrigger.WriteFailure,
        WatchdogEvent => FallbackTrigger.Watchdog,
        SuspendResumeEvent => FallbackTrigger.SuspendResume,
        LeaseLostEvent => FallbackTrigger.LeaseLost,
        FirmwareTakeoverEvent => FallbackTrigger.FirmwareTakeover,
        FallbackFailedEvent => FallbackTrigger.FallbackFailed,
        ShutdownEvent => FallbackTrigger.Shutdown,
        _ => null,
    };
}
