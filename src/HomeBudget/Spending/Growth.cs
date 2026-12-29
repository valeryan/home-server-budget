using HomeBudget.Data;

namespace HomeBudget.Spending;

/// <summary>
/// What an investment account could be worth now and after each month, in today's dollars. What goes in is taken to keep
/// up with prices.
/// </summary>
/// <param name="Expected">With the growth someone chose.</param>
/// <param name="Cautious">With <see cref="Spread"/> points less a year.</param>
/// <param name="Strong">With as many points more.</param>
public record Growth(IReadOnlyList<decimal> Expected, IReadOnlyList<decimal> Cautious, IReadOnlyList<decimal> Strong)
{
    public const decimal Spread = 2;

    /// <summary>False when it's all cash, so the three are the same.</summary>
    public bool HasRange => Cautious[^1] != Strong[^1];

    /// <param name="extra">More of your own money each month.</param>
    public static Growth Of(InvestmentPlan plan, decimal balance, DateOnly today, decimal extra = 0)
    {
        var (yours, employer) = plan.Monthly(extra);
        IReadOnlyList<decimal> With(decimal change) => Months(plan, balance, today, change, _ => yours + employer);
        return new(With(0), With(-Spread), With(Spread));
    }

    /// <param name="change">Points of yearly growth more than the plan has.</param>
    /// <param name="goesIn">What goes in during each month, counted from zero. Loan repayments are added to it.</param>
    public static IReadOnlyList<decimal> Months(InvestmentPlan plan, decimal balance, DateOnly today, decimal change, Func<int, decimal> goesIn)
    {
        var each = (decimal)Math.Pow(1 + (double)((plan.Growth + change) * plan.Invested) / 10000, 1 / 12d);
        var loans = LoanPayback.All(plan, today);
        var worth = new List<decimal> { balance };
        for (var (month, months) = (0, plan.MonthsFrom(today)); month < months; month++)
            // An account can be used up, but it never owes anything.
            worth.Add(Math.Max(0, worth[^1] * each + goesIn(month) + loans.Sum(loan => loan.Monthly.ElementAtOrDefault(month)) - plan.Spends));
        return worth;
    }
}
