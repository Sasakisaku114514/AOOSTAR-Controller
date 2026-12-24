using AOOSTAR.Domain;

namespace AOOSTAR.Application.Display;

// A revision identifies the live topology for this process only. Never expose device paths to the renderer.
public sealed record GFlipLayout(int Revision, int X, int Y, int Width, int Height)
{
    public static GFlipLayout? Read(DisplayState? state)
    {
        if (state is not { Topology: TopologyKind.Extended, HasPhysicalExternal: true } ||
            GFlipTouch.Target(state) is not { IsActive: true, IsPrimary: false } panel ||
            !GFlipTouch.SameTarget(BuiltInDisplayResolver.Resolve(state), panel) ||
            state.ActiveTargets.Count(t => t.IsPrimary && t.Bounds.Left == 0 && t.Bounds.Top == 0) != 1)
            return null;
        var hash = new HashCode();
        foreach (var t in state.ActiveTargets.OrderBy(t => t.GdiDeviceName, StringComparer.OrdinalIgnoreCase))
        {
            if (t.Bounds.Width <= 0 || t.Bounds.Height <= 0) return null;
            hash.Add(t.GdiDeviceName);
            hash.Add(t.MonitorDevicePath);
            hash.Add(t.IsPrimary);
            hash.Add(t.Bounds);
        }
        var r = panel.Bounds;
        return new(hash.ToHashCode(), r.Left, r.Top, r.Width, r.Height);
    }

    public bool Accepts(DisplayState state, LayoutOffset offset)
    {
        if (offset.X is < -32768 or > 32767 || offset.Y is < -32768 or > 32767 || Read(state) != this)
            return false;
        var panel = GFlipTouch.Target(state)!;
        var rects = state.ActiveTargets.Select(t => GFlipTouch.SameTarget(t, panel)
            ? new DisplayRect(offset.X, offset.Y, offset.X + Width, offset.Y + Height) : t.Bounds).ToArray();
        // Require a continuous desktop. Corner contact alone leaves the pointer stranded.
        var reached = new HashSet<DisplayRect> { rects[0] };
        var queue = new Queue<DisplayRect>(reached);
        while (queue.TryDequeue(out var a))
        {
            foreach (var b in rects)
            {
                if (a == b) continue;
                int dx = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
                int dy = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
                if (dx > 0 && dy > 0) return false;
                if (((dx == 0 && dy > 0) || (dy == 0 && dx > 0)) && reached.Add(b)) queue.Enqueue(b);
            }
        }
        return reached.Count == rects.Length;
    }
}
