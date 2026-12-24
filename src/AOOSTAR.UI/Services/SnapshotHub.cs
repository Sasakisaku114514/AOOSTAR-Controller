using AOOSTAR.UI.Services.Ipc;

namespace AOOSTAR.UI.Services;

/// <summary>
/// 最近一次成功快照的单一广播点（M13-C）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要它</b>：<c>ReadAsync</c> 是"发一条 <c>sense.read</c> 请求"，<b>不是</b>缓存。
/// 每个消费者各读一次，就是每拍多一条 IPC；而服务端读设备是串行的，第二条请求只会把第一条排队。
/// 主窗口的悬浮框要的是<b>同一帧</b>数据，不是"另一条独立请求碰巧读到的数"。
/// </para>
/// <para>
/// <b>为什么不与页面共用同一条读法</b>：各页视图模型有自己的"当前页才取数"节拍，
/// 把它们改成读 hub 会把一整片页面的数据流重排（回归面远大于本批要交付的东西）。
/// 因此写入口只有后台采样器一处（它本来就是"独立于当前页"的唯一稳定拍源），
/// 页面维持现状，悬浮框只读这里。
/// </para>
/// <para>
/// <b><see cref="PublishAt"/> 是单调时间（<c>Environment.TickCount64</c>）</b>：
/// <see cref="SensorSnapshot"/> 本身不带时间戳。读失败时 <see cref="Last"/> 不会被覆盖，
/// 没有年龄判据的话悬浮框会永远显示十分钟前那一帧——而且看起来完全正常。
/// </para>
/// </remarks>
internal sealed class SnapshotHub
{
    /// <summary>最近一次成功快照；从未成功读过时为 <c>null</c>。</summary>
    public SensorSnapshot? Last { get; private set; }

    /// <summary>
    /// <see cref="Last"/> 的发布时刻（<c>Environment.TickCount64</c> 毫秒）。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="Last"/> 成对更新：单独读其中一个都会读到"上一帧的数 + 这一帧的时间"。
    /// </remarks>
    public long PublishAt { get; private set; }

    /// <summary>新快照到达（同一线程内同步回调；订阅方自行切到 UI 线程）。</summary>
    public event EventHandler<SensorSnapshot>? Updated;

    public void Invalidate() => Last = null;

    // All consumers run on the UI dispatcher. Keep the device timestamp, including
    // when a new service frame contains values retained from an older sample.
    internal static SensorSnapshot Current(SensorSnapshot frame, DateTimeOffset now, int interval)
    {
        AOOSTAR.Application.Protocol.ReadingDto[]? filtered = null;
        for (int i = 0; i < frame.Readings.Count; i++)
        {
            var r = frame.Readings[i];
            if (r.Value == null || DesktopHost.Valid(r, now, interval)) continue;
            filtered ??= frame.Readings.ToArray();
            filtered[i] = r with { Value = null };
        }
        return filtered == null ? frame : frame with { Readings = filtered };
    }

    internal sealed class FanSource(SnapshotHub hub, Func<int> interval) : ISensorSnapshotSource
    {
        public Task<UiReadResult<SensorSnapshot>> ReadAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            int ms = interval();
            return Task.FromResult(hub.Last is { } frame &&
                Environment.TickCount64 - hub.PublishAt <= Math.Clamp(ms, 1000, 5000) * 3
                ? UiReadResult<SensorSnapshot>.Ok(Current(frame, DateTimeOffset.UtcNow, ms))
                : UiReadResult<SensorSnapshot>.NotConnected);
        }
    }

    /// <summary>
    /// 发布一帧。
    /// </summary>
    /// <param name="snapshot">本拍成功的快照。</param>
    /// <param name="at">发布时刻（<c>Environment.TickCount64</c> 毫秒）。</param>
    /// <remarks>
    /// <paramref name="at"/> 由调用方传入而不是在这里取时钟：后台采样器与本方法若各取一次，
    /// 两次之间可能跨过一整拍，年龄判据会凭空白多算 1 s 的开销。
    /// </remarks>
    public void Publish(SensorSnapshot snapshot, long at)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        Last = snapshot;
        PublishAt = at;
        Updated?.Invoke(this, snapshot);
    }
}
