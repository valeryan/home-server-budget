using HomeBudget.Budgeting;
using Microsoft.Extensions.Configuration;

namespace HomeBudget.Tests;

public class ShowTests
{
    [Theory]
    [InlineData("1250.5", "1250.50")]
    [InlineData("$1,250.50", "1250.50")]
    [InlineData(" 85 ", "85")]
    [InlineData("-3.10", "-3.10")]
    [InlineData("12.345", null)]
    [InlineData("eighty", null)]
    [InlineData("", null)]
    public void Reads_amounts_as_people_type_them(string text, string? expected) =>
        Assert.Equal(expected is null ? null : decimal.Parse(expected), Show.ReadMoney(text));

    private sealed class At(string utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.Parse(utc);
    }

    private static HomeClock Clock(string utc) => new(new At(utc), new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["TimeZone"] = "America/Chicago" }).Build());

    [Fact]
    public void Today_is_the_date_at_home_even_when_it_is_tomorrow_in_UTC() =>
        Assert.Equal(new DateOnly(2026, 12, 28), Clock("2026-12-29T03:00:00Z").Today);

    [Theory]
    [InlineData("2026-12-28T08:00:00Z", 1)] // 2 AM
    [InlineData("2026-12-28T09:00:00Z", 24)] // 3 AM exactly, so tomorrow
    [InlineData("2027-03-14T07:00:00Z", 1)] // 1 AM, and the clocks skip from 2 to 3
    public void Knows_how_long_until_three_in_the_morning(string utc, int hours) =>
        Assert.Equal(TimeSpan.FromHours(hours), Clock(utc).Until(new TimeOnly(3, 0)));
}
