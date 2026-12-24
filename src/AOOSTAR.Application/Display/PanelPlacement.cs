namespace AOOSTAR.Application.Display;

// Separate from an explicit layout preference. Windows can omit the inactive
// panel entirely, so validate the pair after expansion, before planning positions.
public sealed record PanelPlacement(
    string PanelPath, string PrimaryPath, int PanelWidth, int PanelHeight,
    int PrimaryWidth, int PrimaryHeight, int X, int Y)
{
    internal static PanelPlacement? Capture(DisplayState state, DisplayTarget panel, DisplayTarget primary)
    {
        if (state.ActiveTargets.Count != 2 || !panel.IsActive || panel.IsPrimary ||
            !primary.IsActive || !primary.IsPrimary || primary.IsInternal ||
            primary.Bounds.Left != 0 || primary.Bounds.Top != 0 ||
            string.IsNullOrWhiteSpace(panel.MonitorDevicePath) ||
            string.IsNullOrWhiteSpace(primary.MonitorDevicePath) ||
            !state.PhysicalExternalTargets.Any(t => GFlipTouch.SameTarget(t, primary)) ||
            !GFlipTouch.SameTarget(GFlipTouch.Target(state), panel)) return null;

        var p = panel.Bounds;
        var e = primary.Bounds;
        var snapshot = new PanelPlacement(panel.MonitorDevicePath, primary.MonitorDevicePath,
            p.Width, p.Height, e.Width, e.Height, p.Left, p.Top);
        return snapshot.Adjacent() ? snapshot : null;
    }

    private bool Adjacent()
    {
        if (PanelWidth <= 0 || PanelHeight <= 0 || PrimaryWidth <= 0 || PrimaryHeight <= 0) return false;
        long right = (long)X + PanelWidth, bottom = (long)Y + PanelHeight;
        return ((right == 0 || X == PrimaryWidth) && Y < PrimaryHeight && bottom > 0)
            || ((bottom == 0 || Y == PrimaryHeight) && X < PrimaryWidth && right > 0);
    }

    internal LayoutOffset? Resolve(DisplayState state, DisplayTarget panel, DisplayTarget primary)
    {
        if (!Adjacent() || state.ActiveTargets.Count != 2 || !primary.IsPrimary || panel.IsPrimary ||
            !primary.IsActive || primary.IsInternal || primary.Bounds.Left != 0 || primary.Bounds.Top != 0 ||
            !state.PhysicalExternalTargets.Any(t => GFlipTouch.SameTarget(t, primary)) ||
            !GFlipTouch.SameTarget(GFlipTouch.Target(state), panel) ||
            !string.Equals(PanelPath, panel.MonitorDevicePath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(PrimaryPath, primary.MonitorDevicePath, StringComparison.OrdinalIgnoreCase) ||
            panel.Bounds.Width != PanelWidth || panel.Bounds.Height != PanelHeight ||
            primary.Bounds.Width != PrimaryWidth || primary.Bounds.Height != PrimaryHeight) return null;
        return new LayoutOffset(X, Y);
    }
}
