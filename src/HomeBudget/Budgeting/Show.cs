using System.Globalization;
using HomeBudget.Data;

namespace HomeBudget.Budgeting;

/// <summary>How amounts, dates and choices are written everywhere in the app.</summary>
public static class Show
{
    public static string Money(decimal amount) => amount < 0 ? $"-{-amount:C2}" : amount.ToString("C2");

    /// <summary>The amounts a rule looks for.</summary>
    public static string Amounts(decimal? smallest, decimal? largest) => (smallest, largest) switch
    {
        (null, null) => "Any amount",
        ({ } low, { } high) when low == high => $"Exactly {Money(low)}",
        ({ } low, { } high) => $"{Money(low)} to {Money(high)}",
        ({ } low, null) => $"{Money(low)} or more",
        (null, { } high) => $"Up to {Money(high)}",
    };

    /// <summary>The days a rule for something recurring looks for.</summary>
    public static string NearDue(int? days) => days switch
    {
        null => "Any day",
        0 => "On the due date",
        1 => "Within 1 day of the due date",
        _ => $"Within {days} days of the due date",
    };

    /// <summary>The days a rule looks for around a day of the year.</summary>
    public static string NearYearly(DateOnly? around, int? days) => (around, days) switch
    {
        (null, _) or (_, null) => "Any day",
        ({ } day, 0) => $"On {Day(day)} each year",
        ({ } day, 1) => $"Within 1 day of {Day(day)} each year",
        ({ } day, _) => $"Within {days} days of {Day(day)} each year",
    };

    /// <summary>What a rule looks for, inside a sentence. Leaves out what can be anything.</summary>
    public static string LooksFor(string text, decimal? smallest, decimal? largest, int? days, DateOnly? around = null)
    {
        static string Lower(string words) => char.ToLowerInvariant(words[0]) + words[1..];
        return text + (smallest is null && largest is null ? "" : $", {Lower(Amounts(smallest, largest))}") + (days is null ? "" : $", {Lower(around is null ? NearDue(days) : NearYearly(around, days))}");
    }

    public static string Day(DateOnly date) => date.ToString("MMM d");

    public static string FullDay(DateOnly date) => date.ToString("MMM d, yyyy");

    public static string Period(BudgetPeriod period) => $"{Day(period.Start)} to {Day(period.End)}";

    public static string Due(DateOnly due, DateOnly today) =>
        due == today ? "Due today" : due == today.AddDays(1) ? "Due tomorrow" : due < today ? $"Was due {Day(due)}" : $"Due {Day(due)}";

    /// <summary>When something is due. A visit's day is only an estimate, so it's never late.</summary>
    public static string Due(Occurrence one, DateOnly today) => one.Visit is null ? Due(one.Date, today) : $"{one.Visit}, {(one.Date <= today ? "any day now" : $"around {Day(one.Date)}")}";

    public static bool IsLate(Occurrence one, DateOnly today) => one.Visit is null && one.Date <= today;

    /// <summary>What a side panel says about one time an item is due.</summary>
    public static string DueLine(RecurringItem item, DateOnly scheduled, DateOnly date, string? visit) =>
        visit is null ? $"Due {Day(date)}. {Schedule(item.TermsOn(scheduled).Schedule)}." : $"{visit}, expected around {Day(date)}.";

    /// <summary>A number of months, such as "1 year, 4 months".</summary>
    public static string Months(int months)
    {
        static string Count(int number, string one) => number == 1 ? $"1 {one}" : $"{number} {one}s";
        var (years, rest) = (months / 12, months % 12);
        return years == 0 ? Count(rest, "month") : rest == 0 ? Count(years, "year") : $"{Count(years, "year")}, {Count(rest, "month")}";
    }

    /// <summary>How long a budget is, inside a sentence.</summary>
    public static string AtATime(BudgetLength length) => length switch
    {
        BudgetLength.OneWeek => "one week at a time",
        BudgetLength.TwoWeeks => "two weeks at a time",
        BudgetLength.FourWeeks => "four weeks at a time",
        BudgetLength.TwiceAMonth => "half a month at a time",
        BudgetLength.OneMonth => "a month at a time",
        _ => length.ToString(),
    };

    /// <summary>How often something comes that is for one budget, inside a sentence.</summary>
    public static string Every(BudgetLength length) => length switch
    {
        BudgetLength.OneWeek => "every week",
        BudgetLength.TwoWeeks => "every 2 weeks",
        BudgetLength.FourWeeks => "every 4 weeks",
        BudgetLength.TwiceAMonth => "every half month",
        BudgetLength.OneMonth => "every month",
        _ => length.ToString(),
    };

    public static string Icon(AccountType type) => type switch
    {
        AccountType.Savings => "piggy-bank",
        AccountType.CreditCard => "credit-card",
        AccountType.LineOfCredit => "landmark",
        AccountType.Loan => "car",
        AccountType.HealthSavings => "heart-handshake",
        AccountType.Retirement or AccountType.Investment => "trending-up",
        _ => "wallet",
    };

    /// <summary>What money moving to one of your accounts is called. Into a debt it's a payment, at whichever bank.</summary>
    public static string MoveTo(Account? to) => $"{(to?.IsDebt == true ? "Payment" : "Transfer")} to {to?.Name}";

    /// <summary>Reads an amount as someone would type it, such as "$1,250.5". Null if it isn't one, or has part of a cent.</summary>
    public static decimal? ReadMoney(string? text) =>
        decimal.TryParse(text, NumberStyles.Currency & ~NumberStyles.AllowParentheses, CultureInfo.GetCultureInfo("en-US"), out var amount)
        && Math.Abs(amount) < 1_000_000_000m && decimal.Round(amount, 2) == amount
            ? amount
            : null;

    /// <summary>Reads a day from an address, such as 2027-01-14. Null if it isn't one, or is too far away to have a budget.</summary>
    public static DateOnly? ReadDay(string? text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) && day.Year is > 1990 and < 2100 ? day : null;

    public static string Label(Repeats repeats) => repeats switch
    {
        Repeats.EveryBudget => "Every budget",
        Repeats.Weekly => "Every week",
        Repeats.EveryTwoWeeks => "Every 2 weeks",
        Repeats.EveryFourWeeks => "Every 4 weeks",
        Repeats.TwiceAMonth => "Twice a month",
        Repeats.Monthly => "Every month",
        Repeats.EveryThreeMonths => "Every 3 months",
        Repeats.EverySixMonths => "Every 6 months",
        Repeats.Yearly => "Every year",
        Repeats.NoSchedule => "No set schedule",
        Repeats.Service => "By the visit, part of the year",
        _ => repeats.ToString(),
    };

    public static string Label(BudgetLength length) => length switch
    {
        BudgetLength.OneWeek => "1 week",
        BudgetLength.TwoWeeks => "2 weeks",
        BudgetLength.FourWeeks => "4 weeks",
        BudgetLength.TwiceAMonth => "Half a month, from the 1st and 15th",
        BudgetLength.OneMonth => "1 month",
        _ => length.ToString(),
    };

    public static string Label(ItemKind kind) => kind switch
    {
        ItemKind.Bill => "Recurring expense",
        ItemKind.SpendingFund => "Spending fund",
        _ => kind.ToString(),
    };

    public static string Label(AccountType type) => type switch
    {
        AccountType.CreditCard => "Credit card",
        AccountType.LineOfCredit => "Line of credit",
        AccountType.Retirement => "Retirement, such as a 401k",
        AccountType.HealthSavings => "Health savings (HSA)",
        AccountType.Investment => "Other investments",
        _ => type.ToString(),
    };

    /// <summary>What an account is used for. An investment account shows more than its balance.</summary>
    public static string Label(AccountUse use, AccountType type) => use == AccountUse.BalanceOnly && Account.IsInvestmentType(type) ? "Growth" : Label(use);

    public static string Label(AccountUse use) => use switch
    {
        AccountUse.Budgeted => "Budget",
        AccountUse.Payoff => "Payoff",
        AccountUse.BalanceOnly => "Balance only",
        _ => use.ToString(),
    };

    public static string Schedule(Schedule schedule) => schedule.Repeats switch
    {
        Repeats.EveryBudget => "Every budget",
        Repeats.Weekly => $"Every {schedule.First.DayOfWeek}",
        Repeats.EveryTwoWeeks => $"Every other {schedule.First.DayOfWeek}",
        Repeats.EveryFourWeeks => $"Every 4 weeks on {schedule.First.DayOfWeek}",
        Repeats.TwiceAMonth => $"The {DayOfMonth(schedule)} and {Ordinal(schedule.SecondDay ?? 31)} of each month",
        Repeats.Monthly => $"The {DayOfMonth(schedule)} of each month",
        Repeats.EveryThreeMonths => $"The {DayOfMonth(schedule)}, every 3 months",
        Repeats.EverySixMonths => $"The {DayOfMonth(schedule)}, every 6 months",
        Repeats.Yearly => $"Every year on {(schedule.OnLastDay ? $"the last day of {schedule.First:MMMM}" : Day(schedule.First))}",
        Repeats.Service => $"{(schedule.Visits == 1 ? "1 visit" : $"{schedule.Visits} visits")}, {Season(schedule)}",
        _ => Label(schedule.Repeats),
    };

    private static string Season(Schedule schedule) => $"{Month(schedule.FromMonth ?? 1)}{(schedule.FromMonth == schedule.ToMonth ? "" : $" to {Month(schedule.ToMonth ?? 12)}")}";

    public static string Month(int month) => CultureInfo.CurrentCulture.DateTimeFormat.GetMonthName(month);

    private static string DayOfMonth(Schedule schedule) => Ordinal(schedule.OnLastDay ? 31 : schedule.First.Day);

    public static string Ordinal(int day) => day switch
    {
        31 => "last day",
        11 or 12 or 13 => $"{day}th",
        _ when day % 10 == 1 => $"{day}st",
        _ when day % 10 == 2 => $"{day}nd",
        _ when day % 10 == 3 => $"{day}rd",
        _ => $"{day}th",
    };
}
