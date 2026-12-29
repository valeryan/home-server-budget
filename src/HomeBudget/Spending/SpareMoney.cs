using HomeBudget.Data;

namespace HomeBudget.Spending;

/// <summary>Where one way of using spare money ends up, in today's dollars.</summary>
/// <param name="Worth">What is in the investment account.</param>
/// <param name="Owed">What is still owed on every debt.</param>
public record SpareOutcome(decimal Worth, decimal Owed, DateOnly? DebtFree)
{
    public decimal Total => Worth - Owed;
}

/// <summary>
/// Compares putting spare money toward debt with putting it into an investment account. Both ways spend exactly the same
/// each month: once the debt is gone, its payments go into the account too.
/// </summary>
public class SpareMoney(DebtPlanner planner, InvestmentPlan plan, decimal balance, DebtOrder order)
{
    /// <summary>Payments and rates on debt don't follow prices, so what they are worth goes down each year.</summary>
    public const decimal Prices = 2.5m;

    /// <param name="change">Points of yearly growth more than the plan has.</param>
    public SpareOutcome ToDebt(decimal extra, decimal change = 0) => Work(extra, 0, change);

    /// <param name="change">Points of yearly growth more than the plan has.</param>
    public SpareOutcome ToAccount(decimal extra, decimal change = 0) => Work(0, extra, change);

    private SpareOutcome Work(decimal toDebt, decimal toAccount, decimal change)
    {
        var debts = planner.Plan(toDebt, order);
        var worth = Growth.Months(plan, balance, planner.Today, change, month =>
        {
            // Whatever the debts don't use goes into the account, so nothing is lost either way.
            var (yours, employer) = plan.Monthly(InToday(toAccount + planner.Free(debts, month, toDebt), month));
            return yours + employer;
        });
        var months = worth.Count - 1;
        return new(worth[^1], InToday(debts.Totals[Math.Min(months, debts.Totals.Count - 1)], months), debts.DebtFree);
    }

    private static decimal InToday(decimal amount, int month) => amount / (decimal)Math.Pow(1 + (double)Prices / 100, month / 12d);
}
