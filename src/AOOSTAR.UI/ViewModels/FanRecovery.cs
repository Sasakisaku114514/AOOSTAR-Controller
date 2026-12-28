using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;
using AOOSTAR.UI.Services.Diagnostics;
using AOOSTAR.UI.Services.Ipc;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.ViewModels;

public sealed partial class FanControlViewModel
{
    private sealed record Choice(string Preset, IReadOnlyList<FanCurvePoint>? Curve, int? Channel);
    private sealed record Interruption(string Reason, DateTimeOffset At);
    private Choice? _confirmed;
    private Interruption? _pendingLeaseLost;
    private sealed record TemperaturePause(long Version, DateTimeOffset Started);
    private TemperaturePause? _temperaturePause;
    private DateTimeOffset _temperatureRetryAfter;
    private int _resumeAttempts;
    private DateTimeOffset _nextAttempt;

    public Func<bool>? MayReconnect { get; init; }
    internal bool NeedsRecoveryCheck => Volatile.Read(ref _pendingLeaseLost) is not null || _temperaturePause is not null;
    internal bool Recovering { get; private set; }

    private void ForgetChoice()
    {
        _temperaturePause = null;
        _confirmed = null;
        Interlocked.Exchange(ref _pendingLeaseLost, null);
        _resumeAttempts = 0;
        _nextAttempt = default;
    }

    private void ConfirmChoice(string preset, IReadOnlyList<FanCurvePoint>? curve)
    {
        _temperaturePause = null;
        _confirmed = new Choice(preset, curve?.ToArray(), _channel);
        _resumeAttempts = 0;
        _nextAttempt = default;
    }

    private void OnLeaseLost(object? sender, LeaseLostEventArgs e) =>
        Interlocked.CompareExchange(ref _pendingLeaseLost, new Interruption(e.Reason, _clock()), null);

    private async Task<bool> TryResumeTemperatureAsync(StateDto state, bool allowReplay, CancellationToken ct)
    {
        var now = _clock();
        if (_confirmed is not { } choice || _busy || _disposed || App.ReadOnly ||
            MayReconnect?.Invoke() != true || !_fan.IsLeaseHeld || _pendingLeaseLost is not null ||
            state is not { ControlState: ControlState.Locked, LastTrigger: FallbackTrigger.TemperatureInvalid,
                SafeMode: false, ManualEntryBlocked: false, Lease.Holder: "self" } ||
            now < _temperatureRetryAfter || (!IsManual && _temperaturePause is null)) return false;

        _temperaturePause ??= new(state.StateVersion, now);
        var pause = _temperaturePause;
        if (state.StateVersion != pause.Version || now < pause.Started ||
            now - pause.Started > TimeSpan.FromSeconds(60)) return false;

        IsAvailable = false;
        IsManual = false;
        ActivePreset = string.Empty;
        SetStrategy(null);
        SetMode(ModeMessage(ControlState.Locked));
        SetStatus(L10n.Of("S.Fan.Status.Recovering"));
        ClearFeedback();
        if (!allowReplay || !state.CanUnlockFan) return true;
        await RefreshProbeAsync(ct).ConfigureAwait(true);
        if (!_freshWritable) return true;
        if (_disposed || _busy || !_fan.IsLeaseHeld || _pendingLeaseLost is not null ||
            _confirmed != choice || MayReconnect?.Invoke() != true || ct.IsCancellationRequested) return false;

        // A repeated temperature fault needs a deliberate user decision, not an endless takeover loop.
        _temperatureRetryAfter = now.AddMinutes(5);
        UiLog.Write("fan.resume", "temperature-ready");
        return await ReplayChoiceAsync(choice, null, pause.Version, ct).ConfigureAwait(true);
    }

    private async Task<bool> TryResumeAsync(StateDto state, bool allowReplay, CancellationToken ct)
    {
        var lost = Volatile.Read(ref _pendingLeaseLost);
        if (lost is null || _busy) return false;
        if (_confirmed is not { } choice || (state.ControlState == ControlState.Manual && _fan.IsLeaseHeld))
        {
            Interlocked.CompareExchange(ref _pendingLeaseLost, null, lost);
            return false;
        }

        var now = _clock();
        if (_disposed || App.ReadOnly || MayReconnect?.Invoke() != true ||
            lost.Reason is not ("S.Ipc.Disconnected" or "S.Error.LeaseNotHeld") ||
            now < lost.At || now - lost.At > TimeSpan.FromSeconds(45) || _resumeAttempts >= 3 ||
            state.Lease is { Holder: "other" } ||
            (state.ControlState == ControlState.Auto && state.LastTrigger != FallbackTrigger.LeaseLost))
        {
            UiLog.Write("fan.resume", $"stopped state={state.ControlState} trigger={state.LastTrigger} attempts={_resumeAttempts}");
            ExitManualUnknownStrategy(L10n.Of("S.Fan.Feedback.LeaseLost"));
            SetMode(ModeMessage(state.ControlState));
            return false;
        }

        if (state.ControlState == ControlState.Manual)
        {
            if (!allowReplay || state.CanResumeLease != true || !_freshWritable || state.Lease is not null ||
                _fan.IsLeaseHeld || now < _nextAttempt) return true;
            _resumeAttempts++;
            _nextAttempt = now.AddSeconds(5);
            var attached = await _fan.TakeoverAsync(choice.Channel, ct).ConfigureAwait(true);
            if (attached.IsOk && _fan.IsLeaseHeld && _confirmed == choice)
            {
                _channel = attached.Value!.Channel;
                Interlocked.CompareExchange(ref _pendingLeaseLost, null, lost);
                _resumeAttempts = 0;
                IsManual = true;
                SetMode(ModeMessage(ControlState.Manual));
                UiLog.Write("fan.resume", "reattached to active service curve");
            }
            return true;
        }

        IsManual = false;
        ActivePreset = string.Empty;
        SetStrategy(state.ControlState == ControlState.Auto ? FirmwareStrategy : null);
        ClearFeedback();
        if (!allowReplay || state.CanResumeLease == false || !_freshWritable || state.ControlState != ControlState.Auto || state.Lease is not null ||
            _fan.IsLeaseHeld || now < _nextAttempt) return true;

        _resumeAttempts++;
        _nextAttempt = now.AddSeconds(5);
        UiLog.Write("fan.resume", $"attempt={_resumeAttempts} reason={lost.Reason}");
        return await ReplayChoiceAsync(choice, lost, null, ct).ConfigureAwait(true);
    }

    private async Task<bool> ReplayChoiceAsync(Choice choice, Interruption? lost, long? temperatureVersion, CancellationToken ct)
    {
        Recovering = true;
        _busy = true;
        RefreshCommands();
        var acquired = false;
        var restored = false;
        try
        {
            var result = await _fan.TakeoverAsync(choice.Channel, ct,
                unlock: temperatureVersion.HasValue, resumeTemperatureVersion: temperatureVersion).ConfigureAwait(true);
            if (!result.IsOk || !_fan.IsLeaseHeld) return true;
            acquired = true;
            _channel = result.Value!.Channel;
            if (_disposed || MayReconnect?.Invoke() != true || ct.IsCancellationRequested ||
                (choice.Channel.HasValue && choice.Channel != _channel)) return true;

            if (choice.Curve is { } points)
            {
                var applied = await _fan.SetCurveAsync(points, ct).ConfigureAwait(true);
                if (!applied.IsOk || !_fan.IsLeaseHeld) return true;
                ApplyPercentPair(applied.Value!.Applied, applied.Value.Effective);
                SetStrategy(CustomCurveStrategy(points.Count));
            }
            else
            {
                var applied = await _fan.SetPresetAsync(choice.Preset, ct).ConfigureAwait(true);
                if (!applied.IsOk || !_fan.IsLeaseHeld) return true;
                ApplyPercentPair(applied.Value!.Applied, applied.Value.Effective);
                SetStrategy(StrategyForPreset(choice.Preset) ?? ManualNoCurveStrategy);
            }
            restored = true;
            _replayPending = false;
            Interlocked.CompareExchange(ref _pendingLeaseLost, null, lost);
            ConfirmChoice(choice.Preset, choice.Curve);
            CanUnlockFan = false;
            IsProtected = false;
            IsAvailable = true;
            SetStatus(null);
            ClearFeedback();
            ActivePreset = choice.Preset;
            IsManual = true;
            ReportedOwner = ControlState.Manual;
            SetMode(L10n.Of("S.Fan.Mode.Manual"));
            UiLog.Write("fan.resume", choice.Curve is null ? "restored preset=" + choice.Preset : "restored custom curve");
            return true;
        }
        finally
        {
            try
            {
                if (!restored && temperatureVersion.HasValue)
                {
                    ForgetChoice();
                    SetStatus(L10n.Of("S.Fan.Status.Locked"));
                    UiLog.Write("fan.resume", "temperature-replay-stopped");
                }
                if (acquired && !restored)
                {
                    ForgetChoice();
                    SetFeedback(L10n.Of("S.Fan.Feedback.LeaseLost"), armReceipt: false);
                    UiLog.Write("fan.resume", "replay failed, leaving service cooling unchanged");
                }
            }
            finally
            {
                Recovering = false;
                ClearBusy();
            }
        }
    }
}
