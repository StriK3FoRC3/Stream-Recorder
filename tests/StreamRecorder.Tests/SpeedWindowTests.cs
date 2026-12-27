using StreamRecorder.Engine;

namespace StreamRecorder.Tests;

public class SpeedWindowTests
{
    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    public void Chunks_of_a_few_seconds_give_a_steady_speed(int chunkSeconds)
    {
        var speed = new SpeedWindow();
        long bytes = 0;
        for (var t = 0; t <= 60; t++)
        {
            if (t > 0 && t % chunkSeconds == 0) bytes += 750_000L * chunkSeconds;   // 6000 kbit/s on average
            var kbps = speed.Add(S(t), bytes);
            if (t >= 20) Assert.InRange(kbps, 5900, 6100);
            else if (bytes > 0) Assert.True(kbps > 0, $"no speed at {t} s");
        }
    }

    [Fact]
    public void The_wait_before_the_first_data_does_not_count()
    {
        var speed = new SpeedWindow();
        for (var t = 0; t < 8; t++) Assert.Equal(0, speed.Add(S(t), 0));

        Assert.Equal(6000, speed.Add(S(8), 750_000), 3);
        Assert.Equal(6000, speed.Add(S(9), 1_500_000), 3);
    }

    [Fact]
    public void The_speed_is_0_when_nothing_came_for_the_whole_window()
    {
        var speed = new SpeedWindow();
        speed.Add(S(0), 0);
        speed.Add(S(1), 750_000);
        var kbps = 0.0;
        for (var t = 2; t <= 12; t++) kbps = speed.Add(S(t), 750_000);

        Assert.Equal(0, kbps);
    }
}