using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AOOSTAR.Domain;
using AOOSTAR.UI.Services.Ipc;
using AOOSTAR.UI.ViewModels;
using static AOOSTAR.Adapters.UsbPanel.PanelProtocol;

namespace AOOSTAR.UI.Services;

internal enum GemTheme { Spring, Summer, Autumn, Winter, Gaming }

internal readonly record struct GemSample(DateTime Time, string Tier, double? Cpu, double? Gpu,
    double? Memory, double? Temperature, double? Power, double? Fan)
{
    internal static GemSample Capture(SensorSnapshot? source, DateTimeOffset now, int interval,
        FanLayout layout, GpuRouting.Selection graphics, string tier)
    {
        double? Read(string id) => DesktopHost.Fresh(source, id, now, interval) ? source!.Value(id) : null;
        double? Percent(double? n) => n is >= 0 and <= 100 ? n : null;
        var rpm = source == null ? null : FanReadings.ResolveChannels(source, layout,
            id => DesktopHost.Fresh(source, id, now, interval)).Primary;
        var gpu = graphics.cards.FirstOrDefault(c => c.id == graphics.active)?.load;
        var power = Read(SensorIds.CpuPowerPackage);
        return new(now.LocalDateTime, tier, Percent(Read(SensorIds.CpuLoadTotal)), Percent(gpu),
            Percent(Read(SensorIds.MemoryLoadUsed)), Read(SensorIds.CpuTemperaturePackage),
            power is >= 0 ? power : null, rpm is >= 0 ? rpm : null);
    }
}

// The panel is a 960 × 376 output surface, independent of desktop DPI and touch routing.
internal sealed class GemPanelImage
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly Typeface Face = new(new FontFamily("Segoe UI"), FontStyles.Normal,
        FontWeights.SemiBold, FontStretches.Normal);
    private readonly byte[] _pixels = new byte[RgbaBytes];
    private readonly RenderTargetBitmap _target = new(Width, Height, 96, 96, PixelFormats.Pbgra32);
    private GemSample? _last;
    private GemTheme _theme;
    private string? _name;
    private const uint Ink = 0xf4f8ff, Muted = 0xb3c5db, Line = 0x273348;

    private static Color Rgb(uint hex) => Color.FromRgb((byte)(hex >> 16), (byte)(hex >> 8), (byte)hex);
    private static SolidColorBrush Paint(uint hex) => new(Rgb(hex));

    internal ReadOnlyMemory<byte> Render(string name, GemTheme theme, GemSample sample)
    {
        var time = sample.Time;
        sample = sample with { Time = new DateTime(time.Year, time.Month, time.Day, time.Hour, time.Minute, 0) };
        if (_last == sample && _theme == theme && _name == name) return _pixels;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var (accent, caption) = sample.Tier switch
            {
                "silent" => (0x43f6d5u, "QUIET"),
                "balanced" => (0xb99affu, "BALANCED"),
                "performance" => (0xff5365u, "PERFORMANCE"),
                "custom" => (0xffc35cu, "CUSTOM"),
                _ => (0x99aac5u, "—")
            };
            var gaming = theme == GemTheme.Gaming;
            dc.DrawRectangle(Paint(0x0c1422), null, new Rect(0, 0, Width, Height));
            if (gaming) Circuit(dc, accent, sample.Tier);
            else Landscape(dc, theme);
            Text(dc, name.ToUpperInvariant(), 168, 37, 23, Ink);
            Text(dc, time.ToString("HH:mm", Invariant), 168, 115, 94, Ink);
            Text(dc, time.ToString("yyyy  /  MM  /  dd", Invariant), 168, 190, 26, Ink);
            dc.DrawRoundedRectangle(Paint(0x101927), new Pen(Paint(accent), 2), new Rect(49, 286, 238, 54), 27, 27);
            Text(dc, caption, 168, 311, 23, accent);
            string[] names = ["CPU", "GPU", "RAM"];
            double?[] loads = [sample.Cpu, sample.Gpu, sample.Memory];
            for (int i = 0; i < 3; i++)
            {
                if (gaming) Gauge(dc, 450 + 192 * i, names[i], loads[i], accent);
                else Bar(dc, 54 + 62 * i, names[i], loads[i], ThemeAccent(theme));
            }
            dc.DrawLine(new Pen(Paint(Line), 2), new Point(376, 233), new Point(920, 233));
            Metric(dc, 451, "CPU", sample.Temperature, "°C");
            Metric(dc, 642, "CPU", sample.Power, "W", "0.0");
            Metric(dc, 833, "FAN", sample.Fan, "RPM");
        }
        _target.Clear();
        _target.Render(visual);
        _target.CopyPixels(_pixels, Width * 4, 0);
        // The entire background is opaque, so swapping B and R converts Pbgra32 to RGBA32.
        for (int i = 0; i < _pixels.Length; i += 4)
            (_pixels[i], _pixels[i + 2]) = (_pixels[i + 2], _pixels[i]);
        _last = sample;
        _theme = theme;
        _name = name;
        return _pixels;
    }

    private static void Text(DrawingContext dc, string text, double x, double y, double size, uint color)
    {
        var value = new FormattedText(text, Invariant, FlowDirection.LeftToRight, Face, size, Paint(color), 1);
        dc.DrawText(value, new Point(Math.Round(x - value.Width / 2), Math.Round(y - value.Height / 2)));
    }

    private static void Metric(DrawingContext dc, int x, string item, double? reading, string unit, string format = "0")
    {
        Text(dc, item + "   /   " + unit, x, 266, 19, Muted);
        Text(dc, reading?.ToString(format, Invariant) ?? "—", x, 313, 44, Ink);
    }

    private static void Bar(DrawingContext dc, int y, string label, double? load, uint accent)
    {
        Text(dc, label, 405, y, 25, Ink);
        Text(dc, load?.ToString("0'%'", Invariant) ?? "—", 882, y, 29, Ink);
        dc.DrawRoundedRectangle(Paint(Line), null, new Rect(467, y - 8, 346, 18), 9, 9);
        if (load is > 0)
            dc.DrawRoundedRectangle(Paint(accent), null, new Rect(467, y - 8, 3.46 * load.Value, 18), 9, 9);
    }

    private static void Gauge(DrawingContext dc, int x, string label, double? load, uint accent)
    {
        Point Polar(double a, double r) => new(x + Math.Cos(a) * r, 122 + Math.Sin(a) * r);
        for (int i = 0; i < 50; i++)
        {
            double angle = (0.75 + 1.5 * i / 49) * Math.PI;
            var color = load.HasValue && i < Math.Round(load.Value / 2) ? accent : Line;
            dc.DrawLine(new Pen(Paint(color), 5), Polar(angle, 70), Polar(angle, 85));
        }
        Text(dc, label, x, 94, 22, Muted);
        Text(dc, load?.ToString("0'%'", Invariant) ?? "—", x, 139, 41, Ink);
    }

    private static void Circuit(DrawingContext dc, uint accent, string tier)
    {
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, 336, Height)));
        dc.DrawRectangle(Paint(0x10192c), null, new Rect(0, 0, 336, Height));
        for (int i = -6; i <= 13; i++)
            dc.DrawLine(new Pen(Paint(0x18243a), 2), new Point(i * 26, Height), new Point(i * 26 + 132, 0));
        dc.DrawLine(new Pen(Paint(accent), 4), new Point(333, 37), new Point(333, 339));
        int mask = tier switch { "silent" => 1, "balanced" => 3, "performance" => 7, "custom" => 5, _ => 0 };
        for (int i = 0; i < 3; i++)
            dc.DrawLine(new Pen(Paint((mask & (1 << i)) == 0 ? Line : accent), 6),
                new Point(148 + 15 * i, 247), new Point(158 + 15 * i, 226));
        dc.Pop();
    }

    private static uint ThemeAccent(GemTheme theme) => theme switch
    {
        GemTheme.Spring => 0xff9cbc, GemTheme.Summer => 0x52ebcc, GemTheme.Autumn => 0xffb060, _ => 0x92caff
    };

    private static void Landscape(DrawingContext dc, GemTheme theme)
    {
        var (zenith, dusk, distant, near) = theme switch
        {
            GemTheme.Spring => (0x35254fu, 0xffaec4u, 0xa25e8eu, 0x643e72u),
            GemTheme.Summer => (0x043454u, 0x69eaceu, 0x248692u, 0x15526bu),
            GemTheme.Autumn => (0x442738u, 0xffb255u, 0xc96839u, 0x803a34u),
            _ => (0x0e2347u, 0xb1d7ffu, 0x6887bcu, 0x344c7bu)
        };
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, 336, Height)));
        dc.DrawRectangle(new LinearGradientBrush(Rgb(zenith), Rgb(dusk), new Point(0, .18), new Point(0, 1)),
            null, new Rect(0, 0, 336, 260));
        var stars = new Random(19);
        for (int i = 0; i < 34; i++)
            dc.DrawEllipse(Paint(0xadb9cc), null, new Point(stars.Next(336), stars.Next(14, 128)), 1, 1);
        dc.DrawEllipse(Paint(0xfff1cb), null, new Point(244, 234), 20, 20);
        if (theme == GemTheme.Summer)
        {
            for (int i = 0; i < 4; i++)
                dc.DrawGeometry(null, new Pen(Paint(near), 1.8), Geometry.Parse(
                    $"M{68 + i * 19},{210 + i % 3 * 7} q4,-2 8,3 q3,-6 7,-6"));
        }
        void Ridge(string path, uint color) => dc.DrawGeometry(Paint(color), null, Geometry.Parse(path));
        Ridge("M0,202 L59,245 96,231 130,250 177,218 209,249 248,255 308,213 336,221 336,376 0,376 Z", distant);
        Ridge("M0,237 L38,216 84,264 96,254 137,274 187,251 244,266 304,230 336,244 336,376 0,376 Z", near);
        Ridge("M0,250 Q123,330 336,260 L336,376 0,376 Z", 0x1d2843);
        Ridge("M0,275 Q111,309 185,351 Q232,303 336,287 L336,376 0,376 Z", 0x101a2a);
        if (theme == GemTheme.Winter)
        {
            Ridge("M157,235 L177,218 194,234 179,230 175,235 173,229 Z", Ink);
            Ridge("M285,230 L308,213 336,221 314,222 305,227 302,223 Z", Ink);
        }
        if (theme is GemTheme.Spring or GemTheme.Autumn)
        {
            Ridge("M0,98 Q28,65 43,31 L48,20 Q33,65 0,111 Z M18,77 L19,13 25,70 Z", 0x2a1b37);
            var blossom = theme == GemTheme.Spring;
            for (int i = 0; i < 75; i++)
            {
                var x = stars.Next(5, 53);
                var y = stars.Next(5, 65) - (x > 27 ? 12 : 0);
                double size = stars.Next(2, 7);
                dc.DrawEllipse(Paint(blossom ? i % 2 == 0 ? 0xffcfe7u : 0xd97aabu :
                    i % 2 == 0 ? 0xffac4au : 0xcc6035u), null, new Point(x, y), size, size * (blossom ? .83 : .5));
            }
        }
        if (theme is GemTheme.Spring or GemTheme.Autumn or GemTheme.Winter)
        {
            for (int i = 0; i < 36; i++)
            {
                var x = i % 2 == 0 ? stars.Next(0, 49) : stars.Next(281, 336);
                var y = stars.Next(48, 287);
                double size = stars.Next(1, 4);
                dc.DrawEllipse(Paint(theme == GemTheme.Winter ? Ink : ThemeAccent(theme)), null,
                    new Point(x, y), size, size * (theme == GemTheme.Winter ? 1 : .6));
            }
        }
        dc.Pop();
    }
}
