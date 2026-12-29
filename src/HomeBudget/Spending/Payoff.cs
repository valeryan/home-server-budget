using HomeBudget.Budgeting;
using HomeBudget.Data;

namespace HomeBudget.Spending;

/// <summary>When one debt will be paid off, going by the plan for all of them.</summary>
/// <param name="Payments">The transfers that pay it.</param>
/// <param name="Next">The next payment. Null if none is planned.</param>
/// <param name="MonthlyInterest">About what a month of interest costs now. Null if the rate isn't known.</param>
/// <param name="PaidOff">The day of the last payment. Null if the payments never get there.</param>
/// <param name="HasCharges">Something is planned to go on it, and counted.</param>
/// <param name="Lately">About what goes on it each month without a plan. The date doesn't count it.</param>
/// <param name="Monthly">What a usual month does to it. Null when nothing is owed.</param>
/// <param name="Ahead">What is owed now and after each month to come, going by the plan. Empty without a payment.</param>
/// <param name="InTenYears">The monthly payment that would clear it in ten years.</param>
public record Payoff(decimal Owed, IReadOnlyList<RecurringItem> Payments, Occurrence? Next, decimal? MonthlyInterest, DateOnly? PaidOff, bool HasCharges, decimal Lately = 0,
    DebtMonthly? Monthly = null, decimal InTenYears = 0, IReadOnlyList<decimal>? Ahead = null)
{
    /// <param name="extra">More to pay toward debt every month.</param>
    public static Payoff Of(SpendingData data, Account account, DateOnly today, decimal extra = 0)
    {
        var planner = new DebtPlanner(data, today);
        var owed = Math.Max(0, -data.BalanceNow(account, today));
        var next = planner.NextPayment(account);
        var interest = account.InterestRate is { } rate ? decimal.Round(owed * rate / 1200, 2) : (decimal?)null;
        var plan = owed == 0 || next is null ? null : planner.Plan(extra).Debts.FirstOrDefault(debt => debt.Account == account);
        var lately = owed == 0 ? 0 : planner.Lately(account);
        return new Payoff(owed, [.. planner.PaymentsTo(account)], next, interest,
            owed == 0 ? today : plan?.PaidOff, planner.HasCharges(account), lately,
            owed == 0 ? null : planner.Monthly(account), owed == 0 ? 0 : planner.PaymentFor(account, 10), plan?.Left ?? []);
    }

    /// <summary>What was owed on evenly spaced days, up to a year back, ending today. Empty without enough history.</summary>
    public static IReadOnlyList<(DateOnly Day, decimal Owed)> History(SpendingData data, Account account, DateOnly today)
    {
        const int steps = 12;
        var known = account.Balances.Select(balance => balance.Date)
            .Concat(data.Transactions.Where(t => t.EffectOn(account.Id) != 0).Select(t => t.Date))
            .Concat(data.Bank.Where(b => b.BankAccount.AccountId == account.Id && !b.IsPending).Select(b => b.Date))
            .Where(day => day < today).ToList();
        if (known.Count == 0) return [];
        var first = known.Min() is var day && day < today.AddYears(-1) ? today.AddYears(-1) : day;
        var days = today.DayNumber - first.DayNumber;
        if (days < 7) return [];
        var count = Math.Min(steps, days);
        return [.. Enumerable.Range(0, count + 1).Select(i => first.AddDays(days * i / count))
            .Select(on => (on, on == today ? -data.BalanceNow(account, today) : -data.Book.BalanceWas(account, on)))];
    }
}
