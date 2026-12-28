using HomeBudget.Budgeting;
using HomeBudget.Data;

namespace HomeBudget.Spending;

/// <param name="Special">The biggest bill in it that doesn't come in most budgets, such as a yearly one.</param>
public record ComingBudget(Budget Budget, BudgetLine? Special)
{
    public decimal Left => Budget.ExpectedLeft;
}

/// <summary>Where an account's coming budgets end up if everything goes as planned.</summary>
public static class ComingBudgets
{
    /// <summary>Comes less often than every month, so most budgets don't have it. Only the schedule decides, never the kind of item.</summary>
    private static bool IsRare(Repeats repeats) => repeats is Repeats.EveryThreeMonths or Repeats.EverySixMonths or Repeats.Yearly;

    /// <summary>The budget a day is in, or the first one, and those after it.</summary>
    public static IReadOnlyList<ComingBudget> Of(SpendingData data, Account account, DateOnly today, int count)
    {
        if (account.FirstBudgetStart is not { } first || data.Book.CalendarOf(account.Id) is not { } calendar) return [];
        var budgets = new List<ComingBudget>();
        for (var period = calendar.Containing(today < first ? first : today)!.Value; budgets.Count < count; period = calendar.After(period))
        {
            var budget = data.Book.On(account.Id, period.Start)!;
            budgets.Add(new(budget, budget.Lines.Where(line => line.Item.FromAccountId == account.Id && line.Planned > 0
                && IsRare(line.Item.TermsOn(line.Scheduled).Schedule.Repeats)).MaxBy(line => line.Planned)));
        }
        return budgets;
    }

    /// <summary>The next time each bill or transfer that comes less often than every month is due, soonest first.</summary>
    public static IReadOnlyList<Occurrence> Rare(SpendingData data, DateOnly today) =>
        [.. data.Items.Where(item => item.Kind is ItemKind.Bill or ItemKind.Transfer && IsRare(item.TermsOn(today).Schedule.Repeats))
            .Select(item => Occurrences.Of(item, null, today, today.AddYears(1)).FirstOrDefault(due => due.Amount > 0 && !data.IsSettled(item, due.Scheduled)))
            .OfType<Occurrence>().OrderBy(due => due.Date)];
}
