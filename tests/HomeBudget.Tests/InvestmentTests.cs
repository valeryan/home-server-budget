using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Rules;
using HomeBudget.Spending;
using HomeBudget.Suggestions;
using static HomeBudget.Tests.Make;

namespace HomeBudget.Tests;

/// <summary>What goes into investment accounts and what they could become, seen from January 1, 2027. Every amount is made up.</summary>
public class InvestmentTests
{
    private const int Plan = 6, Truck = 5;
    private static readonly DateOnly Today = D("2027-01-01");

    private static Account Retirement(decimal balance, InvestmentPlan? plan = null, params (string Day, decimal Balance)[] known)
    {
        var account = Account(Plan, balance, "2027-01-01");
        (account.Type, account.Investment) = (AccountType.Retirement, plan);
        account.Balances = [.. known.Select(one => new KnownBalance { AccountId = Plan, Date = D(one.Day), Balance = one.Balance })];
        account.BankAccount = new BankAccount { Id = 1, ExternalId = "k", Name = "Work 401k", AccountId = Plan, Account = account };
        return account;
    }

    private static InvestmentPlan Matched(decimal percent) => new() { Pay = 2000, Percent = percent, MatchRate = 50, MatchUpTo = 6, Until = 2046 };

    private static SpendingData Sent(Account account, params (string Day, decimal Amount, string Text)[] rows) => new()
    {
        Accounts = [account],
        Bank = [.. rows.Select((row, i) => new BankTransaction { Id = i + 1, ExternalId = $"{i}", Date = D(row.Day), Amount = row.Amount, Description = row.Text, BankAccountId = 1, BankAccount = account.BankAccount! })],
    };

    [Theory]
    [InlineData(4, 80, 40)]
    [InlineData(6, 120, 60)]
    [InlineData(10, 200, 60)]
    public void The_match_stops_at_its_share_of_pay(decimal percent, decimal yours, decimal employer)
    {
        var plan = Matched(percent);
        Assert.Equal((yours, employer), (plan.Yours, plan.EmployerFor(plan.Yours)));
        Assert.Equal((yours * 26 / 12, employer * 26 / 12), plan.Monthly());
    }

    [Fact]
    public void Growth_follows_the_usual_formula()
    {
        var plan = new InvestmentPlan { Often = Repeats.Monthly, Amount = 100, Growth = 6, Until = 2036 };
        var ahead = Growth.Of(plan, 10_000, Today);
        var months = plan.MonthsFrom(Today);
        var each = Math.Pow(1.06, 1 / 12d);
        var expected = 10_000 * Math.Pow(each, months) + 100 * (Math.Pow(each, months) - 1) / (each - 1);
        Assert.Equal(119, months);
        Assert.Equal((double)ahead.Expected[^1], expected, 1);
        Assert.True(ahead.Cautious[^1] < ahead.Expected[^1] && ahead.Expected[^1] < ahead.Strong[^1]);
    }

    [Fact]
    public void Cash_only_grows_by_what_goes_in_and_never_goes_below_zero()
    {
        var plan = new InvestmentPlan { Often = Repeats.Monthly, Amount = 100, Spends = 40, Invested = 0, Until = 2027 };
        var ahead = Growth.Of(plan, 500, Today);
        Assert.Equal(500 + 11 * 60, ahead.Expected[^1]);
        Assert.False(ahead.HasRange);
        plan.Spends = 300;
        Assert.Equal(0, Growth.Of(plan, 500, Today).Expected[^1]);
    }

    [Fact]
    public void An_HSA_starts_as_cash_and_a_401k_as_invested()
    {
        var account = Retirement(1);
        Assert.Equal(100, InvestmentPlan.Of(account, Today).Invested);
        account.Type = AccountType.HealthSavings;
        Assert.Equal(0, InvestmentPlan.Of(account, Today).Invested);
    }

    [Fact]
    public void Repayments_are_not_contributions_or_growth()
    {
        // Fidelity sends contributions as money going out, split across the funds.
        var account = Retirement(11_500, Matched(6), ("2026-12-01", 10_000));
        var activity = new InvestmentActivity(Sent(account,
            ("2026-11-27", -180, "CONTRIBUTION"),
            ("2026-12-11", -120, "CONTRIBUTION"), ("2026-12-11", -60, "CONTRIBUTION"), ("2026-12-11", 200, "LOAN REPAYMENT"),
            ("2026-12-25", -180, "CONTRIBUTION"), ("2026-12-25", 200, "LOAN REPAYMENT"), ("2026-12-28", 15, "DIVIDEND DISTRIBUTION")), account, Today);
        var result = activity.Result!;
        Assert.Equal((360m, 400m, 0m, 740m), (result.PutIn, result.PaidBack, result.TakenOut, result.Growth));
        Assert.Null(result.Yearly);
        Assert.Equal(decimal.Round(360m / 28 * 365 / 12, 2), activity.PutInLately);
        Assert.Equal([InvestmentMoveKind.Inside, InvestmentMoveKind.PutIn, InvestmentMoveKind.LoanPaidBack, InvestmentMoveKind.PutIn, InvestmentMoveKind.LoanPaidBack, InvestmentMoveKind.PutIn], activity.Moves.Select(move => move.Kind));
        Assert.Equal(180, activity.Moves.First(move => move.Date == D("2026-12-11")).Amount);
        Assert.Equal(2 / 3m, account.Investment!.YourShare!.Value, 10);
    }

    [Theory]
    [InlineData("LOAN WITHDRAWAL", InvestmentMoveKind.TakenOut)]
    [InlineData("Loan Repayments", InvestmentMoveKind.LoanPaidBack)]
    [InlineData("Loanrepayment", InvestmentMoveKind.LoanPaidBack)]
    [InlineData("Loanwithdrawal", InvestmentMoveKind.TakenOut)]
    [InlineData("Employercontribution", InvestmentMoveKind.PutIn)]
    [InlineData("EMPLOYER MATCH", InvestmentMoveKind.PutIn)]
    [InlineData("PAYROLL DEFERRAL", InvestmentMoveKind.PutIn)]
    [InlineData("NEW YORK LIFE LOAN REPAYMENT", InvestmentMoveKind.LoanPaidBack)]
    [InlineData("NEW LOAN", InvestmentMoveKind.TakenOut)]
    [InlineData("LOAN MAINTENANCE FEE", InvestmentMoveKind.Inside)]
    [InlineData("WITHDRAWAL FEE", InvestmentMoveKind.Inside)]
    [InlineData("DISTRIBUTION FEE", InvestmentMoveKind.Inside)]
    [InlineData("DEBIT CARD REPLACEMENT FEE", InvestmentMoveKind.Inside)]
    [InlineData("EXCESS CONTRIBUTION WITHDRAWAL", InvestmentMoveKind.TakenOut)]
    [InlineData("RETURN OF EXCESS CONTRIBUTION", InvestmentMoveKind.TakenOut)]
    [InlineData("PARTIC CONTR CURRENT PARTICIPANT CUR YR (Cash)", InvestmentMoveKind.PutIn)]
    [InlineData("realizedGainLoss", InvestmentMoveKind.Inside)]
    [InlineData("SOMETHING ELSE", InvestmentMoveKind.Unknown)]
    [InlineData("NORMAL DISTRIBUTION", InvestmentMoveKind.TakenOut)]
    [InlineData("LONG-TERM CAP GAIN DISTRIBUTION", InvestmentMoveKind.Inside)]
    [InlineData("Change in Market Value", InvestmentMoveKind.Inside)]
    public void The_words_say_what_moved(string text, InvestmentMoveKind kind)
    {
        var account = Retirement(1);
        Assert.Equal(kind, new InvestmentActivity(Sent(account, ("2026-12-11", 50, text)), account, Today).Moves.Single().Kind);
    }

    [Fact]
    public void A_year_of_balances_gives_a_yearly_return()
    {
        // 10% on what was there all year, and on half of what came in along the way.
        var account = Retirement(12_050, null, ("2026-01-01", 10_000));
        Assert.Equal(10.0m, new InvestmentActivity(Sent(account, ("2026-07-01", 1000, "CONTRIBUTION")), account, Today).Result!.Yearly);
    }

    [Fact]
    public void A_loan_goes_down_with_every_payment_and_its_payments_go_back_in()
    {
        var plan = new InvestmentPlan { Growth = 0, Until = 2027, Loans = [new() { Name = "Roof", Owed = 1000, OwedOn = D("2026-12-04"), Payment = 100 }] };
        // Two payments went by in four weeks, and eight are left.
        var loan = LoanPayback.All(plan, Today).Single();
        Assert.Equal((800m, 800m, 8, D("2027-04-16")), (loan.Owed, loan.Monthly.Sum(), loan.Payments, loan.PaidOff!.Value));
        Assert.Equal(5800, Growth.Of(plan, 5000, Today).Expected[^1]);

        plan.Loans[0].InterestRate = 10;
        Assert.True(LoanPayback.All(plan, Today).Single().Monthly.Sum() > 800);
        plan.Loans[0].Payment = 1;
        Assert.Null(LoanPayback.All(plan, Today).Single().PaidOff);
    }

    [Fact]
    public void Payments_left_match_what_the_plan_says()
    {
        // 10,000 at 8% over 130 payments every two weeks is 93.45 each, rounded to the cent. A few cents left over don't make another payment.
        var plan = new InvestmentPlan { Until = 2046 };
        var loan = new InvestmentLoan { Name = "LOAN1", Borrowed = 10_000, Owed = 10_000, OwedOn = Today, InterestRate = 8, Payment = 93.45m };
        Assert.Equal(130, LoanPayback.Of(loan, plan, Today).Payments);
        Assert.Equal(129, LoanPayback.Of(loan, plan, Today.AddDays(14)).Payments);
        Assert.Equal(LoanPayback.Of(loan, plan, Today).PaidOff, LoanPayback.Of(loan, plan, Today.AddDays(40)).PaidOff);
        loan.Owed = 4_000;
        Assert.Equal(60, LoanPayback.Of(loan, plan, Today).Paid);
    }

    [Theory]
    [InlineData(1900, true)]
    [InlineData(1000, false)]
    [InlineData(0, true)]
    public void The_day_only_matters_for_a_loan_that_could_be_new(decimal owed, bool isNew)
    {
        var loan = new InvestmentLoan { Name = "LOAN1", Borrowed = 2000, Owed = owed, OwedOn = Today, Payment = 50 };
        Assert.Equal(isNew, LoanPayback.CouldBeNew(loan, new InvestmentPlan(), D("2026-12-01")));
        Assert.False(LoanPayback.CouldBeNew(loan, new InvestmentPlan(), null));
    }

    private static SpareMoney Spare(decimal owed, decimal rate, InvestmentPlan plan)
    {
        var debt = Account(Truck, -owed, "2027-01-01");
        (debt.Type, debt.Use, debt.InterestRate) = (AccountType.Loan, AccountUse.Payoff, rate);
        var data = new SpendingData { Accounts = [debt], Items = [Item(ItemKind.Transfer, 300, On(Repeats.Monthly, "2027-01-15"), Checking, Truck)] };
        return new SpareMoney(new DebtPlanner(data, Today), plan, 5000, DebtOrder.SmallestFirst);
    }

    [Theory]
    [InlineData(20, false)]
    [InlineData(2, true)]
    public void Spare_money_belongs_where_the_rate_is_higher(decimal rate, bool isAccount)
    {
        var spare = Spare(10_000, rate, new InvestmentPlan { Until = 2046 });
        var (debt, account) = (spare.ToDebt(200), spare.ToAccount(200));
        Assert.Equal(isAccount, account.Total > debt.Total);
        Assert.True(debt.DebtFree < account.DebtFree);
        Assert.Equal((0m, 0m), (debt.Owed, account.Owed));
    }

    /// <summary>One loan without interest, and what pays it.</summary>
    private static DebtPlanner Free(decimal owed, params RecurringItem[] payments)
    {
        var debt = Account(Truck, -owed, "2027-01-01");
        (debt.Type, debt.Use) = (AccountType.Loan, AccountUse.Payoff);
        return new DebtPlanner(new SpendingData { Accounts = [debt], Items = [.. payments] }, Today);
    }

    private static RecurringItem Pays(decimal amount, string day = "2027-01-15", string? endsOn = null)
    {
        var item = Item(ItemKind.Transfer, amount, On(Repeats.Monthly, day), Checking, Truck);
        item.EndsOn = endsOn is null ? null : D(endsOn);
        return item;
    }

    private static void SpendsTheSame(DebtPlanner planner, decimal extra, int months, decimal planned, decimal? monthly = null)
    {
        foreach (var more in new[] { 0, extra })
        {
            var plan = planner.Plan(more);
            decimal Owed(int month) => plan.Totals[Math.Min(month, plan.Totals.Count - 1)];
            var each = Enumerable.Range(0, months).Select(month => planner.Free(plan, month, more) + Owed(month) - Owed(month + 1)).ToList();
            Assert.Equal(planned + more * months, each.Sum());
            if (monthly is { } same) Assert.All(each, spent => Assert.Equal(same + more, spent));
        }
    }

    [Fact]
    public void A_debt_that_overpays_another_loses_nothing()
    {
        // The card pays the truck 300 a month, and the truck only needs 100 of the fourth one.
        const int card = 7;
        var (truck, other) = (Account(Truck, -1000, "2027-01-01"), Account(card, -5000, "2027-01-01"));
        (truck.Type, truck.Use, other.Type, other.Use) = (AccountType.Loan, AccountUse.Payoff, AccountType.CreditCard, AccountUse.Payoff);
        var planner = new DebtPlanner(new SpendingData { Accounts = [truck, other], Items = [
            Item(ItemKind.Transfer, 300, On(Repeats.Monthly, "2027-01-15"), card, Truck), Item(ItemKind.Transfer, 800, On(Repeats.Monthly, "2027-01-20"), Checking, card)] }, Today);
        Assert.Equal([6000, 5200, 4400, 3600, 2800], planner.Plan().Totals.Take(5));
        SpendsTheSame(planner, 150, 24, 24 * 800, monthly: 800);
    }

    [Fact]
    public void Money_the_last_payment_does_not_need_is_not_lost()
    {
        var planner = Free(10_400, Pays(1500));
        SpendsTheSame(planner, 200, 24, 24 * 1500, monthly: 1500);
        // The seventh payment only needs 1,400, or 200 with the extra.
        Assert.Equal((100, 1500), (planner.Plan().Unused[6], planner.Plan(200).Unused[6]));

        var spare = new SpareMoney(planner, new InvestmentPlan { Growth = 0, Until = 2036 }, 0, DebtOrder.SmallestFirst);
        Assert.InRange(Math.Abs(spare.ToAccount(200).Total - spare.ToDebt(200).Total), 0, 60);
    }

    [Fact]
    public void Only_payments_that_are_really_planned_are_free_later()
    {
        var once = Item(ItemKind.Transfer, 6000, On(Repeats.Yearly, "2027-02-10"), Checking, Truck);
        once.EndsOn = D("2027-02-10");
        var planner = Free(9000, Pays(300), once);
        SpendsTheSame(planner, 200, 36, 36 * 300 + 6000);
        Assert.Equal(300, planner.Free(planner.Plan(), 30, 0));

        SpendsTheSame(Free(1000, Pays(300, endsOn: "2027-06-20")), 200, 24, 6 * 300);
    }

    [Fact]
    public void Without_interest_or_growth_both_ways_come_out_almost_the_same()
    {
        // Only prices are left: a dollar paid later is worth a little less, whichever way it goes.
        var spare = Spare(10_000, 0, new InvestmentPlan { Growth = 0, Until = 2036 });
        Assert.InRange(spare.ToAccount(200).Total / spare.ToDebt(200).Total, 0.995m, 1.01m);
    }

    [Fact]
    public void A_match_on_the_extra_is_counted()
    {
        InvestmentPlan With(decimal match) => new() { Pay = 2000, Percent = 0, MatchRate = match, MatchUpTo = 5, Until = 2046 };
        Assert.True(Spare(10_000, 12, With(100)).ToAccount(200).Total > Spare(10_000, 12, With(100)).ToDebt(200).Total);
        Assert.False(Spare(10_000, 12, With(0)).ToAccount(200).Total > Spare(10_000, 12, With(0)).ToDebt(200).Total);
    }

    [Fact]
    public void Its_transactions_stay_out_of_rules_patterns_and_the_balance()
    {
        var account = Retirement(10_000);
        var data = Sent(account, ("2026-12-11", -180, "CONTRIBUTION"), ("2026-12-25", -180, "CONTRIBUTION"));
        data.Rules.Add(new Rule { Name = "Any", Contains = "CONTRIBUTION", Type = MoneyType.Expense });
        new Matcher(data).Run();
        Assert.Empty(data.Transactions);
        Assert.Empty(Patterns.Find(data));
        Assert.Equal(10_000, data.BalanceNow(account, Today));
    }

    [Fact]
    public void A_loan_taken_along_the_way_is_not_a_loss()
    {
        var loan = new InvestmentLoan { Name = "Roof", Owed = 1900, OwedOn = D("2026-12-31"), Payment = 100, Borrowed = 2000, BorrowedOn = D("2026-12-10") };
        var account = Retirement(8_150, new InvestmentPlan { Until = 2046, Loans = [loan] }, ("2026-12-01", 10_000));
        var repaid = ("2026-12-24", 100m, "Loanrepayment");
        var result = new InvestmentActivity(Sent(account, repaid), account, Today).Result!;
        Assert.Equal((2000m, 100m, 50m), (result.TakenOut, result.PaidBack, result.Growth));

        // When the bank sends it too, it counts once.
        Assert.Equal(2000, new InvestmentActivity(Sent(account, ("2026-12-12", -2000, "LOAN WITHDRAWAL"), repaid), account, Today).Result!.TakenOut);
    }

    [Fact]
    public void An_HSA_read_through_plaid_adds_up()
    {
        var account = Retirement(1_070, null, ("2026-12-01", 1_000));
        account.Type = AccountType.HealthSavings;
        (string Text, string Kind, decimal Amount)[] rows = [("PARTIC CONTR CURRENT PARTICIPANT CUR YR (Cash)", "deposit", 100), ("CORNER PHARMACY #1234", "withdrawal", -45), ("CORNER PHARMACY #1234", "deposit", 20),
            ("NORMAL DISTR PARTIAL (Cash)", "withdrawal", -10), ("SOME MONEY FUND", "bought", -100), ("SOME MONEY FUND", "dividend", 5)];
        var data = Sent(account, [.. rows.Select((row, i) => ($"2026-12-{11 + i}", row.Amount, row.Text))]);
        foreach (var (bank, row) in data.Bank.Zip(rows)) bank.Payee = row.Kind;
        var result = new InvestmentActivity(data, account, Today).Result!;
        Assert.Equal((100m, 35m, 5m, 0m), (result.PutIn, result.TakenOut, result.Growth, result.Unknown));
    }

    [Fact]
    public void An_HSA_purchase_only_names_the_store()
    {
        var account = Retirement(1_055, null, ("2026-12-01", 1_000));
        account.Type = AccountType.HealthSavings;
        var data = Sent(account, ("2026-12-11", 100, "EMPLOYEE CONTRIBUTION"), ("2026-12-12", -45, "CVS PHARMACY #1234"), ("2026-12-13", -100, "YOU BOUGHT FDRXX"), ("2026-12-14", -3, "ADMIN FEE"));
        var result = new InvestmentActivity(data, account, Today).Result!;
        Assert.Equal((100m, 45m, 0m, 0m), (result.PutIn, result.TakenOut, result.Growth, result.Unknown));

        // A 401k has no purchases, so there it's something to point out.
        account.Type = AccountType.Retirement;
        Assert.Equal(45, new InvestmentActivity(data, account, Today).Result!.Unknown);
    }

    [Fact]
    public void A_correction_takes_back_what_it_corrects()
    {
        var account = Retirement(10_180, null, ("2026-12-01", 10_000));
        var activity = new InvestmentActivity(Sent(account, ("2026-12-11", -180, "CONTRIBUTION"), ("2026-12-14", 180, "CONTRIBUTION"), ("2026-12-15", -180, "CONTRIBUTION")), account, Today);
        Assert.Equal((180m, 0m), (activity.Result!.PutIn, activity.Result.Growth));
    }

    [Fact]
    public void A_few_days_say_nothing_about_a_month()
    {
        var account = Retirement(1);
        Assert.Equal(0, new InvestmentActivity(Sent(account, ("2026-12-10", 120, "CONTRIBUTION"), ("2026-12-11", 60, "CONTRIBUTION")), account, Today).PutInLately);
    }

    [Fact]
    public void What_people_recorded_counts_until_the_bank_takes_over()
    {
        var account = Retirement(10_900, null, ("2026-08-01", 10_000));
        var data = Sent(account, ("2026-12-11", 300, "CONTRIBUTION"));
        data.Transactions.AddRange([Move("2026-09-01", 500, Checking, Plan), Move("2026-12-11", 300, Checking, Plan)]);
        var result = new InvestmentActivity(data, account, Today).Result!;
        Assert.Equal((800m, 100m), (result.PutIn, result.Growth));
    }

    [Fact]
    public void Contributions_people_recorded_stop_once_the_bank_sends_them()
    {
        // The bank adds the employer's part, so the amounts differ.
        var account = Retirement(10_900, null, ("2026-11-01", 10_000));
        var data = Sent(account, ("2026-12-11", -450, "CONTRIBUTION"), ("2026-12-25", -450, "CONTRIBUTION"));
        data.Transactions.Add(Move("2026-12-23", 300, Checking, Plan));
        Assert.Equal(900, new InvestmentActivity(data, account, Today).Result!.PutIn);
    }

    [Fact]
    public void What_people_recorded_counts_once_when_the_bank_has_another_day()
    {
        var account = Retirement(10_300, null, ("2026-12-01", 10_000));
        var data = Sent(account, ("2026-12-11", -200, "CONTRIBUTION"), ("2026-12-11", -100, "CONTRIBUTION"));
        data.Transactions.Add(Move("2026-12-09", 300, Checking, Plan));
        var result = new InvestmentActivity(data, account, Today).Result!;
        Assert.Equal((300m, 0m), (result.PutIn, result.Growth));

        // A bank that only sends dividends says nothing about contributions.
        data = Sent(account, ("2026-12-05", 5, "DIVIDEND"));
        data.Transactions.Add(Move("2026-12-09", 300, Checking, Plan));
        Assert.Equal(300, new InvestmentActivity(data, account, Today).Result!.PutIn);
    }

    [Theory]
    [InlineData("WITHDRAWAL", -500, "WITHDRAWAL", 500, 0)]
    [InlineData("WITHDRAWAL", -500, "WITHDRAWAL REVERSAL", 500, 0)]
    [InlineData("WITHDRAWAL", -500, "WITHDRAWAL", 200, 300)]
    [InlineData("WITHDRAWAL", -500, "RETURN OF EXCESS CONTRIBUTION", 200, 700)]
    public void A_withdrawal_that_was_put_back_is_not_taken_out(string text, decimal amount, string next, decimal nextAmount, decimal takenOut)
    {
        var account = Retirement(10_000 - takenOut, null, ("2026-12-01", 10_000));
        var result = new InvestmentActivity(Sent(account, ("2026-12-11", amount, text), ("2026-12-14", nextAmount, next)), account, Today).Result!;
        Assert.Equal((takenOut, 0m), (result.TakenOut, result.Growth));
    }

    [Fact]
    public void A_refund_from_a_store_takes_back_the_purchase()
    {
        var account = Retirement(975, null, ("2026-12-01", 1_000));
        account.Type = AccountType.HealthSavings;
        var data = Sent(account, ("2026-12-11", -45, "CVS PHARMACY #1234"), ("2026-12-14", 10, "CVS PHARMACY #1234"), ("2026-12-15", 10, "CVS PHARMACY #88 REFUND"), ("2026-12-16", 7, "SOMEONE ELSE"));
        var result = new InvestmentActivity(data, account, Today).Result!;
        Assert.Equal((25m, 0m, 7m), (result.TakenOut, result.Growth, result.Unknown));
    }

    [Fact]
    public void Parts_that_arrive_on_different_days_are_one_payday()
    {
        var account = Retirement(1);
        (string, decimal, string)[] rows = [.. new[] { "2026-10", "2026-11", "2026-12", "2027-01" }.SelectMany(month => new[] { ($"{month}-01", -300m, "CONTRIBUTION"), ($"{month}-03", -150m, "CONTRIBUTION") })];
        // October started before the days looked at, and January isn't complete.
        Assert.Equal(decimal.Round(450m / 30 * 365 / 12, 2), new InvestmentActivity(Sent(account, rows), account, Today).PutInLately);
    }

    [Fact]
    public void A_loan_that_arrives_another_way_counts_once()
    {
        InvestmentLoan Loan(string name, decimal borrowed) => new() { Name = name, Borrowed = borrowed, BorrowedOn = D("2026-12-10"), OwedOn = D("2026-12-31") };
        var account = Retirement(8_000, new InvestmentPlan { Until = 2046, Loans = [Loan("Roof", 2000)] }, ("2026-12-01", 10_000));
        void CountsOnce(SpendingData data) => Assert.Equal((2000m, 0m), (new InvestmentActivity(data, account, Today).Result!.TakenOut, new InvestmentActivity(data, account, Today).Result!.Growth));
        CountsOnce(Sent(account, ("2026-12-12", -2000, "WITHDRAWAL")));
        var recorded = Sent(account);
        recorded.Transactions.Add(Move("2026-12-08", 2000, Plan, Checking));
        CountsOnce(recorded);
        // Recorded, sent by the bank and typed in.
        recorded = Sent(account, ("2026-12-12", -2000, "LOAN WITHDRAWAL"));
        recorded.Transactions.Add(Move("2026-12-08", 2000, Plan, Checking));
        CountsOnce(recorded);

        // The one the bank sent is the second loan, not the first.
        account.Investment!.Loans.Add(Loan("Car", 1500));
        Assert.Equal(3500, new InvestmentActivity(Sent(account, ("2026-12-12", -1500, "LOAN WITHDRAWAL")), account, Today).Result!.TakenOut);
    }

    [Theory]
    [InlineData(1925, 2000)]
    [InlineData(1400, 2000)]
    [InlineData(500, 2500)]
    public void A_withdrawal_can_arrive_smaller_after_fees_and_taxes(decimal arrived, decimal takenOut)
    {
        var account = Retirement(10_000 - takenOut, null, ("2026-12-01", 10_000));
        var data = Sent(account, ("2026-12-11", -2000, "WITHDRAWAL"));
        data.Transactions.Add(Move("2026-12-14", arrived, Plan, Checking));
        var result = new InvestmentActivity(data, account, Today).Result!;
        Assert.Equal((takenOut, 0m), (result.TakenOut, result.Growth));
    }

    [Fact]
    public void A_loan_recorded_with_what_arrived_counts_once()
    {
        var loan = new InvestmentLoan { Name = "Roof", Borrowed = 2000, BorrowedOn = D("2026-12-10"), OwedOn = D("2026-12-31") };
        var account = Retirement(8_000, new InvestmentPlan { Until = 2046, Loans = [loan] }, ("2026-12-01", 10_000));
        var data = Sent(account);
        data.Transactions.Add(Move("2026-12-14", 1925, Plan, Checking));
        // The fee is a cost, so it's in the growth.
        var result = new InvestmentActivity(data, account, Today).Result!;
        Assert.Equal((1925m, -75m), (result.TakenOut, result.Growth));

        data = Sent(account, ("2026-12-11", -2000, "WITHDRAWAL"));
        data.Transactions.Add(Move("2026-12-14", 1925, Plan, Checking));
        result = new InvestmentActivity(data, account, Today).Result!;
        Assert.Equal((2000m, 0m), (result.TakenOut, result.Growth));
    }

    [Fact]
    public void A_year_that_is_over_moves_to_the_next()
    {
        var plan = new InvestmentPlan { Until = 2026 };
        Assert.Equal((true, 2028, 23), (plan.IsPast(Today), plan.LastYear(Today), plan.MonthsFrom(Today)));
    }

    [Fact]
    public void The_chart_ends_at_what_it_is_worth_now()
    {
        var account = Retirement(10_000, null, ("2026-12-01", 9_000));
        Assert.Equal(10_250, InvestmentActivity.History(account, Today, 10_250)[^1].Worth);
    }
}
