using HomeBudget.Data;

namespace HomeBudget.Budgeting;

/// <summary>One visit a service plan has in a season.</summary>
/// <param name="Day">Its place in the plan, which never moves and identifies it. When it's expected is worked out by <see cref="Service.Place"/>.</param>
/// <param name="What">Which one it is, such as "Visit 3 of 8" or the name of an extra.</param>
/// <param name="Extra">Null for a regular visit.</param>
public record Visit(DateOnly Day, string What, ServiceExtra? Extra);

/// <summary>
/// Services that come a number of times in a season and charge for each visit, such as lawn care. Nobody knows the days
/// ahead, so they are estimated from the last visit that was charged.
/// </summary>
public static class Service
{
    /// <summary>How long after a season its last charge can still come.</summary>
    private const int DaysAfter = 31;

    /// <summary>Every season with at least one day from start to end. One can go on into the next year.</summary>
    public static IEnumerable<BudgetPeriod> Seasons(Schedule schedule, DateOnly start, DateOnly end)
    {
        if (schedule is not { FromMonth: { } from, ToMonth: { } to }) yield break;
        for (var year = start.Year - 1; year <= end.Year; year++)
        {
            var season = new BudgetPeriod(new DateOnly(year, from, 1), new DateOnly(to < from ? year + 1 : year, to, 1).AddMonths(1).AddDays(-1));
            if (season.End >= start && season.Start <= end) yield return season;
        }
    }

    /// <summary>The season a charge belongs to: the one it's in, or else one that ended shortly before or is about to start.</summary>
    public static BudgetPeriod? SeasonFor(Schedule schedule, DateOnly day) =>
        Seasons(schedule, day.AddDays(-DaysAfter), day.AddDays(DaysAfter)).OrderBy(season => season.Contains(day) ? 0 : 1)
            .ThenBy(season => Math.Min(Math.Abs(day.DayNumber - season.Start.DayNumber), Math.Abs(day.DayNumber - season.End.DayNumber))).Select(season => (BudgetPeriod?)season).FirstOrDefault();

    /// <summary>The visits of a season: the regular ones spread evenly, and each extra in the middle of its month.</summary>
    public static List<Visit> Of(Schedule schedule, IEnumerable<ServiceExtra> extras, BudgetPeriod season)
    {
        var (count, days) = (schedule.Visits ?? 0, season.End.DayNumber - season.Start.DayNumber + 1);
        List<Visit> visits = [.. Enumerable.Range(0, count).Select(i => new Visit(season.Start.AddDays((2 * i + 1) * days / (2 * count)), $"Visit {i + 1} of {count}", null))];
        foreach (var extra in extras.OrderBy(extra => extra.Id))
        {
            var day = new DateOnly(extra.Month < season.Start.Month ? season.End.Year : season.Start.Year, extra.Month, 15);
            // Each day stands for one visit.
            while (visits.Exists(visit => visit.Day == day)) day = day.AddDays(1);
            visits.Add(new(day, extra.Name, extra));
        }
        return [.. visits.OrderBy(visit => visit.Day)];
    }

    /// <summary>
    /// When each visit is expected, by its place in the plan. One that was charged is on that day. The others are spread over
    /// what is left of the season after the last charge, and never before what is known, so a late one moves the rest along.
    /// </summary>
    /// <param name="known">The day everything up to is known.</param>
    public static Dictionary<DateOnly, DateOnly> Place(RecurringItem item, IEnumerable<Transaction> transactions, DateOnly known)
    {
        var places = new Dictionary<DateOnly, DateOnly>();
        var charged = transactions.Where(t => t.RecurringItemId == item.Id && t.Scheduled is not null).ToLookup(t => t.Scheduled!.Value);
        if (item.Terms.Where(terms => terms.Schedule.Repeats == Repeats.Service).OrderBy(terms => terms.From).ToList() is not [var first, ..] all) return places;

        foreach (var season in Seasons(all[^1].Schedule, first.From, known.AddYears(1)))
        {
            var end = item.EndsOn < season.End ? item.EndsOn.Value : season.End;
            var visits = Occurrences.VisitsOf(item, season.Start, season.End);
            foreach (var visit in visits) if (charged.Contains(visit.Day)) places[visit.Day] = charged[visit.Day].Min(t => t.BudgetDay);

            OneTimeChange? ChangeOf(Visit visit) => item.Changes.Find(change => change.Scheduled == visit.Day);
            DateOnly NotPast(DateOnly day) => day < known && known <= end ? known : day;
            var open = visits.Where(visit => !charged.Contains(visit.Day) && ChangeOf(visit)?.Amount != 0).ToList();
            foreach (var visit in open.Where(visit => visit.Extra is not null)) places[visit.Day] = NotPast(ChangeOf(visit)?.Date ?? visit.Day);

            var last = visits.Where(visit => visit.Extra is null && charged.Contains(visit.Day)).Select(visit => (DateOnly?)charged[visit.Day].Max(t => t.Date)).Max();
            var start = first.From > season.Start ? first.From : season.Start;
            // A skipped one keeps its share of the time, so the next one doesn't take its place right away.
            var latest = visits.Where(visit => visit.Extra is null && charged.Contains(visit.Day)).Select(visit => (DateOnly?)visit.Day).Max();
            var ahead = visits.Where(visit => visit.Extra is null && !charged.Contains(visit.Day) && (open.Contains(visit) || latest is null || visit.Day > latest)).ToList();
            var left = ahead.Count;
            foreach (var visit in ahead)
            {
                // Half a gap is left at the end, and before the first one.
                var gap = last is { } before ? Math.Max(0, end.DayNumber - before.DayNumber) / (left + 0.5) : Math.Max(0, end.DayNumber - start.DayNumber) / (2.0 * left);
                var day = ChangeOf(visit)?.Date ?? Earlier((last ?? start).AddDays((int)Math.Round(gap)), end);
                if (open.Contains(visit)) day = NotPast(day);
                places[visit.Day] = day;
                (last, left) = (day, left - 1);
            }
        }
        return places;
    }

    private static DateOnly Earlier(DateOnly one, DateOnly other) => one < other ? one : other;
}
