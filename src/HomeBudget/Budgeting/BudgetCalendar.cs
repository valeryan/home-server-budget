using HomeBudget.Data;

namespace HomeBudget.Budgeting;

/// <summary>The first and last day of a budget.</summary>
public readonly record struct BudgetPeriod(DateOnly Start, DateOnly End)
{
    public bool Contains(DateOnly day) => day >= Start && day <= End;
}

/// <summary>Works out an account's budgets from its budget dates. Budgets themselves are never stored.</summary>
public class BudgetCalendar(IEnumerable<BudgetDates> dates)
{
    private readonly BudgetDates[] dates = [.. dates.OrderBy(d => d.Start)];

    /// <summary>The budget a day falls in, or null before the first one.</summary>
    public BudgetPeriod? Containing(DateOnly day)
    {
        var index = Array.FindLastIndex(dates, d => d.Start <= day);
        if (index < 0) return null;

        var (start, next) = Around(day, dates[index]);
        // New dates cut the budget before them short, so no day is ever in two budgets or in none.
        if (index + 1 < dates.Length && dates[index + 1].Start < next) next = dates[index + 1].Start;
        return new BudgetPeriod(start, next.AddDays(-1));
    }

    public BudgetPeriod? Before(BudgetPeriod period) => Containing(period.Start.AddDays(-1));

    public BudgetPeriod After(BudgetPeriod period) => Containing(period.End.AddDays(1))!.Value;

    /// <summary>How early money can come and still be taken for what was due in the next budget.</summary>
    private const int DaysEarly = 7;

    /// <summary>The budget that money was due in, if it came a few days early and landed in the one before. Null if it didn't.</summary>
    public BudgetPeriod? CameEarlyFor(DateOnly came, DateOnly due) =>
        due.DayNumber - came.DayNumber is > 0 and <= DaysEarly && Containing(came) is { } landed && After(landed) is var next && next.Contains(due) ? next : null;

    /// <summary>Every budget with at least one day from start to end.</summary>
    public IEnumerable<BudgetPeriod> Overlapping(DateOnly start, DateOnly end)
    {
        if (dates.Length == 0) yield break;
        if (start < dates[0].Start) start = dates[0].Start;
        while (start <= end)
        {
            var period = Containing(start)!.Value;
            yield return period;
            start = period.End.AddDays(1);
        }
    }

    private static (DateOnly Start, DateOnly Next) Around(DateOnly day, BudgetDates dates) => dates.Length switch
    {
        BudgetLength.OneWeek => ByDays(day, dates.Start, 7),
        BudgetLength.TwoWeeks => ByDays(day, dates.Start, 14),
        BudgetLength.FourWeeks => ByDays(day, dates.Start, 28),
        BudgetLength.TwiceAMonth => ByHalfMonth(day, dates.Start),
        BudgetLength.OneMonth => ByMonth(day, dates.Start),
        _ => throw new InvalidOperationException($"Unknown budget length {dates.Length}."),
    };

    private static (DateOnly, DateOnly) ByDays(DateOnly day, DateOnly first, int length)
    {
        var start = first.AddDays((day.DayNumber - first.DayNumber) / length * length);
        return (start, start.AddDays(length));
    }

    /// <summary>Budgets start on the 1st and the 15th. The first can be shorter, to lead into those days.</summary>
    private static (DateOnly, DateOnly) ByHalfMonth(DateOnly day, DateOnly first)
    {
        var month = new DateOnly(day.Year, day.Month, 1);
        var (start, next) = day.Day < 15 ? (month, month.AddDays(14)) : (month.AddDays(14), month.AddMonths(1));
        return (start < first ? first : start, next);
    }

    private static (DateOnly, DateOnly) ByMonth(DateOnly day, DateOnly first)
    {
        var months = (day.Year - first.Year) * 12 + day.Month - first.Month;
        // Counted from the first date each time, so starting on the 31st doesn't drift to the 28th.
        if (first.AddMonths(months) > day) months--;
        return (first.AddMonths(months), first.AddMonths(months + 1));
    }
}
