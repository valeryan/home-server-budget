namespace HomeBudget.Budgeting;

/// <summary>How amounts and dates are written everywhere in the app.</summary>
public static class Show
{
    public static string Money(decimal amount) => amount < 0 ? $"-{-amount:C2}" : amount.ToString("C2");

    public static string Day(DateOnly date) => date.ToString("MMM d");

    public static string Period(DateOnly start, DateOnly end) => $"{Day(start)} to {Day(end)}";
}
