using HomeBudget.Budgeting;
using static HomeBudget.Tests.Make;

namespace HomeBudget.Tests;

public class ScheduleTests
{
    private static string[] Days(Schedule schedule, string start, string end) => schedule.Between(D(start), D(end)).Text();

    [Fact]
    public void Two_weeks_count_from_the_first_date_across_a_new_year() =>
        Assert.Equal(["2026-12-31", "2027-01-14", "2027-01-28"],
            Days(On(Repeats.EveryTwoWeeks, "2026-12-03"), "2026-12-20", "2027-01-31"));

    [Fact]
    public void Two_weeks_do_not_shift_when_the_clocks_change() =>
        Assert.Equal(["2027-03-04", "2027-03-18", "2027-04-01"],
            Days(On(Repeats.EveryTwoWeeks, "2027-03-04"), "2027-03-01", "2027-04-10"));

    [Fact]
    public void Nothing_happens_before_the_first_date() =>
        Assert.Equal(["2027-01-10"], Days(On(Repeats.Weekly, "2027-01-10"), "2026-01-01", "2027-01-16"));

    [Fact]
    public void Both_ends_are_included() =>
        Assert.Equal(["2027-01-01", "2027-01-08"], Days(On(Repeats.Weekly, "2027-01-01"), "2027-01-01", "2027-01-08"));

    [Fact]
    public void A_bill_on_the_30th_moves_to_the_end_of_February_and_back() =>
        Assert.Equal(["2027-01-30", "2027-02-28", "2027-03-30"],
            Days(On(Repeats.Monthly, "2026-06-30"), "2027-01-01", "2027-03-31"));

    [Fact]
    public void February_29_is_used_in_a_leap_year() =>
        Assert.Equal(["2028-02-29"], Days(On(Repeats.Monthly, "2026-01-31"), "2028-02-01", "2028-02-29"));

    [Fact]
    public void Last_day_of_the_month_can_start_in_a_short_month() =>
        Assert.Equal(["2027-02-28", "2027-03-31", "2027-04-30"],
            Days(On(Repeats.Monthly, "2027-02-28", lastDay: true), "2027-02-01", "2027-04-30"));

    [Fact]
    public void Twice_a_month_can_use_the_last_day() =>
        Assert.Equal(["2027-01-15", "2027-01-31", "2027-02-15", "2027-02-28"],
            Days(On(Repeats.TwiceAMonth, "2027-01-15", second: 31), "2027-01-01", "2027-02-28"));

    [Fact]
    public void Twice_a_month_works_when_the_second_day_comes_earlier_in_the_month() =>
        Assert.Equal(["2027-01-15", "2027-02-01", "2027-02-15"],
            Days(On(Repeats.TwiceAMonth, "2027-01-15", second: 1), "2027-01-01", "2027-02-15"));

    [Theory]
    [InlineData(Repeats.EveryThreeMonths, new[] { "2027-01-31", "2027-04-30", "2027-07-31", "2027-10-31" })]
    [InlineData(Repeats.EverySixMonths, new[] { "2027-04-30", "2027-10-31" })]
    [InlineData(Repeats.Yearly, new[] { "2027-10-31" })]
    public void Longer_gaps_count_in_months_from_the_first(Repeats repeats, string[] expected) =>
        Assert.Equal(expected, Days(On(repeats, "2026-10-31"), "2027-01-01", "2027-12-31"));

    [Fact]
    public void Splitting_a_range_never_loses_or_repeats_a_day()
    {
        foreach (var repeats in Enum.GetValues<Repeats>().Where(r => r != Repeats.EveryBudget))
        {
            var schedule = On(repeats, "2026-01-31", second: 15);
            var whole = Days(schedule, "2026-01-01", "2028-12-31");
            var pieces = new List<string>();
            for (var day = D("2026-01-01"); day <= D("2028-12-31"); day = day.AddDays(1))
                pieces.AddRange(schedule.Between(day, day).Text());
            Assert.Equal(whole, pieces);
        }
    }

    [Theory]
    [InlineData(Repeats.Yearly, "2026-12-20", "2025-12-22", 2)]
    [InlineData(Repeats.Yearly, "2026-12-30", "2028-01-02", 3)]
    [InlineData(Repeats.Yearly, "2028-02-29", "2026-02-28", 0)]
    [InlineData(Repeats.Monthly, "2026-12-30", "2026-11-02", 3)]
    [InlineData(Repeats.EveryThreeMonths, "2026-12-20", "2026-11-20", 30)]
    [InlineData(Repeats.EveryTwoWeeks, "2026-12-18", "2026-12-02", 2)]
    [InlineData(Repeats.EveryBudget, "2026-12-18", "2026-12-18", null)]
    [InlineData(Repeats.NoSchedule, "2026-12-18", "2026-12-18", null)]
    public void Knows_how_far_a_day_is_from_the_nearest_due_date(Repeats repeats, string first, string day, int? days) =>
        Assert.Equal(days, On(repeats, first).DaysFrom(D(day)));
}
