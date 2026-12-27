using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace StreamRecorder.App.Controls;

/// <summary>
/// Builds the track of a colour channel slider the way OVR Space Control draws it: a horizontal gradient over the whole track from the
/// picked colour with this channel at 0 to the picked colour with this channel at 255. Values: red, green, blue (0 to 255).
/// The parameter is the channel: 0 red, 1 green, 2 blue.
/// </summary>
public sealed class ChannelTrackConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 3) return DependencyProperty.UnsetValue;
        var rgb = new byte[3];
        for (var i = 0; i < 3; i++)
        {
            if (values[i] is not double d) return DependencyProperty.UnsetValue;
            rgb[i] = (byte)Math.Clamp(Math.Round(d), 0, 255);
        }

        var channel = int.TryParse(parameter as string, NumberStyles.Integer, CultureInfo.InvariantCulture, out var c) ? Math.Clamp(c, 0, 2) : 0;
        var from = (byte[])rgb.Clone();
        var to = (byte[])rgb.Clone();
        from[channel] = 0;
        to[channel] = 255;

        var brush = new LinearGradientBrush(
            Color.FromRgb(from[0], from[1], from[2]), Color.FromRgb(to[0], to[1], to[2]), new Point(0, 0), new Point(1, 0));
        brush.Freeze();
        return brush;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
