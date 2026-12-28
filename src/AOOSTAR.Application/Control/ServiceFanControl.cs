using AOOSTAR.Application.State;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Control;

public sealed partial class ControlWorker
{
    // A client lease authorizes changes. The service may keep running the
    // accepted curve independently while the UI reconnects or is closed.
    public bool MaintainCooling { get; init; }
    private readonly SemaphoreSlim _output = new(1, 1);
    private bool _verifiedOutput;
    private bool _returnPending;
    private long _retryCoolingAt;

    private void RetryProtectiveCooling(DateTimeOffset now)
    {
        if (!MaintainCooling || State != ControlState.Manual || _stateStore.Snapshot.DegradedReason != ControlSnapshot.CoolingOverride)
            return;
        var due = Interlocked.Read(ref _retryCoolingAt);
        if (due == 0 || now.UtcTicks < due || Interlocked.CompareExchange(ref _retryCoolingAt, 0, due) != due) return;
        Enqueue(new WriteFailedEvent(now));
    }

    internal bool CanRunSavedCurve => MaintainCooling && State == ControlState.Manual &&
        Volatile.Read(ref _verifiedOutput) && !Volatile.Read(ref _returnPending) &&
        !IsFallingBack && Volatile.Read(ref _suspended) == 0 && _capabilitySupported() &&
        _stateStore.Snapshot is { SafeMode: false, ManualEntryBlocked: false };

    internal Task<ManualTargetResult> ContinueCurveAsync(double percent, CancellationToken ct) =>
        ApplyTargetAsync(null, percent, ct);

    public async Task<ErrorCode> ReturnByUserAsync(int? channel, CancellationToken ct)
    {
        await _output.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsFallingBack || _returnPending || (channel.HasValue && channel != ManualChannel))
                return ErrorCode.ControlUnavailable;
            var result = await _fan.SetDefaultAsync(channel, ct).ConfigureAwait(false);
            if (result == ErrorCode.Ok)
            {
                // Do not let an already queued curve tick take over again before
                // the dispatcher posts the completed handoff.
                Volatile.Write(ref _returnPending, true);
                Volatile.Write(ref _verifiedOutput, false);
                ClearFanRestriction();
            }
            return result;
        }
        finally { _output.Release(); }
    }

    private void ClearFanRestriction()
    {
        Interlocked.Exchange(ref _retryCoolingAt, 0);
        if (_stateStore.Snapshot.DegradedReason is ControlSnapshot.CoolingOverride or ControlSnapshot.PendingFan)
            _stateStore.UpdateDegradedReason(null);
    }

    private async Task<bool> KeepCoolingAsync(ControlEvent e, CancellationToken ct)
    {
        if (!MaintainCooling || State != ControlState.Manual) return false;
        if (e is LeaseLostEvent)
        {
            Audit("fan-service:client-detached");
            return true;
        }
        if (e is not (TempInvalidatedEvent or WriteFailedEvent or WatchdogEvent)) return false;

        await _output.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_returnPending || Volatile.Read(ref _suspended) != 0) return true;
            if (e is TempInvalidatedEvent && _temps.IsCurrentlyValid(_time.GetUtcNow())) return true;
            var changed = _stateStore.UpdateDegradedReason(ControlSnapshot.CoolingOverride);
            Interlocked.Exchange(ref _retryCoolingAt, _time.GetUtcNow().AddSeconds(1).UtcTicks);
            if (ManualChannel is not { } channel || !_capabilitySupported() || _stateStore.Snapshot.SafeMode)
            {
                if (changed) Audit("fan-service:protective-cooling:channel-unavailable");
                return true;
            }

            var result = await _fan.SetDutyAsync(channel, 100, ct).ConfigureAwait(false);
            var confirmed = result.Code == ErrorCode.Ok && result.ReadbackPercent is >= 99 and <= 100;
            if (confirmed)
            {
                Interlocked.Exchange(ref _retryCoolingAt, 0);
                Interlocked.Exchange(ref _lastAppliedBits, BitConverter.DoubleToInt64Bits(result.AppliedPercent));
            }
            if (changed || !confirmed)
                Audit($"fan-service:protective-cooling:trigger={e.GetType().Name}:code={result.Code}:confirmed={confirmed}");
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            Audit("fan-service:protective-cooling:failed=" + ex.GetType().Name);
        }
        finally { _output.Release(); }
        return true;
    }
}
