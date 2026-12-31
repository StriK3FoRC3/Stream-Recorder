using System.Globalization;
using StreamRecorder.Repeats.Cli;
using StreamRecorder.Repeats.Cli.Commands;
using StreamRecorder.Repeats;

namespace StreamRecorder.Repeats.Tests;

public class CultureTests
{
    [Fact]
    public void German_culture_changes_no_number_or_date()
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal("0,5", 0.5.ToString()); // the culture is really active

            var source = new SetInfo(1, "DJ", "a.mkv", "a.mkv", new DateTime(2026, 12, 17, 23, 7, 0), 9000, SetStatus.Ok, null)
            {
                Repeat = new SetRepeat(RepeatLevel.New, 0, 0, 0, 0, [], []),
            };
            var repeated = new SetInfo(2, "DJ", "b.mkv", "b.mkv", new DateTime(2026, 12, 26, 5, 14, 0), 8448, SetStatus.Ok, null)
            {
                Repeat = new SetRepeat(
                    RepeatLevel.MostlyRepeat, 4393.5, 0.52, 4393.5, 700.5,
                    [new RepeatRange(0.5, 4394, RangeKind.Earlier)],
                    [new RepeatSource(1, 4393.5, PairKind.SameTracks)]),
            };
            var report = new ScanReport(
                new DateTime(2026, 12, 29, 10, 0, 0, DateTimeKind.Utc), "x", new MatchOptions(), [source, repeated], [], []);

            string json = JsonReport.Serialize(report);
            Assert.Contains("\"fraction\": 0.52", json);
            Assert.Contains("\"repeatedSeconds\": 4393.5", json);
            Assert.Contains("\"maxChunkBer\": 0.3", json);
            Assert.Contains("\"2026-12-26T05:14:00\"", json);
            Assert.Equal(0.52, JsonReport.Deserialize(json).Sets[1].Repeat!.Fraction);

            Assert.Equal("2:20:48", TimeText.Clock(8448));
            Assert.Equal("52 %", CompareCommand.Percent(0.52));
            Assert.Equal(
                [
                    "DJ  (2 sets, 1 repeat)",
                    "  MostlyRepeat   52 %  2026-12-26 05:14 (2:20:48)  same as 2026-12-17 23:07; repeats itself for 0:11:40",
                    "report.json has 0 pairs.",
                ],
                ScanCommand.Summary(report));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }
}
