using StreamRecorder.Core;
using Xunit;

namespace StreamRecorder.Tests;

public class SettingsDefaultsTests
{
    [Fact]
    public void New_settings_have_the_current_defaults()
    {
        var settings = new AppSettings();
        Assert.Equal(50, settings.MinFreeDiskGb);
        Assert.Equal(120, settings.DirectCheckSeconds);
        Assert.Equal(120, settings.PageCheckSeconds);
        Assert.Equal("#3A009C", settings.AccentColor);
        Assert.Equal("#680091", settings.Accent2Color);
        Assert.False(settings.AnimatePatterns);
        Assert.False(settings.CutSilence);                 // silence cutting is opt-in
        Assert.Equal(120, settings.SilenceMinSeconds);     // 2 minutes
        Assert.Equal(-50, settings.SilenceThresholdDb);
        Assert.True(settings.TrashSilentRecordings);
    }

    [Fact]
    public async Task An_old_settings_file_without_the_silence_values_loads_with_the_defaults()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        File.WriteAllText(Path.Combine(kit.Paths.Data, "settings.json"), """{ "MinFreeDiskGb": 20, "AccentColor": "#00FF88" }""");

        var settings = kit.Create().Settings;

        Assert.Equal(20, settings.MinFreeDiskGb);   // what was stored stays
        Assert.False(settings.CutSilence);
        Assert.Equal(120, settings.SilenceMinSeconds);
        Assert.Equal(-50, settings.SilenceThresholdDb);
        Assert.True(settings.TrashSilentRecordings);
    }

    [Fact]
    public async Task The_silence_values_are_stored_and_loaded_again()
    {
        await using var kit = new EngineKit();
        kit.Engine.UpdateSettings(s => s with { CutSilence = true, SilenceMinSeconds = 45, SilenceThresholdDb = -35, TrashSilentRecordings = false });
        await kit.Engine.DisposeAsync();

        var settings = kit.Create().Settings;

        Assert.True(settings.CutSilence);
        Assert.Equal(45, settings.SilenceMinSeconds);
        Assert.Equal(-35, settings.SilenceThresholdDb);
        Assert.False(settings.TrashSilentRecordings);
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(-5, 10)]
    [InlineData(9, 10)]
    [InlineData(10, 10)]
    [InlineData(120, 120)]
    [InlineData(3600, 3600)]
    [InlineData(3601, 3600)]
    [InlineData(int.MaxValue, 3600)]
    public async Task The_silence_length_is_kept_between_10_seconds_and_60_minutes(int given, int expected)
    {
        await using var kit = new EngineKit();
        kit.Engine.UpdateSettings(s => s with { SilenceMinSeconds = given });
        Assert.Equal(expected, kit.Engine.Settings.SilenceMinSeconds);
    }

    [Theory]
    [InlineData(0, -20)]
    [InlineData(-10, -20)]
    [InlineData(-19, -20)]
    [InlineData(-20, -20)]
    [InlineData(-50, -50)]
    [InlineData(-80, -80)]
    [InlineData(-81, -80)]
    [InlineData(int.MinValue, -80)]
    public async Task The_silence_level_is_kept_between_minus_80_and_minus_20_dB(int given, int expected)
    {
        await using var kit = new EngineKit();
        kit.Engine.UpdateSettings(s => s with { SilenceThresholdDb = given });
        Assert.Equal(expected, kit.Engine.Settings.SilenceThresholdDb);
    }

    [Fact]
    public async Task Bad_silence_values_in_a_stored_file_are_corrected_at_load()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        File.WriteAllText(Path.Combine(kit.Paths.Data, "settings.json"), """{ "SilenceMinSeconds": 1, "SilenceThresholdDb": -200 }""");

        var settings = kit.Create().Settings;

        Assert.Equal(10, settings.SilenceMinSeconds);
        Assert.Equal(-80, settings.SilenceThresholdDb);
    }

    [Theory]
    [InlineData("""{ "AccentColor": "#7200D3" }""")]                                  // no Color 2
    [InlineData("""{ "AccentColor": "#7200D3", "Accent2Color": null }""")]
    [InlineData("""{ "AccentColor": "#7200D3", "Accent2Color": "#cc00ff" }""")]       // the earlier default Color 2
    public void The_old_default_accent_is_migrated_to_the_new_default(string json)
    {
        var migrated = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json)!.MigrateAccentDefaults();
        Assert.Equal("#3A009C", migrated.AccentColor);
        Assert.Equal("#680091", migrated.Accent2Color);
        Assert.True(migrated.AccentColorsMigrated);
    }

    [Theory]
    [InlineData("""{ "AccentColor": "#6000FF" }""")]                                  // not migrated, no Color 2
    [InlineData("""{ "AccentColor": "#6000FF", "Accent2Color": "#CC00FF" }""")]
    [InlineData("""{ "AccentColor": "#6000FF", "Accent2Color": "#CC00FF", "AccentColorsMigrated": true }""")]
    public void A_file_with_the_earlier_default_colors_keeps_them(string json)
    {
        var migrated = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json)!.MigrateAccentDefaults();
        Assert.Equal("#6000FF", migrated.AccentColor);
        Assert.Equal("#CC00FF", migrated.Accent2Color);
    }

    [Fact]
    public void An_own_color_1_with_the_earlier_default_color_2_gets_the_turned_color()
    {
        var stored = new AppSettings { AccentColor = "#00FF88", Accent2Color = "#CC00FF" };
        Assert.Equal("#00FFDD", stored.MigrateAccentDefaults().Accent2Color);
    }

    [Fact]
    public void The_migration_runs_only_once()
    {
        var chosen = new AppSettings { AccentColor = "#7200D3", Accent2Color = "#112233", AccentColorsMigrated = true };
        var migrated = chosen.MigrateAccentDefaults();
        Assert.Equal("#7200D3", migrated.AccentColor);
        Assert.Equal("#112233", migrated.Accent2Color);
    }

    [Fact]
    public void A_file_without_color_2_gets_color_1_turned_by_20_degrees_for_an_own_color_1()
    {
        var loaded = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{\"AccentColor\":\"#00FF88\"}")!;
        var migrated = loaded.MigrateAccentDefaults();
        Assert.Equal("#00FF88", migrated.AccentColor);
        Assert.Equal("#00FFDD", migrated.Accent2Color);   // literal: hue 152 + 20 = 172 degrees
        Assert.NotEqual(AppSettings.DefaultAccent2Color, migrated.Accent2Color);
    }

    [Fact]
    public async Task A_migrated_file_with_a_null_color_2_loads_with_the_rotated_color()
    {
        await using var kit = new EngineKit();
        await kit.Engine.DisposeAsync();
        File.WriteAllText(Path.Combine(kit.Paths.Data, "settings.json"),
            """{ "AccentColor": "#00FF88", "Accent2Color": null, "AccentColorsMigrated": true }""");
        var settings = kit.Create().Settings;
        Assert.Equal("#00FF88", settings.AccentColor);
        Assert.Equal("#00FFDD", settings.Accent2Color);
    }

    [Fact]
    public void Hue_shift_turns_a_pure_red_by_20_degrees()
    {
        // HSL hue 0 -> 20 degrees: (255, 85, 0)
        Assert.Equal("#FF5500", AccentMath.AutoColor2Hex("#FF0000"));
        // an invalid Color 1 reads as the default Color 1
        Assert.Equal(AccentMath.AutoColor2Hex(AppSettings.DefaultAccentColor), AccentMath.AutoColor2Hex("nope"));
    }

    [Theory]
    [InlineData("#7200D3", "#112233")]   // the old Color 1 with an own Color 2
    [InlineData("#00FF88", "#0088FF")]
    public void Other_stored_accents_are_not_migrated(string color1, string color2)
    {
        var stored = new AppSettings { AccentColor = color1, Accent2Color = color2 };
        var migrated = stored.MigrateAccentDefaults();
        Assert.Equal(color1, migrated.AccentColor);
        Assert.Equal(color2, migrated.Accent2Color);
    }

    [Theory]
    [InlineData("#7200D3", "#7200D3")]
    [InlineData("#ab12cd", "#AB12CD")]
    [InlineData("7200D3", null)]
    [InlineData("#7200D", null)]
    [InlineData("#7200D3F", null)]
    [InlineData("#GG00D3", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void NormalizeHex_accepts_only_full_hex_colors(string? input, string? expected) =>
        Assert.Equal(expected, AppSettings.NormalizeHex(input));

    [Fact]
    public void The_repeat_check_is_off_by_default_and_would_remove_from_90_percent()
    {
        var settings = new AppSettings();
        Assert.False(settings.CheckRepeats);
        Assert.False(settings.RemoveRepeats);
        Assert.Equal(90, settings.RepeatRemovePercent);
        Assert.True(settings.RepeatCountSameTracks);
    }

    [Theory]
    [InlineData(int.MinValue, 50)]
    [InlineData(0, 50)]
    [InlineData(49, 50)]
    [InlineData(50, 50)]
    [InlineData(75, 75)]
    [InlineData(100, 100)]
    [InlineData(101, 100)]
    [InlineData(int.MaxValue, 100)]
    public async Task The_percent_to_remove_from_is_kept_between_50_and_100(int given, int expected)
    {
        await using var kit = new EngineKit();
        kit.Engine.UpdateSettings(s => s with { RepeatRemovePercent = given });
        Assert.Equal(expected, kit.Engine.Settings.RepeatRemovePercent);

        // a stored file with a bad value is clamped when it is loaded
        await kit.Engine.DisposeAsync();
        File.WriteAllText(Path.Combine(kit.Paths.Data, "settings.json"), $$"""{ "RepeatRemovePercent": {{given}} }""");
        Assert.Equal(expected, kit.Create().Settings.RepeatRemovePercent);
    }

    [Fact]
    public async Task Bad_accent_colors_fall_back_when_settings_are_saved()
    {
        await using var kit = new EngineKit();
        kit.Engine.UpdateSettings(s => s with { AccentColor = "#00ff88", Accent2Color = "#0088ff" });
        Assert.Equal("#00FF88", kit.Engine.Settings.AccentColor);
        Assert.Equal("#0088FF", kit.Engine.Settings.Accent2Color);

        // An invalid Color 2 becomes Color 1 turned by 20 degrees; an invalid Color 1 becomes the default
        kit.Engine.UpdateSettings(s => s with { AccentColor = "nope", Accent2Color = "also nope" });
        Assert.Equal("#3A009C", kit.Engine.Settings.AccentColor);
        Assert.Equal("#750DA1", kit.Engine.Settings.Accent2Color);   // literal: the default Color 1, lifted and turned by 20 degrees

        // A null Color 2 (an old "auto" file) becomes an explicit colour and is never null
        kit.Engine.UpdateSettings(s => s with { AccentColor = "#00FF88", Accent2Color = null! });
        Assert.Equal("#00FF88", kit.Engine.Settings.AccentColor);
        Assert.Equal("#00FFDD", kit.Engine.Settings.Accent2Color);
    }
}
