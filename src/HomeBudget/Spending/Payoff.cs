using HomeBudget.Budgeting;
using HomeBudget.Data;

namespace HomeBudget.Spending;

/// <summary>When a debt will be paid off, if nothing new goes on it and the planned payments are made.</summary>
/// <param name="Payments">The transfers that pay it.</param>
/// <param name="Next">The next payment. Null if none is planned.</param>
/// <param name="MonthlyInterest">About what a month of interest costs now. Null if the rate isn't known.</param>
/// <param name="PaidOff">The day of the last payment. Null if the payments never get there.</param>
public record Payoff(decimal Owed, IReadOnlyList<RecurringItem> Payments, Occurrence? Next, decimal? MonthlyInterest, DateOnly? PaidOff)
{
    private const int MostMonths = 50 * 12;

    /// <param name="extra">More to pay every month.</param>
    public static Payoff Of(SpendingData data, Account account, DateOnly today, decimal extra = 0)
    {
        var owed = -data.BalanceNow(account, today);
        List<RecurringItem> payments = [.. data.Items.Where(item => item.Kind == ItemKind.Transfer && item.ToAccountId == account.Id && !(item.EndsOn < today))];
        List<Occurrence> Due(DateOnly start, DateOnly end) =>
            [.. payments.SelectMany(item => Occurrences.Of(item, data.Book.CalendarFor(item), start, end))
                .Where(due => due.Amount > 0 && !data.IsSettled(due.Item, due.Scheduled)).OrderBy(due => due.Date)];

        var next = Due(today, today.AddYears(1)).FirstOrDefault();
        var interest = account.InterestRate is { } rate ? decimal.Round(Math.Max(0, owed) * rate / 1200, 2) : (decimal?)null;
        return new Payoff(owed, payments, next, interest, next is null ? null : LastPayment());

        DateOnly? LastPayment()
        {
            var left = owed;
            if (left <= 0) return today;
            for (var month = 0; month < MostMonths; month++)
            {
                var (start, end) = (today.AddMonths(month), today.AddMonths(month + 1).AddDays(-1));
                left += left * (account.InterestRate ?? 0) / 1200;
                var due = Due(start, end);
                foreach (var payment in due)
                {
                    left -= payment.Amount;
                    if (left <= 0) return payment.Date;
                }
                // Extra goes with that month's payment, and only while there is one to add to.
                if (due.Count > 0 && (left -= extra) <= 0) return due[^1].Date;
            }
            return null;
        }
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
