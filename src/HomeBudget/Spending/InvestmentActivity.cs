using System.Text.RegularExpressions;
using HomeBudget.Data;

namespace HomeBudget.Spending;

public enum InvestmentMoveKind
{
    PutIn,

    /// <summary>Paying back a loan from the account. Your own money coming back, so it isn't new and isn't growth.</summary>
    LoanPaidBack,
    TakenOut, Other,
}

/// <summary>Something the bank sent for an investment account.</summary>
/// <param name="Amount">Above zero for money put in or taken out. As the bank sent it for anything else.</param>
public record InvestmentMove(DateOnly Date, string Name, decimal Amount, InvestmentMoveKind Kind);

/// <summary>How an account really did since its balance was first kept.</summary>
/// <param name="Growth">What's left of the change after money put in, paid back and taken out.</param>
/// <param name="Yearly">About how many percent that is a year. Null in the first year, when it says very little.</param>
public record InvestmentResult(DateOnly Since, decimal PutIn, decimal PaidBack, decimal TakenOut, decimal Growth, decimal? Yearly);

/// <summary>What really happened in an investment account.</summary>
public partial class InvestmentActivity
{
    private const int DaysToLookAt = 90;

    /// <summary>The newest first. What went in on one day is one move, even if it was split across funds.</summary>
    public IReadOnlyList<InvestmentMove> Moves { get; }

    /// <summary>About what went in each month lately, yours and the employer's together. Zero if the bank doesn't say.</summary>
    public decimal PutInLately { get; }

    /// <summary>Null until there is a week of balances.</summary>
    public InvestmentResult? Result { get; }

    public InvestmentActivity(SpendingData data, Account account, DateOnly today)
    {
        var bank = data.Bank.Where(b => b.BankAccount.AccountId == account.Id && b is { IsPending: false } && b.Amount != 0)
            .Select(b => (b.Date, Name: b.Description, b.Amount, Kind: KindOf(b)));
        // The bank tells what happened in an account that's connected. For the others it's what people recorded.
        var recorded = account.IsConnected ? [] : data.Transactions.Where(t => t.EffectOn(account.Id) != 0).Select(t => (t.Date,
            Name: t.IsTransfer ? $"{(t.ToAccountId == account.Id ? $"From {t.FromAccount?.Name}" : $"To {t.ToAccount?.Name}")}" : t.Payee?.Name ?? "No payee",
            Amount: t.EffectOn(account.Id), Kind: t.EffectOn(account.Id) > 0 ? InvestmentMoveKind.PutIn : InvestmentMoveKind.TakenOut));
        var all = bank.Concat(recorded).Where(move => move.Date <= today).ToList();
        static bool IsSplit(InvestmentMoveKind kind) => kind is InvestmentMoveKind.PutIn or InvestmentMoveKind.LoanPaidBack;
        Moves = [.. all.Where(move => IsSplit(move.Kind)).GroupBy(move => (move.Date, move.Kind))
                .Select(day => new InvestmentMove(day.Key.Date, day.Key.Kind == InvestmentMoveKind.PutIn ? "Contribution" : "Loan repayment", day.Sum(move => Math.Abs(move.Amount)), day.Key.Kind))
            .Concat(all.Where(move => !IsSplit(move.Kind))
                .Select(move => new InvestmentMove(move.Date, move.Name, move.Kind == InvestmentMoveKind.TakenOut ? Math.Abs(move.Amount) : move.Amount, move.Kind)))
            .OrderByDescending(move => move.Date).ThenBy(move => move.Kind).ThenBy(move => move.Name)];

        var recent = Moves.Where(move => move.Kind == InvestmentMoveKind.PutIn && move.Date > today.AddDays(-DaysToLookAt)).ToList();
        if (recent.Count > 1)
        {
            // From the first to the last covers one gap less than there are contributions.
            var days = recent[0].Date.DayNumber - recent[^1].Date.DayNumber;
            PutInLately = decimal.Round(recent.Skip(1).Sum(move => move.Amount) / days * 365 / 12, 2);
        }
        Result = Work(account, today);
    }

    private InvestmentResult? Work(Account account, DateOnly today)
    {
        if (account.Balances.MinBy(known => known.Date) is not { } first || account.BalanceDate.DayNumber - first.Date.DayNumber is not (>= 7 and var days)) return null;
        decimal Sum(InvestmentMoveKind kind) => Moves.Where(move => move.Kind == kind && move.Date > first.Date && move.Date <= account.BalanceDate).Sum(move => move.Amount);
        var (putIn, paidBack, takenOut) = (Sum(InvestmentMoveKind.PutIn), Sum(InvestmentMoveKind.LoanPaidBack), Sum(InvestmentMoveKind.TakenOut));
        var growth = account.Balance - first.Balance - putIn - paidBack + takenOut;
        // Money that came in along the way was there for about half of the time.
        var worked = first.Balance + (putIn + paidBack - takenOut) / 2;
        var yearly = days < 365 || worked <= 0 || growth <= -worked ? (decimal?)null
            : decimal.Round((decimal)(Math.Pow((double)(1 + growth / worked), 365d / days) - 1) * 100, 1);
        return new(first.Date, putIn, paidBack, takenOut, growth, yearly);
    }

    /// <summary>What it was worth on evenly spaced days, up to a year back, ending today. Only from balances that were kept, because markets move it without a transaction.</summary>
    public static IReadOnlyList<(DateOnly Day, decimal Worth)> History(Account account, DateOnly today)
    {
        const int steps = 12;
        var known = account.Balances.Where(balance => balance.Date <= today).OrderBy(balance => balance.Date).ToList();
        if (known.Count == 0) return [];
        var first = known[0].Date < today.AddYears(-1) ? today.AddYears(-1) : known[0].Date;
        var days = today.DayNumber - first.DayNumber;
        if (days < 7) return [];
        var count = Math.Min(steps, days);
        return [.. Enumerable.Range(0, count + 1).Select(i => first.AddDays(days * i / count))
            .Select(day => (day, day == today ? account.Balance : known.Last(balance => balance.Date <= day).Balance))];
    }

    /// <summary>
    /// Goes by the words, not the sign: Fidelity sends contributions as money going out, because cash buys the funds.
    /// It also runs words together, such as "Loanrepayment", so these match inside a longer word.
    /// </summary>
    private static InvestmentMoveKind KindOf(BankTransaction bank)
    {
        var text = $"{bank.Description} {bank.Payee}";
        if (Loan().IsMatch(text)) return Borrowed().IsMatch(text) ? InvestmentMoveKind.TakenOut : InvestmentMoveKind.LoanPaidBack;
        return Contribution().IsMatch(text) ? InvestmentMoveKind.PutIn
            : Withdrawal().IsMatch(text) && !FundPayout().IsMatch(text) ? InvestmentMoveKind.TakenOut : InvestmentMoveKind.Other;
    }

    [GeneratedRegex(@"contrib", RegexOptions.IgnoreCase)]
    private static partial Regex Contribution();

    [GeneratedRegex(@"\bloan", RegexOptions.IgnoreCase)]
    private static partial Regex Loan();

    [GeneratedRegex(@"\bnew\b|issue|withdraw|distribution|disburse|proceeds", RegexOptions.IgnoreCase)]
    private static partial Regex Borrowed();

    [GeneratedRegex(@"withdraw|distribution|debit card|bill payment", RegexOptions.IgnoreCase)]
    private static partial Regex Withdrawal();

    /// <summary>Funds pay these out into the account itself.</summary>
    [GeneratedRegex(@"dividend|gain|reinvest", RegexOptions.IgnoreCase)]
    private static partial Regex FundPayout();
}
