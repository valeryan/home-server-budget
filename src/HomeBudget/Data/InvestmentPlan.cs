using System.ComponentModel.DataAnnotations;
using HomeBudget.Budgeting;

namespace HomeBudget.Data;

/// <summary>
/// What goes into an investment account, and what someone expects of it. It never counts in a budget, because money
/// taken out of a paycheck doesn't pass through checking.
/// </summary>
public class InvestmentPlan
{
    [Key]
    public int AccountId { get; set; }

    /// <summary>How often money goes in. Usually every paycheck.</summary>
    public Repeats Often { get; set; } = Repeats.EveryTwoWeeks;

    /// <summary>One paycheck before anything is taken out. Only known when the rest is a share of it.</summary>
    public decimal? Pay { get; set; }

    /// <summary>What you put in as a percentage of <see cref="Pay"/>. Null when it's an amount.</summary>
    public decimal? Percent { get; set; }

    /// <summary>What you put in each time, when it isn't a share of your pay.</summary>
    public decimal Amount { get; set; }

    /// <summary>What the employer puts in each time, whatever you do.</summary>
    public decimal Employer { get; set; }

    /// <summary>How much the employer adds to what you put in. 50 is half as much again.</summary>
    public decimal? MatchRate { get; set; }

    /// <summary>The share of your pay the employer matches. Anything above it gets nothing.</summary>
    public decimal? MatchUpTo { get; set; }

    /// <summary>What is usually taken out in a month, such as medical costs.</summary>
    public decimal Spends { get; set; }

    /// <summary>Yearly growth of what is invested, as a percentage on top of rising prices.</summary>
    public decimal Growth { get; set; } = 5;

    /// <summary>The percentage of the account that is in funds. The rest is cash, which only keeps up with prices.</summary>
    public decimal Invested { get; set; } = 100;

    /// <summary>The year to look ahead to.</summary>
    public int Until { get; set; }

    /// <summary>What was borrowed from the account itself. Repayments go back in, so they aren't contributions or growth.</summary>
    public List<InvestmentLoan> Loans { get; set; } = [];

    public const int MostYears = 40;

    /// <summary>What someone saved, or something to start from.</summary>
    public static InvestmentPlan Of(Account account, DateOnly today) => account.Investment ?? new InvestmentPlan
    {
        AccountId = account.Id, Until = today.Year + 20,
        // Many HSAs keep everything in cash until someone invests it.
        Invested = account.Type == AccountType.HealthSavings ? 0 : 100,
    };

    public bool IsShareOfPay => Pay is > 0 && Percent is not null;

    public int TimesAYear => Often switch
    {
        Repeats.Weekly => 52,
        Repeats.EveryFourWeeks => 13,
        Repeats.TwiceAMonth => 24,
        Repeats.Monthly => 12,
        Repeats.Yearly => 1,
        _ => 26,
    };

    /// <summary>The days from one time to the next. Whole weeks stay whole weeks.</summary>
    public decimal DaysApart => (TimesAYear is 52 or 26 or 13 ? 364m : 365m) / TimesAYear;

    /// <summary>What you put in each time.</summary>
    public decimal Yours => IsShareOfPay ? Pay!.Value * Percent!.Value / 100 : Amount;

    /// <summary>What the employer adds each time when you put in some amount.</summary>
    public decimal EmployerFor(decimal yours) =>
        Employer + (Pay is { } pay && MatchRate is { } rate && MatchUpTo is { } most ? Math.Min(Math.Max(0, yours), pay * most / 100) * rate / 100 : 0);

    /// <summary>What goes in during a usual month.</summary>
    /// <param name="extra">More of your own money each month.</param>
    public (decimal Yours, decimal Employer) Monthly(decimal extra = 0)
    {
        var yours = Yours + extra * 12 / TimesAYear;
        return (yours * TimesAYear / 12, EmployerFor(yours) * TimesAYear / 12);
    }

    /// <summary>Whether the year someone chose is over, so they should choose another.</summary>
    public bool IsPast(DateOnly today) => Until < today.Year;

    /// <summary>The year a forecast ends. The next one if the chosen year is over.</summary>
    public int LastYear(DateOnly today) => IsPast(today) ? today.Year + 1 : Until;

    /// <summary>The part of what goes in that is yours. The bank only sends the total.</summary>
    public decimal? YourShare => Yours + EmployerFor(Yours) is > 0 and var both ? Yours / both : null;

    /// <summary>How many months from now until the end of the last year.</summary>
    public int MonthsFrom(DateOnly today) => Math.Clamp((LastYear(today) - today.Year) * 12 + 12 - today.Month, 1, MostYears * 12);
}

/// <summary>Money borrowed from a 401k, paid back from each paycheck. The bank doesn't send these, so people type them in.</summary>
public class InvestmentLoan
{
    public int Id { get; set; }
    public int AccountId { get; set; }

    [MaxLength(100)]
    public required string Name { get; set; }

    /// <summary>What was owed at the end of <see cref="OwedOn"/>.</summary>
    public decimal Owed { get; set; }
    public DateOnly OwedOn { get; set; }

    /// <summary>What was borrowed, and when if that was after the app began following the account. It left the account that day, which isn't a loss.</summary>
    public decimal? Borrowed { get; set; }
    public DateOnly? BorrowedOn { get; set; }

    /// <summary>What is paid back each time money goes into the account.</summary>
    public decimal Payment { get; set; }

    /// <summary>Yearly interest as a percentage. It goes into the account too.</summary>
    public decimal InterestRate { get; set; }
}
