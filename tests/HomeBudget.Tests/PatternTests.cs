using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Rules;
using HomeBudget.Spending;
using HomeBudget.Suggestions;
using static HomeBudget.Tests.Make;

namespace HomeBudget.Tests;

/// <summary>What the history shows. All of it is made up.</summary>
public class PatternTests
{
    private readonly Account checking = Account(Checking, 1000, "2026-12-28"), savings = Account(Savings, 500, "2026-12-28");
    private readonly BankAccount bank, other;
    private readonly List<BankTransaction> sent = [];

    public PatternTests()
    {
        bank = checking.BankAccount = new() { Id = 1, ExternalId = "c", Name = "Checking XXXX1111", AccountId = checking.Id, Account = checking };
        other = savings.BankAccount = new() { Id = 2, ExternalId = "s", Name = "Savings XXXX2222", AccountId = savings.Id, Account = savings };
    }

    private void Sent(BankAccount on, string text, decimal amount, params string[] days) => sent.AddRange(days.Select(day => new BankTransaction
    {
        Id = sent.Count + day.GetHashCode(), ExternalId = $"{sent.Count}{day}", BankAccountId = on.Id, BankAccount = on, Date = D(day), Amount = amount, Description = text,
    }));

    private void Sent(string text, decimal amount, params string[] days) => Sent(bank, text, amount, days);

    private List<Pattern> Found() => Patterns.Find(new SpendingData { Accounts = [checking, savings], Bank = sent });

    [Theory]
    [InlineData(Repeats.Weekly, "2026-12-25", "2026-12-04", "2026-12-11", "2026-12-18")]
    [InlineData(Repeats.EveryTwoWeeks, "2026-12-31", "2026-11-05", "2026-11-19", "2026-12-03", "2026-12-17")]
    // The one before the holiday came a day early, and it still goes by Thursdays.
    [InlineData(Repeats.EveryTwoWeeks, "2026-12-10", "2026-10-29", "2026-11-12", "2026-11-25")]
    [InlineData(Repeats.Monthly, "2027-01-15", "2026-10-15", "2026-11-16", "2026-12-15")]
    // Due on the 30th, and seen after the weekend once.
    [InlineData(Repeats.Monthly, "2026-12-30", "2026-09-30", "2026-11-02", "2026-11-30")]
    [InlineData(Repeats.EveryThreeMonths, "2027-03-10", "2026-09-10", "2026-12-10")]
    public void Finds_how_often_something_comes(Repeats repeats, string next, params string[] days)
    {
        var rhythm = Patterns.FindRhythm([.. days.Select(D)]);
        Assert.Equal((repeats, D(next)), (rhythm!.Repeats, rhythm.Next));
    }

    [Fact]
    public void Shopping_has_no_rhythm()
    {
        Assert.Null(Patterns.FindRhythm([D("2026-12-01"), D("2026-12-04"), D("2026-12-13"), D("2026-12-14")]));
        // Two trips a month apart for very different amounts are only two trips.
        Sent("BULK BARN 77", -210, "2026-11-10");
        Sent("BULK BARN 77", -35, "2026-12-10");
        Assert.Null(Found().Single().Rhythm);
    }

    [Fact]
    public void A_schedule_can_start_before_the_last_one_seen()
    {
        Assert.Equal(D("2026-12-21"), new Rhythm(Repeats.Monthly, D("2027-01-21")).From(D("2026-12-18")).First);
        Assert.Equal(D("2026-12-18"), new Rhythm(Repeats.EveryTwoWeeks, D("2027-01-01")).From(D("2026-12-18")).First);
        Assert.Equal(["2027-02-28", "2027-03-31"], new Rhythm(Repeats.Monthly, D("2027-01-31")).From(D("2027-02-10")).Between(D("2027-02-01"), D("2027-04-01")).Text());
    }

    [Fact]
    public void Twice_a_month_keeps_both_days_whichever_comes_first()
    {
        var rhythm = Patterns.FindRhythm([D("2026-10-30"), D("2026-11-13"), D("2026-11-30"), D("2026-12-14")]);
        Assert.Equal(Repeats.TwiceAMonth, rhythm!.Repeats);
        var schedule = new Rhythm(Repeats.TwiceAMonth, D("2027-01-01"), 15).From(D("2026-12-10"));
        Assert.Equal(["2026-12-15", "2027-01-01", "2027-01-15"], schedule.Between(D("2026-12-01"), D("2027-01-20")).Text());
    }

    [Fact]
    public void Two_bills_under_one_name_are_told_apart_by_amount()
    {
        Sent("ACME INSURANCE 01", -80, "2026-10-05", "2026-11-05", "2026-12-05");
        Sent("ACME INSURANCE 01", -145, "2026-10-20", "2026-11-20", "2026-12-20");
        var found = Found().OrderBy(pattern => pattern.Smallest).ToList();
        Assert.Equal([(72m, 88m, "2027-01-05"), (130.5m, 159.5m, "2027-01-20")],
            found.Select(pattern => (pattern.Smallest!.Value, pattern.Largest!.Value, pattern.Rhythm!.Next.ToString("yyyy-MM-dd"))));
        Assert.Equal("Seen 3 times, about a month apart, always about the same amount.", found[0].Reason);
    }

    [Fact]
    public void The_other_account_comes_from_its_number_or_from_the_same_amount_arriving()
    {
        Sent("INTERNET TRANSFER TO : XXXX2222", -50, "2026-12-01");
        Sent("SWEEP OUT", -75, "2026-12-10");
        Sent(other, "SWEEP IN", 75, "2026-12-11");
        Assert.Equal([("INTERNET TRANSFER TO : XXXX2222", savings), ("SWEEP IN", checking), ("SWEEP OUT", savings)], Found().Select(pattern => (pattern.Text, pattern.Other!)));
    }

    [Fact]
    public void The_side_without_a_number_is_found_through_the_one_that_has_it()
    {
        Sent("INTERNET TRANSFER TO : XXXX2222", -50, "2026-12-01");
        Sent(other, "PAYMENT RECEIVED", 50, "2026-12-03");
        Assert.Equal(checking, Found().Single(pattern => pattern.IsMoneyIn).Other);
    }

    [Fact]
    public void A_purchase_that_matches_a_deposit_by_chance_is_not_a_transfer()
    {
        Sent("CORNER MARKET 0412", -40, "2026-12-01", "2026-12-05", "2026-12-09");
        Sent("CORNER MARKET 0412", -25, "2026-12-15");
        Sent(other, "BRANCH DEPOSIT", 25, "2026-12-15");
        Assert.Null(Found().Single(pattern => pattern.Text == "CORNER MARKET").Other);
    }

    [Theory]
    [InlineData("POINT OF SALE WITHDRAWAL SQ *RED BARN BAKERY   12 MAIN ST   MAPLETON", "RED BARN BAKERY")]
    [InlineData("Electronic Withdrawal CITY POWER / WEB PMT", "CITY POWER WEB PMT")]
    [InlineData("INTERNET TRANSFER FROM / : XXXX4411 REF 88", "INTERNET TRANSFER FROM : XXXX4411")]
    [InlineData("Withdrawal House", "WITHDRAWAL HOUSE")]
    [InlineData("CHECK 1042", "CHECK")]
    [InlineData("BIGSTORE*2K4", "BIGSTORE")]
    public void A_rule_looks_for_the_name_without_the_banks_wording(string description, string expected)
    {
        var text = RuleText.Suggest(description, null);
        Assert.Equal(expected, text);
        Assert.Contains(text, RuleText.Clean(description));
    }
}
