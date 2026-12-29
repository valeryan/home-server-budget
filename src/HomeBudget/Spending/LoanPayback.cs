using HomeBudget.Data;

namespace HomeBudget.Spending;

/// <summary>How a loan from an investment account goes down, counting on every payment since the balance was typed in.</summary>
/// <param name="Owed">About what is owed now.</param>
/// <param name="Payments">How many payments are left.</param>
/// <param name="PaidOff">About when it's done. Null if the payments never get there.</param>
/// <param name="Monthly">What goes back into the account during each month from now.</param>
public record LoanPayback(InvestmentLoan Loan, decimal Owed, int Payments, DateOnly? PaidOff, IReadOnlyList<decimal> Monthly)
{
    /// <summary>The last payment takes what's left over from rounding along with it, up to this part of a payment.</summary>
    private const decimal Rounding = 0.05m;

    /// <summary>How much of the loan is paid back, as a percentage. Null if nobody said how much it was.</summary>
    public decimal? Paid => Loan.Borrowed is > 0 and var all ? Math.Clamp(100 - Owed / all * 100, 0, 100) : null;

    public static LoanPayback Of(InvestmentLoan loan, InvestmentPlan plan, DateOnly today)
    {
        var timesAYear = plan.TimesAYear;
        var each = loan.InterestRate / 100 / timesAYear;
        var owed = loan.Owed;
        // One payment. Gives back what was paid.
        decimal Pay()
        {
            owed += decimal.Round(owed * each, 2);
            var pays = owed <= loan.Payment * (1 + Rounding) ? owed : loan.Payment;
            owed -= pays;
            return pays;
        }

        var made = 0;
        for (var past = (int)(Math.Max(0, today.DayNumber - loan.OwedOn.DayNumber) / plan.DaysApart); made < past && owed > 0; made++) Pay();
        var now = owed;
        var monthly = new List<decimal>();
        var count = 0;
        for (; owed > 0 && count < InvestmentPlan.MostYears * timesAYear; count++)
        {
            var month = count * 12 / timesAYear;
            while (monthly.Count <= month) monthly.Add(0);
            monthly[month] += Pay();
        }
        // The first payment after the balance was typed in could come the next day or a whole time later, so it's taken to be in the middle.
        return new(loan, now, count, owed > 0 ? null : loan.OwedOn.AddDays((int)(Math.Max(0, made + count - 0.5m) * plan.DaysApart)), monthly);
    }

    /// <summary>
    /// Whether it could have been taken after the app began following the account, going by how many payments it took to get
    /// from the full amount to what's owed. Only then does the day matter, because the money left the account while the app was watching.
    /// </summary>
    /// <param name="since">When the first balance was kept.</param>
    public static bool CouldBeNew(InvestmentLoan loan, InvestmentPlan plan, DateOnly? since)
    {
        const int slack = 60;
        if (since is not { } start) return false;
        // One that's paid off could have been paid off early.
        if (loan is not { Borrowed: { } owed, Owed: > 0, Payment: > 0 }) return true;
        var each = loan.InterestRate / 100 / plan.TimesAYear;
        var count = 0;
        for (; owed > loan.Owed && count < InvestmentPlan.MostYears * plan.TimesAYear; count++) owed += decimal.Round(owed * each, 2) - loan.Payment;
        return owed > loan.Owed || loan.OwedOn.AddDays(-(int)(count * plan.DaysApart)) > start.AddDays(-slack);
    }

    public static IReadOnlyList<LoanPayback> All(InvestmentPlan plan, DateOnly today) => [.. plan.Loans.Select(loan => Of(loan, plan, today))];
}
