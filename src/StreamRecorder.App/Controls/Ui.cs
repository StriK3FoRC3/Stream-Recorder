using System.Windows;

namespace StreamRecorder.App.Controls;

/// <summary>Attached properties used by the theme.</summary>
public static class Ui
{
    public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.RegisterAttached(
        "Placeholder", typeof(string), typeof(Ui), new PropertyMetadata(""));

    public static string GetPlaceholder(DependencyObject o) => (string)o.GetValue(PlaceholderProperty);
    public static void SetPlaceholder(DependencyObject o, string value) => o.SetValue(PlaceholderProperty, value);

    /// <summary>Geometry shown in front of a menu item, button or search box.</summary>
    public static readonly DependencyProperty IconProperty = DependencyProperty.RegisterAttached(
        "Icon", typeof(System.Windows.Media.Geometry), typeof(Ui), new PropertyMetadata(null));

    public static System.Windows.Media.Geometry? GetIcon(DependencyObject o) => (System.Windows.Media.Geometry?)o.GetValue(IconProperty);
    public static void SetIcon(DependencyObject o, System.Windows.Media.Geometry? value) => o.SetValue(IconProperty, value);

    /// <summary>Fill of the whole track of a ChannelSlider (OVR colour channel sliders: the track shows the channel going from 0 to 255).</summary>
    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.RegisterAttached(
        "TrackBrush", typeof(System.Windows.Media.Brush), typeof(Ui), new PropertyMetadata(null));

    public static System.Windows.Media.Brush? GetTrackBrush(DependencyObject o) => (System.Windows.Media.Brush?)o.GetValue(TrackBrushProperty);
    public static void SetTrackBrush(DependencyObject o, System.Windows.Media.Brush? value) => o.SetValue(TrackBrushProperty, value);

    /// <summary>
    /// True for everything inside a lit tile (a settings row whose switch is on). A switch there is drawn as OVR draws it
    /// on a lit tile: darker track, no extra glow, white check mark. Inherited by child elements.
    /// </summary>
    public static readonly DependencyProperty OnLitProperty = DependencyProperty.RegisterAttached(
        "OnLit", typeof(bool), typeof(Ui), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetOnLit(DependencyObject o) => (bool)o.GetValue(OnLitProperty);
    public static void SetOnLit(DependencyObject o, bool value) => o.SetValue(OnLitProperty, value);
}
