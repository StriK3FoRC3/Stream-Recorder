using StreamRecorder.Core;

namespace StreamRecorder.Tests;

/// <summary>When a recording counts as a repeat, and when the clean-up may move it to the Recycle Bin.</summary>
public class RepeatRulesTests
{
    private static RepeatInfo Checked(double percent, double seconds = 3600, bool keep = false, RepeatState state = RepeatState.Checked) =>
        new() { RecordingId = Guid.NewGuid(), State = state, Percent = percent, RepeatedSeconds = seconds, Keep = keep };

    // ---- settings ----

    [Fact]
    public void The_defaults_are_off_ninety_percent_and_same_tracks_count()
    {
        var settings = new AppSettings();
        Assert.False(settings.CheckRepeats);
        Assert.False(settings.RemoveRepeats);
        Assert.Equal(90, settings.RepeatRemovePercent);
        Assert.True(settings.RepeatCountSameTracks);
        Assert.Equal(50, AppSettings.RepeatPercentLow);
        Assert.Equal(100, AppSettings.RepeatPercentHigh);
    }

    // ---- grades ----

    [Theory]
    [InlineData(0, RepeatGrade.New)]
    [InlineData(14.999, RepeatGrade.New)]
    [InlineData(15, RepeatGrade.Partly)]
    [InlineData(39.999, RepeatGrade.Partly)]
    [InlineData(40, RepeatGrade.Mostly)]
    [InlineData(74.999, RepeatGrade.Mostly)]
    [InlineData(75, RepeatGrade.Repeat)]
    [InlineData(100, RepeatGrade.Repeat)]
    public void The_percent_gives_the_grade(double percent, RepeatGrade expected) =>
        Assert.Equal(expected, RepeatRules.Grade(percent, 3600));

    [Theory]
    [InlineData(0, RepeatGrade.New)]
    [InlineData(179.999, RepeatGrade.New)]
    [InlineData(180, RepeatGrade.Repeat)]
    [InlineData(181, RepeatGrade.Repeat)]
    public void Under_three_minutes_nothing_is_a_repeat(double seconds, RepeatGrade expected) =>
        Assert.Equal(expected, RepeatRules.Grade(100, seconds));

    [Fact]
    public void A_number_that_is_not_a_number_counts_as_new()
    {
        Assert.Equal(RepeatGrade.New, RepeatRules.Grade(double.NaN, 3600));
        Assert.Equal(RepeatGrade.New, RepeatRules.Grade(100, double.NaN));
    }

    // ---- the clean-up ----

    [Theory]
    [InlineData(89.999, 90, false)]
    [InlineData(90, 90, true)]
    [InlineData(100, 100, true)]
    [InlineData(99.999, 100, false)]
    [InlineData(50, 50, true)]
    [InlineData(49.999, 50, false)]
    public void It_is_removed_from_the_set_percent_on(double percent, int limit, bool expected) =>
        Assert.Equal(expected, RepeatRules.MayRemove(Checked(percent), limit));

    [Fact]
    public void A_kept_recording_is_never_removed() =>
        Assert.False(RepeatRules.MayRemove(Checked(100, keep: true), 50));

    [Theory]
    [InlineData(RepeatState.NotChecked)]
    [InlineData(RepeatState.Waiting)]
    [InlineData(RepeatState.Checking)]
    [InlineData(RepeatState.Failed)]
    public void Only_a_checked_recording_is_removed(RepeatState state) =>
        Assert.False(RepeatRules.MayRemove(Checked(100, state: state), 50));

    [Theory]
    [InlineData(179.999, false)]
    [InlineData(180, true)]
    public void A_short_stretch_is_never_removed(double seconds, bool expected) =>
        Assert.Equal(expected, RepeatRules.MayRemove(Checked(100, seconds), 50));

    [Fact]
    public void A_grade_of_new_is_not_removed_even_with_a_very_low_limit() =>
        Assert.False(RepeatRules.MayRemove(Checked(14), 10));

    [Theory]
    [InlineData("a.ts", true, true)]
    [InlineData("a.TS", true, true)]
    [InlineData("a.ts", false, false)]
    [InlineData("a.mkv", true, false)]
    public void Only_a_found_ts_is_a_found_ts(string file, bool found, bool expected) =>
        Assert.Equal(expected, RepeatRules.IsFoundTs(new RecordingEntry { FilePath = file, Found = found }));
}
