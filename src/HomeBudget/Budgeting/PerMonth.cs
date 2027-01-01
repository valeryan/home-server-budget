using HomeBudget.Data;

namespace HomeBudget.Budgeting;

/// <summary>What recurring expenses come to in a month, so ones with different schedules can be added up.</summary>
/// <param name="Count">How many there are.</param>
public record PerMonth(int CategoryId, int Count, decimal Amount)
{
    public static decimal Of(decimal amount, Repeats repeats, BudgetLength length) => amount / 12 * repeats switch
    {
        Repeats.Weekly => 52,
        Repeats.EveryTwoWeeks => 26,
        Repeats.EveryFourWeeks => 13,
        Repeats.TwiceAMonth => 24,
        Repeats.Monthly => 12,
        Repeats.EveryThreeMonths => 4,
        Repeats.EverySixMonths => 2,
        Repeats.Yearly => 1,
        Repeats.NoSchedule or Repeats.Service => 0,
        _ => length switch { BudgetLength.OneWeek => 52, BudgetLength.TwoWeeks => 26, BudgetLength.FourWeeks => 13, BudgetLength.TwiceAMonth => 24, _ => 12 },
    };

    public static decimal Of(RecurringItem item, BudgetLength length) => item.LatestTerms is { Schedule: { Repeats: Repeats.Service } plan } terms
        ? (terms.Amount * (plan.Visits ?? 0) + item.Extras.Sum(extra => extra.Amount)) / 12 : Of(item.LatestTerms.Amount, item.LatestTerms.Schedule.Repeats, length);

    /// <summary>One for each category, the largest first.</summary>
    public static List<PerMonth> ByCategory(IEnumerable<(int CategoryId, decimal Amount)> expenses) =>
        [.. expenses.GroupBy(one => one.CategoryId).Select(group => new PerMonth(group.Key, group.Count(), group.Sum(one => one.Amount))).OrderByDescending(one => one.Amount)];

    /// <summary>Tells someone with a fund for the same categories not to set that money aside twice. Null if there is nothing to say.</summary>
    public static string? Warning(IEnumerable<PerMonth> totals, IReadOnlyCollection<int> covered)
    {
        var same = totals.Where(one => covered.Contains(one.CategoryId)).ToList();
        if (same.Count == 0) return null;
        var count = same.Sum(one => one.Count);
        return $"{(count == 1 ? "1 recurring expense is" : $"{count} recurring expenses are")} in {(covered.Count == 1 ? "this category" : "these categories")} too, about {Show.Money(same.Sum(one => one.Amount))} a month. That money is planned already, so leave it out of this fund.";
    }
}
