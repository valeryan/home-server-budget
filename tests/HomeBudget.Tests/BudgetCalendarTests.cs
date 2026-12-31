using HomeBudget.Budgeting;
using HomeBudget.Data;
using static HomeBudget.Tests.Make;

namespace HomeBudget.Tests;

public class BudgetCalendarTests
{
    private static BudgetDates From(string start, BudgetLength length) => new() { Start = D(start), Length = length };

    private static string[] Budgets(string start, string end, params BudgetDates[] dates) =>
        [.. new BudgetCalendar(dates).Overlapping(D(start), D(end)).Select(p => $"{p.Start:MM-dd} {p.End:MM-dd}")];

    [Fact]
    public void Two_week_budgets_run_back_to_back() =>
        Assert.Equal(["12-31 01-13", "01-14 01-27"],
            Budgets("2027-01-01", "2027-01-20", From("2026-12-17", BudgetLength.TwoWeeks)));

    [Fact]
    public void A_month_that_starts_on_the_31st_does_not_drift() =>
        Assert.Equal(["01-31 02-27", "02-28 03-30", "03-31 04-29", "04-30 05-30"],
            Budgets("2027-01-31", "2027-05-01", From("2027-01-31", BudgetLength.OneMonth)));

    [Fact]
    public void Half_months_start_on_the_1st_and_15th_after_a_short_first_one() =>
        Assert.Equal(["01-05 01-14", "01-15 01-31", "02-01 02-14", "02-15 02-28"],
            Budgets("2027-01-01", "2027-02-20", From("2027-01-05", BudgetLength.TwiceAMonth)));

    [Fact]
    public void New_dates_shorten_the_budget_before_them_and_leave_older_ones_alone() =>
        Assert.Equal(["01-01 01-14", "01-15 01-28", "01-29 01-31", "02-01 02-28", "03-01 03-31"],
            Budgets("2027-01-01", "2027-03-05", From("2027-01-01", BudgetLength.TwoWeeks), From("2027-02-01", BudgetLength.OneMonth)));

    [Fact]
    public void There_is_no_budget_before_the_first_one() =>
        Assert.Null(new BudgetCalendar([From("2027-01-01", BudgetLength.OneWeek)]).Containing(D("2026-12-31")));

    [Fact]
    public void Every_day_is_in_exactly_one_budget()
    {
        foreach (var first in Enum.GetValues<BudgetLength>())
        foreach (var second in Enum.GetValues<BudgetLength>())
        {
            var calendar = new BudgetCalendar([From("2026-08-31", first), From("2027-03-10", second)]);
            var next = D("2026-08-31");
            foreach (var period in calendar.Overlapping(next, D("2028-06-30")))
            {
                Assert.Equal(next, period.Start);
                Assert.True(period.End >= period.Start);
                for (var day = period.Start; day <= period.End; day = day.AddDays(1)) Assert.Equal(period, calendar.Containing(day));
                next = period.End.AddDays(1);
            }
        }
    }

    [Fact]
    public void Changing_dates_replaces_later_changes_but_not_earlier_ones()
    {
        var account = Account(Checking, 0, "2027-01-01", "2027-01-01");
        account.ChangeBudgetDates(D("2027-03-01"), BudgetLength.OneMonth);
        account.ChangeBudgetDates(D("2027-02-01"), BudgetLength.OneWeek);
        Assert.Equal([(D("2027-01-01"), BudgetLength.TwoWeeks), (D("2027-02-01"), BudgetLength.OneWeek)],
            account.BudgetDates.Select(dates => (dates.Start, dates.Length)));
    }

    [Theory]
    [InlineData("2027-01-14", "2027-01-15", true)]
    [InlineData("2027-01-09", "2027-01-16", true)]
    [InlineData("2027-01-07", "2027-01-15", false)]
    [InlineData("2027-01-12", "2027-01-14", false)]
    [InlineData("2027-01-16", "2027-01-15", false)]
    public void Money_a_few_days_early_belongs_to_the_next_budget_only_if_it_was_due_there(string came, string due, bool isEarly)
    {
        var calendar = new BudgetCalendar([new BudgetDates { Start = Make.D("2027-01-01"), Length = BudgetLength.TwoWeeks }]);
        Assert.Equal(isEarly ? Make.D("2027-01-15") : null, calendar.CameEarlyFor(Make.D(came), Make.D(due))?.Start);
    }
}
