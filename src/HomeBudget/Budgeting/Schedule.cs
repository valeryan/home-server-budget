namespace HomeBudget.Budgeting;

public enum Repeats
{
    /// <summary>Once in every budget, whatever its dates are.</summary>
    EveryBudget,
    Weekly,
    EveryTwoWeeks,
    EveryFourWeeks,
    TwiceAMonth,
    Monthly,
    EveryThreeMonths,
    EverySixMonths,
    Yearly,

    /// <summary>It comes now and then, so nothing is ever expected. Only for income.</summary>
    NoSchedule,
}

/// <summary>When something happens. Works in whole calendar days, so time zones never move a due date.</summary>
public record Schedule
{
    public required Repeats Repeats { get; init; }

    /// <summary>The first day it happens. The rest are counted from here.</summary>
    public required DateOnly First { get; init; }

    /// <summary>Always the last day of the month, for a first date such as February 28.</summary>
    public bool OnLastDay { get; init; }

    /// <summary>The other day, for twice a month. 31 means the last day.</summary>
    public int? SecondDay { get; init; }

    public bool IsByMonth => Repeats >= Repeats.TwiceAMonth;

    /// <summary>Every day it falls on from start to end, both included. A date a month doesn't have moves to its last day.</summary>
    public IEnumerable<DateOnly> Between(DateOnly start, DateOnly end)
    {
        if (start < First) start = First;
        return Repeats switch
        {
            Repeats.EveryBudget => throw new InvalidOperationException("Every budget has no dates of its own."),
            Repeats.Weekly => ByDays(7, start, end),
            Repeats.EveryTwoWeeks => ByDays(14, start, end),
            Repeats.EveryFourWeeks => ByDays(28, start, end),
            Repeats.TwiceAMonth => ByMonths(1, start, end, FirstDay, SecondDay ?? 31),
            Repeats.Monthly => ByMonths(1, start, end, FirstDay),
            Repeats.EveryThreeMonths => ByMonths(3, start, end, FirstDay),
            Repeats.EverySixMonths => ByMonths(6, start, end, FirstDay),
            Repeats.Yearly => ByMonths(12, start, end, FirstDay),
            Repeats.NoSchedule => [],
            _ => throw new InvalidOperationException($"Unknown schedule {Repeats}."),
        };
    }

    private int FirstDay => OnLastDay ? 31 : First.Day;

    private IEnumerable<DateOnly> ByDays(int every, DateOnly start, DateOnly end)
    {
        var skip = (start.DayNumber - First.DayNumber + every - 1) / every * every;
        for (var day = First.AddDays(skip); day <= end; day = day.AddDays(every)) yield return day;
    }

    private IEnumerable<DateOnly> ByMonths(int every, DateOnly start, DateOnly end, params int[] days)
    {
        Array.Sort(days);
        var firstMonth = new DateOnly(First.Year, First.Month, 1);
        var passed = (start.Year - First.Year) * 12 + start.Month - First.Month;
        for (var month = firstMonth.AddMonths(passed / every * every); month <= end; month = month.AddMonths(every))
        {
            foreach (var day in days)
            {
                var date = new DateOnly(month.Year, month.Month, Math.Min(day, DateTime.DaysInMonth(month.Year, month.Month)));
                if (date >= start && date <= end) yield return date;
            }
        }
    }
}
