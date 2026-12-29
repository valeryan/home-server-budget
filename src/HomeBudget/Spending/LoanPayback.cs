using HomeBudget.Data;

namespace HomeBudget.Spending;

/// <summary>How a loan from an investment account goes down, counting on every payment since the balance was typed in.</summary>
/// <param name="Owed">About what is owed now.</param>
/// <param name="PaidOff">About when it's done. Null if the payments never get there.</param>
/// <param name="Monthly">What goes back into the account during each month from now.</param>
public record LoanPayback(InvestmentLoan Loan, decimal Owed, DateOnly? PaidOff, IReadOnlyList<decimal> Monthly)
{
    public static LoanPayback Of(InvestmentLoan loan, InvestmentPlan plan, DateOnly today)
    {
        var timesAYear = plan.TimesAYear;
        var each = loan.InterestRate / 100 / timesAYear;
        var owed = loan.Owed;
        // One payment. Gives back what was paid.
        decimal Pay()
        {
            owed += decimal.Round(owed * each, 2);
            var pays = Math.Min(owed, loan.Payment);
            owed -= pays;
            return pays;
        }

        for (var past = (int)(Math.Max(0, today.DayNumber - loan.OwedOn.DayNumber) / plan.DaysApart); past > 0 && owed > 0; past--) Pay();
        var now = owed;
        var monthly = new List<decimal>();
        var count = 0;
        for (; owed > 0 && count < InvestmentPlan.MostYears * timesAYear; count++)
        {
            var month = count * 12 / timesAYear;
            while (monthly.Count <= month) monthly.Add(0);
            monthly[month] += Pay();
        }
        return new(loan, now, owed > 0 ? null : today.AddDays((int)(count * plan.DaysApart)), monthly);
    }

    public static IReadOnlyList<LoanPayback> All(InvestmentPlan plan, DateOnly today) => [.. plan.Loans.Select(loan => Of(loan, plan, today))];
}
