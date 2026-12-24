using System.Windows;
using System.Windows.Media;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>读数条。画布按实际宽度绘制，缺测不着色，分段末格按比例裁切。</summary>
public sealed class UsageMeter : FrameworkElement
{
    private static DependencyProperty Register<T>(string name, T initial) =>
        DependencyProperty.Register(name, typeof(T), typeof(UsageMeter),
            new FrameworkPropertyMetadata(initial, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ValueProperty = Register(nameof(Value), double.NaN);
    public static readonly DependencyProperty SegmentsProperty = Register(nameof(Segments), 1);
    public static readonly DependencyProperty FillProperty = Register<Brush?>(nameof(Fill), null);
    public static readonly DependencyProperty TrackProperty = Register<Brush?>(nameof(Track), null);

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public int Segments { get => (int)GetValue(SegmentsProperty); set => SetValue(SegmentsProperty, value); }
    public Brush? Fill { get => (Brush?)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public Brush? Track { get => (Brush?)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        var w = RenderSize.Width;
        var h = RenderSize.Height;
        if (w <= 0 || h <= 0) return;
        int count = Math.Clamp(Segments, 1, 100);
        var gap = Math.Min(5, w / count * 0.3);
        var cell = (w + gap) / count;
        var radius = Math.Min(h / 2, 4);
        var filled = double.IsFinite(Value) ? Math.Clamp(Value, 0, 100) * count / 100 : 0;
        for (int i = 0; i < count; i++)
        {
            var rect = new Rect(cell * i, 0, cell - gap, h);
            dc.DrawRoundedRectangle(Track, null, rect, radius, radius);
            if (filled <= i) continue;
            rect.Width *= Math.Min(1, filled - i);
            dc.DrawRoundedRectangle(Fill, null, rect, radius, radius);
        }
    }
}
