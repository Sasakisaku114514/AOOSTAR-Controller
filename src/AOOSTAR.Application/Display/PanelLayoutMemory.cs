using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AOOSTAR.Application.Display;

// Windows can renumber DISPLAYn and translate the whole desktop when the primary changes.
// Persist an edge on a physical monitor, never its desktop coordinates or raw device path.
public sealed class PanelLayoutMemory
{
    private const int Capacity = 24;
    private enum Edge { Bottom, Top, Right, Left }
    private sealed record Dock(string Group, string Primary, string Anchor, Edge Edge, int Along, int Span, int PanelSpan);
    private sealed record Monitor(string Id, DisplayRect Bounds, bool Primary);
    private sealed record Desktop(string Group, Monitor[] Screens, GFlipLayout Panel)
    {
        public string Primary => Screens[0].Id;

        public static Desktop? Read(DisplayState state)
        {
            if (GFlipLayout.Read(state) is not { } panel || GFlipTouch.Target(state) is not { } target ||
                state.ActiveTargets.Count(t => t.IsPrimary) != 1) return null;

            var monitors = new List<Monitor>();
            foreach (var t in state.ActiveTargets)
            {
                if (GFlipTouch.SameTarget(t, target)) continue;
                if (!t.IsActive || t.IsInternal || string.IsNullOrWhiteSpace(t.MonitorDevicePath) ||
                    !state.PhysicalExternalTargets.Any(p => GFlipTouch.SameTarget(p, t))) return null;
                monitors.Add(new Monitor(IdOf(t.MonitorDevicePath.Trim().ToUpperInvariant()), t.Bounds, t.IsPrimary));
            }
            var ids = monitors.Select(m => m.Id).Order(StringComparer.Ordinal).ToArray();
            if (ids.Length == 0 || ids.Distinct().Count() != ids.Length) return null;
            return new Desktop(IdOf(string.Concat(ids)), monitors.OrderByDescending(m => m.Primary)
                .ThenBy(m => m.Id, StringComparer.Ordinal).ToArray(), panel);
        }

        private static string IdOf(string value) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

        public bool SameEnvironment(Desktop other) =>
            Panel.Width == other.Panel.Width && Panel.Height == other.Panel.Height &&
            Screens.SequenceEqual(other.Screens);

        public Dock? Capture()
        {
            var p = Panel;
            foreach (var m in Screens)
            {
                var b = m.Bounds;
                if (p.X < b.Right && p.X + p.Width > b.Left && (p.Y == b.Bottom || p.Y + p.Height == b.Top))
                    return new(Group, Primary, m.Id, p.Y == b.Bottom ? Edge.Bottom : Edge.Top,
                        p.X - b.Left, b.Width, p.Width);
                if (p.Y < b.Bottom && p.Y + p.Height > b.Top && (p.X == b.Right || p.X + p.Width == b.Left))
                    return new(Group, Primary, m.Id, p.X == b.Right ? Edge.Right : Edge.Left,
                        p.Y - b.Top, b.Height, p.Height);
            }
            return null;
        }

        public IEnumerable<LayoutOffset> Candidates(Dock dock)
        {
            var anchor = dock.Anchor == dock.Primary ? Primary : dock.Anchor;
            foreach (var m in Screens.OrderByDescending(m => m.Id == anchor))
            {
                var b = m.Bounds;
                foreach (var edge in Enum.GetValues<Edge>().OrderByDescending(e => e == dock.Edge))
                {
                    bool horizontal = edge is Edge.Bottom or Edge.Top;
                    int span = horizontal ? b.Width : b.Height;
                    int size = horizontal ? Panel.Width : Panel.Height;
                    int center = (span - size) / 2;
                    int preferred = dock.Edge != edge ? center : Align(dock, span, size);
                    foreach (int along in new[] { preferred, center, 0, span - size }.Distinct())
                    {
                        yield return edge switch
                        {
                            Edge.Top => new(b.Left + along, b.Top - Panel.Height),
                            Edge.Bottom => new(b.Left + along, b.Bottom),
                            Edge.Left => new(b.Left - Panel.Width, b.Top + along),
                            _ => new(b.Right, b.Top + along)
                        };
                    }
                }
            }
        }

        private static int Align(Dock dock, int span, int size)
        {
            int travel = dock.Span - dock.PanelSpan;
            if (span == dock.Span && size == dock.PanelSpan) return dock.Along;
            if (dock.Along == travel / 2) return (span - size) / 2;
            if (dock.Along == 0) return 0;
            if (dock.Along == travel) return span - size;
            return (int)Math.Round((dock.Along + dock.PanelSpan / 2.0) / dock.Span * span - size / 2.0);
        }
    }

    private readonly List<Dock> _saved = [];
    public bool HasEntries => _saved.Count > 0;

    public PanelLayoutMemory(string? saved = null)
    {
        if (saved is not { Length: > 0 and <= 32768 }) return;
        try
        {
            var docks = JsonSerializer.Deserialize<Dock?[]>(saved);
            if (docks is null) return;
            foreach (var d in docks.Take(Capacity))
            {
                if (d is { Group.Length: 64, Anchor.Length: 64, Primary.Length: 64, Span: > 0 and <= 65536,
                    PanelSpan: > 0 and <= 65536 } && Enum.IsDefined(d.Edge) &&
                    d.Along < d.Span && d.Along > -d.PanelSpan)
                    _saved.Add(d);
            }
        }
        catch (JsonException) { }
    }

    public string Serialize() => JsonSerializer.Serialize(_saved);

    public bool Remember(DisplayState state, bool automatic = false)
    {
        if (Desktop.Read(state) is not { } desktop || desktop.Capture() is not { } dock ||
            !desktop.Panel.Accepts(state, new(desktop.Panel.X, desktop.Panel.Y))) return false;
        _sample = desktop.Panel;
        _settled = desktop;
        // A temporarily blocked edge or a change in resolution must not erase the user's dock.
        if (automatic)
            dock = _saved.FirstOrDefault(d => d.Group == dock.Group && d.Primary == dock.Primary) ?? dock;
        if (_saved.FirstOrDefault() == dock) return false;
        _saved.RemoveAll(d => d.Group == dock.Group && d.Primary == dock.Primary);
        _saved.Insert(0, dock);
        if (_saved.Count > Capacity) _saved.RemoveAt(Capacity);
        return true;
    }

    public LayoutOffset? Resolve(DisplayState state) =>
        Desktop.Read(state) is { } desktop ? Resolve(state, desktop) : null;

    private LayoutOffset? Resolve(DisplayState state, Desktop desktop)
    {
        var dock = _saved.FirstOrDefault(d => d.Group == desktop.Group && d.Primary == desktop.Primary)
            ?? _saved.FirstOrDefault(d => d.Group == desktop.Group)
            ?? _saved.FirstOrDefault();
        if (dock == null) return null;
        foreach (var candidate in desktop.Candidates(dock))
            if (desktop.Panel.Accepts(state, candidate)) return candidate;
        return null;
    }

    private Desktop? _settled;
    private GFlipLayout? _sample;
    private long _sampleAt;
    public bool EnvironmentChanged { get; private set; }
    public bool Settling => _sample != null && _sample != _settled?.Panel;

    public void Reset()
    {
        _sample = null;
        _settled = null;
    }

    // Ignore short-lived intermediate desktops and Windows notifications from our own move.
    // A position-only edit on an unchanged desktop belongs to the user.
    public bool Observe(DisplayState state, long now, out LayoutOffset? move)
    {
        move = null;
        if (Desktop.Read(state) is not { } desktop)
        {
            Reset();
            return false;
        }
        if (_sample != desktop.Panel)
        {
            _sample = desktop.Panel;
            _sampleAt = now;
            return false;
        }
        if (now - _sampleAt < 1000 || _settled?.Panel == desktop.Panel) return false;
        var previous = _settled;
        _settled = desktop;
        EnvironmentChanged = previous == null || !desktop.SameEnvironment(previous);
        if (EnvironmentChanged)
        {
            var desired = Resolve(state, desktop);
            if (desired is { } offset && offset != new LayoutOffset(desktop.Panel.X, desktop.Panel.Y))
                move = offset;
        }
        return true;
    }
}
