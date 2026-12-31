using HomeBudget.Budgeting;
using HomeBudget.Data;
using static HomeBudget.Tests.Make;

namespace HomeBudget.Tests;

/// <summary>Two-week budgets from January 1, 2027: Jan 1 to 14, Jan 15 to 28, Jan 29 to Feb 11.</summary>
public class BudgetBookTests
{
    private readonly RecurringItem pay = Item(ItemKind.Income, 2000, On(Repeats.EveryTwoWeeks, "2027-01-01"), to: Checking);
    private readonly RecurringItem power = Item(ItemKind.Bill, 150, On(Repeats.Monthly, "2027-01-10"), from: Checking);
    private readonly RecurringItem food = Item(ItemKind.SpendingFund, 400, On(Repeats.EveryBudget, "2027-01-01"), from: Checking);

    private static Budget Work(decimal balance, string asOf, string day, RecurringItem[] items, params Transaction[] transactions) =>
        new BudgetBook([Account(Checking, balance, asOf, "2027-01-01")], items, transactions).On(Checking, D(day))!;

    [Fact]
    public void Before_anything_happens_everything_is_expected()
    {
        var budget = Work(500, "2026-12-31", "2027-01-05", [pay, power, food]);
        Assert.Equal((500m, 2000m, 550m, 1950m), (budget.StartingBalance, budget.MoneyIn, budget.MoneyOut, budget.ExpectedLeft));
    }

    [Fact]
    public void A_payment_replaces_the_plan_with_what_was_really_paid()
    {
        var budget = Work(500, "2026-12-31", "2027-01-05", [pay, power, food],
            Move("2027-01-09", 162.35m, from: Checking).Settling(power, "2027-01-10"));
        Assert.Equal(500 + 2000 - 162.35m - 400, budget.ExpectedLeft);
        Assert.Equal((150m, 162.35m, 0m), budget.Lines.Where(l => l.Item == power).Select(l => (l.Planned, l.Actual!.Value, l.Remaining)).Single());
    }

    [Fact]
    public void Spending_uses_up_a_fund_without_changing_what_is_left_at_the_end()
    {
        var spending = Move("2027-01-03", 120.10m, from: Checking).Split((120.10m, food));
        Assert.Equal(1950, Work(500, "2026-12-31", "2027-01-05", [pay, power, food], spending).ExpectedLeft);
    }

    [Fact]
    public void Going_over_a_fund_counts_in_full()
    {
        var spending = Move("2027-01-03", 430.25m, from: Checking).Split((430.25m, food));
        var budget = Work(500, "2026-12-31", "2027-01-05", [pay, power, food], spending);
        Assert.Equal(1950 - 30.25m, budget.ExpectedLeft);
        Assert.Equal(0, budget.Lines.Single(l => l.Item == food).Remaining);
    }

    [Fact]
    public void Only_the_part_of_a_receipt_for_a_fund_uses_it_up()
    {
        var receipt = Move("2027-01-03", 100, from: Checking).Split((60.01m, food), (39.99m, null));
        var budget = Work(500, "2026-12-31", "2027-01-05", [food], receipt);
        Assert.Equal(60.01m, budget.Lines.Single().Actual);
        Assert.Equal(500 - 400 - 39.99m, budget.ExpectedLeft);
    }

    [Fact]
    public void A_refund_frees_up_its_fund()
    {
        var budget = Work(500, "2026-12-31", "2027-01-05", [food],
            Move("2027-01-03", 450, from: Checking).Split((450, food)),
            Move("2027-01-06", 100, to: Checking).Split((100, food)));
        Assert.Equal(350, budget.Lines.Single().Actual);
        Assert.Equal(100, budget.ExpectedLeft);
    }

    [Fact]
    public void A_transfer_can_use_up_a_fund()
    {
        var allowance = Move("2027-01-03", 400, from: Checking, to: Savings).Split((400, food));
        var budget = Work(500, "2026-12-31", "2027-01-05", [food], allowance);
        Assert.Equal((400m, 100m), (budget.Lines.Single().Actual!.Value, budget.ExpectedLeft));
    }

    [Fact]
    public void Several_of_the_same_fund_in_one_budget_add_up()
    {
        var weekly = Item(ItemKind.SpendingFund, 100, On(Repeats.Weekly, "2027-01-01"), from: Checking);
        var line = Work(500, "2026-12-31", "2027-01-05", [weekly], Move("2027-01-02", 150, from: Checking).Split((150, weekly))).Lines.Single();
        Assert.Equal((200m, 50m), (line.Planned, line.Remaining));
    }

    [Fact]
    public void Paying_in_the_budget_before_is_not_counted_twice()
    {
        var rent = Item(ItemKind.Bill, 900, On(Repeats.Monthly, "2027-01-15"), from: Checking);
        var early = Move("2027-01-14", 900, from: Checking).Settling(rent, "2027-01-15");
        Assert.Equal(-400, Work(500, "2026-12-31", "2027-01-05", [rent], early).ExpectedLeft);

        var next = Work(500, "2026-12-31", "2027-01-20", [rent], early);
        Assert.Equal((-400m, -400m, 900m), (next.StartingBalance, next.ExpectedLeft, next.Lines.Single().Actual!.Value));
    }

    [Theory]
    [InlineData("2027-01-13", 2500)]
    [InlineData("2027-01-15", 2500)]
    [InlineData("2027-01-20", 2500)]
    public void Money_that_counts_in_the_next_budget_leaves_the_real_balance_alone(string today, decimal balance)
    {
        var early = Move("2027-01-13", 2000, to: Checking).Settling(pay, "2027-01-15");
        early.CountsOn = D("2027-01-15");
        var book = new BudgetBook([Account(Checking, balance, today, "2027-01-01")], [pay], [early, Move("2027-01-02", 100, to: Checking).Settling(pay, "2027-01-01")]);
        var (landed, dueIn) = (book.On(Checking, D("2027-01-05"))!, book.On(Checking, D("2027-01-20"))!);
        Assert.Equal((400m, 100m, 500m), (landed.StartingBalance, landed.MoneyIn, landed.ExpectedLeft));
        Assert.Equal((500m, 2000m, 2500m), (dueIn.StartingBalance, dueIn.MoneyIn, dueIn.ExpectedLeft));
        Assert.Equal(2500, book.BalanceOn(Account(Checking, balance, today), D("2027-01-14")));
    }

    [Fact]
    public void Each_payment_settles_only_the_time_it_was_for()
    {
        var weekly = Item(ItemKind.Bill, 50, On(Repeats.Weekly, "2027-01-01"), from: Checking);
        var budget = Work(500, "2026-12-31", "2027-01-05", [weekly], Move("2027-01-08", 50, from: Checking).Settling(weekly, "2027-01-08"));
        Assert.Equal([50m, 0m], budget.Lines.Select(line => line.Remaining));
        Assert.Equal(400, budget.ExpectedLeft);
    }

    [Fact]
    public void A_known_balance_partway_through_gives_the_same_answer_as_one_from_the_start()
    {
        Transaction[] moved =
        [
            Move("2027-01-01", 2000, to: Checking).Settling(pay, "2027-01-01"),
            Move("2027-01-03", 75.40m, from: Checking).Split((75.40m, food)),
        ];
        var atStart = Work(500, "2026-12-31", "2027-01-05", [pay, power, food], moved);
        var partway = Work(500 + 2000 - 75.40m, "2027-01-05", "2027-01-05", [pay, power, food], moved);
        Assert.Equal((atStart.StartingBalance, atStart.ExpectedLeft), (partway.StartingBalance, partway.ExpectedLeft));
        Assert.Equal((500m, 1950m), (partway.StartingBalance, partway.ExpectedLeft));
    }

    [Fact]
    public void Each_budget_starts_with_what_the_one_before_should_leave()
    {
        var book = new BudgetBook([Account(Checking, 500, "2026-12-31", "2027-01-01")], [pay, power, food], []);
        var first = book.On(Checking, D("2027-01-01"))!;
        var second = book.On(Checking, D("2027-01-15"))!;
        var third = book.On(Checking, D("2027-01-29"))!;
        Assert.Equal((first.ExpectedLeft, second.ExpectedLeft), (second.StartingBalance, third.StartingBalance));
        // The power bill falls in the first and third budgets, not the second.
        Assert.Equal((1950m, 3550m, 5000m), (first.ExpectedLeft, second.ExpectedLeft, third.ExpectedLeft));
    }

    [Fact]
    public void Money_that_moves_before_the_first_budget_changes_what_it_starts_with()
    {
        var budget = Work(500, "2026-12-20", "2027-01-05", [], Move("2026-12-28", 80, from: Checking), Move("2026-12-15", 999, from: Checking));
        Assert.Equal(420, budget.StartingBalance);
    }

    [Fact]
    public void Accounts_never_mix_except_through_a_transfer()
    {
        var onHeloc = Item(ItemKind.Bill, 300, On(Repeats.Monthly, "2027-01-05"), from: Heloc);
        var payBack = Item(ItemKind.Transfer, 250, On(Repeats.Monthly, "2027-01-08"), from: Checking, to: Heloc);
        var book = new BudgetBook(
            [Account(Checking, 500, "2026-12-31", "2027-01-01"), Account(Heloc, -1000, "2026-12-31", "2027-01-01")],
            [onHeloc, payBack],
            [Move("2027-01-06", 40, from: Heloc).Split((40, food))]);

        var checking = book.On(Checking, D("2027-01-05"))!;
        var heloc = book.On(Heloc, D("2027-01-05"))!;
        Assert.Equal(250, checking.ExpectedLeft);
        // Owes 1000, spends 300 and 40 more, gets 250 back.
        Assert.Equal(-1090, heloc.ExpectedLeft);
    }

    [Fact]
    public void A_transfer_every_budget_follows_the_account_it_leaves()
    {
        var payBack = Item(ItemKind.Transfer, 250, On(Repeats.EveryBudget, "2027-01-01"), from: Checking, to: Heloc);
        var book = new BudgetBook(
            [Account(Checking, 500, "2026-12-31", "2027-01-01"), Account(Heloc, -1000, "2026-12-31", "2027-01-01", BudgetLength.OneMonth)],
            [payBack], []);
        // Checking has budgets starting on January 1, 15 and 29.
        Assert.Equal(-250, book.On(Heloc, D("2027-01-05"))!.ExpectedLeft);
    }

    [Fact]
    public void Cents_stay_exact_over_years_of_budgets()
    {
        var odd = Item(ItemKind.Bill, 0.10m, On(Repeats.Weekly, "2027-01-01"), from: Checking);
        var book = new BudgetBook([Account(Checking, 1000, "2026-12-31", "2027-01-01")], [odd], []);
        // 260 budgets of two weeks, twice each.
        Assert.Equal(1000 - 52.00m, book.On(Checking, D("2027-01-01").AddDays(14 * 259))!.ExpectedLeft);
    }

    [Fact]
    public void An_account_without_a_budget_has_none() =>
        Assert.Null(new BudgetBook([Account(Savings, 10, "2027-01-01")], [], []).On(Savings, D("2027-01-05")));
}
