using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace Virarth.Gui;

/// <summary>The GUI's icons (IconData.g.cs): devices from Bootstrap Icons, the rest from Fluent UI System Icons.</summary>
static partial class Icons
{
    static readonly Dictionary<string, Geometry[]> Cache = new();

    public static Geometry[] Shapes(string? kind)
    {
        if (kind is null || !Data.TryGetValue(kind, out var icon)) return [];
        if (Cache.TryGetValue(kind, out var g)) return g;
        var scale = new ScaleTransform(1 / icon.Size, 1 / icon.Size);
        g = icon.Paths.Select(p =>
        {
            var geo = Geometry.Parse((p.EvenOdd ? "F0 " : "F1 ") + p.Data).Clone();
            geo.Transform = scale;
            geo.Freeze();
            return geo;
        }).ToArray();
        return Cache[kind] = g;
    }
}

/// <summary>An icon by name, in Brush or else the surrounding text color; square, 16 by default.</summary>
public sealed class Icon : FrameworkElement
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(string), typeof(Icon), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty BrushProperty = DependencyProperty.Register(
        nameof(Brush), typeof(Brush), typeof(Icon), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(
        typeof(Icon), new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    public string? Kind { get => (string?)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public Brush? Brush { get => (Brush?)GetValue(BrushProperty); set => SetValue(BrushProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    public Icon()
    {
        Width = 16;
        Height = 16;
        SnapsToDevicePixels = true;
        IsEnabledChanged += (_, _) => InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => new(double.IsNaN(Width) ? 16 : Width, double.IsNaN(Height) ? 16 : Height);

    protected override void OnRender(DrawingContext dc)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 0) return;
        var brush = Brush ?? Foreground;
        dc.PushTransform(new TranslateTransform((ActualWidth - size) / 2, (ActualHeight - size) / 2));
        dc.PushTransform(new ScaleTransform(size, size));
        if (!IsEnabled) dc.PushOpacity(0.4);
        foreach (var g in Icons.Shapes(Kind)) dc.DrawGeometry(brush, null, g);
        if (!IsEnabled) dc.Pop();
        dc.Pop();
        dc.Pop();
    }
}
