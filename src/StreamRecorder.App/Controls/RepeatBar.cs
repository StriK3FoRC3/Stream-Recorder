using System.Windows;
using System.Windows.Media;
using StreamRecorder.Core;

namespace StreamRecorder.App.Controls;

/// <summary>
/// The timeline of one recording, left to right, with the stretches that repeat. Drawn once per change, no animation.
/// The brushes are resource references, so the bar follows the accent colour when the user changes it.
/// </summary>
public sealed class RepeatBar : FrameworkElement
{
    public static readonly DependencyProperty SpansProperty = DependencyProperty.Register(
        nameof(Spans), typeof(IReadOnlyList<RepeatSpan>), typeof(RepeatBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty = BrushProperty(nameof(TrackBrush));
    public static readonly DependencyProperty EarlierBrushProperty = BrushProperty(nameof(EarlierBrush));
    public static readonly DependencyProperty WithinBrushProperty = BrushProperty(nameof(WithinBrush));
    public static readonly DependencyProperty LoopBrushProperty = BrushProperty(nameof(LoopBrush));

    public RepeatBar()
    {
        SetResourceReference(TrackBrushProperty, "PillBrush");
        SetResourceReference(EarlierBrushProperty, "AccentBrush");
        SetResourceReference(WithinBrushProperty, "AccentSoftBrush");
        SetResourceReference(LoopBrushProperty, "FaintBrush");
    }

    public IReadOnlyList<RepeatSpan>? Spans { get => (IReadOnlyList<RepeatSpan>?)GetValue(SpansProperty); set => SetValue(SpansProperty, value); }
    public Brush? TrackBrush { get => (Brush?)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public Brush? EarlierBrush { get => (Brush?)GetValue(EarlierBrushProperty); set => SetValue(EarlierBrushProperty, value); }
    public Brush? WithinBrush { get => (Brush?)GetValue(WithinBrushProperty); set => SetValue(WithinBrushProperty, value); }
    public Brush? LoopBrush { get => (Brush?)GetValue(LoopBrushProperty); set => SetValue(LoopBrushProperty, value); }

    private static DependencyProperty BrushProperty(string name) => DependencyProperty.Register(
        name, typeof(Brush), typeof(RepeatBar), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width <= 0 || height <= 0) return;
        var track = new Rect(0, 0, width, height);
        var radius = height / 2;
        dc.DrawRoundedRectangle(TrackBrush, null, track, radius, radius);
        if (Spans is not { Count: > 0 } spans) return;

        dc.PushClip(new RectangleGeometry(track, radius, radius));   // a span at either end keeps the round shape
        // Earlier is drawn last: it is what the percent counts
        foreach (var (kind, brush) in new[] { (RepeatSpanKind.Loop, LoopBrush), (RepeatSpanKind.Within, WithinBrush), (RepeatSpanKind.Earlier, EarlierBrush) })
            foreach (var span in spans)
            {
                if (span.Kind != kind) continue;
                var left = Math.Clamp(span.Start, 0, 1) * width;
                var right = Math.Clamp(span.End, 0, 1) * width;
                if (right > left) dc.DrawRectangle(brush, null, new Rect(left, 0, Math.Max(right - left, 1), height));   // a very short one stays visible
            }
        dc.Pop();
    }
}
