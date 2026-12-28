using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Spending;

namespace HomeBudget.Components.Wizard;

/// <summary>The household's main income, which budgets usually follow.</summary>
public static class Paycheck
{
    /// <summary>The largest income that comes at least once a month.</summary>
    public static RecurringItem? Of(SpendingData data, DateOnly today) => data.Items
        .Where(item => item.Kind == ItemKind.Income && (item.EndsOn is null || item.EndsOn >= today) && item.TermsOn(today).Schedule.Repeats is > Repeats.EveryBudget and <= Repeats.Monthly)
        .MaxBy(item => item.TermsOn(today).Amount);

    /// <summary>The budget that fits between two paychecks.</summary>
    public static BudgetLength Length(RecurringItem paycheck, DateOnly today) => paycheck.TermsOn(today).Schedule.Repeats switch
    {
        Repeats.Weekly => BudgetLength.OneWeek, Repeats.EveryFourWeeks => BudgetLength.FourWeeks,
        Repeats.TwiceAMonth => BudgetLength.TwiceAMonth, Repeats.Monthly => BudgetLength.OneMonth, _ => BudgetLength.TwoWeeks,
    };
}
