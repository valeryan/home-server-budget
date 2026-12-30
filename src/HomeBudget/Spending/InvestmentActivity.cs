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

    /// <summary>Less than a week, so weekly paydays stay apart.</summary>
    private const int DaysInAPayday = 5;

    /// <summary>How far apart the same thing can be here and at the bank.</summary>
    private const int DaysLate = 10;
    private const int DaysToCorrect = 30;

    /// <summary>The smallest part of a withdrawal that arrives after fees and taxes. Often 20% is held back, and sometimes a penalty or state tax too.</summary>
    private const decimal LeastArrives = 0.65m;

    private static bool Arrives(decimal arrived, decimal left) => arrived < left && arrived >= left * LeastArrives;

    /// <summary>The newest first. What went in on one day is one move, even if it was split across funds.</summary>
    public IReadOnlyList<InvestmentMove> Moves { get; }

    /// <summary>About what went in each month lately, yours and the employer's together. Zero if the bank doesn't say.</summary>
    public decimal PutInLately { get; }

    /// <summary>Null until there is a week of balances.</summary>
    public InvestmentResult? Result { get; }

    public InvestmentActivity(SpendingData data, Account account, DateOnly today)
    {
        var isHsa = account.Type == AccountType.HealthSavings;
        var bank = data.Bank.Where(b => b.BankAccount.AccountId == account.Id && b is { IsPending: false } && b.Amount != 0).OrderBy(b => b.Date).ThenBy(b => b.Id).ToList();
        var fromBank = Upright(bank.Select(b => new InvestmentMove(b.Date, b.Description, b.Amount, KindOf($"{b.Description} {b.Payee}", isHsa && b.Amount < 0))).ToList(), isHsa);
        var recorded = Recorded(data, account, fromBank);
        var all = fromBank.Concat(recorded).Concat(Borrowed(account, fromBank, recorded)).Where(move => move.Date <= today).ToList();
        static bool IsSplit(InvestmentMoveKind kind) => kind is InvestmentMoveKind.PutIn or InvestmentMoveKind.LoanPaidBack;
        Moves = [.. all.Where(move => IsSplit(move.Kind)).GroupBy(move => (move.Date, move.Kind))
                .Select(day => new InvestmentMove(day.Key.Date, day.Key.Kind == InvestmentMoveKind.PutIn ? "Contribution" : "Loan repayment", day.Sum(move => move.Amount), day.Key.Kind)).Where(move => move.Amount != 0)
            .Concat(all.Where(move => !IsSplit(move.Kind)))
            .OrderByDescending(move => move.Date).ThenBy(move => move.Kind).ThenBy(move => move.Name)];

        PutInLately = Lately(today);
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

    /// <summary>From one payday to the next. Your part and your employer's can arrive a few days apart, so those are one payday.</summary>
    private decimal Lately(DateOnly today)
    {
        var paydays = new List<(DateOnly Day, decimal Amount)>();
        foreach (var move in Moves.Where(move => move.Kind == InvestmentMoveKind.PutIn).OrderBy(move => move.Date))
        {
            if (paydays.Count > 0 && move.Date <= paydays[^1].Day.AddDays(DaysInAPayday)) paydays[^1] = (paydays[^1].Day, paydays[^1].Amount + move.Amount);
            else paydays.Add((move.Date, move.Amount));
        }
        // The rest of a payday that only just started may still be on its way.
        var recent = paydays.Where(payday => payday.Day > today.AddDays(-DaysToLookAt) && payday.Day.AddDays(DaysInAPayday) <= today).ToList();
        // A few days say nothing about a month.
        if (recent.Count < 2 || recent[^1].Day.DayNumber - recent[0].Day.DayNumber is not (>= 28 and var days)) return 0;
        // From the first to the last covers one gap less than there are paydays.
        return decimal.Round(recent.Skip(1).Sum(payday => payday.Amount) / days * 365 / 12, 2);
    }

    /// <summary>Turns amounts so that the usual direction is above zero, and a correction the other way is below it.</summary>
    /// <param name="moves">What the bank sent, the oldest first.</param>
    private static List<InvestmentMove> Upright(List<InvestmentMove> moves, bool isHsa)
    {
        static IEnumerable<InvestmentMove> Turned(IEnumerable<InvestmentMove> some)
        {
            var group = some.ToList();
            // The usual direction moves the most money, because a correction only takes some of it back.
            var usual = group.Count == 0 ? 1 : Math.Sign(group.Sum(move => move.Amount)) is not 0 and var most ? most : Math.Sign(group[0].Amount);
            return group.Select(move => move with { Amount = move.Amount * usual });
        }

        if (isHsa)
        {
            // A refund only names the store, like the purchase did.
            var stores = new HashSet<string>();
            for (var i = 0; i < moves.Count; i++)
            {
                if (Store(moves[i].Name) is not { Length: > 0 } store) continue;
                if (moves[i] is { Kind: InvestmentMoveKind.TakenOut, Amount: < 0 }) stores.Add(store);
                else if (moves[i] is { Kind: InvestmentMoveKind.Unknown, Amount: > 0 } && stores.Contains(store)) moves[i] = moves[i] with { Kind = InvestmentMoveKind.TakenOut };
            }
        }
        var kinds = moves.ToLookup(move => move.Kind);
        var upright = kinds[InvestmentMoveKind.Inside].Concat(kinds[InvestmentMoveKind.Unknown])
            .Concat(Turned(kinds[InvestmentMoveKind.PutIn])).Concat(Turned(kinds[InvestmentMoveKind.LoanPaidBack]));
        if (isHsa) return [.. upright, .. Turned(kinds[InvestmentMoveKind.TakenOut])];

        // Different kinds of withdrawal can be sent with different signs, so only the same words are compared, or the exact opposite amount soon after.
        var (alone, corrected) = (new List<InvestmentMove>(), new List<InvestmentMove>());
        foreach (var move in kinds[InvestmentMoveKind.TakenOut])
        {
            if (alone.FindIndex(one => one.Amount == -move.Amount && SpendingData.Apart(one.Date, move.Date) <= DaysToCorrect) is >= 0 and var found)
            {
                corrected.AddRange([alone[found] with { Amount = Math.Abs(move.Amount) }, move with { Amount = -Math.Abs(move.Amount) }]);
                alone.RemoveAt(found);
            }
            else alone.Add(move);
        }
        return [.. upright, .. corrected, .. alone.GroupBy(move => move.Name, StringComparer.OrdinalIgnoreCase).SelectMany(Turned)];
    }

    /// <summary>The name without the number of the store and words about a refund.</summary>
    private static string Store(string text) => string.Join(' ', NotTheStore().Replace(text, " ").Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    /// <summary>What people recorded and the bank didn't send. The bank can be some days later or earlier.</summary>
    private static List<InvestmentMove> Recorded(SpendingData data, Account account, List<InvestmentMove> sent)
    {
        static bool IsIn(InvestmentMove move) => move.Kind is InvestmentMoveKind.PutIn or InvestmentMoveKind.LoanPaidBack;
        // What went in on one day can be split across funds.
        var unused = sent.Where(IsIn).GroupBy(move => (move.Date, move.Kind)).Select(day => day.First() with { Amount = day.Sum(move => move.Amount) })
            .Concat(sent.Where(move => move.Kind == InvestmentMoveKind.TakenOut)).ToList();
        // Contributions keep coming, so once the bank sends them it sends all of them, often as one amount with the employer's.
        var takenOver = sent.Where(move => move.Kind == InvestmentMoveKind.PutIn).Select(move => move.Date).DefaultIfEmpty(DateOnly.MaxValue).Min();
        var recorded = data.Transactions.Where(t => t.EffectOn(account.Id) != 0 && t.InBank(account.Id) is null).OrderBy(t => t.Date).ToList();
        bool IsSent(Transaction t, Func<InvestmentMove, bool> fits) => unused.Where(move => IsIn(move) == t.EffectOn(account.Id) > 0 && SpendingData.Apart(move.Date, t.Date) <= DaysLate && fits(move))
            .MinBy(move => (Math.Abs(move.Amount - t.Amount), SpendingData.Apart(move.Date, t.Date))) is { } same && unused.Remove(same);

        // The same amount first. Then a withdrawal that arrived smaller, which an HSA doesn't have.
        recorded.RemoveAll(t => IsSent(t, move => move.Amount == t.Amount));
        if (account.Type != AccountType.HealthSavings) recorded.RemoveAll(t => t.EffectOn(account.Id) < 0 && IsSent(t, move => Arrives(t.Amount, move.Amount)));
        return [.. recorded.Select(t => (Row: t, IsIn: t.EffectOn(account.Id) > 0)).Where(one => !one.IsIn || one.Row.Date < takenOver)
            .Select(one => new InvestmentMove(one.Row.Date, one.Row.IsTransfer ? (one.IsIn ? $"From {one.Row.FromAccount?.Name}" : $"To {one.Row.ToAccount?.Name}") : one.Row.Payee?.Name ?? "No payee",
                one.Row.Amount, one.IsIn ? InvestmentMoveKind.PutIn : InvestmentMoveKind.TakenOut))];
    }

    /// <summary>Loans someone typed in that didn't arrive another way. The money left the account the day it was borrowed.</summary>
    private static IEnumerable<InvestmentMove> Borrowed(Account account, List<InvestmentMove> sent, List<InvestmentMove> recorded)
    {
        var unused = sent.Concat(recorded).Where(move => move is { Kind: InvestmentMoveKind.TakenOut, Amount: > 0 }).ToList();
        var loans = (account.Investment?.Loans ?? []).Where(loan => loan is { Borrowed: not null, BorrowedOn: not null }).ToList();
        bool IsKnown(InvestmentLoan loan, Func<InvestmentMove, bool> fits)
        {
            var same = unused.Where(move => SpendingData.Apart(move.Date, loan.BorrowedOn!.Value) <= DaysLate && fits(move))
                .MinBy(move => (Math.Abs(move.Amount - loan.Borrowed!.Value), SpendingData.Apart(move.Date, loan.BorrowedOn!.Value)));
            return same is not null && unused.Remove(same);
        }

        // The same amount first, whatever it's called. Then one that says it's a loan, or one recorded with what arrived, because a fee can make the amount differ.
        loans.RemoveAll(loan => IsKnown(loan, move => move.Amount == loan.Borrowed));
        loans.RemoveAll(loan => IsKnown(loan, move => Loan().IsMatch(move.Name)));
        loans.RemoveAll(loan => IsKnown(loan, move => Arrives(move.Amount, loan.Borrowed!.Value) && recorded.Contains(move)));
        return loans.Select(loan => new InvestmentMove(loan.BorrowedOn!.Value, $"Borrowed, {loan.Name}", loan.Borrowed!.Value, InvestmentMoveKind.TakenOut));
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
    /// It also runs words together, such as "Loanrepayment", or shortens them to "contr", so most of these match inside a longer word.
    /// </summary>
    /// <param name="isSpending">Money leaving an HSA, where a purchase only has the name of the store.</param>
    private static InvestmentMoveKind KindOf(string text, bool isSpending)
    {
        // First, because a fee names what it's for, such as "Withdrawal fee".
        if (Fee().IsMatch(text)) return InvestmentMoveKind.Inside;
        if (Loan().IsMatch(text))
            return Repaid().IsMatch(text) ? InvestmentMoveKind.LoanPaidBack
                : NewLoan().IsMatch(text) ? InvestmentMoveKind.TakenOut : InvestmentMoveKind.Unknown;
        if (Contribution().IsMatch(text) && Returned().IsMatch(text)) return InvestmentMoveKind.TakenOut;
        return Payout().IsMatch(text) ? InvestmentMoveKind.Inside
            : Contribution().IsMatch(text) ? InvestmentMoveKind.PutIn
            : Withdrawal().IsMatch(text) ? InvestmentMoveKind.TakenOut
            : Trade().IsMatch(text) ? InvestmentMoveKind.Inside
            : isSpending ? InvestmentMoveKind.TakenOut : InvestmentMoveKind.Unknown;
    }

    private const RegexOptions AnyCase = RegexOptions.IgnoreCase;

    [GeneratedRegex(@"\bloan", AnyCase)]
    private static partial Regex Loan();

    [GeneratedRegex(@"repay|payment|payoff|paid", AnyCase)]
    private static partial Regex Repaid();

    [GeneratedRegex(@"\bnew loan|issue|withdraw|distribution|disburse|proceeds", AnyCase)]
    private static partial Regex NewLoan();

    [GeneratedRegex(@"contrib|\bcontr\b|\bmatch|deferral|payroll|profit sharing|safe harbor", AnyCase)]
    private static partial Regex Contribution();

    [GeneratedRegex(@"withdraw|return|excess|refund|remov", AnyCase)]
    private static partial Regex Returned();

    [GeneratedRegex(@"withdraw|distribution|debit card|bill payment", AnyCase)]
    private static partial Regex Withdrawal();

    /// <summary>Funds pay these out into the account itself.</summary>
    [GeneratedRegex(@"dividend|(\b|realized)gains?(\b|loss)|reinvest|\binterest\b|market value", AnyCase)]
    private static partial Regex Payout();

    [GeneratedRegex(@"\b(you bought|bought|you sold|sold|exchanges?|purchase into|redemption from|core account|fund transfer|rebalanc\w*)\b", AnyCase)]
    private static partial Regex Trade();

    [GeneratedRegex(@"\bfees?\b", AnyCase)]
    private static partial Regex Fee();

    [GeneratedRegex(@"[^\p{L}\s]*\d\S*|[^\p{L}\s]|\b(refund\w*|return\w*|revers\w*|credit|purchase)\b", AnyCase)]
    private static partial Regex NotTheStore();
}
