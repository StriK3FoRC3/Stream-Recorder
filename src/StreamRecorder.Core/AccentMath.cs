using System.Globalization;

namespace StreamRecorder.Core;

/// <summary>A colour without WPF types, so Core and the engine can work with accent colours too.</summary>
public readonly record struct Rgb(byte R, byte G, byte B);

/// <summary>
/// The one formula for "Color 1 turned by 20 degrees in hue" (OVR AutoHueShift): it gives the default Color 2 for a Color 1
/// when a stored settings file has no usable Color 2. The theme uses the same Lifted step for its accent.
/// </summary>
public static class AccentMath
{
    /// <summary>Color 2 derived from Color 1: its hue is turned by this many degrees.</summary>
    public const double HueShift = 20;

    private const double LiftedLuma = 0.16;
    private const int LiftedMaxSteps = 10;
    private const double LiftedStep = 0.05;

    /// <summary>Color 2 for a Color 1 as "#RRGGBB"; an invalid Color 1 reads as the default Color 1.</summary>
    public static string AutoColor2Hex(string? color1Hex)
    {
        var color1 = ParseHex(color1Hex) ?? ParseHex(AppSettings.DefaultAccentColor)!.Value;
        return ToHex(AutoColor2(color1));
    }

    /// <summary>The lifted Color 1 with the hue turned by <see cref="HueShift"/>.</summary>
    public static Rgb AutoColor2(Rgb color1) => RotateHue(Lifted(color1), HueShift);

    /// <summary>Very dark picks are lifted toward white until they are visible (OVR Lifted).</summary>
    public static Rgb Lifted(Rgb chosen)
    {
        var lifted = chosen;
        for (var step = 1; step <= LiftedMaxSteps; step++)
        {
            if (Luma(lifted) >= LiftedLuma) break;
            lifted = Blend(chosen, new Rgb(255, 255, 255), step * LiftedStep);
        }
        return lifted;
    }

    /// <summary>Turns the hue in HSL, saturation and lightness stay (OVR RotateHue).</summary>
    public static Rgb RotateHue(Rgb color, double degrees)
    {
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        var l = (max + min) / 2;
        var s = delta <= 0 ? 0 : (l < 0.5 ? delta / (max + min) : delta / (2 - max - min));
        var hue = ((((HueOf(r, g, b, max, delta) + degrees) % 360) + 360) % 360) / 360;
        var q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        var p = 2 * l - q;

        byte Ch(double t)
        {
            t = (t % 1 + 1) % 1;
            var v = t < 1.0 / 6 ? p + (q - p) * 6 * t
                : t < 0.5 ? q
                : t < 2.0 / 3 ? p + (q - p) * (2.0 / 3 - t) * 6
                : p;
            return Channel(v * 255);
        }
        return new Rgb(Ch(hue + 1.0 / 3), Ch(hue), Ch(hue - 1.0 / 3));
    }

    /// <summary>"#RRGGBB" to a colour; null when it is not that form.</summary>
    public static Rgb? ParseHex(string? hex)
    {
        if (AppSettings.NormalizeHex(hex) is not { } normal) return null;
        byte Part(int start) => byte.Parse(normal.AsSpan(start, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return new Rgb(Part(1), Part(3), Part(5));
    }

    public static string ToHex(Rgb color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    /// <summary>Per channel round(from + (to - from) * amount), rounding to even (OVR Blend).</summary>
    private static Rgb Blend(Rgb from, Rgb to, double amount) => new(
        Channel(from.R + (to.R - from.R) * amount),
        Channel(from.G + (to.G - from.G) * amount),
        Channel(from.B + (to.B - from.B) * amount));

    private static byte Channel(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);

    /// <summary>The quick luma used for lifting dark colours, 0 to 1.</summary>
    private static double Luma(Rgb color) => (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255;

    private static double HueOf(double r, double g, double b, double max, double delta)
    {
        if (delta <= 0) return 0;
        double hue;
        if (max == r) hue = 60 * (((g - b) / delta) % 6);
        else if (max == g) hue = 60 * ((b - r) / delta + 2);
        else hue = 60 * ((r - g) / delta + 4);
        return hue < 0 ? hue + 360 : hue;
    }
}
