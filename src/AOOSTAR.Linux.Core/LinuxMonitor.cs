using System.Reflection;

namespace AOOSTAR.Linux;

/// <summary>Filesystem capacity for / in bytes. Reserved blocks affect available space.</summary>
public sealed record VolumeSpace(long TotalBytes, long UsedBytes, long AvailableBytes)
{
    internal static VolumeSpace? FromCounters(long total, long free, long available) =>
        total > 0 && free >= 0 && free <= total && available >= 0 && available <= free
            ? new(total, total - free, available) : null;

    internal static VolumeSpace? ReadRoot()
    {
        try
        {
            var root = new DriveInfo("/");
            return FromCounters(root.TotalSize, root.TotalFreeSpace, root.AvailableFreeSpace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}

/// <summary>One read-only sampler per consumer. Reuse it for CPU deltas across samples.</summary>
public sealed class LinuxMonitor
{
    private readonly Probe probe;
    private readonly SemaphoreSlim sampling = new(1, 1);
    private bool primed;

    public static string Version { get; } =
        typeof(LinuxMonitor).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    public LinuxMonitor()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Requires Linux procfs and sysfs.");
        probe = new Probe(new LinuxFiles("/"), VolumeSpace.ReadRoot);
    }

    internal LinuxMonitor(Probe probe) => this.probe = probe;

    /// <summary>The first reading waits 350 ms for a CPU baseline. No timer runs between calls.</summary>
    public Task<Snapshot> ReadAsync(CancellationToken cancellationToken = default) =>
        ReadAsync(false, cancellationToken);

    /// <summary>Set restartInterval after a pause to exclude the time spent paused.</summary>
    public async Task<Snapshot> ReadAsync(bool restartInterval, CancellationToken cancellationToken)
    {
        await sampling.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!primed || restartInterval)
            {
                await Task.Run(probe.CpuUsage, cancellationToken).ConfigureAwait(false);
                await Task.Delay(350, cancellationToken).ConfigureAwait(false);
            }
            var result = await Task.Run(() => probe.Sample(cancellationToken), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            primed = true;
            return result;
        }
        catch
        {
            primed = false;
            throw;
        }
        finally { sampling.Release(); }
    }
}
