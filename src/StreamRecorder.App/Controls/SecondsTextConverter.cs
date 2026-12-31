using System.Globalization;
using System.Windows.Data;
using StreamRecorder.App.Services;

namespace StreamRecorder.App.Controls;

/// <summary>Seconds as a readable length for a <see cref="Stepper"/>: "45 s", "2 min", and typed text back into seconds.</summary>
public sealed class SecondsTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double seconds ? Format.Seconds(seconds) : "";

    /// <summary>The parameter is the value in seconds now: it says what a number without a unit means.</summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        TypedText.TrySeconds(value as string, parameter as double? ?? 0, out var seconds) ? seconds : Binding.DoNothing;
}
