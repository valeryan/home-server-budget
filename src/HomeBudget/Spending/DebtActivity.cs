using HomeBudget.Data;
using HomeBudget.Rules;

namespace HomeBudget.Spending;

/// <summary>Something that really moved on a debt.</summary>
/// <param name="Amount">Negative when it went on it, positive when it was paid.</param>
public record DebtMove(DateOnly Date, string Name, decimal Amount, bool IsPayment, bool IsPending);

/// <summary>One calendar month of a debt.</summary>
/// <param name="WentOn">Purchases, interest and anything else, less refunds.</param>
public record DebtMonth(DateOnly First, decimal WentOn, decimal Paid);

/// <summary>What the bank and the household have for one debt, whether or not anyone sorted it.</summary>
public class DebtActivity
{
    private const int DaysToLookAt = 90;

    /// <summary>The newest first.</summary>
    public IReadOnlyList<DebtMove> Moves { get; }

    /// <summary>The newest first. Without anything pending.</summary>
    public IReadOnlyList<DebtMonth> Months { get; }

    /// <summary>About what goes on it in a month, from the last 90 days. Leaves out interest if the rate is known, because that is worked out.</summary>
    public decimal Lately { get; }

    /// <summary>About what is paid on it in a month, from the same days.</summary>
    public decimal PaidLately { get; }

    public DebtActivity(SpendingData data, Account debt, DateOnly today)
    {
        var known = data.Transactions.Where(t => t.EffectOn(debt.Id) != 0).Select(t => new DebtMove(t.Date,
            t.RecurringItem?.Name ?? (t.IsTransfer ? $"{(t.ToAccountId == debt.Id ? $"From {t.FromAccount?.Name}" : $"To {t.ToAccount?.Name}")}" : t.Payee?.Name) ?? t.BankTransactions.FirstOrDefault()?.Description ?? "No payee",
            t.EffectOn(debt.Id), t.IsTransfer && t.ToAccountId == debt.Id, false));
        // Money back from somewhere that also charged it is a refund. Any other money coming in is a payment.
        var bank = data.Bank.Where(b => b.BankAccount.AccountId == debt.Id && b.Amount != 0).ToList();
        var shops = bank.Where(b => !b.IsMoneyIn).Select(Text).ToHashSet();
        var unsorted = bank.Where(b => b.TransactionId is null && b.Transaction is null && data.RecordedAs(b) is null)
            .Select(b => new DebtMove(b.Date, b.Payee ?? b.Description, b.Amount, b.IsMoneyIn && !shops.Contains(Text(b)), b.IsPending));
        static string Text(BankTransaction b) => RuleText.Suggest(b.Description, b.Payee);
        Moves = [.. known.Concat(unsorted).OrderByDescending(move => move.Date).ThenBy(move => move.Name)];

        var done = Moves.Where(move => !move.IsPending && move.Date <= today).ToList();
        Months = [.. done.GroupBy(move => new DateOnly(move.Date.Year, move.Date.Month, 1)).OrderByDescending(month => month.Key)
            .Select(month => new DebtMonth(month.Key, -month.Where(move => !move.IsPayment).Sum(move => move.Amount), month.Where(move => move.IsPayment).Sum(move => move.Amount)))];

        var since = today.AddDays(-DaysToLookAt);
        var recent = done.Where(move => move.Date > since).ToList();
        if (recent.Count == 0) return;
        // One busy week isn't a month like any other.
        var days = Math.Max(30, today.DayNumber - recent.Min(move => move.Date).DayNumber + 1);
        decimal PerMonth(decimal sum) => Math.Max(0, decimal.Round(sum / days * 365 / 12, 2));
        PaidLately = PerMonth(recent.Where(move => move.IsPayment).Sum(move => move.Amount));
        // Nobody shops with a loan. What goes on it is the money that was borrowed, and that happens once.
        if (debt.Type == AccountType.Loan) return;
        var wentOn = -recent.Where(move => !move.IsPayment && (debt.InterestRate is null || !move.Name.Contains("interest", StringComparison.OrdinalIgnoreCase))).Sum(move => move.Amount);
        Lately = PerMonth(wentOn);
    }
}
