using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Spending;
using static HomeBudget.Tests.Make;

namespace HomeBudget.Tests;

/// <summary>The numbers on Overview and on the payoff page. Two-week budgets from January 1, 2027.</summary>
public class OverviewTests
{
    private static readonly Category Food = new() { Id = 1, Name = "Groceries" }, Power = new() { Id = 2, Name = "Utilities" };

    private static SpendingData Data(Account[] accounts, RecurringItem[] items, params Transaction[] transactions) =>
        new() { Accounts = [.. accounts], Items = [.. items], Transactions = [.. transactions] };

    private static AccountView View(SpendingData data, string today, string? on = null) => AccountView.On(data, data.Accounts[0], D(on ?? today), D(today))!;

    private static Transaction For(Transaction transaction, Category category, RecurringItem? fund = null)
    {
        transaction.Lines = [new SplitLine { Amount = transaction.Amount, Category = category, CategoryId = category.Id, SpendingFundId = fund?.Id, SpendingFund = fund }];
        return transaction;
    }

    /// <summary>1,000 to begin with, 2,000 in on the 1st, a 300 bill on the 10th and 280 for food.</summary>
    private static (SpendingData Data, RecurringItem Bill, RecurringItem Fund) Budget()
    {
        var pay = Item(ItemKind.Income, 2000, On(Repeats.EveryTwoWeeks, "2027-01-01"), to: Checking);
        var bill = Item(ItemKind.Bill, 300, On(Repeats.Monthly, "2027-01-10"), from: Checking);
        var fund = Item(ItemKind.SpendingFund, 280, On(Repeats.EveryBudget, "2027-01-01"), from: Checking);
        (bill.Category, fund.Category) = (Power, Food);
        var data = Data([Account(Checking, 1000, "2026-12-31", "2027-01-01")], [pay, bill, fund],
            Move("2027-01-01", 2000, to: Checking).Settling(pay, "2027-01-01"), For(Move("2027-01-04", 140, Checking), Food, fund));
        return (data, bill, fund);
    }

    [Fact]
    public void The_chart_follows_what_happened_then_what_should_and_ends_where_the_budget_does()
    {
        var view = View(Budget().Data, "2027-01-07");
        var (was, ahead, planned) = view.Balances;

        Assert.Equal([1000, 3000, 3000, 3000, 2860, 2860, 2860, 2860], was);
        // The 140 left for food goes evenly over the seven days left, and the bill on its day.
        Assert.Equal([2840, 2820, 2500, 2480, 2460, 2440, 2420], ahead);
        Assert.Equal(view.Budget.ExpectedLeft, ahead[^1]);
        Assert.Equal((1000m, 2980m, 2420m), (planned[0], planned[1], planned[^1]));
        Assert.Equal(view.PlannedLeft, planned[^1]);
        Assert.Equal(2860, view.BalanceNow);
    }

    [Fact]
    public void A_budget_still_to_come_is_all_ahead_and_a_finished_one_is_all_behind()
    {
        var data = Budget().Data;
        var next = View(data, "2027-01-07", "2027-01-15").Balances;
        Assert.Equal((1, 14), (next.Was.Count, next.Ahead.Count));

        var over = View(data, "2027-01-20", "2027-01-07");
        Assert.Equal((15, 0), (over.Balances.Was.Count, over.Balances.Ahead.Count));
        Assert.Equal(over.Budget.ExpectedLeft, over.Balances.Was[^1]);
    }

    [Fact]
    public void The_last_day_still_shows_what_should_happen_on_it()
    {
        var (was, ahead, _) = View(Budget().Data, "2027-01-14").Balances;
        Assert.Equal((14, 1), (was.Count, ahead.Count));
    }

    [Fact]
    public void What_is_left_to_pay_and_to_spend_are_counted_apart()
    {
        var view = View(Budget().Data, "2027-01-07");
        Assert.Equal((300m, 140m), (view.StillToPay, view.LeftToSpend));
        Assert.Equal((140m, 580m), (view.Spent, view.PlannedSpending));
    }

    [Fact]
    public void Where_it_went_adds_up_to_what_was_spent()
    {
        var data = Budget().Data;
        var bank = new BankAccount { Id = 1, ExternalId = "a", Name = "a", AccountId = Checking, Account = data.Accounts[0] };
        data.Transactions.AddRange([
            For(Move("2027-01-05", 90, Checking), Power),
            // A refund comes off its category, and moving money isn't spending.
            For(Move("2027-01-06", 15, to: Checking), Food),
            Move("2027-01-06", 500, Checking, Savings),
        ]);
        data.Bank.Add(new BankTransaction { Id = 1, BankAccount = bank, BankAccountId = 1, ExternalId = "t", Description = "?", Date = D("2027-01-06"), Amount = -20 });

        var view = View(data, "2027-01-07");
        Assert.Equal([("Groceries", 125), ("Utilities", 90), (null, 20)], view.WhereItWent);
        Assert.Equal(view.Spent, view.WhereItWent.Sum(part => part.Amount));
    }

    [Fact]
    public void Only_what_is_in_the_budget_shown_counts_as_waiting_for_review()
    {
        var data = Budget().Data;
        var bank = new BankAccount { Id = 1, ExternalId = "a", Name = "a", AccountId = Checking, Account = data.Accounts[0] };
        data.Bank.AddRange(new[] { "2027-01-06", "2027-01-14", "2027-01-15" }.Select((day, i) =>
            new BankTransaction { Id = i + 1, BankAccount = bank, BankAccountId = 1, ExternalId = day, Description = "?", Date = D(day), Amount = -20 }));

        Assert.Equal((2, 1, 0), (View(data, "2027-01-20", "2027-01-01").ToReview, View(data, "2027-01-20").ToReview, View(data, "2027-01-20", "2027-01-29").ToReview));
        Assert.Equal(3, data.ToReview(data.Accounts[0]));
    }

    [Fact]
    public void The_last_budgets_stop_at_the_first_one()
    {
        var data = Budget().Data;
        Assert.Equal([D("2027-01-01"), D("2027-01-15"), D("2027-01-29")],
            AccountView.Last(6, data, data.Accounts[0], D("2027-02-01")).Select(view => view.Period.Start));
        Assert.Equal(2, AccountView.Last(2, data, data.Accounts[0], D("2027-02-01")).Count);
        Assert.Empty(AccountView.Last(6, data, data.Accounts[0], D("2026-12-20")));
    }

    // Payoff

    private static Account Loan(decimal owed, decimal? rate, string asOf = "2027-01-01")
    {
        var loan = Account(Heloc, -owed, asOf);
        (loan.Type, loan.Use, loan.InterestRate) = (AccountType.Loan, AccountUse.Payoff, rate);
        return loan;
    }

    [Fact]
    public void A_debt_is_paid_off_on_the_day_of_the_payment_that_finishes_it()
    {
        var payment = Item(ItemKind.Transfer, 100, On(Repeats.Monthly, "2027-01-20"), Checking, Heloc);
        var loan = Loan(1000, null);
        var payoff = Payoff.Of(Data([loan], [payment]), loan, D("2027-01-01"));

        Assert.Equal((1000m, D("2027-01-20"), D("2027-10-20")), (payoff.Owed, payoff.Next!.Date, payoff.PaidOff));
        Assert.Null(payoff.MonthlyInterest);
        Assert.Equal(D("2027-05-20"), Payoff.Of(Data([loan], [payment]), loan, D("2027-01-01"), 100).PaidOff);
    }

    [Fact]
    public void Interest_makes_a_payoff_take_longer_or_never_end()
    {
        var payment = Item(ItemKind.Transfer, 100, On(Repeats.Monthly, "2027-01-20"), Checking, Heloc);
        var loan = Loan(1000, 12);
        var payoff = Payoff.Of(Data([loan], [payment]), loan, D("2027-01-01"));
        // By hand: n = -ln(1 - 1000 * 0.01 / 100) / ln(1.01) = 10.6 payments.
        Assert.Equal((10m, D("2027-11-20")), (payoff.MonthlyInterest, payoff.PaidOff));
        // The interest comes out of the payment, so 90 of the first 100 comes off.
        Assert.Equal((1000m, 910m, 0m, 12), (payoff.Ahead![0], payoff.Ahead[1], payoff.Ahead[^1], payoff.Ahead.Count));

        var big = Loan(10000, 12);
        Assert.Null(Payoff.Of(Data([big], [payment]), big, D("2027-01-01")).PaidOff);
    }

    [Fact]
    public void A_payment_already_made_does_not_count_again()
    {
        var payment = Item(ItemKind.Transfer, 100, On(Repeats.Monthly, "2027-01-20"), Checking, Heloc);
        var loan = Loan(100, null, "2027-01-15");
        var early = Move("2027-01-10", 100, Checking, Heloc).Settling(payment, "2027-01-20");
        Assert.Equal(D("2027-02-20"), Payoff.Of(Data([loan], [payment], early), loan, D("2027-01-15")).Next!.Date);
    }

    [Fact]
    public void New_purchases_on_a_card_are_shown_next_to_the_plan_unless_they_are_planned()
    {
        var payment = Item(ItemKind.Transfer, 300, On(Repeats.Monthly, "2027-04-20"), Checking, Heloc);
        var card = Loan(1000, null, "2027-04-01");
        card.Type = AccountType.CreditCard;
        // 90 days: 292 of purchases less a refund of 22 is 270, so 91.25 in a month of 365 / 12 days.
        Transaction[] moves = [Move("2027-01-02", 292, Heloc, null), Move("2027-02-10", 22, null, Heloc), Move("2027-03-20", 300, Checking, Heloc)];
        var data = Data([card], [payment], moves);
        var activity = new DebtActivity(data, card, D("2027-04-01"));
        Assert.Equal(91.25m, activity.Lately);
        Assert.Equal([(3, 0m, 300m), (2, -22m, 0m), (1, 292m, 0m)], activity.Months.Select(month => (month.First.Month, month.WentOn, month.Paid)));

        Assert.Equal(101.39m, activity.PaidLately);

        // The plan is four payments of 300. What was bought lately doesn't change it.
        var payoff = Payoff.Of(data, card, D("2027-04-01"));
        Assert.Equal((91.25m, D("2027-07-20")), (payoff.Lately, payoff.PaidOff));

        var plan = Item(ItemKind.Bill, 50, On(Repeats.Monthly, "2027-04-05"), Heloc);
        Assert.Equal(0, Payoff.Of(Data([card], [payment, plan], moves), card, D("2027-04-01")).Lately);
    }

    [Fact]
    public void Without_a_payment_there_is_no_date()
    {
        var loan = Loan(1000, 5);
        var payoff = Payoff.Of(Data([loan], []), loan, D("2027-01-01"));
        Assert.True(payoff is { Next: null, PaidOff: null });
    }

    [Fact]
    public void History_uses_the_balances_that_were_kept_where_transactions_do_not_explain_them()
    {
        var loan = Loan(900, 5, "2027-03-01");
        // Paid 100 in February, but 20 of interest never showed up as a transaction.
        loan.Balances = [new() { Date = D("2027-01-20"), Balance = -980 }, new() { Date = D("2027-03-01"), Balance = -900 }];
        var data = Data([loan], [], Move("2027-01-10", 50, Checking, Heloc), Move("2027-02-10", 100, Checking, Heloc));

        var history = Payoff.History(data, loan, D("2027-03-01"));
        Assert.Equal((D("2027-01-10"), 980m), history[0]);
        Assert.Equal((D("2027-03-01"), 900m), history[^1]);
        Assert.Equal(980, -data.Book.BalanceWas(loan, D("2027-02-09")));
        Assert.Equal(880, -data.Book.BalanceWas(loan, D("2027-02-10")));
        Assert.Equal(1030, -data.Book.BalanceWas(loan, D("2027-01-09")));
        Assert.Empty(Payoff.History(Data([loan = Loan(1, null)], []), loan, D("2027-01-01")));
    }

    /// <summary>Checking pays the line of credit, which pays the truck. Some goes back to checking too.</summary>
    private static (SpendingData Data, RecurringItem LumpSum, RecurringItem Truck) Payments()
    {
        const int truckId = 9;
        var accounts = new[] { Account(Checking, 1000, "2026-12-31", "2027-01-01"), Account(Heloc, -5000, "2026-12-31", "2027-01-01"), Account(truckId, -9000, "2026-12-31") };
        (accounts[1].Type, accounts[2].Type) = (AccountType.LineOfCredit, AccountType.Loan);
        (accounts[0].Name, accounts[1].Name, accounts[2].Name) = ("Everyday", "Credit line", "Truck");
        RecurringItem Between(RecurringItem item, int from, int to)
        {
            (item.FromAccount, item.ToAccount) = (accounts.Single(a => a.Id == from), accounts.Single(a => a.Id == to));
            return item;
        }
        var lumpSum = Between(Item(ItemKind.Transfer, 400, On(Repeats.Monthly, "2027-01-05"), Checking, Heloc), Checking, Heloc);
        var truck = Between(Item(ItemKind.Transfer, 150, On(Repeats.Monthly, "2027-01-08"), Heloc, truckId), Heloc, truckId);
        Transaction Moved(string date, decimal amount, int from, int to)
        {
            var moved = Move(date, amount, from, to);
            (moved.FromAccount, moved.ToAccount) = (accounts.Single(a => a.Id == from), accounts.Single(a => a.Id == to));
            return moved;
        }
        var data = Data(accounts, [lumpSum, truck], Moved("2027-01-03", 50, Checking, Heloc), Moved("2027-01-05", 400, Checking, Heloc).Settling(lumpSum, "2027-01-05"), Moved("2027-01-06", 30, Heloc, Checking));
        return (data, lumpSum, truck);
    }

    [Fact]
    public void Money_into_a_debt_is_a_payment_and_money_out_of_one_is_a_transfer()
    {
        var (data, lumpSum, truck) = Payments();
        Assert.True(lumpSum.IsPayment);
        Assert.True(truck.IsPayment);

        var lines = View(data, "2027-01-07").Lines;
        Assert.Equal([("Payment to Credit line", "Payment"), ("Payment to Credit line", "Payment"), ("Transfer from Credit line", "Transfer")], lines.Select(line => (line.Name, line.Category!)));

        var debt = AccountView.On(data, data.Accounts[1], D("2027-01-07"), D("2027-01-07"))!;
        Assert.Equal(["Payment from Everyday", "Transfer to Everyday"], debt.Lines.Where(line => line.Line is null).Select(line => line.Name));
    }

    [Fact]
    public void Debt_payments_have_a_total_of_their_own_and_are_never_spending()
    {
        var (data, _, _) = Payments();
        var view = View(data, "2027-01-07");
        Assert.Equal((450m, 400m, 0m), (view.DebtPayments, view.PlannedDebtPayments, view.Spent));
        Assert.Equal(450, view.Expenses);

        // The line of credit pays the truck itself, and what comes into it is no payment of its own.
        var debt = AccountView.On(data, data.Accounts[1], D("2027-01-07"), D("2027-01-07"))!;
        Assert.Equal((0m, 150m, 30m), (debt.DebtPayments, debt.PlannedDebtPayments, debt.Expenses));

        Assert.False(View(Budget().Data, "2027-01-07").HasDebtPayments);
    }

    [Fact]
    public void A_payment_that_counts_toward_a_fund_is_only_counted_there()
    {
        var (data, _, _) = Payments();
        data.Transactions[0].Lines = [new SplitLine { Amount = 50, Category = Food, CategoryId = Food.Id }];
        var view = View(data, "2027-01-07");
        Assert.Equal((400m, 50m), (view.DebtPayments, view.Spent));
    }

    [Fact]
    public void Money_moved_in_for_a_fund_gives_it_more_and_leaves_the_plan_even()
    {
        var (data, bill, fund) = Budget();
        fund.FromAccount = data.Accounts[0];
        data.Transactions.Add(For(Move("2027-01-05", 100, Savings, Checking), Food, fund));
        var view = View(data, "2027-01-07");
        var line = view.Funds.Single();
        Assert.Equal((380m, 100m, 140m, 240m), (line.Planned, line.Added, line.Actual!.Value, line.Remaining));
        // The money came with it, so nothing about what's left changes, and it isn't spending or a refund.
        Assert.Equal((2420m, 2420m, 140m), (view.Budget.ExpectedLeft, view.PlannedLeft, view.Spent));
        Assert.Equal(view.PlannedLeft, view.Balances.Planned[^1]);
        Assert.Equal(140, view.Categories.Single(total => total.Name == "Groceries").Spent);
        Assert.Equal("Added to SpendingFund", view.Lines.Single(l => l.Effect == 100).Detail);
        Assert.NotNull(bill);
    }

    private static readonly Category Family = new() { Id = 3, Name = "Family", IsIncome = true }, Debts = new() { Id = 4, Name = "Debts" };

    private static Transaction Aside(Transaction transaction, Category toward, Category? category = null)
    {
        transaction.Lines = [new SplitLine { Amount = transaction.Amount, Category = category, CategoryId = category?.Id, TowardCategory = toward, TowardCategoryId = toward.Id }];
        return transaction;
    }

    [Fact]
    public void Money_set_aside_for_a_category_is_its_plan_and_never_counts_twice()
    {
        var data = Budget().Data;
        var before = View(data, "2027-01-07").Budget.ExpectedLeft;
        data = Budget().Data;
        data.Transactions.AddRange([Aside(Move("2027-01-02", 300, to: Checking), Debts, Family), Aside(Move("2027-01-03", 50, Savings, Checking), Debts)]);

        // Nothing is spent yet, so all of it is still expected to go.
        var view = View(data, "2027-01-07");
        Assert.Equal((before, 2350m, 350m, view.PlannedLeft), (view.Budget.ExpectedLeft, view.Income, view.SetAside, view.Budget.ExpectedLeft));
        Assert.Equal((490m, view.Budget.ExpectedLeft), (view.LeftToSpend, view.Balances.Ahead[^1]));
        Assert.Equal(new CategoryTotal("Debts", 350, 0, 350), view.Categories.Single(total => total.Name == "Debts"));
        Assert.Equal("Set aside for Debts", view.Lines.Single(line => line.Effect == 300).Detail);

        // Going over takes only the part that went over.
        data = new() { Accounts = data.Accounts, Items = data.Items, Transactions = [.. data.Transactions, For(Move("2027-01-05", 240, Checking), Debts), For(Move("2027-01-06", 130, Checking), Debts)] };
        view = View(data, "2027-01-07");
        Assert.Equal((before - 20, 140m), (view.Budget.ExpectedLeft, view.LeftToSpend));
        Assert.Equal(new CategoryTotal("Debts", 350, 370, 350), view.Categories.Single(total => total.Name == "Debts"));
        Assert.Equal([(-1, 130m), (-1, 240m), (1, 50m), (1, 300m)], view.PartsOf("Debts").Select(part => (part.IsSetAside ? 1 : -1, part.Amount)));

        // It's for this budget only.
        Assert.Empty(View(data, "2027-01-07", "2027-01-15").Budget.SetAside);
    }

    [Fact]
    public void Money_set_aside_for_a_category_with_a_fund_goes_into_the_fund_once()
    {
        var (data, _, fund) = Budget();
        fund.CategoryId = Food.Id;
        data.Transactions.Add(Aside(Move("2027-01-05", 100, to: Checking), Food, Family));
        var view = View(data, "2027-01-07");
        var line = view.Funds.Single();
        Assert.Equal((380m, 100m, 140m, 240m), (line.Planned, line.Added, line.Actual!.Value, line.Remaining));
        Assert.Empty(view.Budget.SetAside);
        Assert.Equal((2420m, 2420m), (view.Budget.ExpectedLeft, view.PlannedLeft));
        Assert.Equal(new CategoryTotal("Groceries", 380, 140, 100), view.Categories.Single(total => total.Name == "Groceries"));
    }

    [Fact]
    public void Income_can_go_into_a_fund_and_a_refund_only_takes_off_what_was_spent()
    {
        var (data, _, fund) = Budget();
        data.Transactions.Add(For(Move("2027-01-05", 100, to: Checking), Family, fund));
        data.Transactions.Add(For(Move("2027-01-06", 40, to: Checking), Food, fund));
        var view = View(data, "2027-01-07");
        var line = view.Funds.Single();
        Assert.Equal((380m, 100m, 100m, 280m), (line.Planned, line.Added, line.Actual!.Value, line.Remaining));
        Assert.Equal((2100m, 100m, 100m), (view.Income, view.SetAside, view.Spent));
    }
}
