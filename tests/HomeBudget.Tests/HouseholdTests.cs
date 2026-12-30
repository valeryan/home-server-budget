using HomeBudget.Budgeting;
using HomeBudget.Data;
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
    private readonly List<Category> categories = [new() { Id = 1, Name = "Paycheck", IsIncome = true }, new() { Id = 2, Name = "Refunds", IsIncome = true }];

    public HouseholdTests()
    {
        bank = checking.BankAccount = new() { Id = 1, ExternalId = "c", Name = "Checking", AccountId = checking.Id, Account = checking };
        Sent("CORNER SHOP 11", -3.33m, "2026-12-28");
    }

    /// <param name="text">{n} is a number that is another one each time.</param>
    private void Sent(string text, decimal amount, params string[] days)
    {
        foreach (var day in days)
        {
            var id = sent.Count + 1;
            sent.Add(new() { Id = id, ExternalId = $"{id}", BankAccountId = bank.Id, BankAccount = bank, Date = D(day), Amount = amount, Description = text.Replace("{n}", $"{10000 + id * 7919 % 90000}") });
        }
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

    private Findings Found() => new(new SpendingData { Accounts = [checking], Bank = sent, Labels = labels, Categories = categories }, checking);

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
        // The AI has a say in this one, because no account number shows that it's a transfer.
        Knows("ONLINE BANKING TRANSFER TO SAV", "Other", false);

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
}
