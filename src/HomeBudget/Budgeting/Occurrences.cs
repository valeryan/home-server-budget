using HomeBudget.Data;

namespace HomeBudget.Budgeting;

/// <summary>One time a recurring item is expected.</summary>
/// <param name="Scheduled">The day its schedule puts it on. Identifies the occurrence.</param>
/// <param name="Date">The day it's expected, which a one-time change can move.</param>
public record Occurrence(RecurringItem Item, DateOnly Scheduled, DateOnly Date, decimal Amount, string? Note)
{
    /// <summary>For a service, which visit it is. Its date is an estimate then, until it's charged.</summary>
    public string? Visit { get; init; }
}

public static class Occurrences
{
    /// <summary>Every time an item is expected from start to end, with one-time changes applied.</summary>
    /// <param name="budgets">The budgets that "every budget" follows. Null if the account has none.</param>
    public static IEnumerable<Occurrence> Of(RecurringItem item, BudgetCalendar? budgets, DateOnly start, DateOnly end)
    {
        // Any visit of a season can be expected far from its place in the plan.
        var reach = item.Terms.Exists(terms => terms.Schedule.Repeats == Repeats.Service) ? 366 : 0;
        if (reach > 0)
            return Scheduled(item, budgets, start.AddDays(-reach), end.AddDays(reach)).Select(found => WithChange(item, found))
                .Where(occurrence => occurrence.Date >= start && occurrence.Date <= end).OrderBy(occurrence => occurrence.Date).ThenBy(occurrence => occurrence.Scheduled);

        var planned = Scheduled(item, budgets, start, end);

        // Something moved into these days is scheduled outside them.
        var movedIn = item.Changes
            .Where(change => change.Date is { } date && date >= start && date <= end
                && (change.Scheduled < start || change.Scheduled > end))
            .SelectMany(change => Scheduled(item, budgets, change.Scheduled, change.Scheduled));

        return planned.Concat(movedIn)
            .Select(found => WithChange(item, found))
            .Where(occurrence => occurrence.Date >= start && occurrence.Date <= end)
            .OrderBy(occurrence => occurrence.Date);
    }

    /// <summary>The occurrence its schedule puts on a day, even if a one-time change moved it. Null if there isn't one.</summary>
    public static Occurrence? At(RecurringItem item, BudgetCalendar? budgets, DateOnly scheduled) =>
        Scheduled(item, budgets, scheduled, scheduled).Select(found => WithChange(item, found)).FirstOrDefault();

    /// <summary>What a service plans from start to end.</summary>
    public static List<Visit> VisitsOf(RecurringItem item, DateOnly start, DateOnly end) => [.. Scheduled(item, null, start, end).Select(found => found.Visit).OfType<Visit>()];

    private static Occurrence WithChange(RecurringItem item, (DateOnly Day, RecurringTerms Terms, Visit? Visit) found)
    {
        var (day, terms, visit) = found;
        var change = item.Changes.FirstOrDefault(change => change.Scheduled == day);
        var date = visit is not null && item.Places.TryGetValue(day, out var place) ? place : change?.Date ?? day;
        return new Occurrence(item, day, date, change?.Amount ?? visit?.Extra?.Amount ?? terms.Amount, change?.Note) { Visit = visit?.What };
    }

    private static IEnumerable<(DateOnly Day, RecurringTerms Terms, Visit? Visit)> Scheduled(
        RecurringItem item, BudgetCalendar? budgets, DateOnly start, DateOnly end)
    {
        if (item.EndsOn is { } last && last < end) end = last;

        var all = item.Terms.OrderBy(terms => terms.From).ToArray();
        for (var i = 0; i < all.Length; i++)
        {
            var terms = all[i];
            var from = terms.From > start ? terms.From : start;
            var until = i + 1 < all.Length && all[i + 1].From <= end ? all[i + 1].From.AddDays(-1) : end;

            if (terms.Schedule.Repeats == Repeats.Service)
            {
                if (terms.Schedule.First > from) from = terms.Schedule.First;
                foreach (var visit in Service.Seasons(terms.Schedule, from, until).SelectMany(season => Service.Of(terms.Schedule, item.Extras, season)))
                    if (visit.Day >= from && visit.Day <= until) yield return (visit.Day, terms, visit);
                continue;
            }

            if (terms.Schedule.Repeats != Repeats.EveryBudget)
            {
                foreach (var day in terms.Schedule.Between(from, until)) yield return (day, terms, null);
                continue;
            }

            // It belongs to a budget as a whole, so it follows whatever applied on the budget's first day.
            // A new item also counts in the budget it was added in.
            foreach (var budget in budgets?.Overlapping(start, end) ?? [])
            {
                if (budget.Start < start || budget.Start > end) continue;
                var applies = budget.Start >= from && budget.Start <= until;
                var isNew = i == 0 && budget.Start < terms.From && terms.From <= budget.End;
                if (applies || isNew) yield return (budget.Start, terms, null);
            }
        }
    }
}
