using System.Globalization;
using System.Reflection;

namespace StreamRecorder.App.Services;

/// <summary>The version the user sees: "V0.1.0-dev V3" for a dev build, "V0.1.0" for the final one.</summary>
internal static class AppVersion
{
    public static string Text { get; } = Read(typeof(AppVersion).Assembly);

    private static string Read(Assembly assembly) => Format(
        assembly.GetName().Version,
        assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "DevBuild")?.Value);

    /// <param name="devBuild">The number build.ps1 counts up. Missing, 0 or no number: no dev label.</param>
    internal static string Format(Version? version, string? devBuild)
    {
        var text = "V" + (version?.ToString(3) ?? "0.1.0");
        return int.TryParse(devBuild, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{text}-dev V{n}")
            : text;
    }
}