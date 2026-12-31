using System.Globalization;
using StreamRecorder.Core;

namespace StreamRecorder.App.Controls;

/// <summary>Plain rules for text that was typed into a field. No WPF types, so the tests can use it.</summary>
public static class TypedText
{
    /// <summary>Decimals a typed value keeps: as many as <paramref name="step"/> has, at most 2.</summary>
    public static int Decimals(double step)
    {
        for (var decimals = 0; decimals < 2; decimals++)
            if (Math.Abs(Math.Round(step, decimals) - step) < 1e-9) return decimals;
        return 2;
    }

    /// <summary>
    /// A number, with "," or "." as the decimal mark and no thousands separators. A trailing <paramref name="suffix"/>
    /// (" s", " GB") may be typed or left out. False for anything else.
    /// </summary>
    public static bool TryNumber(string? text, string? suffix, int decimals, out double value)
    {
        value = 0;
        var trimmed = (text ?? "").Trim();
        var unit = (suffix ?? "").Trim();
        if (unit.Length > 0 && trimmed.EndsWith(unit, StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[..^unit.Length].TrimEnd();
        if (!TryPlain(trimmed, out var number)) return false;
        value = Math.Round(number, decimals, MidpointRounding.AwayFromZero);
        return true;
    }

    /// <summary>
    /// A length of time as whole seconds: "90", "90 s", "90 sec", "2 min", "2 m". Without a unit the number means the unit
    /// that <paramref name="currentSeconds"/> is shown in now: seconds below 60, else minutes.
    /// </summary>
    public static bool TrySeconds(string? text, double currentSeconds, out double seconds)
    {
        seconds = 0;
        var trimmed = (text ?? "").Trim();
        double? factor = null;
        foreach (var (unit, unitFactor) in Units)
        {
            if (!trimmed.EndsWith(unit, StringComparison.OrdinalIgnoreCase)) continue;
            trimmed = trimmed[..^unit.Length].TrimEnd();
            factor = unitFactor;
            break;
        }
        if (!TryPlain(trimmed, out var number)) return false;
        var total = number * (factor ?? (currentSeconds < 60 ? 1 : 60));
        if (!double.IsFinite(total)) return false;
        seconds = Math.Round(total, MidpointRounding.AwayFromZero);
        return true;
    }

    /// <summary>A typed colour as "#RRGGBB": spaces around it and any number of leading "#" are fine. Null when it is not a full colour.</summary>
    public static string? Hex(string? text) => AppSettings.NormalizeHex("#" + (text ?? "").Trim().TrimStart('#'));

    // a longer unit comes before a shorter one that it ends in
    private static readonly (string Unit, double Factor)[] Units = [("min", 60), ("sec", 1), ("m", 60), ("s", 1)];

    private static bool TryPlain(string text, out double number)
    {
        // the real minus sign, and the one the culture writes numbers with, mean "-"
        var sign = CultureInfo.CurrentCulture.NumberFormat.NegativeSign;
        if (sign.Length > 0) text = text.Replace(sign, "-", StringComparison.Ordinal);
        text = text.Replace('\u2212', '-').Replace(',', '.');
        return double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out number)
            && double.IsFinite(number);
    }
}
