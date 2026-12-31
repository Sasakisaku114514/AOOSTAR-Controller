namespace AOOSTAR.Linux;

// Owned by the GTK thread. Keep just one in-flight read, even across rapid pause/resume.
internal sealed class DesktopSampling(Func<bool, CancellationToken, Task<Snapshot>> read) : IDisposable
{
    private Task<Snapshot>? pending;
    private CancellationTokenSource? request;
    private bool restart;
    private long next;
    internal int IntervalMs { get; set; } = 2000;

    public bool Paused { get; private set; }
    public bool Retrying { get; private set; }
    public bool Resuming { get; private set; }

    public void TogglePause()
    {
        Paused = !Paused;
        request?.Cancel();
        next = 0;
        restart = true;
        Resuming = !Paused;
        Retrying = false;
    }

    public bool Tick(long now, out Snapshot? fresh)
    {
        fresh = null;
        bool changed = false;
        if (pending is { IsCompleted: true })
        {
            // A task can finish just before Cancel, but after the last UI tick.
            if (!request!.IsCancellationRequested)
            {
                Resuming = false;
                Retrying = !pending.IsCompletedSuccessfully;
                if (!Retrying) fresh = pending.Result;
                changed = true;
            }
            if (pending.IsFaulted) _ = pending.Exception;
            request.Dispose();
            request = null;
            pending = null;
        }
        if (!Paused && pending == null && now >= next)
        {
            request = new CancellationTokenSource();
            next = now + IntervalMs;
            pending = read(restart, request.Token);
            restart = false;
        }
        return changed;
    }

    public void Dispose()
    {
        request?.Cancel();
        request?.Dispose();
    }
}
