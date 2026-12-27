using StreamRecorder.Core;
using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

public class FileNameBuilderTests
{
    private static readonly DateTime When = new(2026, 12, 13, 21, 4, 10);

    private static string Build(string root, string name, string pattern = FileNameBuilder.DefaultPattern,
        bool folder = true, string? title = null, string ext = ".mkv", Func<string, bool>? exists = null) =>
        FileNameBuilder.Build(root, folder, pattern, name, title, When, ext, exists ?? (_ => false));

    [Theory]
    [InlineData("a<b>c:d\"e/f\\g|h?i*j", "a_b_c_d_e_f_g_h_i_j")]
    [InlineData("tab\there", "tab_here")]
    [InlineData("  many    spaces  ", "many spaces")]
    [InlineData("..dots..", "dots")]
    [InlineData(" . name . ", "name")]
    [InlineData("", "stream")]
    [InlineData("...", "stream")]
    [InlineData(null, "stream")]
    [InlineData("Pixel`", "Pixel`")]
    [InlineData("Kiki ^ᆺ^", "Kiki ^ᆺ^")]
    public void SanitizeSegment_cleans_one_segment(string? input, string expected) =>
        Assert.Equal(expected, FileNameBuilder.SanitizeSegment(input));

    [Theory]
    [InlineData("CON", "_CON")]
    [InlineData("con", "_con")]
    [InlineData("NUL.txt", "_NUL.txt")]
    [InlineData("COM1", "_COM1")]
    [InlineData("lpt9", "_lpt9")]
    [InlineData("AUX", "_AUX")]
    [InlineData("CONSOLE", "CONSOLE")]
    [InlineData("COM0", "COM0")]
    public void SanitizeSegment_protects_reserved_device_names(string input, string expected) =>
        Assert.Equal(expected, FileNameBuilder.SanitizeSegment(input));

    [Fact]
    public void SanitizeSegment_caps_at_100_characters_and_keeps_surrogate_pairs()
    {
        Assert.Equal(100, FileNameBuilder.SanitizeSegment(new string('a', 300)).Length);

        var emoji = new string('a', 99) + "😀";
        var cut = FileNameBuilder.SanitizeSegment(emoji);
        Assert.Equal(new string('a', 99), cut);
    }

    [Fact]
    public void ApplyPattern_fills_tokens_in_local_time()
    {
        Assert.Equal("DJ - 2026-12-13 21-04-10", FileNameBuilder.ApplyPattern("{name} - {date} {time}", "DJ", null, When));
        Assert.Equal("DJ | Big Set | {unknown}", FileNameBuilder.ApplyPattern("{name} | {title} | {unknown}", "DJ", "Big Set", When));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{title}")]
    public void ApplyPattern_falls_back_to_the_default_when_empty(string pattern) =>
        Assert.Equal("DJ - 2026-12-13 21-04-10", FileNameBuilder.ApplyPattern(pattern, "DJ", null, When));

    [Fact]
    public void Build_uses_a_folder_per_channel_or_not()
    {
        using var dir = new TempDir();
        Assert.Equal(Path.Combine(dir.Path, "DJ Foo", "DJ Foo - 2026-12-13 21-04-10.mkv"), Build(dir.Path, "DJ Foo"));
        Assert.Equal(Path.Combine(dir.Path, "DJ Foo - 2026-12-13 21-04-10.ts"), Build(dir.Path, "DJ Foo", folder: false, ext: ".ts"));
    }

    [Fact]
    public void Build_sanitizes_odd_characters_and_reserved_names()
    {
        using var dir = new TempDir();
        Assert.Equal(Path.Combine(dir.Path, "Kiki ^ᆺ^", "Kiki ^ᆺ^ - 2026-12-13 21-04-10.mkv"), Build(dir.Path, "Kiki ^ᆺ^"));
        Assert.Equal(Path.Combine(dir.Path, "_CON", "CON - 2026-12-13 21-04-10.mkv"), Build(dir.Path, "CON"));
        Assert.Equal(Path.Combine(dir.Path, "a_b", "a_b - 2026-12-13 21-04-10.mkv"), Build(dir.Path, "a:b"));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../../evil")]
    [InlineData("..\\..\\evil")]
    [InlineData("C:\\Windows\\System32")]
    [InlineData("\\\\server\\share")]
    public void Build_cannot_leave_the_recordings_folder(string name)
    {
        using var dir = new TempDir();
        var root = Path.GetFullPath(dir.Path) + Path.DirectorySeparatorChar;
        Assert.StartsWith(root, Build(dir.Path, name), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(root, Build(dir.Path, "x", pattern: name + "{name}", folder: false), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(root, Build(dir.Path, "x", pattern: "{title}", title: name, folder: false), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Build_works_with_a_drive_root_as_the_recordings_folder()
    {
        Assert.Equal(@"E:\DJ\DJ - 2026-12-13 21-04-10.mkv", Build(@"E:\", "DJ"));
        Assert.Equal(@"E:\DJ - 2026-12-13 21-04-10.ts", Build(@"E:\", "DJ", folder: false, ext: ".ts"));
        Assert.StartsWith(@"E:\", Build(@"E:\", "..\\..\\evil"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Build_appends_a_number_when_the_file_exists()
    {
        using var dir = new TempDir();
        var first = Build(dir.Path, "DJ");
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { first };
        var second = Build(dir.Path, "DJ", exists: taken.Contains);
        taken.Add(second);
        var third = Build(dir.Path, "DJ", exists: taken.Contains);

        Assert.EndsWith("DJ - 2026-12-13 21-04-10 (2).mkv", second);
        Assert.EndsWith("DJ - 2026-12-13 21-04-10 (3).mkv", third);
    }

    [Fact]
    public void Build_checks_the_disk_by_default()
    {
        using var dir = new TempDir();
        var first = FileNameBuilder.Build(dir.Path, false, "x", "DJ", null, When, ".mkv");
        File.WriteAllText(first, "x");
        Assert.EndsWith("x (2).mkv", FileNameBuilder.Build(dir.Path, false, "x", "DJ", null, When, ".mkv"));
    }

    [Fact]
    public void Build_keeps_long_paths_under_240_characters()
    {
        using var dir = new TempDir();
        var longName = new string('n', 300);
        var path = Build(dir.Path, longName, pattern: "{name} {name} {name}", title: longName, exists: _ => false);
        Assert.True(path.Length <= FileNameBuilder.MaxPathLength, path.Length.ToString());
        Assert.EndsWith(".mkv", path);

        var withNumber = Build(dir.Path, longName, exists: p => !p.EndsWith(" (12).mkv"));
        Assert.True(withNumber.Length <= FileNameBuilder.MaxPathLength);
    }

    [Fact]
    public void Build_refuses_a_recordings_folder_that_is_too_long()
    {
        var root = @"C:\" + string.Join(@"\", Enumerable.Repeat(new string('d', 50), 5));
        Assert.Throws<UserInputException>(() => Build(root, "DJ"));
    }
}
