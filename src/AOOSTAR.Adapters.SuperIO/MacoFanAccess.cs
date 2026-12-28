using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Devices;

namespace AOOSTAR.Adapters.SuperIO;

internal static class MacoFanAccess
{
    // LHM 0.9.6 IT87XX can silently skip SetControl or Update after a 10 ms wait.
    // Acquire its recursive mutex before changing the cached mode. The device gate
    // runs this entire callback, including readback, on one OS thread.
    private const string IsaBus = @"Global\Access_ISABUS.HTP.Method";

    internal static T Execute<T>(DeviceOpPriority priority, CancellationToken ct, Func<T> operation,
        string mutexName = IsaBus)
    {
        ct.ThrowIfCancellationRequested();
        Mutex? bus;
        try
        {
            if (!Mutex.TryOpenExisting(mutexName, out bus))
                throw new DeviceAccessException(ErrorCode.ControlUnavailable, "fan-isa:missing");
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new DeviceAccessException(ErrorCode.ControlUnavailable, "fan-isa:access-denied", ex);
        }

        using (bus)
        {
            var waitMs = priority switch
            {
                DeviceOpPriority.Fallback => 250,
                DeviceOpPriority.Write => 40,
                _ => 20,
            };
            try
            {
                if (!bus.WaitOne(waitMs))
                    throw new DeviceAccessException(ErrorCode.DeviceBusy, "fan-isa:busy");
            }
            catch (AbandonedMutexException)
            {
                // The OS transferred ownership. Always refresh hardware before use.
            }

            try
            {
                ct.ThrowIfCancellationRequested();
                return operation();
            }
            finally { bus.ReleaseMutex(); }
        }
    }

    internal static void CheckManualChannel(int channel, int? tach, float? duty)
    {
        if (channel != 1 || tach != 1 || duty is not (null or >= 0 and <= 100))
            throw new InvalidOperationException("fan-manual:unverified-channel");
    }

    // A fresh LHM object cannot restore a previous process's saved PWM. Do not
    // turn an inherited software duty into the baseline of another session.
    internal static void CheckBaseline(FanChannelMode mode, float? duty)
    {
        if (mode != FanChannelMode.Software && duty.HasValue)
            throw new InvalidOperationException("fan-restore:no-session-baseline");
    }
}
