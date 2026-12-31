using System.Globalization;
using System.Windows;
using System.Windows.Media;
using StreamRecorder.App.Controls;
using StreamRecorder.Core;

namespace StreamRecorder.App.Services;

/// <summary>Every colour that follows the two accent colours (derived exactly as OVR Space Control's InterfaceStyle does).</summary>
public sealed record AccentPalette(
    Color Accent, Color Accent2, Color LitStart, Color LitEnd, Color LitMid, Color LitTrack, Color LitText,
    Color Soft, Color Bright, Color Tile, Color Dim);

/// <summary>
/// Turns the two accent colours (Color 1 and Color 2) into all accent resources of the app and replaces them while the app runs.
/// Freezables in Application.Resources are frozen and cannot be changed, so each resource is replaced by a new object;
/// XAML refers to them with DynamicResource and follows at once. Nothing here creates effects: glows are drawn by <see cref="SoftGlow"/>.
/// </summary>
public static class ThemeService
{
    // OVR InterfaceStyle palette (the parts the accent derivation needs)
    private static readonly Color s_card = Color.FromRgb(0x1A, 0x1C, 0x24);
    private static readonly Color s_button = Color.FromRgb(0x25, 0x28, 0x33);
    private static readonly Color s_pill = Color.FromRgb(0x32, 0x36, 0x48);
    private static readonly Color s_labelLight = Color.FromRgb(0xF4, 0xF5, 0xFA);
    private static readonly Color s_labelDark = Color.FromRgb(0x10, 0x11, 0x16);

    // OVR constants for the lit look
    private const double LitStartWhite = 0.10;
    private const double LitEndBlack = 0.10;
    private const double LitFillStep = 0.02;
    private const int LitMaxSteps = 50;
    private const int LitContrastSteps = 8;
    private const double LitLabelKeepContrast = 3.0;
    private const double LabelContrastMin = 4.5;
    // Not in OVR: lit faces are built from the accents made a quarter darker, so the text on them is easy to read.
    // Only the lit colours use it; glow, borders and the soft accent keep the full accent.
    private const double LitDarken = 0.25;

    private static string? _appliedKey;

    /// <summary>The palette in effect. LitPattern reads it; <see cref="Version"/> changes with every new palette.</summary>
    public static AccentPalette Palette { get; private set; } = Derive(ParseHex(AppSettings.DefaultAccentColor)!.Value, ParseHex(AppSettings.DefaultAccent2Color)!.Value);

    public static int Version { get; private set; }

    // ---- applying (UI thread) ----

    public static void Apply(string? accentHex, string? accent2Hex)
    {
        var key = accentHex + "|" + accent2Hex;
        if (key == _appliedKey) return;
        _appliedKey = key;

        var color1 = ParseHex(accentHex) ?? ParseHex(AppSettings.DefaultAccentColor)!.Value;
        // Color 2 is always explicit after the engine's sanitize; the fallback is only a guard
        var color2 = ParseHex(accent2Hex) ?? ParseHex(AccentMath.AutoColor2Hex(accentHex))!.Value;
        var palette = Derive(color1, color2);
        Palette = palette;
        Version++;

        var resources = Application.Current?.Resources;
        if (resources is not null)
        {
            resources["AccentColor"] = palette.Accent;
            resources["Accent2Color"] = palette.Accent2;
            resources["LitStartColor"] = palette.LitStart;
            resources["LitEndColor"] = palette.LitEnd;
            resources["LitMidColor"] = palette.LitMid;
            resources["LitTrackColor"] = palette.LitTrack;
            resources["LitTextColor"] = palette.LitText;
            resources["AccentBrush"] = Solid(palette.Accent);
            resources["Accent2Brush"] = Solid(palette.Accent2);
            resources["AccentSoftBrush"] = Solid(palette.Soft);
            resources["AccentBrightBrush"] = Solid(palette.Bright);
            resources["AccentTileBrush"] = Solid(palette.Tile);
            resources["AccentDimBrush"] = Solid(palette.Dim);
            resources["LitTrackBrush"] = Solid(palette.LitTrack);
            resources["LitTextBrush"] = Solid(palette.LitText);
            resources["LitBrush"] = Gradient(palette.LitStart, palette.LitEnd);

            // The soft light in two corners of the window
            resources["BackdropGlow1Color"] = WithAlpha(palette.Accent, 0x29);
            resources["BackdropGlow1ClearColor"] = WithAlpha(palette.Accent, 0);
            resources["BackdropGlow2Color"] = WithAlpha(palette.Accent2, 0x29);
            resources["BackdropGlow2ClearColor"] = WithAlpha(palette.Accent2, 0);
        }

        LitPattern.ThemeChanged();   // still patterns are drawn again in the new colours
    }

    private static SolidColorBrush Solid(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>Diagonal start to end, the same as the lit faces use (OVR LitBrush, forward diagonal).</summary>
    public static LinearGradientBrush Gradient(Color start, Color end)
    {
        var brush = new LinearGradientBrush(start, end, new Point(0, 0), new Point(1, 1));
        brush.Freeze();
        return brush;
    }

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    // ---- deriving (pure; OVR InterfaceStyle.ApplyAccent) ----

    /// <summary>All accent colours for Color 1 and Color 2.</summary>
    public static AccentPalette Derive(Color color1, Color color2)
    {
        var accent = Lifted(color1);
        var accent2 = Lifted(color2);
        var (litStart, litEnd, litText) = LitColors(Blend(accent, Colors.Black, LitDarken), Blend(accent2, Colors.Black, LitDarken));
        var litMid = Blend(litStart, litEnd, 0.5);
        var litTrack = Blend(litMid, Colors.Black, 0.6);   // OVR LitTrack: the middle of the lit colours, 60 % toward black
        return new AccentPalette(
            accent, accent2, litStart, litEnd, litMid, litTrack, litText,
            SoftOf(accent), Blend(accent, Colors.White, 0.35), Blend(s_button, accent, 0.22), Blend(s_card, accent, 0.30));
    }

    /// <summary>Very dark picks are lifted toward white until they are visible (OVR Lifted; shared with Core).</summary>
    private static Color Lifted(Color chosen)
    {
        var lifted = AccentMath.Lifted(new Rgb(chosen.R, chosen.G, chosen.B));
        return Color.FromRgb(lifted.R, lifted.G, lifted.B);
    }

    /// <summary>The soft accent: lifted toward white until it has 4.5:1 contrast on the pill colour (OVR SoftOf).</summary>
    private static Color SoftOf(Color accent)
    {
        var soft = Blend(accent, Colors.White, 0.62);
        var amount = 0.64;
        while (amount <= 1.0 && ContrastRatio(soft, s_pill) < LabelContrastMin)
        {
            soft = Blend(accent, Colors.White, amount);
            amount += 0.02;
        }
        return soft;
    }

    /// <summary>The lit face: a diagonal gradient plus a label colour that stays readable (OVR LitColors).</summary>
    private static (Color Start, Color End, Color Label) LitColors(Color accent, Color accent2)
    {
        var light = ContrastRatio(s_labelLight, accent) >= LitLabelKeepContrast
            && ContrastRatio(s_labelLight, accent2) >= LitLabelKeepContrast;
        var label = light ? s_labelLight : s_labelDark;
        var toward = light ? Colors.Black : Colors.White;
        Color start = accent, end = accent2;
        for (var step = 0; step <= LitMaxSteps; step++)
        {
            var amount = Math.Min(1.0, step * LitFillStep);
            var fill = Blend(accent, toward, amount);
            start = Blend(fill, Colors.White, LitStartWhite);
            end = Blend(Blend(accent2, toward, amount), Colors.Black, LitEndBlack);
            var worst = double.MaxValue;
            for (var point = 0; point <= LitContrastSteps; point++)
                worst = Math.Min(worst, ContrastRatio(label, Blend(start, end, point / (double)LitContrastSteps)));
            if (worst >= LabelContrastMin) break;
        }
        return (start, end, label);
    }

    /// <summary>Per channel round(from + (to - from) * amount), rounding to even (OVR Blend).</summary>
    public static Color Blend(Color from, Color to, double amount) => Color.FromRgb(
        Channel(from.R + (to.R - from.R) * amount),
        Channel(from.G + (to.G - from.G) * amount),
        Channel(from.B + (to.B - from.B) * amount));

    private static byte Channel(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);

    /// <summary>WCAG relative luminance of a colour, 0 to 1.</summary>
    private static double Luminance(Color color)
    {
        static double Lin(byte c)
        {
            var v = c / 255.0;
            return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Lin(color.R) + 0.7152 * Lin(color.G) + 0.0722 * Lin(color.B);
    }

    private static double ContrastRatio(Color a, Color b)
    {
        double l1 = Luminance(a), l2 = Luminance(b);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    // ---- hex ----

    /// <summary>"#RRGGBB" to a colour; null when it is not that form.</summary>
    public static Color? ParseHex(string? hex)
    {
        if (AppSettings.NormalizeHex(hex) is not { } normal) return null;
        byte Part(int start) => byte.Parse(normal.AsSpan(start, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return Color.FromRgb(Part(1), Part(3), Part(5));
    }

    public static string ToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
}
