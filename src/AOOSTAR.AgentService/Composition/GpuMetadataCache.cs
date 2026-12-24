namespace AOOSTAR.AgentService.Composition;

/// <summary>显卡附加信息慢查不阻塞温控采样。冷启动返回空，刷新期间只读上一张完整表。</summary>
internal sealed class GpuMetadataCache<T>(Func<Dictionary<string, T>> build, TimeProvider? time = null)
{
    private readonly TimeProvider _clock = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private Dictionary<string, T> _map = new(StringComparer.Ordinal);
    private long? _completedAt;
    private bool _refreshing;

    public Dictionary<string, T> Snapshot()
    {
        lock (_gate)
        {
            if (!_refreshing && (_completedAt is not { } at || _clock.GetElapsedTime(at) >= TimeSpan.FromMinutes(1)))
            {
                _refreshing = true;
                _ = Task.Run(Refresh);
            }

            return _map;
        }
    }

    private void Refresh()
    {
        Dictionary<string, T>? next = null;
        try
        {
            next = build();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning("GPU metadata: {0}", ex.GetType().Name);
        }
        finally
        {
            lock (_gate)
            {
                if (next is not null) _map = next;
                _completedAt = _clock.GetTimestamp();
                _refreshing = false;
            }
        }
    }
}
