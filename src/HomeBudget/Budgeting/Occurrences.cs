using HomeBudget.Data;

namespace HomeBudget.Budgeting;

/// <summary>One time a recurring item is expected.</summary>
/// <param name="Scheduled">The day its schedule puts it on. Identifies the occurrence.</param>
/// <param name="Date">The day it's expected, which a one-time change can move.</param>
public record Occurrence(RecurringItem Item, DateOnly Scheduled, DateOnly Date, decimal Amount, string? Note);

public static class Occurrences
{
    /// <summary>Every time an item is expected from start to end, with one-time changes applied.</summary>
    /// <param name="budgets">The budgets that "every budget" follows. Null if the account has none.</param>
    public static IEnumerable<Occurrence> Of(RecurringItem item, BudgetCalendar? budgets, DateOnly start, DateOnly end)
    {
        var planned = Scheduled(item, budgets, start, end);

        // Something moved into these days is scheduled outside them.
        var movedIn = item.Changes
            .Where(change => change.Date is { } date && date >= start && date <= end
                && (change.Scheduled < start || change.Scheduled > end))
            .SelectMany(change => Scheduled(item, budgets, change.Scheduled, change.Scheduled));

        return planned.Concat(movedIn)
            .Select(found => WithChange(item, found.Day, found.Terms))
            .Where(occurrence => occurrence.Date >= start && occurrence.Date <= end)
            .OrderBy(occurrence => occurrence.Date);
    }

    /// <summary>The occurrence its schedule puts on a day, even if a one-time change moved it. Null if there isn't one.</summary>
    public static Occurrence? At(RecurringItem item, BudgetCalendar? budgets, DateOnly scheduled) =>
        Scheduled(item, budgets, scheduled, scheduled).Select(found => WithChange(item, found.Day, found.Terms)).FirstOrDefault();

    private static Occurrence WithChange(RecurringItem item, DateOnly day, RecurringTerms terms)
    {
        var change = item.Changes.FirstOrDefault(change => change.Scheduled == day);
        return new Occurrence(item, day, change?.Date ?? day, change?.Amount ?? terms.Amount, change?.Note);
    }

    private static IEnumerable<(DateOnly Day, RecurringTerms Terms)> Scheduled(
        RecurringItem item, BudgetCalendar? budgets, DateOnly start, DateOnly end)
    {
        if (item.EndsOn is { } last && last < end) end = last;

        var all = item.Terms.OrderBy(terms => terms.From).ToArray();
        for (var i = 0; i < all.Length; i++)
        {
            var terms = all[i];
            var from = terms.From > start ? terms.From : start;
            var until = i + 1 < all.Length && all[i + 1].From <= end ? all[i + 1].From.AddDays(-1) : end;

            if (terms.Schedule.Repeats != Repeats.EveryBudget)
            {
                foreach (var day in terms.Schedule.Between(from, until)) yield return (day, terms);
                continue;
            }

            // It belongs to a budget as a whole, so it follows whatever applied on the budget's first day.
            // A new item also counts in the budget it was added in.
            foreach (var budget in budgets?.Overlapping(start, end) ?? [])
            {
                if (budget.Start < start || budget.Start > end) continue;
                var applies = budget.Start >= from && budget.Start <= until;
                var isNew = i == 0 && budget.Start < terms.From && terms.From <= budget.End;
                if (applies || isNew) yield return (budget.Start, terms);
            }
        }
    }
}
