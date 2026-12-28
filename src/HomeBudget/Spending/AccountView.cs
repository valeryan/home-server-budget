using HomeBudget.Budgeting;
using HomeBudget.Data;

namespace HomeBudget.Spending;

public enum LineState
{
    /// <summary>Due, and nobody has recorded it.</summary>
    ToRecord,

    /// <summary>The bank sent it and nothing explains it, or it was recorded and the bank never sent it.</summary>
    NeedsReview,

    /// <summary>Someone entered it, and the bank hasn't sent it yet.</summary>
    Recorded,

    /// <summary>The bank is still working on it.</summary>
    Pending,

    Matched,
}

/// <summary>One line of the Spending page.</summary>
/// <param name="Date">The day it's listed under. Something past due is listed today.</param>
/// <param name="Effect">What it did to the account. Null if it hasn't happened.</param>
/// <param name="Line">The recurring item it's for.</param>
public record LedgerLine(
    DateOnly Date, LineState State, string Name, string Detail, string? Category, string? Note, decimal? Effect,
    Occurrence? Due = null, BudgetLine? Line = null, Transaction? Transaction = null, BankTransaction? Bank = null)
{
    public bool Has(string text) => new[] { Name, Detail, Category, Note, Bank?.Description, Bank?.Payee, Transaction?.Payee?.Name }
        .Concat(Transaction?.BankTransactions.Select(bank => bank.Description) ?? [])
        .Concat(Transaction?.Lines.SelectMany(line => new[] { line.Name, line.Category?.Name, line.SpendingLimit?.Name }) ?? [])
        .Any(part => part?.Contains(text, StringComparison.CurrentCultureIgnoreCase) == true);
}

public record CategoryTotal(string Name, decimal Planned, decimal Spent);

/// <summary>One account's budget as the Spending page shows it, worked out from the same math as everything else.</summary>
public class AccountView
{
    private readonly SpendingData data;
    private readonly List<Transaction> moved;
    private readonly List<BankTransaction> unsorted;

    public Account Account { get; }
    public DateOnly Today { get; }
    public Budget Budget { get; }
    public BudgetPeriod Period => Budget.Period;

    /// <summary>Oldest first.</summary>
    public IReadOnlyList<LedgerLine> Lines { get; }

    public bool IsNow => Period.Contains(Today);
    public bool IsPast => Period.End < Today;

    private AccountView(SpendingData data, Account account, Budget budget, DateOnly today)
    {
        (this.data, Account, Budget, Today) = (data, account, budget, today);
        moved = [.. data.Transactions.Where(t => Period.Contains(t.Date) && t.EffectOn(account.Id) != 0)];
        unsorted = [.. data.Bank.Where(b => b.BankAccount.AccountId == account.Id && b.TransactionId is null && b.Amount != 0
            && Period.Contains(b.Date) && data.RecordedAs(b) is null)];
        Lines = [.. moved.Select(ForTransaction).Concat(unsorted.Select(ForBank)).Concat(ToRecord().Select(ForDue))
            .OrderBy(line => line.Date).ThenBy(line => line.State == LineState.ToRecord).ThenBy(line => line.State == LineState.ToRecord ? line.Due!.Date : line.Date).ThenBy(line => line.Transaction?.Id).ThenBy(line => line.Name)];
    }

    /// <summary>The budget a day falls in, or the first one. Null if the account has no budgets.</summary>
    public static AccountView? On(SpendingData data, Account account, DateOnly day, DateOnly today)
    {
        if (account.FirstBudgetStart is not { } first) return null;
        return data.Book.On(account.Id, day < first ? first : day) is { } budget ? new AccountView(data, account, budget, today) : null;
    }

    public BudgetPeriod? Before => data.Book.CalendarOf(Account.Id)!.Before(Period);
    public BudgetPeriod After => data.Book.CalendarOf(Account.Id)!.After(Period);

    // The ledger

    private LedgerLine ForTransaction(Transaction t)
    {
        var occurrence = t is { RecurringItem: { } settled, Scheduled: { } scheduled }
            ? Occurrences.At(settled, data.Book.CalendarFor(settled), scheduled) : null;
        var line = t.RecurringItemId is null ? null : LineFor(t.RecurringItemId.Value, t.Scheduled);
        var limits = t.Lines.Select(l => l.SpendingLimit?.Name).OfType<string>().Distinct().ToList();
        var other = Account.Id == t.FromAccountId ? t.ToAccount : t.FromAccount;
        var isOverdue = SpendingData.IsOverdue(t, Account);

        var detail = isOverdue ? "The bank hasn't sent this"
            : t.RecurringItem is { } item ? t.IsTransfer ? Direction(t.FromAccountId, other) : t.Payee?.Name ?? Show.Schedule(item.TermsOn(t.Scheduled ?? t.Date).Schedule)
            : t.Lines.Count > 1 ? $"Split: {string.Join(", ", t.Lines.Select(l => l.SpendingLimit?.Name ?? l.Category?.Name).OfType<string>().Distinct())}"
            : limits.Count > 0 ? $"Counts toward {limits[0]}"
            : t.IsTransfer ? "Between your accounts"
            : t.FromAccountId is null ? "" : "Not in the budget";
        var name = t.RecurringItem?.Name
            ?? (t.IsTransfer ? $"Transfer {char.ToLower(Direction(t.FromAccountId, other)[0])}{Direction(t.FromAccountId, other)[1..]}" : t.Payee?.Name)
            ?? t.BankTransactions.FirstOrDefault()?.Description ?? t.Lines.FirstOrDefault()?.Category?.Name ?? "No payee";
        var category = t.Lines.Count > 1 ? "Split" : t.Lines.FirstOrDefault()?.Category?.Name ?? (t.IsTransfer ? "Transfer" : null);

        return new LedgerLine(t.Date, isOverdue ? LineState.NeedsReview : t.InBank(Account.Id) is not null ? LineState.Matched : LineState.Recorded,
            name, detail, category, t.Notes ?? occurrence?.Note, t.EffectOn(Account.Id), occurrence, line, t);
    }

    private static LedgerLine ForBank(BankTransaction bank) => new(
        bank.Date, bank.IsPending ? LineState.Pending : LineState.NeedsReview, bank.IsPending ? bank.Payee ?? bank.Description : bank.Description,
        bank.IsPending ? "The bank hasn't finished this one" : "New from the bank", null, null, bank.Amount, Bank: bank);

    private IEnumerable<BudgetLine> ToRecord() =>
        Budget.Lines.Concat(Budget.Late).Where(line => line.Item.Kind != ItemKind.SpendingLimit && line.Actual is null && line.Planned > 0);

    private LedgerLine ForDue(BudgetLine line)
    {
        var item = line.Item;
        var date = !IsNow || line.Date > Today ? line.Date : Today;
        if (date < Period.Start) date = Period.Start;
        var detail = item.Kind == ItemKind.Transfer
            ? Direction(item.FromAccountId, item.FromAccountId == Account.Id ? item.ToAccount : item.FromAccount)
            : item.Payee?.Name ?? Show.Schedule(item.TermsOn(line.Scheduled).Schedule);
        return new LedgerLine(date, LineState.ToRecord, item.Name, detail, item.Category?.Name ?? (item.Kind == ItemKind.Transfer ? "Transfer" : null),
            line.Note, null, new Occurrence(item, line.Scheduled, line.Date, line.Planned, line.Note), line);
    }

    private string Direction(int? from, Account? other) => from == Account.Id ? $"To {other?.Name}" : $"From {other?.Name}";

    public BudgetLine? LineFor(int itemId, DateOnly? scheduled) =>
        Budget.Lines.Concat(Budget.Late).FirstOrDefault(line => line.Item.Id == itemId && (scheduled is null || line.Scheduled == scheduled));

    /// <summary>What the account has at the end of a day. For a day still to come, what it should have if everything due happens.</summary>
    public decimal BalanceAfter(DateOnly day)
    {
        // Spending limits have no day of their own, so what is left of them comes off at the end.
        if (day >= Period.End) return Budget.ExpectedLeft;
        var balance = Budget.StartingBalance
            + moved.Where(t => t.Date <= day).Sum(t => BudgetBook.Cash(t, Account))
            + unsorted.Where(b => b.Date <= day).Sum(b => b.Amount);
        if (Budget.IsOver || day <= Today) return balance;
        return balance + Lines.Where(line => line.State == LineState.ToRecord && line.Date <= day)
            .Sum(line => line.Line!.Item.ToAccountId == Account.Id ? line.Line.Remaining : -line.Line.Remaining);
    }

    // Totals

    /// <summary>Money coming back for something that was bought, rather than money earned.</summary>
    private bool IsRefund(Transaction t) => t is { FromAccountId: null } && t.Lines.Exists(line => line.Category is { IsIncome: false });

    private decimal Effects(Func<Transaction, bool> which) => moved.Where(which).Sum(t => t.EffectOn(Account.Id));

    public decimal Income => Effects(t => t.EffectOn(Account.Id) > 0 && !IsRefund(t)) + unsorted.Where(b => b.IsMoneyIn).Sum(b => b.Amount);
    public decimal Expenses => -Effects(t => t.EffectOn(Account.Id) < 0 || IsRefund(t)) - unsorted.Where(b => !b.IsMoneyIn).Sum(b => b.Amount);
    public decimal PlannedIncome => Budget.Lines.Where(line => line.Item.ToAccountId == Account.Id).Sum(line => line.Planned);
    public decimal PlannedExpenses => Budget.Lines.Where(line => line.Item.FromAccountId == Account.Id).Sum(line => line.Planned);
    public int LeftToRecord => Lines.Count(line => line.State == LineState.ToRecord);

    public IEnumerable<BudgetLine> Limits => Budget.Lines.Where(line => line.Item.Kind == ItemKind.SpendingLimit);

    public IReadOnlyList<Transaction> CountedToward(int limitId) =>
        [.. moved.Where(t => t.Lines.Exists(line => line.SpendingLimitId == limitId)).OrderByDescending(t => t.Date)];

    /// <summary>Planned and spent for each category, biggest plan first.</summary>
    public IReadOnlyList<CategoryTotal> Categories
    {
        get
        {
            var planned = Budget.Lines.Where(line => line.Item is { Kind: ItemKind.Bill or ItemKind.SpendingLimit, Category: not null })
                .GroupBy(line => line.Item.Category!.Name).ToDictionary(group => group.Key, group => group.Sum(line => line.Planned));
            var spent = moved.SelectMany(t => t.Lines.Where(line => line.Category is { IsIncome: false })
                    .Select(line => (line.Category!.Name, Amount: -Math.Sign(t.EffectOn(Account.Id)) * line.Amount)))
                .GroupBy(line => line.Name).ToDictionary(group => group.Key, group => group.Sum(line => line.Amount));
            return [.. planned.Keys.Union(spent.Keys).Select(name => new CategoryTotal(name, planned.GetValueOrDefault(name), spent.GetValueOrDefault(name)))
                .OrderByDescending(total => total.Planned).ThenByDescending(total => total.Spent)];
        }
    }

    // Charts

    /// <summary>Spent and planned in total at the end of each day, starting from zero. Moving money between accounts isn't spending.</summary>
    public (IReadOnlyList<decimal> Spent, IReadOnlyList<decimal> Planned) Pace
    {
        get
        {
            var days = Period.End.DayNumber - Period.Start.DayNumber + 1;
            var spending = moved.Where(t => t.EffectOn(Account.Id) < 0 ? !t.IsTransfer || t.Lines.Count > 0 : IsRefund(t)).ToList();
            var bills = Budget.Lines.Where(line => line.Item.Kind == ItemKind.Bill).ToList();
            var limits = Limits.Sum(line => line.Planned);
            var spent = new List<decimal> { 0 };
            var planned = new List<decimal> { 0 };
            for (var i = 0; i < days; i++)
            {
                var day = Period.Start.AddDays(i);
                if (day <= Today)
                    spent.Add(-spending.Where(t => t.Date <= day).Sum(t => t.EffectOn(Account.Id)) - unsorted.Where(b => !b.IsMoneyIn && b.Date <= day).Sum(b => b.Amount));
                planned.Add(bills.Where(line => line.Date <= day).Sum(line => line.Planned) + limits * (i + 1) / days);
            }
            return (spent, planned);
        }
    }

    /// <summary>What was owed at the start of each of the last budgets and this one, then what will be at the end.</summary>
    public IReadOnlyList<(DateOnly Day, decimal Owed)> Owed(int budgets)
    {
        var points = new List<(DateOnly, decimal)> { (Period.End, -Budget.ExpectedLeft) };
        for (BudgetPeriod? period = Period; period is { } p && points.Count <= budgets + 1; period = data.Book.CalendarOf(Account.Id)!.Before(p))
            points.Add((p.Start.AddDays(-1), -data.Book.On(Account.Id, p.Start)!.StartingBalance));
        points.Reverse();
        return points;
    }
}
