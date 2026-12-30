using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Spending;
using HomeBudget.Suggestions;

namespace HomeBudget.Components.Wizard;

/// <summary>The household's main income, which budgets usually follow.</summary>
/// <param name="Schedule">Starts early enough to have the last one in it.</param>
/// <param name="IsSaved">Someone added it. If not, it's what the bank's history looks like.</param>
public record Paycheck(string Name, Schedule Schedule, bool IsSaved)
{
    /// <summary>The largest income that comes at least once a month. What someone saved comes before what was only found.</summary>
    public static Paycheck? Of(SpendingData data, IEnumerable<Findings> found, DateOnly today)
    {
        static bool Fits(Repeats repeats) => repeats is > Repeats.EveryBudget and <= Repeats.Monthly;
        var item = data.Items.Where(item => item.Kind == ItemKind.Income && (item.EndsOn is null || item.EndsOn >= today) && Fits(item.TermsOn(today).Schedule.Repeats))
            .MaxBy(item => item.TermsOn(today).Amount);
        if (item?.TermsOn(today).Schedule is { } schedule)
            // One added by hand begins with its next date, but it must have come before that too.
            return new(item.Name, schedule.First <= today ? schedule : new Rhythm(schedule.Repeats, schedule.First, schedule.SecondDay).From(today.AddMonths(-2)), true);
        return found.SelectMany(account => account.Income).Where(finding => !finding.IsPast && !finding.Pattern.MayBeOwnMoney && finding.Suggestion.Type == MoneyType.Income && finding.Pattern.Rhythm is { } rhythm && Fits(rhythm.Repeats))
            .MaxBy(finding => (finding.Suggestion.Category is not null, finding.Pattern.Usual)) is { } likely ? new(likely.Pattern.Text, likely.Pattern.Rhythm!.From(today.AddMonths(-2)), false) : null;
    }

    /// <summary>The budget that fits between two paychecks.</summary>
    public BudgetLength Length => Schedule.Repeats switch
    {
        Repeats.Weekly => BudgetLength.OneWeek, Repeats.EveryFourWeeks => BudgetLength.FourWeeks,
        Repeats.TwiceAMonth => BudgetLength.TwiceAMonth, Repeats.Monthly => BudgetLength.OneMonth, _ => BudgetLength.TwoWeeks,
    };
}
