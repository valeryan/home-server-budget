using HomeBudget.Budgeting;
using HomeBudget.Data;
using static HomeBudget.Tests.Make;

namespace HomeBudget.Tests;

public class OccurrenceTests
{
    private static readonly BudgetCalendar TwoWeeks = new([new BudgetDates { Start = D("2027-01-01"), Length = BudgetLength.TwoWeeks }]);

    private static (string, decimal)[] Of(RecurringItem item, string start, string end) =>
        [.. Occurrences.Of(item, TwoWeeks, D(start), D(end)).Select(o => (o.Date.ToString("MM-dd"), o.Amount))];

    [Fact]
    public void A_new_amount_only_applies_from_its_date()
    {
        var bill = Item(ItemKind.Bill, 80, On(Repeats.Monthly, "2027-01-10"), from: Checking);
        bill.ChangeTerms(D("2027-02-11"), 95, bill.Terms[0].Schedule);
        Assert.Equal([("01-10", 80m), ("02-10", 80m), ("03-10", 95m)], Of(bill, "2027-01-01", "2027-03-31"));
    }

    [Fact]
    public void A_new_schedule_takes_over_without_a_double_or_a_gap()
    {
        var bill = Item(ItemKind.Bill, 80, On(Repeats.Monthly, "2027-01-10"), from: Checking);
        bill.ChangeTerms(D("2027-02-01"), 80, On(Repeats.Monthly, "2027-02-20"));
        Assert.Equal([("01-10", 80m), ("02-20", 80m), ("03-20", 80m)], Of(bill, "2027-01-01", "2027-03-31"));
    }

    [Fact]
    public void Saving_the_same_terms_again_changes_nothing()
    {
        var bill = Item(ItemKind.Bill, 80, On(Repeats.Monthly, "2027-01-10"), from: Checking);
        bill.ChangeTerms(D("2027-02-01"), 80, On(Repeats.Monthly, "2027-01-10"));
        Assert.Single(bill.Terms);
    }

    [Fact]
    public void The_last_day_is_included_and_nothing_follows_it()
    {
        var bill = Item(ItemKind.Bill, 80, On(Repeats.Weekly, "2027-01-01"), from: Checking);
        bill.EndsOn = D("2027-01-15");
        Assert.Equal(["01-01", "01-08", "01-15"], Of(bill, "2027-01-01", "2027-02-28").Select(o => o.Item1));
    }

    [Fact]
    public void Every_budget_happens_once_per_budget()
    {
        var limit = Item(ItemKind.SpendingLimit, 400, On(Repeats.EveryBudget, "2027-01-01"), from: Checking);
        Assert.Equal(["01-01", "01-15", "01-29"], Of(limit, "2027-01-01", "2027-02-11").Select(o => o.Item1));
    }

    [Fact]
    public void Every_budget_counts_in_the_budget_it_was_added_in_but_a_change_waits_for_the_next()
    {
        var limit = Item(ItemKind.SpendingLimit, 400, On(Repeats.EveryBudget, "2027-01-05"), from: Checking);
        limit.ChangeTerms(D("2027-01-20"), 450, limit.Terms[0].Schedule);
        Assert.Equal([("01-01", 400m), ("01-15", 400m), ("01-29", 450m)], Of(limit, "2027-01-01", "2027-02-11"));
    }

    [Fact]
    public void A_one_time_change_affects_one_occurrence()
    {
        var bill = Item(ItemKind.Bill, 80, On(Repeats.Monthly, "2027-01-10"), from: Checking);
        bill.Changes.Add(new OneTimeChange { Scheduled = D("2027-02-10"), Amount = 120 });
        Assert.Equal([("01-10", 80m), ("02-10", 120m), ("03-10", 80m)], Of(bill, "2027-01-01", "2027-03-31"));
    }

    [Fact]
    public void Something_moved_shows_up_only_where_it_was_moved_to()
    {
        var bill = Item(ItemKind.Bill, 80, On(Repeats.Monthly, "2027-01-14"), from: Checking);
        bill.Changes.Add(new OneTimeChange { Scheduled = D("2027-01-14"), Date = D("2027-01-16") });
        Assert.Empty(Of(bill, "2027-01-01", "2027-01-14"));
        Assert.Equal([("01-16", 80m)], Of(bill, "2027-01-15", "2027-01-28"));
    }
}
