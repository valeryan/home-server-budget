using System.Text.RegularExpressions;
using HomeBudget.Data;

namespace HomeBudget.Spending;

public enum InvestmentMoveKind
{
    PutIn,

    /// <summary>Paying back a loan from the account. Your own money coming back, so it isn't new and isn't growth.</summary>
    LoanPaidBack,
    TakenOut,

    /// <summary>Something inside the account, such as a trade, a dividend or a fee. It's part of growth.</summary>
    Inside,

    /// <summary>The words say nothing the app knows, so it may be counted as growth when it isn't.</summary>
    Unknown,
}

/// <summary>Something the bank sent for an investment account.</summary>
/// <param name="Amount">Above zero for money put in, paid back or taken out, and below zero when that was corrected. As the bank sent it for anything else.</param>
public record InvestmentMove(DateOnly Date, string Name, decimal Amount, InvestmentMoveKind Kind);

/// <summary>How an account really did since its balance was first kept.</summary>
/// <param name="Growth">What's left of the change after money put in, paid back and taken out.</param>
/// <param name="Unknown">How much moved that the app didn't recognize, whichever way it went.</param>
/// <param name="Yearly">About how many percent that is a year. Null in the first year, when it says very little.</param>
public record InvestmentResult(DateOnly Since, decimal PutIn, decimal PaidBack, decimal TakenOut, decimal Growth, decimal Unknown, decimal? Yearly);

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
        var isHsa = account.Type == AccountType.HealthSavings;
        var bank = data.Bank.Where(b => b.BankAccount.AccountId == account.Id && b is { IsPending: false } && b.Amount != 0).ToList();
        var fromBank = bank.Select(b => new InvestmentMove(b.Date, b.Description, b.Amount, KindOf($"{b.Description} {b.Payee}", isHsa && b.Amount < 0)))
            .GroupBy(move => move.Kind).SelectMany(group => group.Key is InvestmentMoveKind.PutIn or InvestmentMoveKind.LoanPaidBack || group.Key == InvestmentMoveKind.TakenOut && isHsa
                ? Upright([.. group]) : group.Key == InvestmentMoveKind.TakenOut ? group.Select(move => move with { Amount = Math.Abs(move.Amount) }) : group).ToList();

        // Once an account is connected the bank tells what happened, and before that it's what people recorded.
        var firstSent = bank.Count == 0 ? DateOnly.MaxValue : bank.Min(b => b.Date);
        var recorded = data.Transactions.Where(t => t.EffectOn(account.Id) != 0 && t.Date < firstSent && t.InBank(account.Id) is null).Select(t => new InvestmentMove(t.Date,
            t.IsTransfer ? $"{(t.ToAccountId == account.Id ? $"From {t.FromAccount?.Name}" : $"To {t.ToAccount?.Name}")}" : t.Payee?.Name ?? "No payee",
            t.Amount, t.EffectOn(account.Id) > 0 ? InvestmentMoveKind.PutIn : InvestmentMoveKind.TakenOut));

        var all = fromBank.Concat(recorded).Concat(Borrowed(account, bank)).Where(move => move.Date <= today).ToList();
        static bool IsSplit(InvestmentMoveKind kind) => kind is InvestmentMoveKind.PutIn or InvestmentMoveKind.LoanPaidBack;
        Moves = [.. all.Where(move => IsSplit(move.Kind)).GroupBy(move => (move.Date, move.Kind))
                .Select(day => new InvestmentMove(day.Key.Date, day.Key.Kind == InvestmentMoveKind.PutIn ? "Contribution" : "Loan repayment", day.Sum(move => move.Amount), day.Key.Kind)).Where(move => move.Amount != 0)
            .Concat(all.Where(move => !IsSplit(move.Kind)))
            .OrderByDescending(move => move.Date).ThenBy(move => move.Kind).ThenBy(move => move.Name)];

        var recent = Moves.Where(move => move.Kind == InvestmentMoveKind.PutIn && move.Date > today.AddDays(-DaysToLookAt)).ToList();
        // A few days say nothing about a month.
        if (recent.Count > 1 && recent[0].Date.DayNumber - recent[^1].Date.DayNumber is >= 28 and var days)
        {
            // From the first to the last covers one gap less than there are contributions.
            PutInLately = decimal.Round(recent.SkipLast(1).Sum(move => move.Amount) / days * 365 / 12, 2);
        }
        Result = Work(account, today);
    }

    private InvestmentResult? Work(Account account, DateOnly today)
    {
        if (account.Balances.MinBy(known => known.Date) is not { } first || account.BalanceDate.DayNumber - first.Date.DayNumber is not (>= 7 and var days)) return null;
        var since = Moves.Where(move => move.Date > first.Date && move.Date <= account.BalanceDate).ToList();
        decimal Sum(InvestmentMoveKind kind) => since.Where(move => move.Kind == kind).Sum(move => move.Amount);
        var (putIn, paidBack, takenOut) = (Sum(InvestmentMoveKind.PutIn), Sum(InvestmentMoveKind.LoanPaidBack), Sum(InvestmentMoveKind.TakenOut));
        var growth = account.Balance - first.Balance - putIn - paidBack + takenOut;
        // Money that came in along the way was there for about half of the time.
        var worked = first.Balance + (putIn + paidBack - takenOut) / 2;
        var yearly = days < 365 || worked <= 0 || growth <= -worked ? (decimal?)null
            : decimal.Round((decimal)(Math.Pow((double)(1 + growth / worked), 365d / days) - 1) * 100, 1);
        return new(first.Date, putIn, paidBack, takenOut, growth, since.Where(move => move.Kind == InvestmentMoveKind.Unknown).Sum(move => Math.Abs(move.Amount)), yearly);
    }

    /// <summary>Turns amounts so that the usual direction is above zero, and a correction the other way is below it.</summary>
    private static IEnumerable<InvestmentMove> Upright(List<InvestmentMove> moves)
    {
        var usual = moves.Sum(move => Math.Sign(move.Amount)) is not 0 and var most ? Math.Sign(most) : Math.Sign(moves.MinBy(move => move.Date)!.Amount);
        return moves.Select(move => move with { Amount = move.Amount * usual });
    }

    /// <summary>Loans someone typed in that the bank didn't send. The money left the account the day it was borrowed.</summary>
    private static IEnumerable<InvestmentMove> Borrowed(Account account, List<BankTransaction> bank)
    {
        var sent = bank.Where(b => Loan().IsMatch(b.Description) && KindOf($"{b.Description} {b.Payee}", false) == InvestmentMoveKind.TakenOut).ToList();
        foreach (var loan in account.Investment?.Loans ?? [])
        {
            if (loan is not { Borrowed: { } amount, BorrowedOn: { } day }) continue;
            if (sent.Where(b => SpendingData.Apart(b.Date, day) <= 10).MinBy(b => Math.Abs(Math.Abs(b.Amount) - amount)) is { } same) sent.Remove(same);
            else yield return new(day, $"Borrowed, {loan.Name}", amount, InvestmentMoveKind.TakenOut);
        }
    }

    /// <summary>What it was worth on evenly spaced days, up to a year back, ending today. Only from balances that were kept, because markets move it without a transaction.</summary>
    /// <param name="now">What it's worth today.</param>
    public static IReadOnlyList<(DateOnly Day, decimal Worth)> History(Account account, DateOnly today, decimal now)
    {
        const int steps = 12;
        var known = account.Balances.Where(balance => balance.Date <= today).OrderBy(balance => balance.Date).ToList();
        if (known.Count == 0) return [];
        var first = known[0].Date < today.AddYears(-1) ? today.AddYears(-1) : known[0].Date;
        var days = today.DayNumber - first.DayNumber;
        if (days < 7) return [];
        var count = Math.Min(steps, days);
        return [.. Enumerable.Range(0, count + 1).Select(i => first.AddDays(days * i / count))
            .Select(day => (day, day == today ? now : known.Last(balance => balance.Date <= day).Balance))];
    }

    /// <summary>
    /// Goes by the words, not the sign: Fidelity sends contributions as money going out, because cash buys the funds.
    /// It also runs words together, such as "Loanrepayment", so most of these match inside a longer word.
    /// </summary>
    /// <param name="isSpending">Money leaving an HSA, where a purchase only has the name of the store.</param>
    private static InvestmentMoveKind KindOf(string text, bool isSpending)
    {
        if (Loan().IsMatch(text))
            return Fee().IsMatch(text) ? InvestmentMoveKind.Inside : Repaid().IsMatch(text) ? InvestmentMoveKind.LoanPaidBack
                : NewLoan().IsMatch(text) ? InvestmentMoveKind.TakenOut : InvestmentMoveKind.Unknown;
        if (Contribution().IsMatch(text) && Returned().IsMatch(text)) return InvestmentMoveKind.TakenOut;
        return Payout().IsMatch(text) ? InvestmentMoveKind.Inside
            : Contribution().IsMatch(text) ? InvestmentMoveKind.PutIn
            : Withdrawal().IsMatch(text) ? InvestmentMoveKind.TakenOut
            : Trade().IsMatch(text) || Fee().IsMatch(text) ? InvestmentMoveKind.Inside
            : isSpending ? InvestmentMoveKind.TakenOut : InvestmentMoveKind.Unknown;
    }

    private const RegexOptions AnyCase = RegexOptions.IgnoreCase;

    [GeneratedRegex(@"\bloan", AnyCase)]
    private static partial Regex Loan();

    [GeneratedRegex(@"repay|payment|payoff|paid", AnyCase)]
    private static partial Regex Repaid();

    [GeneratedRegex(@"\bnew loan|issue|withdraw|distribution|disburse|proceeds", AnyCase)]
    private static partial Regex NewLoan();

    [GeneratedRegex(@"contrib|\bmatch|deferral|payroll|profit sharing|safe harbor", AnyCase)]
    private static partial Regex Contribution();

    [GeneratedRegex(@"withdraw|return|excess|refund|remov", AnyCase)]
    private static partial Regex Returned();

    [GeneratedRegex(@"withdraw|distribution|debit card|bill payment", AnyCase)]
    private static partial Regex Withdrawal();

    /// <summary>Funds pay these out into the account itself.</summary>
    [GeneratedRegex(@"dividend|\bgains?\b|reinvest|\binterest\b|market value", AnyCase)]
    private static partial Regex Payout();

    [GeneratedRegex(@"\b(you bought|bought|you sold|sold|exchanges?|purchase into|redemption from|core account|fund transfer|rebalanc\w*)\b", AnyCase)]
    private static partial Regex Trade();

    [GeneratedRegex(@"\bfees?\b", AnyCase)]
    private static partial Regex Fee();
}
