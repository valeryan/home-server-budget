using HomeBudget.Budgeting;
using HomeBudget.Components.Wizard;
using HomeBudget.Data;
using HomeBudget.Rules;
using HomeBudget.Spending;
using HomeBudget.Suggestions;
using static HomeBudget.Tests.Make;

namespace HomeBudget.Tests;

/// <summary>
/// Made-up households that have little in common, each with another bank's wording. The setup guide has to make sense for all of them, so a limit
/// that is tuned to one can't quietly break the others. When one of these fails, change the rule and not the household.
/// </summary>
public class HouseholdTests
{
    private readonly Account checking = Account(Checking, 1000, "2026-12-28");
    private readonly BankAccount bank;
    private readonly List<BankTransaction> sent = [];
    private readonly List<Label> labels = [];
    private readonly List<Rule> rules = [];
    private readonly List<Account> accounts = [];
    private readonly List<Category> categories = [new() { Id = 1, Name = "Paycheck", IsIncome = true }, new() { Id = 2, Name = "Refunds", IsIncome = true }];

    public HouseholdTests()
    {
        accounts.Add(checking);
        bank = checking.BankAccount = new() { Id = 1, ExternalId = "c", Name = "Checking", AccountId = checking.Id, Account = checking };
        Sent("CORNER SHOP 11", -3.33m, "2026-12-28");
    }

    /// <param name="text">{n} is a number that is another one each time.</param>
    private void Sent(string text, decimal amount, params string[] days) => Sent(bank, text, amount, days);

    private void Sent(BankAccount bank, string text, decimal amount, params string[] days)
    {
        foreach (var day in days)
        {
            var id = sent.Count + 1;
            sent.Add(new() { Id = id, ExternalId = $"{id}", BankAccountId = bank.Id, BankAccount = bank, Date = D(day), Amount = amount, Description = text.Replace("{n}", $"{10000 + id * 7919 % 90000}") });
        }
    }

    private BankAccount Add(int id, string name, AccountType type)
    {
        var account = new Account { Id = id, Name = name, Type = type };
        accounts.Add(account);
        return account.BankAccount = new() { Id = id, ExternalId = $"{id}", Name = $"{name} XXXX{id}{id}{id}{id}", AccountId = id, Account = account };
    }

    private void Move(BankAccount from, BankAccount to, string text, decimal amount, params string[] days)
    {
        Sent(from, text, -amount, days);
        Sent(to, "MONEY RECEIVED", amount, days);
    }

    private static string[] Weeks(int count, int apart, string last) => [.. Enumerable.Range(0, count).Select(i => D(last).AddDays((i - count + 1) * apart).ToString("yyyy-MM-dd"))];
    private static string[] Months(int first, int last, int day) => [.. Enumerable.Range(first, last - first + 1).Select(month => $"2026-{month:00}-{day:00}")];

    /// <summary>The same, for an amount that is a little different each time.</summary>
    private void Changing(string text, decimal amount, params string[] days)
    {
        for (var i = 0; i < days.Length; i++) Sent(text, amount + i * 7 % 23 - 11, days[i]);
    }

    /// <summary>What the AI would say.</summary>
    private void Knows(string text, string category, bool isBill)
    {
        var known = categories.Find(one => one.Name == category);
        if (known is null) categories.Add(known = new() { Id = categories.Count + 1, Name = category });
        labels.Add(new() { Text = text, Payee = text, CategoryId = known.Id, Category = known, IsBill = isBill });
    }

    private Findings Found() => new(new SpendingData { Accounts = accounts, Bank = sent, Labels = labels, Rules = rules, Categories = categories }, checking);

    /// <summary>What is checked for them under Recurring.</summary>
    private static IEnumerable<(string, decimal)> Checked(Findings found) => found.Recurring.Where(one => one.IsLikely).Select(one => (one.Pattern.Text, one.Pattern.Usual)).Order();
    private static IEnumerable<string> Spending(Findings found) => found.Everyday.Select(one => one.Pattern.Text).Where(text => text != "CORNER SHOP").Distinct().Order();

    [Fact]
    public void Weekly_pay_and_rent_by_check()
    {
        Changing("ACME WAREHOUSE DES:PAYROLL ID:XXXXX{n} INDN:PAT DOE CO ID:XXXXX90210 PPD", 612, Weeks(26, 7, "2026-12-25"));
        Sent("CHECK {n}", -950, Months(7, 12, 2));
        Sent("CHECK {n}", -60, "2026-08-15");
        Changing("FRESH FOODS 22", -85, Weeks(25, 7, "2026-12-26"));
        // The same amount of gas and cash every few weeks is still just gas and cash.
        Sent("GAS N GO 77", -40, "2026-07-10", "2026-07-29", "2026-08-14", "2026-09-05", "2026-09-22", "2026-10-11", "2026-11-02", "2026-11-25", "2026-12-12");
        Sent("GAS N GO 77", -23, "2026-08-02", "2026-10-01");
        Sent("ATM CASH 9 MAIN ST", -100, "2026-07-12", "2026-08-01", "2026-08-20", "2026-09-15", "2026-10-05", "2026-11-01", "2026-11-28");
        Sent("ATM CASH 9 MAIN ST", -60, "2026-09-01");
        foreach (var (text, category) in new[] { ("CHECK", "Other"), ("FRESH FOODS", "Groceries"), ("GAS N GO", "Fuel"), ("ATM CASH", "Other") }) Knows(text, category, false);

        var found = Found();
        Assert.Equal((Repeats.Weekly, "Paycheck"), (found.Income.Single().Pattern.Rhythm!.Repeats, found.Income.Single().Suggestion.Category!.Name));
        Assert.Equal([("CHECK", 950m)], Checked(found));
        Assert.Single(found.Recurring);
        // The rule can't take every check for the rent.
        Assert.True(found.Recurring.Single().Suggestion.Rule.SmallestAmount > 60);
        Assert.Equal(["ATM CASH", "CHECK", "FRESH FOODS", "GAS N GO"], Spending(found));
    }

    [Fact]
    public void Several_small_incomes_and_no_paycheck()
    {
        Sent("Deposit Riverside Pension", 900, Months(7, 12, 3));
        Sent("ZELLE TRANSFER FROM TENANT", 800, Months(7, 12, 1));
        Sent("DESIGN CLIENT INVOICE", 1250, "2026-07-20", "2026-09-02");
        Sent("DESIGN CLIENT INVOICE", 2100, "2026-10-15", "2026-12-11");
        Sent("ONLINE TRANSFER TO DOE J SAVINGS XXXXXX9087 REF #{n}", -200, Months(7, 12, 16));

        var found = Found();
        // All of it is there to choose from. What the bank calls a transfer or a deposit could be their own money, so nobody checks it for them.
        Assert.Equal(["RIVERSIDE PENSION", "ZELLE TRANSFER FROM TENANT"], found.Income.Select(one => one.Pattern.Text).Order());
        Assert.All(found.Income, one => Assert.Equal((null, "It could be your own money."), (one.Suggestion.Category, one.Doubt)));
        Assert.Equal("DESIGN CLIENT INVOICE", found.MoreIncome.Single().Pattern.Text);
        Assert.Equal([("ONLINE TRANSFER TO DOE J SAVINGS XXXXXX9087", 200m)], Checked(found));
    }

    [Fact]
    public void Only_one_month_of_history()
    {
        Sent("ACME CO DIRECT DEP", 1850, "2026-12-04", "2026-12-18");
        Sent("OAK APARTMENTS", -1400, "2026-12-01");
        Sent("CITY POWER", -88, "2026-12-09");
        Changing("FRESH FOODS 22", -90, "2026-12-03", "2026-12-10", "2026-12-17", "2026-12-26");
        Knows("OAK APARTMENTS", "Housing", true);
        Knows("CITY POWER", "Utilities", true);
        Knows("FRESH FOODS", "Groceries", false);

        var found = Found();
        Assert.Equal("ACME CO DIRECT DEP", found.MoreIncome.Single().Pattern.Text);
        // Too early to plan anything, but the bills are listed.
        Assert.Empty(Checked(found));
        Assert.Equal(["CITY POWER", "OAK APARTMENTS"], found.Recurring.Select(one => one.Pattern.Text).Order());
        Assert.Equal(["FRESH FOODS"], Spending(found));
    }

    [Fact]
    public void A_bank_that_hides_part_of_each_payments_number()
    {
        Changing("CITY POWER DES:BILLPAY ID:XXXXX{n} INDN:PAT DOE CO ID:XXXXX44210 WEB", -90, Months(3, 12, 8));
        Sent("Online Banking transfer to SAV 7788 Confirmation# XXXXX{n}", -150, Months(3, 12, 11));
        Knows("CITY POWER DES:BILLPAY", "Utilities", true);

        var found = Found();
        Assert.Equal(["CITY POWER DES:BILLPAY", "ONLINE BANKING TRANSFER TO SAV"], Checked(found).Select(one => one.Item1));
        Assert.Empty(Spending(found));
    }

    [Fact]
    public void Few_bills_and_prices_that_change()
    {
        Sent("CITY TRANSIT PASS", -60, Months(7, 12, 1));
        Sent("TRASH SERVICE", -30, Months(1, 6, 9));
        Sent("TRASH SERVICE", -52, Months(7, 12, 9));
        // A flat price for each season.
        Sent("HEATING CO", -60, Months(1, 4, 9));
        Sent("HEATING CO", -20, Months(5, 9, 9));
        Sent("HEATING CO", -75, Months(10, 12, 9));
        Sent("PREPAID WIRELESS", -20, "2026-04-01", "2026-05-03", "2026-06-20", "2026-07-12", "2026-08-25", "2026-09-14", "2026-10-30", "2026-11-15", "2026-12-22");
        Sent("COFFEE HUT 3", -5.25m, "2026-10-01", "2026-10-15", "2026-11-02", "2026-11-20", "2026-12-09");
        Sent("COFFEE HUT 3", -9.75m, "2026-10-05", "2026-10-28", "2026-12-01");
        foreach (var text in new[] { "CITY TRANSIT PASS", "TRASH SERVICE", "HEATING CO", "PREPAID WIRELESS" }) Knows(text, "Utilities", true);
        Knows("COFFEE HUT", "Dining", false);

        var found = Found();
        Assert.Equal([("CITY TRANSIT PASS", 60m), ("HEATING CO", 75m), ("TRASH SERVICE", 52m)], Checked(found));
        // Bought whenever it runs out, so it's there to check if they want to plan it.
        Assert.Equal("PREPAID WIRELESS", found.Recurring.Single(one => !one.IsLikely).Pattern.Text);
        Assert.Equal(["COFFEE HUT"], Spending(found));
    }

    [Fact]
    public void A_flat_price_that_became_a_changing_one_is_still_one_bill()
    {
        Sent("CITY WATER", -45, Months(1, 7, 9));
        Sent("CITY WATER", -12, "2026-07-20");
        Changing("CITY WATER", -58, Months(8, 12, 9));
        Knows("CITY WATER", "Utilities", true);

        var found = Found();
        Assert.Equal("CITY WATER", Checked(found).Single().Item1);
        Assert.Single(found.Recurring);
        Assert.Empty(Spending(found));
    }

    [Fact]
    public void Money_moved_now_and_then_to_an_account_that_is_not_here()
    {
        Sent("Online Banking transfer to SAV 7788 Confirmation# XXXXX{n}", -150, "2026-08-03", "2026-09-19", "2026-12-02");
        Sent("Zelle transfer to Pat Doe Conf# XXXXX{n}", -35, "2026-08-04", "2026-09-29", "2026-12-07");
        // The AI has no say in what the bank calls a transfer, and Zelle can pay anybody.
        Knows("ONLINE BANKING TRANSFER TO SAV", "Groceries", true);

        var found = Found();
        Assert.Empty(found.Recurring);
        Assert.Equal([("ONLINE BANKING TRANSFER TO SAV", true, null), ("ZELLE TRANSFER TO PAT DOE CONF", false, null)], found.Everyday.Where(one => one.Pattern.Text != "CORNER SHOP")
            .Select(one => (one.Pattern.Text, one.IsMove, one.Suggestion.Category)).Order());
    }

    [Fact]
    public void A_bill_that_is_set_up_already_is_not_planned_again()
    {
        Changing("ACME INSURANCE", -91, Months(8, 12, 5));
        Sent("ACME INSURANCE", -31, "2026-10-17");
        Sent("ACME INSURANCE", -34, "2026-12-20");
        Knows("ACME INSURANCE", "Insurance", true);
        var bill = new RecurringItem { Id = 1, Name = "Car insurance", Kind = ItemKind.Bill, FromAccountId = checking.Id };
        rules.Add(new() { Id = 1, Name = "Car insurance", Contains = "ACME INSURANCE", Type = MoneyType.Expense, SmallestAmount = 75, LargestAmount = 110, RecurringItemId = 1, RecurringItem = bill });

        var found = Found();
        Assert.Equal([-31m, -34m], found.Recurring.Concat(found.Everyday).Where(one => one.Pattern.Text == "ACME INSURANCE").SelectMany(one => one.Pattern.Seen).Select(one => one.Amount));
        Assert.Empty(Checked(found));
    }

    [Fact]
    public void Their_own_savings_are_not_a_paycheck()
    {
        Sent("ONLINE TRANSFER FROM SAVINGS", 700, Months(7, 12, 4));
        var found = Found();
        Assert.Equal((false, "It could be your own money."), (found.Income.Single().IsLikely, found.Income.Single().Doubt));
        Assert.Null(Paycheck.Of(new() { Bank = sent }, [found], D("2026-12-28")));
    }

    [Fact]
    public void A_note_used_for_two_accounts_makes_no_rule()
    {
        var (loan, savings, joint) = (Add(7, "Boat loan", AccountType.Loan), Add(8, "Savings", AccountType.Savings), Add(9, "Joint", AccountType.Checking));
        Move(bank, loan, "Withdrawal Summer", 210, "2026-07-02", "2026-09-20");
        Move(bank, loan, "TRANSFER TO XXXX7777", 215, "2026-08-14", "2026-12-01");
        Move(joint, savings, "Withdrawal Summer", 95, "2026-07-11", "2026-10-03");

        var paid = Found().Everyday.Single(one => one.Pattern.Other == loan.Account);
        Assert.Equal(4, paid.Pattern.Seen.Count);
        Assert.Equal(("TRANSFER TO XXXX7777", false), (paid.Pattern.Text, paid.AsksEachTime));
        Assert.Empty(paid.Pattern.AlsoTexts!);

        // With only the note to go by, each one waits for a person.
        var moved = new Findings(new SpendingData { Accounts = accounts, Bank = sent }, joint.Account!).Everyday.Single();
        Assert.Equal((savings.Account, true), (moved.Pattern.Other, moved.AsksEachTime));
    }

    [Theory]
    // One small check came when the next rent was due.
    [InlineData(950, "2026-12-04")]
    // The rent went up first.
    [InlineData(890, "2026-12-04")]
    [InlineData(890, null)]
    // The small one came before any rent.
    [InlineData(950, "2026-01-05")]
    public void An_odd_check_does_not_replace_the_rent(int before, string? odd)
    {
        // The history ends when the next rent is due.
        sent[0].Date = D("2026-12-04");
        Sent("CHECK {n}", -before, Months(2, 6, 2));
        Sent("CHECK {n}", -950, Months(7, 11, 2));
        if (odd is not null) Sent("CHECK {n}", -60, odd);
        sent.Sort((one, other) => one.Date.CompareTo(other.Date));
        Knows("CHECK", "Housing", true);

        var found = Found();
        Assert.Equal([("CHECK", 950m)], Checked(found));
        // Nor can the rule take every check for the rent.
        var rule = found.Recurring.Single(one => one.IsLikely).Suggestion.Rule;
        Assert.True(rule is { SmallestAmount: > 700 and <= 950, LargestAmount: >= 950 and < 1300 });
    }

    [Theory]
    [InlineData(new[] { 50, 50, 50, 50, 50, 50, 50, 50, 50, 50, 50, 85 }, 85)]
    [InlineData(new[] { 120, 95, 70, 45, 20, 20, 20, 20, 20, 20, 20, 45 }, 20)]
    [InlineData(new[] { 60, 60, 60, 60, 20, 20, 20, 20, 20, 20, 20, 75 }, 75)]
    public void A_named_bill_stays_in_one_piece_whatever_it_costs(int[] amounts, int expected)
    {
        for (var i = 0; i < amounts.Length; i++) Sent("CITY GAS", -amounts[i], $"2026-{i + 1:00}-10");
        Knows("CITY GAS", "Utilities", true);
        var found = Found();
        Assert.Equal([("CITY GAS", (decimal)expected)], Checked(found));
        Assert.Single(found.Recurring);
        Assert.Empty(Spending(found));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void A_transfer_is_clear_even_if_the_other_account_has_less_history(int missing)
    {
        var savings = Add(8, "Savings", AccountType.Savings);
        Sent("Withdrawal Summer", -150, Months(1, 12, 5));
        Sent(savings, "MONEY RECEIVED", 150, Months(1 + missing, 12, 5));
        var moved = Found().Recurring.Single(one => one.Pattern.Other == savings.Account);
        Assert.Equal((true, null), (moved.IsLikely, moved.Doubt));
    }

    [Fact]
    public void A_sitter_paid_by_check_is_left_to_a_person_when_the_amount_says_nothing()
    {
        for (var i = 0; i < 12; i++) Sent("CHECK {n}", -140 - i * 50 % 130, D("2026-12-23").AddDays((i - 11) * 7).ToString("yyyy-MM-dd"));
        Sent("CHECK CARD PURCHASE CORNER TOYS 12", -180, "2026-11-20");
        Knows("CHECK", "Kids and School", true);
        var sitter = Found().Recurring.Single(one => one.Pattern.Text == "CHECK");
        Assert.Equal((false, "The bank writes the same for other payments."), (sitter.IsLikely, sitter.Doubt));
    }

    [Fact]
    public void A_sitter_paid_by_check_each_week_is_one_bill()
    {
        int[] amounts = [100, 150, 100, 180, 100, 160];
        var days = Weeks(amounts.Length, 7, "2026-12-23");
        for (var i = 0; i < amounts.Length; i++) Sent("CHECK {n}", -amounts[i], days[i]);
        Knows("CHECK", "Kids and School", true);
        var sitter = Found().Recurring.Single();
        Assert.Equal((6, Repeats.Weekly, true), (sitter.Pattern.Seen.Count, sitter.Pattern.Rhythm!.Repeats, sitter.IsLikely));
    }

    [Fact]
    public void Two_transfers_under_one_note_are_both_planned()
    {
        var (savings, joint) = (Add(8, "Savings", AccountType.Savings), Add(9, "Joint", AccountType.Checking));
        Move(bank, savings, "Withdrawal Summer", 100, Months(7, 12, 1));
        Move(bank, savings, "Withdrawal Summer", 120, Months(7, 12, 15));
        Move(bank, joint, "Withdrawal Summer", 40, "2026-09-22");
        Assert.Equal([100m, 120m], Found().Recurring.Where(one => one.IsLikely && one.Pattern.Other == savings.Account).Select(one => one.Pattern.Usual).Order());
    }

    [Fact]
    public void The_same_transfer_from_two_accounts_is_planned_on_each()
    {
        var (savings, joint, trip) = (Add(8, "Savings", AccountType.Savings), Add(9, "Joint", AccountType.Checking), Add(6, "Trip", AccountType.Savings));
        Move(bank, savings, "Withdrawal Summer", 100, Months(7, 12, 1));
        Move(joint, trip, "Withdrawal Summer", 100, Months(7, 12, 15));
        var data = new SpendingData { Accounts = accounts, Bank = sent };
        foreach (var (from, to) in new[] { (bank, savings), (joint, trip) })
        {
            var moved = new Findings(data, from.Account!).Recurring.Single();
            Assert.Equal((to.Account, true, null), (moved.Pattern.Other, moved.IsLikely, moved.Doubt));
        }
    }
}
