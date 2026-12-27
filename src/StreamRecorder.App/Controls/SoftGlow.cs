using System.Windows;
using System.Windows.Media;

namespace StreamRecorder.App.Controls;

/// <summary>
/// A cheap soft glow around a rounded rectangle, the same recipe as OVR Space Control's SoftGlow: a few stacked translucent strokes
/// (widest first) whose opacity falls off with a power of 1.7. It is drawn once into the visual tree and only drawn again when its
/// size or colour changes: no Effect, no off-screen surface, nothing per frame. The strokes reach outside the element, so place it
/// behind the face it belongs to and give it the size of that face.
/// </summary>
public sealed class SoftGlow : FrameworkElement
{
    private const int Steps = 8;
    private const double Falloff = 1.7;

    public static readonly DependencyProperty ColorProperty = DependencyProperty.Register(
        nameof(Color), typeof(Color), typeof(SoftGlow),
        new FrameworkPropertyMetadata(Color.FromRgb(0x60, 0x00, 0xFF), FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Corner radius of the face the glow surrounds.</summary>
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.Register(
        nameof(Radius), typeof(double), typeof(SoftGlow),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>How far the glow reaches outside the face, in DIPs.</summary>
    public static readonly DependencyProperty ReachProperty = DependencyProperty.Register(
        nameof(Reach), typeof(double), typeof(SoftGlow),
        new FrameworkPropertyMetadata(14.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Opacity next to the face, 0 to 1.</summary>
    public static readonly DependencyProperty PeakProperty = DependencyProperty.Register(
        nameof(Peak), typeof(double), typeof(SoftGlow),
        new FrameworkPropertyMetadata(0.45, FrameworkPropertyMetadataOptions.AffectsRender));

    public SoftGlow()
    {
        IsHitTestVisible = false;
        Focusable = false;
    }

    public Color Color { get => (Color)GetValue(ColorProperty); set => SetValue(ColorProperty, value); }
    public double Radius { get => (double)GetValue(RadiusProperty); set => SetValue(RadiusProperty, value); }
    public double Reach { get => (double)GetValue(ReachProperty); set => SetValue(ReachProperty, value); }
    public double Peak { get => (double)GetValue(PeakProperty); set => SetValue(PeakProperty, value); }

    protected override Size MeasureOverride(Size availableSize) => new(
        double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
        double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);

    /// <summary>Opacity reached by the strokes up to and including this band (band 0 is the narrowest, next to the face).</summary>
    private double Total(int band)
    {
        if (band >= Steps) return 0;
        var t = 1 - (band + 0.5) / Steps;
        return Peak * Math.Pow(t, Falloff) / Math.Pow(1 - 0.5 / Steps, Falloff);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 1 || height < 1 || Reach <= 0 || Peak <= 0) return;

        var rect = new Rect(0, 0, width, height);
        var radius = Math.Max(0, Math.Min(Radius, Math.Min(width, height) / 2));
        var color = Color;
        for (var band = Steps - 1; band >= 0; band--)   // outermost (widest) first
        {
            var alpha = 1 - (1 - Total(band)) / (1 - Total(band + 1));
            var a = (byte)Math.Clamp(Math.Round(alpha * 255), 1, 255);
            var brush = new SolidColorBrush(Color.FromArgb(a, color.R, color.G, color.B));
            brush.Freeze();
            var pen = new Pen(brush, 2 * Reach * (band + 1) / Steps) { LineJoin = PenLineJoin.Round };
            pen.Freeze();
            drawingContext.DrawRoundedRectangle(null, pen, rect, radius, radius);
        }
    }
}
