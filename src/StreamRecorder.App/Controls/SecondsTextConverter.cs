using System.Globalization;
using System.Windows.Data;
using StreamRecorder.App.Services;

namespace StreamRecorder.App.Controls;

/// <summary>Seconds as a readable length for a <see cref="Stepper"/>: "45 s", "2 min". One way only.</summary>
public sealed class SecondsTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double seconds ? Format.Seconds(seconds) : "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
