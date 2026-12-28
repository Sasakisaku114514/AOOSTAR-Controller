using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;

namespace AOOSTAR.Infrastructure.Storage;

public sealed class NativeSmartDetail(IStorageSmartSource source) : ISmartDetailPort
{
    private readonly object _gate = new();
    private Task<IReadOnlyList<StorageSmartReport>>? _batch;

    public async Task<SmartDetailResult> ReadAsync(string? serial, string? model, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(serial) && string.IsNullOrWhiteSpace(model))
            return SmartDetailResult.Failed(ErrorCode.CdiNoMatch, "identity");
        Task<IReadOnlyList<StorageSmartReport>> batch;
        lock (_gate)
        {
            // A stalled driver must not start a new worker for every retry.
            if (_batch is null || _batch.IsCompleted) _batch = Task.Run(source.ReadAll);
            batch = _batch;
        }
        try
        {
            var reports = await batch.WaitAsync(ProtocolOps.SmartDetailServerTimeout, ct).ConfigureAwait(false);
            return Match(reports, serial, model);
        }
        catch (TimeoutException) { return SmartDetailResult.Failed(ErrorCode.CdiTimeout, "timeout"); }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            return SmartDetailResult.Failed(ErrorCode.NotSupported, "smart-unavailable");
        }
    }

    // Keep legacy wire error numbers for installed clients. Never guess between identical disks.
    public static SmartDetailResult Match(IReadOnlyList<StorageSmartReport> reports, string? serial, string? model)
    {
        static bool Same(string? a, string? b) => !string.IsNullOrWhiteSpace(a) &&
            string.Equals(a.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);
        bool bySerial = !string.IsNullOrWhiteSpace(serial);
        var matches = reports.Where(r => r.Info is { } s && r.Outcome == SmartProbeOutcome.Available &&
            s.Bus != StorageBusKind.Usb && (bySerial ? Same(s.SerialNumber, serial) : Same(s.Model, model))).Take(2).ToArray();
        if (matches.Length != 1 || matches[0].Info is not { } info)
            return SmartDetailResult.Failed(ErrorCode.CdiNoMatch, "no-unique-drive");
        if (info.Health == SmartHealthKind.Unknown && matches[0].Attributes.Length == 0)
            return SmartDetailResult.Failed(ErrorCode.NotSupported, "smart-unavailable");
        int? remaining = info.PercentageUsed is { } used ? Math.Clamp(100 - used, 0, 100) : null;
        return SmartDetailResult.Ok(new SmartDetailData(bySerial, info.Model, info.Firmware, info.SerialNumber,
            info.Bus switch { StorageBusKind.Nvme => "NVMe", StorageBusKind.Sata => "SATA", _ => null },
            info.PowerOnHours, info.PowerCycles, info.HostReadBytes, info.HostWrittenBytes, info.TemperatureCelsius,
            info.Health switch { SmartHealthKind.Ok => "Good", SmartHealthKind.Bad => "Bad",
                SmartHealthKind.Warning => "Warning", _ => null },
            null, remaining, info.UnsafeShutdowns, info.MediaErrors, matches[0].Attributes, info.TransferMode));
    }
}
