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
        Assert.Equal([InvestmentMoveKind.Other, InvestmentMoveKind.PutIn, InvestmentMoveKind.LoanPaidBack, InvestmentMoveKind.PutIn, InvestmentMoveKind.LoanPaidBack, InvestmentMoveKind.PutIn], activity.Moves.Select(move => move.Kind));
        Assert.Equal(180, activity.Moves.First(move => move.Date == D("2026-12-11")).Amount);
        Assert.Equal(2 / 3m, account.Investment!.YourShare!.Value, 10);
    }

    [Theory]
    [InlineData("LOAN WITHDRAWAL", InvestmentMoveKind.TakenOut)]
    [InlineData("Loan Repayments", InvestmentMoveKind.LoanPaidBack)]
    [InlineData("Loanrepayment", InvestmentMoveKind.LoanPaidBack)]
    [InlineData("Loanwithdrawal", InvestmentMoveKind.TakenOut)]
    [InlineData("Employercontribution", InvestmentMoveKind.PutIn)]
    [InlineData("NORMAL DISTRIBUTION", InvestmentMoveKind.TakenOut)]
    [InlineData("LONG-TERM CAP GAIN DISTRIBUTION", InvestmentMoveKind.Other)]
    [InlineData("Change in Market Value", InvestmentMoveKind.Other)]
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
        Assert.Equal((800m, 800m, D("2027-04-23")), (loan.Owed, loan.Monthly.Sum(), loan.PaidOff!.Value));
        Assert.Equal(5800, Growth.Of(plan, 5000, Today).Expected[^1]);

        plan.Loans[0].InterestRate = 10;
        Assert.True(LoanPayback.All(plan, Today).Single().Monthly.Sum() > 800);
        plan.Loans[0].Payment = 1;
        Assert.Null(LoanPayback.All(plan, Today).Single().PaidOff);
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

    [Fact]
    public void Without_interest_or_growth_both_ways_come_out_almost_the_same()
    {
        // Only prices are left: a dollar paid later is worth a little less, whichever way it goes.
        var spare = Spare(10_000, 0, new InvestmentPlan { Growth = 0, Until = 2036 });
        Assert.InRange(spare.ToAccount(200).Total / spare.ToDebt(200).Total, 0.98m, 1.04m);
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
}
