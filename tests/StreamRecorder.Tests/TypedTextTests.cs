using System.Globalization;
using StreamRecorder.App.Controls;

namespace StreamRecorder.Tests;

public sealed class TypedTextTests
{
    [Theory]
    [InlineData("47", " s", 0, 47)]
    [InlineData("  47  ", " s", 0, 47)]
    [InlineData("47 s", " s", 0, 47)]
    [InlineData("47S", " s", 0, 47)]
    [InlineData("12 gb", " GB", 0, 12)]
    [InlineData("80 %", " %", 0, 80)]
    [InlineData("-40 dB", " dB", 0, -40)]
    [InlineData("3x", "x", 0, 3)]
    [InlineData("1,5", "", 1, 1.5)]
    [InlineData("1.5", "", 1, 1.5)]
    [InlineData("2.5", " s", 0, 3)]
    [InlineData("-2.5", "", 0, -3)]
    [InlineData("1.005", "", 2, 1.0)]
    public void Numbers_are_read(string text, string suffix, int decimals, double expected)
    {
        Assert.True(TypedText.TryNumber(text, suffix, decimals, out var value));
        Assert.Equal(expected, value, 2);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("abc")]
    [InlineData("s")]
    [InlineData("12 min")]
    [InlineData("1 000")]
    [InlineData("1,000.5")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("1e5")]
    [InlineData("--3")]
    public void Garbage_is_not_a_number(string? text) => Assert.False(TypedText.TryNumber(text, " s", 0, out _));

    [Fact]
    public void Numbers_do_not_depend_on_the_culture()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.True(TypedText.TryNumber("1.5", "", 1, out var dot));
            Assert.True(TypedText.TryNumber("1,5", "", 1, out var comma));
            Assert.Equal(1.5, dot);
            Assert.Equal(1.5, comma);
            Assert.True(TypedText.TrySeconds("1,5 min", 120, out var seconds));
            Assert.Equal(90, seconds);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void The_real_minus_sign_is_a_minus()
    {
        Assert.True(TypedText.TryNumber("\u221240 dB", " dB", 0, out var value));
        Assert.Equal(-40, value);
    }

    [Fact]
    public void The_minus_sign_of_the_culture_is_a_minus()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            culture.NumberFormat.NegativeSign = "~";
            CultureInfo.CurrentCulture = culture;
            Assert.True(TypedText.TryNumber("~40", "", 0, out var value));
            Assert.Equal(-40, value);
            Assert.True(TypedText.TryNumber("-40", "", 0, out var plain));
            Assert.Equal(-40, plain);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(5, 0)]
    [InlineData(0.5, 1)]
    [InlineData(0.25, 2)]
    [InlineData(0.001, 2)]
    public void Decimals_follow_the_step(double step, int expected) => Assert.Equal(expected, TypedText.Decimals(step));

    [Theory]
    [InlineData("45 s", 120, 45)]
    [InlineData("45s", 120, 45)]
    [InlineData("45 SEC", 120, 45)]
    [InlineData("2 min", 30, 120)]
    [InlineData("2MIN", 30, 120)]
    [InlineData("2 m", 30, 120)]
    [InlineData("1,5 min", 30, 90)]
    [InlineData("45", 30, 45)]
    [InlineData("45", 59, 45)]
    [InlineData("3", 60, 180)]
    [InlineData("3", 600, 180)]
    [InlineData("10.4 s", 60, 10)]
    public void Seconds_are_read(string text, double current, double expected)
    {
        Assert.True(TypedText.TrySeconds(text, current, out var seconds));
        Assert.Equal(expected, seconds);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("min")]
    [InlineData("2 h")]
    [InlineData("two min")]
    [InlineData("NaN s")]
    public void Garbage_is_not_a_length(string? text) => Assert.False(TypedText.TrySeconds(text, 60, out _));

    [Theory]
    [InlineData("#6000FF")]
    [InlineData("6000FF")]
    [InlineData("6000ff")]
    [InlineData("##6000FF")]
    [InlineData("  #6000ff  ")]
    public void Hex_is_tolerant(string text) => Assert.Equal("#6000FF", TypedText.Hex(text));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("#60")]
    [InlineData("#6000F")]
    [InlineData("#6000FFF")]
    [InlineData("#6000GG")]
    [InlineData("60 00FF")]
    public void Hex_needs_six_digits(string? text) => Assert.Null(TypedText.Hex(text));
}
