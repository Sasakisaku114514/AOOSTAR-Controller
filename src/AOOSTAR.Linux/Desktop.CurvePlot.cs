using static AOOSTAR.Linux.Gtk;

namespace AOOSTAR.Linux;

internal readonly record struct CurvePlot(int Width, int Height, int Start = 30)
{
    internal const int Left = 54, Right = 25, Top = 14, Bottom = 34;
    private double SpanX => Width - Left - Right;
    private double SpanY => Height - Top - Bottom;
    internal double X(double celsius) => Left + SpanX * (celsius - Start) / (100 - Start);
    internal double Y(double duty) => Top + SpanY * (100 - duty) / 100;
    internal double Temperature(double x) => Start + (x - Left) * (100 - Start) / SpanX;
    internal static int Origin(int[] points) => Math.Min(30, points[0] / 10 * 10);

    internal int Hit(int[] points, double x, double y)
    {
        int best = -1;
        double radiusSquared = 14 * 14;
        for (int i = 0; i < points.Length; i += 2)
        {
            double dx = x - X(points[i]), dy = y - Y(points[i + 1]);
            double distance = dx * dx + dy * dy;
            if (distance >= radiusSquared) continue;
            radiusSquared = distance;
            best = i / 2;
        }
        return best == points.Length / 2 - 1 ? -1 : best;
    }

    internal bool Move(int[] points, int index, double x, double y)
    {
        if (index < 0 || index >= points.Length / 2 - 1 || SpanX <= 0 || SpanY <= 0) return false;
        int i = index * 2;
        int t = (int)Math.Round(Temperature(x));
        int d = (int)Math.Round(100 - (y - Top) * 100 / SpanY);
        var bounds = CurveRange.For(points, index);
        int previousTemp = points[i], previousDuty = points[i + 1];
        points[i] = Math.Clamp(t, bounds.MinTemp, bounds.MaxTemp);
        bounds = CurveRange.For(points, index);
        points[i + 1] = Math.Clamp(d, bounds.MinDuty, bounds.MaxDuty);
        return points[i] != previousTemp || points[i + 1] != previousDuty;
    }
}

internal sealed partial class Desktop
{
    private void EnableCurveDrag(nint area)
    {
        const int pointerMotion = 1 << 2, buttonPress = 1 << 8, buttonRelease = 1 << 9;
        const uint primaryButton = 1 << 8;
        const int leave = 1 << 13;
        gtk_widget_add_events(area, pointerMotion | buttonPress | buttonRelease | leave);
        CurvePlot Plot() => new(gtk_widget_get_allocated_width(area), gtk_widget_get_allocated_height(area), CurvePlot.Origin(ShownCurve()));
        gtk_widget_set_can_focus(area, 1);
        int[]? before = null;
        int drag = -1;
        Bind("key-press-event", (_, evt, _) =>
        {
            if (!Editable() || gdk_event_get_keyval(evt, out var key) == 0) return 0;
            if (drag >= 0)
            {
                if (key == 0xff1b && before != null)
                {
                    draft = before;
                    before = null;
                    drag = -1;
                    Render();
                }
                return 1;
            }
            if (gdk_event_get_state(evt, out uint state) != 0 && (state & 4) != 0 && key is 0x7a or 0x79)
            {
                StepHistory(key == 0x79);
                return 1;
            }
            switch (key)
            {
                case 0xff51: Nudge(-1, 0); break;
                case 0xff53: Nudge(1, 0); break;
                case 0xff52: Nudge(0, 1); break;
                case 0xff54: Nudge(0, -1); break;
                case 0xffff: ChangeCount(false); break;
                default: return 0;
            }
            return 1;
        });
        double offsetX = 0, offsetY = 0;
        bool Editable() => editingFan && pending == null && !profilesOpen && page == "cooling" && control != null;
        Bind("button-press-event", (_, evt, _) =>
        {
            drag = -1;
            if (!Editable() || gdk_event_get_button(evt, out var button) == 0 || button != 1 ||
                gdk_event_get_coords(evt, out var x, out var y) == 0) return 0;
            var plot = Plot();
            drag = plot.Hit(draft, x, y);
            if (drag < 0) return 0;
            offsetX = plot.X(draft[2 * drag]) - x;
            offsetY = plot.Y(draft[2 * drag + 1]) - y;
            gtk_widget_grab_focus(area);
            before = [.. draft];
            EditPoint(drag);
            return 1;
        });
        Bind("leave-notify-event", (_, _, _) =>
        {
            if (hoverTemperature != null) { hoverTemperature = null; Render(); }
            return 0;
        });
        Bind("motion-notify-event", (_, evt, _) =>
        {
            if (!editingFan && gdk_event_get_coords(evt, out double mouseX, out _) != 0)
            {
                var plot = Plot();
                double? hover = mouseX >= CurvePlot.Left && mouseX <= plot.Width - CurvePlot.Right
                    ? Math.Round(plot.Temperature(mouseX), 1) : null;
                if (hover != hoverTemperature) { hoverTemperature = hover; Render(); }
            }
            if (drag < 0) return 0;
            if (!Editable() || gdk_event_get_state(evt, out uint state) == 0 || (state & primaryButton) == 0)
            {
                drag = -1;
                return 0;
            }
            if (gdk_event_get_coords(evt, out var x, out var y) != 0 &&
                Plot().Move(draft, drag, x + offsetX, y + offsetY)) EditPoint(drag);
            return 1;
        });
        Bind("button-release-event", (_, evt, _) =>
        {
            if (drag < 0 || gdk_event_get_button(evt, out var button) == 0 || button != 1) return 0;
            if (before != null && Editable()) changes.Record(before, draft, drag);
            before = null;
            drag = -1;
            Render();
            return 1;
        });

        void Bind(string name, Gtk.EventHandler handler)
        {
            signals.Add(handler);
            ConnectEvent(area, name, handler, 0, 0, 0);
        }
    }
}
