using System.Runtime.InteropServices;

namespace AOOSTAR.Linux;

internal sealed class DashboardArt(nint cr, int width, int height)
{
    private const string Lib = "libcairo.so.2";
    [DllImport(Lib)] private static extern void cairo_set_source_rgba(nint cr, double r, double g, double b, double a);
    [DllImport(Lib)] private static extern void cairo_move_to(nint cr, double x, double y);
    [DllImport(Lib)] private static extern void cairo_line_to(nint cr, double x, double y);
    [DllImport(Lib)] private static extern void cairo_arc(nint cr, double x, double y, double radius, double from, double to);
    [DllImport(Lib)] private static extern void cairo_set_line_width(nint cr, double size);
    [DllImport(Lib)] private static extern void cairo_stroke(nint cr);
    [DllImport(Lib)] private static extern void cairo_fill(nint cr);
    [DllImport(Lib)] private static extern void cairo_fill_preserve(nint cr);
    [DllImport(Lib)] private static extern void cairo_paint(nint cr);
    [DllImport(Lib)] private static extern void cairo_clip(nint cr);
    [DllImport(Lib)] private static extern void cairo_close_path(nint cr);
    [DllImport(Lib)] private static extern nint cairo_pattern_create_linear(double x, double y, double endX, double endY);
    [DllImport(Lib)] private static extern void cairo_pattern_add_color_stop_rgba(nint p, double stop, double r, double g, double b, double a);
    [DllImport(Lib)] private static extern void cairo_set_source(nint cr, nint pattern);
    [DllImport(Lib)] private static extern void cairo_pattern_destroy(nint pattern);

    private void Color(int c, double a = 1) =>
        cairo_set_source_rgba(cr, (c >> 16) / 255d, ((c >> 8) & 255) / 255d, (c & 255) / 255d, a);

    private void Path(params (double X, double Y)[] points)
    {
        cairo_move_to(cr, points[0].X, points[0].Y);
        for (int i = 1; i < points.Length; i++) cairo_line_to(cr, points[i].X, points[i].Y);
    }

    private void Line(int color, double size, params (double, double)[] points)
    {
        Color(color);
        Path(points);
        cairo_set_line_width(cr, size);
        cairo_stroke(cr);
    }

    private void Dot(double x, double y, double radius, int color, double alpha = 1)
    {
        Color(color, alpha);
        cairo_arc(cr, x, y, radius, 0, Math.Tau);
        cairo_fill(cr);
    }

    public void Ring(double? used, bool light, int? color = null)
    {
        double cx = width * .5, cy = height * .5, r = Math.Min(cx, cy) - 7;
        if (r <= 0) return;
        cairo_set_line_width(cr, 10);
        Color(light ? 0xdfe8f3 : 0x233141);
        cairo_arc(cr, cx, cy, r, 0, Math.Tau);
        cairo_stroke(cr);
        Color(color ?? (light ? 0x7453cc : 0xaa94ff));
        cairo_arc(cr, cx, cy, r, -Math.PI / 2, Math.Clamp(used ?? 0, 0, 1) * Math.Tau - Math.PI / 2);
        cairo_stroke(cr);
    }

    public void History(IReadOnlyList<double?> samples, bool light, double scale = 100)
    {
        int ink = light ? 0x00867f : 0x49e5db;
        double bottom = height - 6;
        for (int i = 0; i <= 3; i++)
        {
            double y = 6 + (bottom - 6) * i / 3;
            Line(light ? 0xdce5ed : 0x253243, 1, (0, y), (width, y));
        }
        var points = new List<(double X, double Y)>();
        for (int i = 0; i < samples.Count; i++)
        {
            if (samples[i] is double value)
                points.Add((width - 7 - (samples.Count - 1 - i) * (width - 14d) / Math.Max(1, samples.Count - 1),
                    bottom - (bottom - 6) * Math.Clamp(value / scale, 0, 1)));
            if (i + 1 < samples.Count && samples[i + 1] != null) continue;
            if (points.Count == 0) continue;
            if (points.Count > 1)
            {
                var line = points.ToArray();
                Path(line);
                cairo_line_to(cr, points[^1].X, bottom);
                cairo_line_to(cr, points[0].X, bottom);
                var gradient = cairo_pattern_create_linear(0, points.Min(p => p.Y), 0, bottom);
                cairo_pattern_add_color_stop_rgba(gradient, 0, .19, .83, .79, .34);
                cairo_pattern_add_color_stop_rgba(gradient, 1, .19, .83, .79, .01);
                cairo_set_source(cr, gradient);
                cairo_fill(cr);
                cairo_pattern_destroy(gradient);
                Line(ink, 2, line);
            }
            if (i + 1 == samples.Count || points.Count == 1)
            {
                var (x, y) = points[^1];
                Dot(x, y, 7, ink, .18);
                Dot(x, y, 3.5, ink);
            }
            points.Clear();
        }
    }

    [DllImport(Lib)] private static extern void cairo_set_font_size(nint cr, double size);
    [DllImport(Lib)] private static extern void cairo_show_text(nint cr, string text);

    public void Curve(int[] points, int selected, bool light, double? temperature)
    {
        if (height < 60 || width < 120) return;
        int start = CurvePlot.Origin(points);
        var plot = new CurvePlot(width, height, start);
        int accent = light ? 0x007d77 : 0x4be3dc;
        int grid = light ? 0xd7e3ec : 0x273647;
        int muted = light ? 0x56687c : 0x9db1c7;
        int violet = light ? 0x6949b3 : 0xb19aff;
        double bottom = plot.Y(0);
        void Label(double x, double y, string value)
        {
            Color(muted);
            cairo_move_to(cr, x, y);
            cairo_show_text(cr, value);
        }
        cairo_set_font_size(cr, width < 650 ? 11 : 13);
        for (int d = 0; d <= 100; d += 20)
        {
            var y = plot.Y(d);
            Line(grid, 1, (plot.X(start), y), (plot.X(100), y));
            Label(42 - (d.ToString().Length * 8 + 12), y + 4, $"{d}%");
        }
        for (int t = start; t <= 100; t += 10)
        {
            var x = plot.X(t);
            Line(grid, 1, (x, plot.Y(100)), (x, bottom));
            Label(x - (t == 100 ? 16 : 11), bottom + 22, $"{t}°");
        }
        var dots = points.Chunk(2).Select(p => (X: plot.X(p[0]), Y: plot.Y(p[1]))).ToArray();
        Path(dots);
        cairo_line_to(cr, dots[^1].X, bottom);
        cairo_line_to(cr, dots[0].X, bottom);
        var gradient = cairo_pattern_create_linear(0, plot.Y(100), 0, bottom);
        cairo_pattern_add_color_stop_rgba(gradient, 0, .25, .86, .82, .33);
        cairo_pattern_add_color_stop_rgba(gradient, 1, .25, .86, .82, .02);
        cairo_set_source(cr, gradient);
        cairo_fill(cr);
        cairo_pattern_destroy(gradient);
        Line(accent, 2.8, dots);
        if (temperature is double temp && double.IsFinite(temp))
        {
            double x = plot.X(Math.Clamp(temp, start, 100));
            for (double y = plot.Y(100); y < bottom; y += 8)
                Line(violet, 1.3, (x, y), (x, Math.Min(y + 4, bottom)));
        }
        for (int i = 0; i < dots.Length; i++)
        {
            var (x, y) = dots[i];
            if (selected == i) Dot(x, y, 13, accent, .3);
            Dot(x, y, selected == i ? 9 : 7.8, accent);
            if (selected != i) Dot(x, y, 5.5, light ? 0xffffff : 0x101a26);
        }
    }

    // Use the Windows dashboard's isometric projection in the available GTK allocation.
    public void Chip()
    {
        var w = width;
        var h = height;
        double k = Math.Min(h / 204d, w / 970d), x = w * .76, y = h * .47;
        if (k <= 0) return;
        const double corner = 16;
        cairo_arc(cr, w - corner, corner, corner, -Math.PI / 2, 0);
        cairo_arc(cr, w - corner, h - corner, corner, 0, Math.PI / 2);
        cairo_arc(cr, corner, h - corner, corner, Math.PI / 2, Math.PI);
        cairo_arc(cr, corner, corner, corner, Math.PI, Math.PI * 1.5);
        cairo_clip(cr);
        Color(0x102839);
        cairo_paint(cr);

        (double X, double Y) Q(double u, double v, double z = 0) =>
            (x + (u - v) * 1.27 * k, y + ((u + v) * .55 - z) * k);
        void Plane(double s, double z, int fill, int edge)
        {
            Path(Q(-s, -s, z), Q(s, -s, z), Q(s, s, z), Q(-s, s, z));
            cairo_close_path(cr);
            Color(fill);
            cairo_fill_preserve(cr);
            Color(edge);
            cairo_set_line_width(cr, 1);
            cairo_stroke(cr);
        }
        for (int i = 0; i < 17; i++)
        {
            int d = (i - 8) * 13;
            int color = i % 4 == 0 ? 0x276373 : 0x1c4255;
            for (int sign = -1; sign <= 1; sign += 2)
            {
                int bend = sign * (100 + (17 * i % 9) * 6);
                var node = Q(d, bend);
                Line(color, 1, Q(d, sign * 65), node, Q(d - 30, bend + sign * 25), Q(d - 30, sign * 230));
                Dot(node.X, node.Y, 2 * k, color);
                Line(color, 1, Q(sign * 65, d), Q(sign * 250, d));
            }
        }
        var fade = cairo_pattern_create_linear(w * .45, 0, w * .64, 0);
        cairo_pattern_add_color_stop_rgba(fade, 0, 16 / 255d, 40 / 255d, 57 / 255d, 1);
        cairo_pattern_add_color_stop_rgba(fade, 1, 16 / 255d, 40 / 255d, 57 / 255d, 0);
        cairo_set_source(cr, fade);
        Path((0, 0), (w, 0), (w, h), (0, h));
        cairo_fill(cr);
        cairo_pattern_destroy(fade);
        Plane(79, -12, 0x091b28, 0x091b28);
        for (int z = -10; z < 9; z++)
        {
            int color = z switch { < -6 => 0x145d73, < -4 => 0x4de4df, < 1 => 0x0d2435, _ => 0x23526b };
            Plane(74, z, color, color);
        }
        Plane(74, 9, 0x123141, 0x4d9aa6);
        for (int d = -56; d <= 56; d += 7)
            for (int sign = -1; sign <= 1; sign += 2)
            {
                Line(0x62c0c6, 2 * k, Q(d, sign * 60, 10), Q(d, sign * 68, 10));
                Line(0x62c0c6, 2 * k, Q(sign * 60, d, 10), Q(sign * 68, d, 10));
            }
        for (int z = 10; z < 19; z++) Plane(54, z, 0x0d1b2a, 0x18394f);
        Plane(54, 19, 0x23475d, 0x81def1);
        Plane(49, 19, 0x16384c, 0x437485);
        for (int s = -1; s <= 1; s += 2)
        {
            Color(0x54e4e1);
            Path(Q(0, 25, 20), Q(22 * s, -8, 20), Q(21 * s, -24, 20), Q(9 * s, -2, 20));
            cairo_fill(cr);
        }
        Color(0x54e4e1);
        Path(Q(0, 19, 20), Q(6, 0, 20), Q(0, -23, 20), Q(-6, 0, 20));
        cairo_fill(cr);
    }

    private static int PowerAccent(int id, bool light) => id switch
    {
        0 => light ? 0x266bcc : 0x70adff,
        2 => light ? 0x7149c2 : 0xae90ff,
        _ => light ? 0x007e77 : 0x53e4de
    };

    public void PowerIcon(int id, bool light)
    {
        int ink = PowerAccent(id, light);
        if (id == 3)
        {
            Line(ink, 1.8, (2, 24), (3, 18), (17, 4), (19, 4), (22, 7), (22, 9), (8, 23), (2, 24));
            Line(ink, 1.8, (14, 7), (19, 12));
            return;
        }
        for (int i = 0; i < 3; ++i)
        {
            int color = i <= id ? ink : light ? 0xcad6e4 : 0x263548;
            double x = 3.5 + 8.5 * i, top = 18.5 - 7 * i;
            Line(color, 5, (x, top), (x, 22.5));
            Dot(x, top, 2.5, color);
            Dot(x, 22.5, 2.5, color);
        }
    }

    public void PowerTick(int id, bool light) =>
        Line(PowerAccent(id, light), 1.9, (1, 9), (5.5, 13.5), (15, 4));

    public void PowerSwitch(bool enabled, bool light)
    {
        int track = enabled ? PowerAccent(1, light) : light ? 0x8da0b7 : 0x263548;
        Line(track, 30, (15, 15), (41, 15));
        Dot(15, 15, 15, track);
        Dot(41, 15, 15, track);
        Dot(enabled ? 41 : 15, 15, 11.5, enabled && !light ? 0x0b1018 : 0xf3f8ff);
    }

    public void Icon(string name, int ink)
    {
        void Stroke(params (double, double)[] points) => Line(ink, 1.5, points);
        switch (name)
        {
            case "overview":
                Stroke((2, 9), (10, 1), (18, 9), (18, 18), (12, 18), (12, 12), (8, 12), (8, 18), (2, 18), (2, 9));
                break;
            case "performance":
                Stroke((2, 10), (6, 10), (8, 5), (12, 15), (14, 10), (18, 10));
                Stroke((2, 2), (18, 2), (18, 18), (2, 18), (2, 2));
                break;
            case "storage":
                Stroke((1, 6), (19, 6), (19, 14), (1, 14), (1, 6));
                Dot(15, 10, 1.2, ink);
                break;
            case "cooling":
                Stroke((1, 6), (10, 1), (19, 6), (10, 11), (1, 6));
                Stroke((1, 10), (10, 15), (19, 10));
                Stroke((1, 14), (10, 19), (19, 14));
                break;
            case "power":
                Stroke((7, 1), (15, 1), (12, 8), (17, 8), (6, 19), (9, 11), (4, 11), (7, 1));
                break;
            case "settings":
                for (int i = 0; i < 3; i++)
                {
                    int x = i == 1 ? 13 : 7;
                    int y = i * 6 + 4;
                    Stroke((1, y), (19, y));
                    Dot(x, y, 2.5, ink);
                }
                break;
            default:
                Stroke((1, 2), (19, 2), (19, 14), (1, 14), (1, 2));
                Stroke((10, 14), (10, 18));
                Stroke((5, 18), (15, 18));
                break;
        }
    }
}
