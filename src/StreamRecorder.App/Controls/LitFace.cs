using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace StreamRecorder.App.Controls;

/// <summary>
/// The lit look of an active control face, to be placed in a template behind the content (and hidden while the face is inactive), as OVR Space Control draws a lit tile:
/// a soft glow around the face (<see cref="SoftGlow"/>, stacked strokes, no Effect), the <see cref="LitPattern"/> (bubbles, still or moving) clipped to the corner radius,
/// and OVR's top highlight (a 1 px white line along the top that fades out over one corner radius).
/// </summary>
public sealed class LitFace : Grid
{
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.Register(
        nameof(Radius), typeof(double), typeof(LitFace), new PropertyMetadata(0.0, (d, e) => ((LitFace)d).OnRadiusChanged((double)e.NewValue)));

    /// <summary>How much of the pattern is blended toward <see cref="DimColor"/>, 0 to 1.</summary>
    public static readonly DependencyProperty DimProperty = DependencyProperty.Register(
        nameof(Dim), typeof(double), typeof(LitFace), new PropertyMetadata(0.0, (d, e) => ((LitFace)d)._pattern.Dim = (double)e.NewValue));

    public static readonly DependencyProperty DimColorProperty = DependencyProperty.Register(
        nameof(DimColor), typeof(Color), typeof(LitFace), new PropertyMetadata(Colors.Black, (d, e) => ((LitFace)d)._pattern.DimColor = (Color)e.NewValue));

    public static readonly DependencyProperty HasGlowProperty = DependencyProperty.Register(
        nameof(HasGlow), typeof(bool), typeof(LitFace), new PropertyMetadata(true, (d, e) => ((LitFace)d)._glow.Visibility = (bool)e.NewValue ? Visibility.Visible : Visibility.Collapsed));

    public static readonly DependencyProperty HasEdgeProperty = DependencyProperty.Register(
        nameof(HasEdge), typeof(bool), typeof(LitFace), new PropertyMetadata(true, (d, e) => ((LitFace)d)._edge.Visibility = (bool)e.NewValue ? Visibility.Visible : Visibility.Collapsed));

    /// <summary>Opacity of the top highlight, 0 to 1 (OVR: 0.16 on big cards, 0.07 on small rows, 0.20 on switch tracks).</summary>
    public static readonly DependencyProperty HighlightProperty = DependencyProperty.Register(
        nameof(Highlight), typeof(double), typeof(LitFace), new PropertyMetadata(0.16, (d, _) => ((LitFace)d).UpdateEdge()));

    /// <summary>How far the glow reaches outside the face, in DIPs.</summary>
    public static readonly DependencyProperty GlowReachProperty = DependencyProperty.Register(
        nameof(GlowReach), typeof(double), typeof(LitFace), new PropertyMetadata(14.0, (d, e) => ((LitFace)d)._glow.Reach = (double)e.NewValue));

    /// <summary>Opacity of the glow next to the face, 0 to 1.</summary>
    public static readonly DependencyProperty GlowPeakProperty = DependencyProperty.Register(
        nameof(GlowPeak), typeof(double), typeof(LitFace), new PropertyMetadata(0.45, (d, e) => ((LitFace)d)._glow.Peak = (double)e.NewValue));

    /// <summary>Text the pattern seed comes from. By default the label of the control the face belongs to.</summary>
    public static readonly DependencyProperty PatternKeyProperty = DependencyProperty.Register(
        nameof(PatternKey), typeof(string), typeof(LitFace), new PropertyMetadata(null, (d, e) => ((LitFace)d)._pattern.PatternKey = (string?)e.NewValue));

    private readonly SoftGlow _glow = new() { Reach = 14, Peak = 0.45 };
    private readonly LitPattern _pattern = new();
    private readonly Border _edge = new() { BorderThickness = new Thickness(1), IsHitTestVisible = false };

    public LitFace()
    {
        IsHitTestVisible = false;
        Focusable = false;
        _glow.SetResourceReference(SoftGlow.ColorProperty, "AccentColor");   // OVR draws the glow in the accent colour
        Children.Add(_glow);
        Children.Add(_pattern);
        Children.Add(_edge);
        UpdateEdge();
        Loaded += (_, _) =>
        {
            ResolvePatternKey();
            HookOwner();
        };
        Unloaded += (_, _) => UnhookOwner();
    }

    /// <summary>
    /// True for a face that is always shown (a push button): a press gives it its next pattern. Other faces are hidden while their control is off
    /// and get their next pattern when they are shown again (OVR: a control that goes from off to on).
    /// </summary>
    public static readonly DependencyProperty RerollOnClickProperty = DependencyProperty.Register(
        nameof(RerollOnClick), typeof(bool), typeof(LitFace), new PropertyMetadata(false));

    public bool RerollOnClick { get => (bool)GetValue(RerollOnClickProperty); set => SetValue(RerollOnClickProperty, value); }

    private ButtonBase? _hooked;

    private void HookOwner()
    {
        UnhookOwner();
        if (RerollOnClick && TemplatedParent is ButtonBase owner)
        {
            _hooked = owner;
            owner.Click += OnOwnerClick;
        }
    }

    private void UnhookOwner()
    {
        if (_hooked is not null) _hooked.Click -= OnOwnerClick;
        _hooked = null;
    }

    private void OnOwnerClick(object sender, RoutedEventArgs e) => _pattern.Reroll();

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        // off to on: the control turned this face on while it was shown (not at start-up, not when only the page became visible)
        if (e.Property == VisibilityProperty && IsLoaded && !RerollOnClick
            && (Visibility)e.OldValue != Visibility.Visible && (Visibility)e.NewValue == Visibility.Visible)
            _pattern.Reroll();
    }

    public double Radius { get => (double)GetValue(RadiusProperty); set => SetValue(RadiusProperty, value); }
    public double Dim { get => (double)GetValue(DimProperty); set => SetValue(DimProperty, value); }
    public Color DimColor { get => (Color)GetValue(DimColorProperty); set => SetValue(DimColorProperty, value); }
    public bool HasGlow { get => (bool)GetValue(HasGlowProperty); set => SetValue(HasGlowProperty, value); }
    public bool HasEdge { get => (bool)GetValue(HasEdgeProperty); set => SetValue(HasEdgeProperty, value); }
    public double Highlight { get => (double)GetValue(HighlightProperty); set => SetValue(HighlightProperty, value); }
    public double GlowReach { get => (double)GetValue(GlowReachProperty); set => SetValue(GlowReachProperty, value); }
    public double GlowPeak { get => (double)GetValue(GlowPeakProperty); set => SetValue(GlowPeakProperty, value); }
    public string? PatternKey { get => (string?)GetValue(PatternKeyProperty); set => SetValue(PatternKeyProperty, value); }

    private void OnRadiusChanged(double radius)
    {
        _glow.Radius = radius;
        _edge.CornerRadius = new CornerRadius(radius);
        _pattern.Radius = radius;
        UpdateEdge();
    }

    /// <summary>OVR TopHighlight: white at the given opacity at the top edge, fading to nothing one corner radius further down.</summary>
    private void UpdateEdge()
    {
        var alpha = (byte)Math.Clamp(Math.Round(Highlight * 255), 0, 255);
        var brush = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, Math.Max(1, Radius)),
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, 255, 255, 255), 0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1));
        brush.Freeze();
        _edge.BorderBrush = brush;
    }

    /// <summary>OVR seeds a pattern by the label of its tile: the name of the control that owns this face gives the same pattern at every start.</summary>
    private void ResolvePatternKey()
    {
        if (PatternKey is not null || TemplatedParent is not FrameworkElement owner) return;
        var key = AutomationProperties.GetName(owner);
        if (string.IsNullOrEmpty(key))
            key = owner switch
            {
                SettingRow row => row.Label,
                ContentControl { Content: string text } => text,
                _ => null,
            };
        if (!string.IsNullOrEmpty(key)) _pattern.PatternKey = key;
    }
}
