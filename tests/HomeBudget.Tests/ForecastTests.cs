using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Spending;
using static HomeBudget.Tests.Make;

namespace HomeBudget.Tests;

/// <summary>The numbers on Forecast, seen from January 1, 2027.</summary>
public class ForecastTests
{
    private const int Card = 4, Truck = 5;
    private static readonly DateOnly Today = D("2027-01-01");

    private static Account Debt(int id, decimal owed, decimal? rate = null)
    {
        var debt = Account(id, -owed, "2027-01-01");
        (debt.Type, debt.Use, debt.InterestRate) = (AccountType.Loan, AccountUse.Payoff, rate);
        return debt;
    }

    private static RecurringItem Monthly(ItemKind kind, decimal amount, int? from, int? to = null) => Item(kind, amount, On(Repeats.Monthly, "2027-01-15"), from, to);

    private static DebtPlanner Planner(Account[] accounts, params RecurringItem[] items) =>
        new(new SpendingData { Accounts = [.. accounts], Items = [.. items] }, Today);

    private static string[] Ends(DebtPlan plan) => [.. plan.Debts.Select(debt => $"{debt.Account.Id} {debt.PaidOff:yyyy-MM-dd}")];

    [Fact]
    public void A_payment_moves_to_the_next_debt_when_one_is_done()
    {
        // 300 at 100 a month is done in March. The truck then gets 200 a month: 1000 - 300, then 200, 200, 200 and 100.
        var plan = Planner([Debt(Card, 300, 20), Debt(Truck, 1000)], Monthly(ItemKind.Transfer, 110, Checking, Card), Monthly(ItemKind.Transfer, 100, Checking, Truck)).Plan();
        Assert.Equal(["4 2027-03-15", "5 2027-07-15"], Ends(plan));
        Assert.Equal(D("2027-07-15"), plan.DebtFree);
        Assert.Equal((1300m, 0m, 8), (plan.Totals[0], plan.Totals[^1], plan.Totals.Count));
    }

    [Fact]
    public void Extra_goes_to_the_highest_interest_first_and_saves_interest()
    {
        var planner = Planner([Debt(Truck, 1000, 5), Debt(Card, 1000, 20)], Monthly(ItemKind.Transfer, 100, Checking, Card), Monthly(ItemKind.Transfer, 100, Checking, Truck));
        var (now, more) = (planner.Plan(), planner.Plan(100, DebtOrder.HighestInterestFirst));
        Assert.Equal(Card, more.Debts[0].Account.Id);
        Assert.True(more.Debts[0].Month < now.Debts.Single(debt => debt.Account.Id == Card).Month);
        Assert.True(more.Interest < now.Interest && more.DebtFree < now.DebtFree);
    }

    [Theory]
    [InlineData(34000, 6.25, 700)]
    [InlineData(24000, 5.6, 390)]
    [InlineData(12000, 19.7, 400)]
    [InlineData(5000, 0, 125)]
    public void A_fixed_payment_ends_a_loan_when_the_formula_says(decimal owed, double rate, decimal payment)
    {
        // The usual formula for the number of payments, worked out apart from the planner.
        var each = rate / 1200;
        var count = each == 0 ? (double)(owed / payment) : -Math.Log(1 - (double)owed * each / (double)payment) / Math.Log(1 + each);
        var planner = Planner([Debt(Truck, owed, (decimal)rate)], Monthly(ItemKind.Transfer, payment, Checking, Truck));
        Assert.Equal((int)Math.Ceiling(count), planner.Plan().Debts[0].Month);

        // And back: the payment for ten years takes ten years.
        var ten = planner.PaymentFor(planner.Debts[0], 10);
        Assert.InRange(Planner([Debt(Truck, owed, (decimal)rate)], Monthly(ItemKind.Transfer, ten, Checking, Truck)).Plan().Debts[0].Month!.Value, 118, 120);
    }

    [Fact]
    public void The_order_decides_who_gets_the_extra()
    {
        var planner = Planner([Debt(Truck, 3000, 5), Debt(Card, 4000, 20)], Monthly(ItemKind.Transfer, 100, Checking, Card), Monthly(ItemKind.Transfer, 100, Checking, Truck));
        var (small, high) = (planner.Plan(300), planner.Plan(300, DebtOrder.HighestInterestFirst));
        Assert.Equal((Truck, Card), (small.Debts[0].Account.Id, high.Debts[0].Account.Id));
        Assert.True(high.Interest < small.Interest);
    }

    [Fact]
    public void Borrowing_the_money_is_not_what_a_loan_costs_each_month()
    {
        var loan = Debt(Truck, 24000, 6);
        var bank = new BankAccount { ExternalId = "t", Name = "Truck", AccountId = Truck, Account = loan };
        var data = new SpendingData { Accounts = [loan], Items = [Monthly(ItemKind.Transfer, 400, Checking, Truck)],
            Bank = [new() { ExternalId = "1", Date = D("2026-12-01"), Amount = -24000, Description = "NEW LOAN", BankAccount = bank }] };
        Assert.Equal(0, new DebtActivity(data, loan, Today).Lately);
        Assert.NotNull(new DebtPlanner(data, Today).Plan().DebtFree);
    }

    [Fact]
    public void A_debt_that_grows_says_by_how_much_and_the_others_still_end()
    {
        var planner = Planner([Debt(Heloc, 12000, 10), Debt(Card, 200)], Monthly(ItemKind.Transfer, 300, Checking, Heloc), Monthly(ItemKind.Bill, 250, Heloc), Monthly(ItemKind.Transfer, 100, Checking, Card));
        Assert.Equal(new DebtMonthly(300, 250, 100), planner.Monthly(planner.Debts[1]));
        Assert.Equal((350, 50), (planner.Monthly(planner.Debts[1]).ToHold, planner.Monthly(planner.Debts[1]).Grows));
        var (plan, two) = (planner.Plan(), 2);
        Assert.Equal((Card, (int?)two), (plan.Debts[0].Account.Id, plan.Debts[0].Month));
        Assert.Equal("4 2027-02-15", Ends(plan)[0]);
    }

    [Fact]
    public void What_is_left_over_is_worked_out_for_a_month()
    {
        var pay = Item(ItemKind.Income, 1000, On(Repeats.EveryTwoWeeks, "2027-01-01"), to: Checking);
        var food = Item(ItemKind.SpendingFund, 860, On(Repeats.EveryBudget, "2027-01-01"), from: Checking);
        var data = new SpendingData { Accounts = [Account(Checking, 200, "2026-12-31", "2027-01-01")], Items = [pay, food] };
        // 140 every 14 days is 10 a day.
        Assert.Equal(304.17m, ComingBudgets.LeftOver(data, data.Accounts[0], Today));
    }

    [Fact]
    public void What_is_planned_to_go_on_a_debt_counts_against_it()
    {
        // 1000 owed, 300 paid and 200 charged every month: 100 less each time.
        var plan = Planner([Debt(Heloc, 1000)], Monthly(ItemKind.Transfer, 300, Checking, Heloc), Monthly(ItemKind.Bill, 200, Heloc)).Plan();
        Assert.Equal(D("2027-10-15"), plan.DebtFree);
        Assert.Equal(900, plan.Totals[1]);

        Assert.Null(Planner([Debt(Heloc, 1000)], Monthly(ItemKind.Transfer, 200, Checking, Heloc), Monthly(ItemKind.Bill, 200, Heloc)).Plan().DebtFree);
    }

    [Fact]
    public void An_interest_bill_is_not_counted_on_top_of_the_rate()
    {
        var interest = Monthly(ItemKind.Bill, 10, Heloc);
        interest.Category = new Category { Name = "Fees and Interest" };
        var payment = Monthly(ItemKind.Transfer, 110, Checking, Heloc);
        Assert.Equal(900, Planner([Debt(Heloc, 1000, 12)], payment, interest).Plan().Totals[1]);
        // Without a rate, the bill is all there is to go by.
        Assert.Equal(900, Planner([Debt(Heloc, 1000)], payment, interest).Plan().Totals[1]);
    }

    [Fact]
    public void Paying_a_loan_from_a_line_of_credit_stops_costing_it_when_the_loan_is_done()
    {
        // The HELOC pays the truck 100 and gets 300. It goes down 200 a month until the truck is done, then 300.
        var plan = Planner([Debt(Heloc, 1000), Debt(Truck, 200)], Monthly(ItemKind.Transfer, 300, Checking, Heloc), Monthly(ItemKind.Transfer, 100, Heloc, Truck)).Plan();
        Assert.Equal(["5 2027-02-15", "2 2027-04-15"], Ends(plan));
        Assert.Equal([1200, 900, 600, 300, 0], plan.Totals);
    }

    [Fact]
    public void A_debt_without_a_payment_gets_what_the_others_free_up()
    {
        var accounts = new[] { Debt(Card, 100), Debt(Truck, 100) };
        Assert.Null(Planner(accounts).Plan().DebtFree);
        Assert.Equal(2, Planner(accounts, Monthly(ItemKind.Transfer, 100, Checking, Card)).Plan().Debts.Max(debt => debt.Month));
        Assert.Equal(D("2027-02-28"), Planner(accounts).Plan(100).DebtFree);
    }

    [Fact]
    public void Nothing_owed_needs_no_plan()
    {
        var planner = Planner([Account(Checking, 100, "2027-01-01"), Debt(Card, 0, 20)]);
        Assert.Empty(planner.Debts);
        Assert.Single(planner.Plan().Totals);
    }

    // Budgets ahead

    [Fact]
    public void Coming_budgets_carry_on_from_each_other_and_name_the_rare_bill()
    {
        var pay = Item(ItemKind.Income, 1000, On(Repeats.EveryTwoWeeks, "2027-01-01"), to: Checking);
        var rent = Item(ItemKind.Bill, 900, On(Repeats.EveryTwoWeeks, "2027-01-02"), from: Checking);
        var tax = Item(ItemKind.Bill, 540, On(Repeats.Yearly, "2027-02-03"), from: Checking);
        var data = new SpendingData { Accounts = [Account(Checking, 200, "2026-12-31", "2027-01-01")], Items = [pay, rent, tax] };

        var coming = ComingBudgets.Of(data, data.Accounts[0], Today, 4);
        Assert.Equal([300, 400, -40, 60], coming.Select(one => one.Left));
        Assert.Equal([null, null, tax, null], coming.Select(one => one.Special?.Item));
        Assert.Equal(D("2027-02-03"), Assert.Single(ComingBudgets.Rare(data, Today)).Date);
        // Before the first budget starts, it begins with that one.
        Assert.Equal(D("2027-01-01"), ComingBudgets.Of(data, data.Accounts[0], D("2026-12-20"), 1)[0].Budget.Period.Start);
    }

    [Fact]
    public void Coming_budgets_count_spending_funds()
    {
        var pay = Item(ItemKind.Income, 1000, On(Repeats.EveryTwoWeeks, "2027-01-01"), to: Checking);
        var food = Item(ItemKind.SpendingFund, 400, On(Repeats.EveryBudget, "2027-01-01"), from: Checking);
        var data = new SpendingData { Accounts = [Account(Checking, 200, "2026-12-31", "2027-01-01")], Items = [pay, food] };
        Assert.Equal([800, 1400, 2000], ComingBudgets.Of(data, data.Accounts[0], Today, 3).Select(one => one.Left));
    }

    [Fact]
    public void What_left_lately_is_worked_out_for_one_budget_and_names_debts_without_a_plan()
    {
        var (checking, card) = (Account(Checking, 200, "2027-01-01", "2027-01-01"), Debt(Card, 500));
        BankTransaction Out(string date, decimal amount, string text, Account? to = null) => new()
        {
            ExternalId = date + text, Date = D(date), Amount = -amount, Description = text, BankAccount = new BankAccount { ExternalId = "c", Name = "Checking", AccountId = Checking, Account = checking },
            Transaction = to is null ? null : new Transaction { FromAccountId = Checking, FromAccount = checking, ToAccountId = to.Id, ToAccount = to, Amount = amount, Date = D(date) },
        };
        // December 3 to January 1 is 30 days, so two budgets of 15.
        var data = new SpendingData { Accounts = [checking, card], Bank = [Out("2026-12-03", 100, "SHOP"), Out("2026-12-10", 200, "CARD PAYMENT", card)] };
        var (all, debts) = ComingBudgets.Lately(data, checking, Today, 15)!.Value;
        Assert.Equal((150m, 100m, Card), (all, debts.Single().Amount, debts.Single().Debt.Id));

        data.Items.Add(new RecurringItem { Name = "Card", Kind = ItemKind.Transfer, FromAccountId = Checking, ToAccountId = Card, ToAccount = card });
        Assert.Empty(ComingBudgets.Lately(data, checking, Today, 15)!.Value.NotPlanned);
        Assert.Null(ComingBudgets.Lately(data, checking, D("2026-12-20"), 15));
    }
}
