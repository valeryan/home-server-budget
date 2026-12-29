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

    /// <summary>What the debts take from the household each month, which is free when they're gone.</summary>
    private readonly decimal payments = Math.Max(0, planner.Debts.Sum(debt => planner.Monthly(debt) is var each ? each.Paid - each.GoesOn : 0));

    /// <param name="change">Points of yearly growth more than the plan has.</param>
    public SpareOutcome ToDebt(decimal extra, decimal change = 0) =>
        Work(planner.Plan(extra, order), change, isGone => isGone ? extra + payments : 0);

    /// <param name="change">Points of yearly growth more than the plan has.</param>
    public SpareOutcome ToAccount(decimal extra, decimal change = 0) =>
        Work(planner.Plan(0, order), change, isGone => isGone ? extra + payments : extra);

    private SpareOutcome Work(DebtPlan debts, decimal change, Func<bool, decimal> spare)
    {
        var gone = debts.DebtFree is null ? int.MaxValue : debts.Totals.Count - 1;
        var worth = Growth.Months(plan, balance, planner.Today, change, month =>
        {
            var (yours, employer) = plan.Monthly(InToday(spare(month >= gone), month));
            return yours + employer;
        });
        var months = worth.Count - 1;
        return new(worth[^1], InToday(debts.Totals[Math.Min(months, debts.Totals.Count - 1)], months), debts.DebtFree);
    }

    private static decimal InToday(decimal amount, int month) => amount / (decimal)Math.Pow(1 + (double)Prices / 100, month / 12d);
}
