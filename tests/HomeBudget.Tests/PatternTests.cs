using HomeBudget.Budgeting;
using HomeBudget.Components.Wizard;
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

    private Finding Only(Func<Finding, bool>? which = null) => Listed().Single(which ?? (_ => true));

    private List<Finding> Listed(Account? on = null) => new Findings(History(), on ?? checking).Recurring;

    private readonly List<Label> labels = [];

    private SpendingData History() => new() { Accounts = [checking, savings], Bank = [.. sent], Labels = labels };

    private void Knows(string text, string payee, bool isBill = true) => labels.Add(new() { Text = text, Payee = payee, IsBill = isBill });

    private static string[] Months(int from, int to, int day) => [.. Enumerable.Range(from, to - from + 1).Select(month => $"2026-{month:00}-{day:00}")];

    /// <summary>Something new, so that what stopped shows.</summary>
    private void Newest() => Sent("CORNER MARKET", -12.34m, "2026-12-28");

    [Fact]
    public void A_bill_is_found_by_its_last_payments()
    {
        // The first one came at an odd time, and one month was skipped.
        Sent("CITY POWER", -120, "2026-01-29");
        Sent("CITY POWER", -120, [.. Months(3, 6, 15), .. Months(8, 12, 15)]);
        var bill = Only();
        Assert.Equal((Repeats.Monthly, D("2027-01-15"), 9, true), (bill.Pattern.Rhythm!.Repeats, bill.Pattern.Rhythm.Next, bill.Pattern.Times, bill.IsLikely));
    }

    [Fact]
    public void A_new_price_is_the_same_bill()
    {
        Sent("CLEAN CAR CLUB", -50, Months(1, 8, 12));
        Sent("CLEAN CAR CLUB", -70, Months(9, 12, 12));
        var bill = Only();
        Assert.Equal((70m, 12, true), (bill.Pattern.Usual, bill.Pattern.Times, bill.IsLikely));
        Assert.Contains($"{Show.Money(70)} now and {Show.Money(50)} before", bill.Pattern.Reason);
    }

    [Fact]
    public void A_new_price_is_found_among_other_payments_to_one_service()
    {
        Sent("PAYSERVICE", -19.99m, Months(6, 10, 5));
        Sent("PAYSERVICE", -21.99m, Months(11, 12, 5));
        Sent("PAYSERVICE", -88, "2026-07-19");
        Sent("PAYSERVICE", -7.5m, "2026-09-02", "2026-09-20");
        // Almost the same amount, by chance.
        Sent("PAYSERVICE", -21.89m, "2026-11-27");
        var bill = Only();
        Assert.Equal((21.99m, 7, true), (bill.Pattern.Usual, bill.Pattern.Times, bill.IsLikely));
        // Neither the old price nor the purchase that costs almost the same is what the rule looks for.
        Assert.Equal((21.99m, 21.99m), (bill.Suggestion.Rule.SmallestAmount!.Value, bill.Suggestion.Rule.LargestAmount!.Value));
    }

    [Fact]
    public void New_wording_is_the_same_bill_when_the_payee_and_the_schedule_agree()
    {
        Sent("PARENT HOLDINGS 4411 DEBIT", -60, Months(1, 5, 14));
        Sent("FASTNET WEB 88", -60, Months(6, 12, 14));
        Knows("PARENT HOLDINGS", "Fast Fiber");
        Knows("FASTNET WEB", "Fast Fiber");
        var bill = Only();
        Assert.Equal(("FASTNET WEB", 12, true, false), (bill.Pattern.Text, bill.Pattern.Times, bill.IsLikely, bill.IsPast));
    }

    [Fact]
    public void A_bill_that_moved_is_only_listed_where_it_is_paid_now()
    {
        Sent("ACME INSURANCE", -100, Months(4, 10, 20));
        Sent(other, "ACME INSURANCE", -80, Months(11, 12, 20));
        Newest();
        Assert.Empty(Listed());
        var bill = Listed(savings).Single();
        Assert.Equal((80m, 9, true), (bill.Pattern.Usual, bill.Pattern.Times, bill.IsLikely));
        Assert.Contains($"7 times from {checking.Name}", bill.Pattern.Reason);
    }

    [Fact]
    public void Another_policy_that_took_over_is_not_a_new_price()
    {
        Sent("ACME INSURANCE", -340, Months(1, 3, 7));
        Sent("ACME INSURANCE", -350, Months(4, 7, 7));
        Sent("ACME INSURANCE", -110, Months(9, 12, 7));
        Assert.Empty(new Findings(History(), checking).Everyday);
        var found = Listed();
        Assert.Equal([(110m, false, true), (350m, true, false)], found.Select(one => (one.Pattern.Usual, one.IsPast, one.IsLikely)).Order());
        Assert.Equal(121m, found.Single(one => !one.IsPast).Suggestion.Rule.LargestAmount);
    }

    [Fact]
    public void A_policy_that_ended_with_a_late_payment_stays_in_one_piece()
    {
        Sent("ACME INSURANCE", -340, Months(1, 3, 7));
        Sent("ACME INSURANCE", -350, Months(4, 6, 7));
        Sent("ACME INSURANCE", -350, "2026-07-20");
        Sent("ACME INSURANCE", -110, Months(9, 12, 7));
        Knows("ACME INSURANCE", "Acme Insurance");
        Assert.Empty(new Findings(History(), checking).Everyday);
        Assert.Equal([(4, false), (7, true)], Listed().Select(one => (one.Pattern.Seen.Count, one.IsPast)).Order());
    }

    [Fact]
    public void Extra_visits_do_not_hide_the_price_it_has_now()
    {
        Sent("CLEAN CAR CLUB", -50, Months(1, 8, 12));
        Sent("CLEAN CAR CLUB", -8, "2026-07-03", "2026-07-22");
        Sent("CLEAN CAR CLUB", -70, Months(9, 12, 12));
        Knows("CLEAN CAR CLUB", "Clean Car Club", isBill: false);
        Assert.Equal((70m, true), (Only().Pattern.Usual, Only().IsLikely));
    }

    [Fact]
    public void A_changing_bill_goes_by_what_it_came_to_lately()
    {
        foreach (var (amount, month) in new[] { 150, 155, 160, 170, 180, 190, 200, 240, 262, 255, 271, 280 }.Select((amount, i) => (amount, i + 1))) Sent("TALK MOBILE", -amount, $"2026-{month:00}-08");
        Assert.Equal(262, Only().Pattern.Usual);
    }

    [Fact]
    public void A_rule_leaves_out_single_payments_with_the_same_words()
    {
        Sent("ACME INSURANCE", -10, Months(4, 12, 20));
        Sent("ACME INSURANCE INC", -85, "2026-06-02");
        Knows("ACME INSURANCE", "Acme Insurance");
        Assert.Equal((7.5m, 12.5m), (Only().Suggestion.Rule.SmallestAmount!.Value, Only().Suggestion.Rule.LargestAmount!.Value));
    }

    [Fact]
    public void Two_purchases_on_one_day_are_not_a_bill()
    {
        Sent("QUICK FUEL", -33, "2026-10-30");
        Sent("QUICK FUEL", -12, "2026-10-30");
        Knows("QUICK FUEL", "Quick Phone");
        Assert.Empty(Listed());
    }

    [Fact]
    public void Two_bills_with_one_payee_at_the_same_time_stay_apart()
    {
        Sent("ACME INSURANCE", -100, Months(4, 12, 20));
        Sent("ACME INSURANCE INC", -80, Months(4, 12, 22));
        var found = Listed();
        Assert.Equal(2, found.Count);
        // "ACME INSURANCE" is in both, so only the amount says which one it is.
        var first = found.Single(finding => finding.Pattern.Text == "ACME INSURANCE").Suggestion.Rule;
        Assert.True(first.SmallestAmount > 80 && first.LargestAmount >= 100);
        Assert.Null(found.Single(finding => finding.Pattern.Text == "ACME INSURANCE INC").Suggestion.Rule.SmallestAmount);
    }

    [Fact]
    public void One_payment_is_not_a_monthly_bill()
    {
        Sent("HOME LENDER", -750, "2026-07-10");
        Sent(other, "HOME LENDER", -1400, Months(3, 12, 1));
        Knows("HOME LENDER", "Home Lender");
        Newest();
        var once = Only();
        Assert.Equal((true, false, "It only came once, on Jul 10, 2026."), (once.IsPast, once.IsLikely, once.Doubt));
        Assert.Equal((true, false), (Listed(savings).Single().IsLikely, Listed(savings).Single().IsPast));
    }

    [Fact]
    public void A_bill_that_stopped_says_so()
    {
        Sent("OLD GYM", -40, Months(2, 8, 10));
        Knows("OLD GYM", "Old Gym");
        Newest();
        var gone = Only();
        Assert.Equal((true, false, "The last one was on Aug 10, 2026."), (gone.IsPast, gone.IsLikely, gone.Doubt));
        Assert.Equal(D("2027-01-10"), new Draft(gone).Next);
    }

    [Fact]
    public void A_donation_that_is_sometimes_skipped_is_still_recurring()
    {
        Sent("TOWN CHARITY", -30, "2026-05-01", "2026-05-16", "2026-06-25", "2026-07-10", "2026-07-26", "2026-08-09", "2026-09-05", "2026-09-29", "2026-10-13");
        Knows("TOWN CHARITY", "Town Charity");
        Newest();
        Assert.Equal((true, false), (Only().IsLikely, Only().IsPast));
        Assert.Equal((Repeats.Monthly, D("2027-01-13")), (new Draft(Only()).Repeats, new Draft(Only()).Next));
    }

    [Fact]
    public void The_same_amount_on_schedule_is_a_bill_even_if_the_AI_says_no()
    {
        Sent("PLAIN BOX", -25, Months(9, 12, 18));
        Sent("SOME CAFE", -9, Months(10, 12, 18));
        Knows("PLAIN BOX", "Plain Box", isBill: false);
        Knows("SOME CAFE", "Some Cafe", isBill: false);
        Assert.Equal([("PLAIN BOX", true), ("SOME CAFE", false)], Listed().Select(finding => (finding.Pattern.Text, finding.IsLikely)).Order());
    }

    [Fact]
    public void A_payment_on_a_debt_here_needs_only_two()
    {
        savings.Type = AccountType.Loan;
        Sent("PAYMENT TO XXXX2222", -300, Months(11, 12, 17));
        Assert.True(Only().IsLikely);
    }

    [Fact]
    public void A_transfer_with_every_paycheck_comes_every_budget()
    {
        checking.BudgetDates = [new() { Start = D("2026-01-02"), Length = BudgetLength.TwoWeeks }];
        var day = D("2026-07-03");
        foreach (var gap in new[] { 0, 12, 15, 14, 11, 17, 14, 13, 16, 14 }) Sent("INTERNET TRANSFER TO XXXX2222", -100 - gap, (day = day.AddDays(gap)).ToString("yyyy-MM-dd"));
        Assert.Equal((true, true, false), (Only().IsLikely, Only().IsHabit, Only().IsPast));
        var draft = new Draft(Only());
        Assert.Equal((Repeats.EveryBudget, 114m), (draft.Repeats, draft.Amount!.Value));
    }

    [Fact]
    public void The_regular_visit_is_offered_apart_from_the_extras()
    {
        Sent("GREEN LAWNS", -45, "2026-08-03", "2026-08-20", "2026-09-28", "2026-10-15", "2026-11-28");
        Sent("GREEN LAWNS", -90, "2026-09-10", "2026-12-20");
        Knows("GREEN LAWNS", "Green Lawns", isBill: false);
        var found = new Findings(History(), checking);
        Assert.Equal((45m, 5, true), (found.Recurring.Single().Pattern.Usual, found.Recurring.Single().Pattern.Seen.Count, found.Recurring.Single().IsHabit));
        Assert.Equal((2, false), (found.Everyday.Single().Pattern.Seen.Count, found.Everyday.Single().IsHabit));
    }

    [Fact]
    public void Paying_through_a_service_says_nothing_about_what_it_was_for()
    {
        Sent("PAYPAL / INSTANT TRANSFER 7781", -14, "2026-09-02", "2026-09-21");
        Sent("PAYPAL / INSTANT TRANSFER 7781", -33, "2026-11-02");
        labels.Add(new() { Text = "PAYPAL INSTANT TRANSFER", Payee = "PayPal", Category = new() { Id = 9, Name = "Dining" } });
        var rest = new Findings(History(), checking).Everyday.Single().Suggestion;
        Assert.Equal(("PayPal", "PayPal", null), (rest.Service, rest.Payee, rest.Category));
        Assert.Null(RuleText.PaymentService("Movie Tickets", "PAYPAL *MOVIETICKETS"));
        Assert.Null(RuleText.PaymentService(null, "PAYPAL CREDIT PMT"));
    }

    [Fact]
    public void A_transfer_to_an_account_that_is_not_here_is_not_an_internet_bill()
    {
        Sent("INTERNET TRANSFER TO : XXXX7777", -40, "2026-07-03", "2026-08-19");
        labels.Add(new() { Text = "INTERNET TRANSFER TO : XXXX7777", Payee = "Internet", IsBill = true });
        var found = new Findings(History(), checking);
        Assert.Empty(found.Recurring);
        Assert.Equal((true, null), (found.Everyday.Single().IsMove, found.Everyday.Single().Suggestion.Payee));
        Assert.Equal("Transfer to account ending in 7777", new Draft(found.Everyday.Single()).Name);
    }

    [Fact]
    public void A_payment_plan_written_two_ways_is_still_a_debt()
    {
        Sent("PLANPAY 0412", -30, "2026-09-03", "2026-09-19", "2026-11-02");
        Sent("PLANPAY LOANS 0412", -41, "2026-10-03");
        labels.Add(new() { Text = "PLANPAY", Payee = "Planpay", CategoryId = 1, Category = new() { Id = 1, Name = "Debt Payments" } });
        labels.Add(new() { Text = "PLANPAY LOANS", Payee = "Planpay", CategoryId = 2, Category = new() { Id = 2, Name = "Other" } });
        var board = new FundBoard();
        board.Refresh([.. new Findings(History(), checking).Everyday.Select(finding => new Draft(finding))], [], [.. labels.Select(label => label.Category!)], (_, total) => total, _ => 0);
        Assert.Empty(board.Funds);
        // They are recorded as payments on a debt, whichever way the bank writes them.
        Assert.Equal((true, true), (board.MovedOut.Single().IsMove, board.MovedOut.Single().IsSorted));
        Assert.Equal([(1, null), (1, null)], board.Sorted().Select(one => (one.Rule.CategoryId!.Value, one.Rule.SpendingFundId)));
        board.Move(board.MovedOut.Single(), null);
        Assert.Empty(board.Sorted());
    }

    [Theory]
    [InlineData("Debt Payments", 30, true)]
    [InlineData("Other", 30, false)]
    [InlineData("Debt Payments", 0.12, false)]
    public void Payments_to_a_lender_are_only_recorded_alone_when_it_is_clear_what_they_are(string category, decimal first, bool isSorted)
    {
        Sent("RIVERSIDE FCU 0412", -first, "2026-09-03");
        Sent("RIVERSIDE FCU 0412", -41, "2026-10-19", "2026-12-02");
        labels.Add(new() { Text = "RIVERSIDE FCU", Payee = "Riverside FCU", CategoryId = 1, Category = new() { Id = 1, Name = category } });
        var board = new FundBoard();
        board.Refresh([.. new Findings(History(), checking).Everyday.Select(finding => new Draft(finding))], [], [labels[0].Category!], (_, total) => total, _ => 0);
        Assert.Equal(isSorted, board.MovedOut.Single().IsSorted);
    }

    [Fact]
    public void A_payment_to_another_bank_is_not_shopping()
    {
        Sent("ELECTRONIC WITHDRAWAL RIVERSIDE FCU 0412", -210, "2026-10-03", "2026-11-19");
        Sent("CORNER MARKET 0412", -21, "2026-10-04", "2026-11-19");
        Assert.Equal([("CORNER MARKET", false), ("RIVERSIDE FCU", true)], new Findings(History(), checking).Everyday.Select(finding => (finding.Pattern.Text, finding.IsMove)).Order());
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
    [InlineData("Withdrawal Boat", "WITHDRAWAL BOAT")]
    [InlineData("CHECK 1042", "CHECK")]
    [InlineData("BIGSTORE*2K4", "BIGSTORE")]
    public void A_rule_looks_for_the_name_without_the_banks_wording(string description, string expected)
    {
        var text = RuleText.Suggest(description, null);
        Assert.Equal(expected, text);
        Assert.Contains(text, RuleText.Clean(description));
    }
}
