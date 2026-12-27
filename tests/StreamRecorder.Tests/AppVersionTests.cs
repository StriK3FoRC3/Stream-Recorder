using StreamRecorder.App.Services;

namespace StreamRecorder.Tests;

public class AppVersionTests
{
    [Theory]
    [InlineData("1", "V0.1.0-dev V1")]
    [InlineData("12", "V0.1.0-dev V12")]
    [InlineData("0", "V0.1.0")]
    [InlineData("", "V0.1.0")]
    [InlineData(null, "V0.1.0")]
    [InlineData("abc", "V0.1.0")]
    public void The_dev_label_shows_only_for_a_dev_build(string? devBuild, string expected) =>
        Assert.Equal(expected, AppVersion.Format(new Version(0, 1, 0, 0), devBuild));
}