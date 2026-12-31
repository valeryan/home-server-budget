using HomeBudget.Budgeting;
using HomeBudget.Data;
using static HomeBudget.Tests.Make;

namespace HomeBudget.Tests;

/// <summary>A lawn service with 8 visits from February to November, and what it really charged in 2026.</summary>
public class ServiceTests
{
    private static readonly string[] Charged = ["2026-02-12", "2026-04-02", "2026-05-13", "2026-06-24", "2026-08-10", "2026-09-15", "2026-10-17", "2026-11-19"];

    private static Schedule Plan(int visits = 8, int from = 2, int to = 11, string first = "2026-01-01") =>
        new() { Repeats = Repeats.Service, First = D(first), Visits = visits, FromMonth = from, ToMonth = to };

    private static RecurringItem Lawn(params (string Name, int Month, decimal Amount)[] extras)
    {
        var item = Item(ItemKind.Bill, 60, Plan(), from: Checking);
        item.Extras = [.. extras.Select((extra, i) => new ServiceExtra { Id = i + 1, Name = extra.Name, Month = extra.Month, Amount = extra.Amount })];
        return item;
    }

    private static Transaction[] Paid(RecurringItem item, int count) =>
        [.. Charged.Take(count).Zip(item.Terms[0].Schedule.Between(D("2026-01-01"), D("2026-12-31")), (day, visit) => Move(day, 60, from: Checking).Settling(item, visit.ToString("yyyy-MM-dd")))];

    private static List<Occurrence> Year(RecurringItem item, int year = 2026) => [.. Occurrences.Of(item, null, new(year, 1, 1), new(year, 12, 31))];

    [Fact]
    public void Visits_are_spread_over_the_season_and_nothing_is_expected_outside_it()
    {
        var visits = Year(Lawn());
        Assert.Equal((8, "Visit 1 of 8", "Visit 8 of 8"), (visits.Count, visits[0].Visit, visits[^1].Visit));
        Assert.All(visits, visit => Assert.InRange(visit.Date, D("2026-02-01"), D("2026-11-30")));
        Assert.All(visits.Zip(visits.Skip(1)), pair => Assert.InRange(pair.Second.Date.DayNumber - pair.First.Date.DayNumber, 36, 39));
        Assert.Equal(8, Year(Lawn(), 2027).Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void The_next_visit_is_estimated_within_two_weeks_of_when_it_really_came(int paid)
    {
        var item = Lawn();
        item.Places = Service.Place(item, Paid(item, paid), D(Charged[paid - 1]));
        var next = Year(item)[paid];
        Assert.InRange(Math.Abs(next.Date.DayNumber - D(Charged[paid]).DayNumber), 0, 14);
        Assert.Equal(Charged.Take(paid), Year(item).Take(paid).Select(visit => visit.Date).Text());
    }

    [Fact]
    public void A_visit_that_does_not_come_moves_along_and_takes_the_rest_with_it()
    {
        var item = Lawn();
        item.Places = Service.Place(item, Paid(item, 2), D("2026-07-01"));
        var open = Year(item).Skip(2).Select(visit => visit.Date).ToList();
        Assert.Equal(D("2026-07-01"), open[0]);
        Assert.All(open.Zip(open.Skip(1)), pair => Assert.True(pair.Second > pair.First));
        Assert.True(open[^1] <= D("2026-11-30"));
    }

    [Fact]
    public void After_the_last_visit_nothing_is_expected_until_the_next_season()
    {
        var item = Lawn();
        item.Places = Service.Place(item, Paid(item, 8), D("2026-12-20"));
        Assert.Empty(Occurrences.Of(item, null, D("2026-11-20"), D("2027-01-31")));
        Assert.Equal(8, Year(item, 2027).Count);
    }

    [Fact]
    public void A_visit_can_be_skipped_or_moved()
    {
        var item = Lawn();
        var slots = item.Terms[0].Schedule.Between(D("2026-01-01"), D("2026-12-31")).ToList();
        item.Changes = [new() { Scheduled = slots[1], Amount = 0 }, new() { Scheduled = slots[2], Date = D("2026-07-10") }];
        item.Places = Service.Place(item, Paid(item, 1), D("2026-03-01"));
        var open = Year(item).Where(visit => visit.Amount > 0).Skip(1).ToList();
        Assert.Equal((6, D("2026-07-10"), "Visit 3 of 8"), (open.Count, open[0].Date, open[0].Visit));
        Assert.True(open[1].Date > D("2026-07-10"));
    }

    [Fact]
    public void Skipping_a_visit_does_not_bring_the_next_one_forward()
    {
        var item = Lawn();
        item.Places = Service.Place(item, Paid(item, 2), D("2026-05-01"));
        var (skipped, next) = (Year(item)[2], Year(item)[3]);
        item.Changes = [new() { Scheduled = skipped.Scheduled, Amount = 0 }];
        item.Places = Service.Place(item, Paid(item, 2), D("2026-05-01"));
        Assert.Equal(next.Date, Year(item).First(visit => visit.Amount > 0 && visit.Date > D("2026-05-01")).Date);
    }

    [Fact]
    public void Extras_have_their_own_month_and_price()
    {
        var visits = Year(Lawn(("Grub control", 5, 118), ("Aeration", 8, 118), ("Potash", 10, 57)));
        Assert.Equal((11, 773m), (visits.Count, visits.Sum(visit => visit.Amount)));
        Assert.Equal(("Aeration", 8), visits.Where(visit => visit.Amount == 118).Select(visit => (visit.Visit!, visit.Date.Month)).Last());
        Assert.Equal(11, visits.Select(visit => visit.Scheduled).Distinct().Count());
        Assert.Equal(64.42m, decimal.Round(PerMonth.Of(Lawn(("a", 5, 118), ("b", 8, 118), ("c", 10, 57)), BudgetLength.TwoWeeks), 2));
    }

    [Fact]
    public void A_season_can_go_on_into_the_next_year()
    {
        var item = Item(ItemKind.Bill, 90, Plan(5, 10, 3), from: Checking);
        item.Extras = [new() { Name = "Deep clean", Month = 2, Amount = 150 }];
        var visits = Occurrences.Of(item, null, D("2026-07-01"), D("2027-06-30")).ToList();
        Assert.Equal(6, visits.Count);
        Assert.All(visits, visit => Assert.InRange(visit.Date, D("2026-10-01"), D("2027-03-31")));
        Assert.Equal((2027, 2), visits.Where(visit => visit.Amount == 150).Select(visit => (visit.Date.Year, visit.Date.Month)).Single());
    }

    [Theory]
    [InlineData("2026-12-20", 2026)]
    [InlineData("2027-01-10", 2027)]
    [InlineData("2027-05-01", 2027)]
    public void A_charge_just_outside_the_season_still_belongs_to_the_nearest_one(string day, int year) =>
        Assert.Equal(year, Service.SeasonFor(Plan(), D(day))!.Value.Start.Year);
}
