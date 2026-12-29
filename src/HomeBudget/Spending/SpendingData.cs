using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Rules;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Spending;

/// <summary>Everything about the household's money, loaded together so that all of it refers to each other.</summary>
public class SpendingData
{
    /// <summary>After this many days, something the bank never sent needs a look.</summary>
    public const int DaysToWait = 10;

    public List<Account> Accounts { get; init; } = [];
    public List<RecurringItem> Items { get; init; } = [];
    public List<Transaction> Transactions { get; init; } = [];
    public List<BankTransaction> Bank { get; init; } = [];
    public List<Rule> Rules { get; init; } = [];
    public List<Category> Categories { get; init; } = [];
    public List<Payee> Payees { get; init; } = [];
    public List<Label> Labels { get; init; } = [];

    /// <summary>Without the photos and what was read from them.</summary>
    public List<Receipt> Receipts { get; init; } = [];

    /// <summary>What someone said about patterns in the history, by their key.</summary>
    public Dictionary<string, PatternKind> Answers { get; init; } = [];
    public List<BankConnection> Connections { get; init; } = [];

    /// <summary>What is wrong with any of the banks. Says which one if there are several.</summary>
    public string? BankProblem => Connections.Where(c => c.Problem is not null).Select(c => Connections.Count == 1 ? c.Problem : $"{c.Name}: {c.Problem}").ToList() is { Count: > 0 } all
        ? string.Join(" ", all) : null;

    /// <summary>When every bank had been checked. Null if one never was.</summary>
    public DateTimeOffset? BankChecked => Connections.Exists(c => c.LastChecked is null) ? null : Connections.Min(c => c.LastChecked);

    /// <summary>The accounts with a budget. Cash first, then debt.</summary>
    public List<Account> Budgeted => [.. Accounts.Where(a => a is { IsRetired: false, FirstBudgetStart: not null }).OrderBy(a => a.IsDebt).ThenBy(a => a.Type)];

    private BudgetBook? book;

    /// <summary>A bank transaction nobody has explained still counts, because the money moved.</summary>
    public BudgetBook Book => book ??= new BudgetBook(Accounts, Items,
        [.. Transactions, .. Bank.Where(b => b.TransactionId is null && b.Transaction is null && b.BankAccount.AccountId is not null && CountedAs(b) is null)
            .Select(b => b.AsTransaction())]);

    /// <summary>Loads through one context, which connects every row to the ones it points to.</summary>
    public static async Task<SpendingData> LoadAsync(BudgetDb db)
    {
        await db.Set<BudgetDates>().LoadAsync();
        await db.BankAccounts.LoadAsync();
        await db.Balances.LoadAsync();
        await db.InvestmentPlans.Include(plan => plan.Loans).LoadAsync();
        return new SpendingData
        {
            Accounts = await db.Accounts.OrderBy(a => a.Name).ToListAsync(),
            Payees = await db.Payees.OrderBy(p => p.Name).ToListAsync(),
            Categories = await db.Categories.OrderBy(c => c.Name).ToListAsync(),
            Items = await db.RecurringItems.Include(i => i.Terms).Include(i => i.Changes).Include(i => i.MoreCategories).AsSplitQuery().OrderBy(i => i.Name).ToListAsync(),
            Rules = await db.Rules.OrderBy(r => r.Priority).ThenBy(r => r.Id).ToListAsync(),
            Transactions = await db.Transactions.Include(t => t.Lines).AsSplitQuery().ToListAsync(),
            Bank = await db.BankTransactions.OrderBy(b => b.Date).ThenBy(b => b.Id).ToListAsync(),
            Labels = await db.Labels.ToListAsync(),
            Receipts = await db.Receipts.OrderBy(r => r.Id).ToListAsync(),
            Answers = await db.PatternAnswers.ToDictionaryAsync(answer => answer.Key, answer => answer.Kind),
            Connections = await db.BankConnections.OrderBy(c => c.Id).ToListAsync(),
        };
    }

    /// <summary>Whether someone has to say what a bank transaction was. History from before the first budget doesn't count.</summary>
    public static bool IsForReview(BankTransaction bank) =>
        bank is { IsPending: false, TransactionId: null, Transaction: null, BankAccount.Account: { IsRetired: false } account }
        && bank.Date >= account.FirstBudgetStart;

    /// <summary>Whether the bank should have sent something by now. Waits from the day it was recorded, if that was later.</summary>
    public static bool IsOverdue(Transaction transaction, Account account)
    {
        if (!account.IsConnected || transaction.IsKeptWithoutBank || transaction.InBank(account.Id) is not null) return false;
        var since = transaction.RecordedOn is { } day && day > transaction.Date ? day : transaction.Date;
        return since >= account.FirstBudgetStart && since.AddDays(DaysToWait) <= account.BalanceDate;
    }

    /// <summary>What an account has right now, with anything recorded that the bank hasn't sent. Money owed is negative.</summary>
    /// <remarks>An investment account is worth what the bank says. Its transactions are partly the account buying its own funds.</remarks>
    public decimal BalanceNow(Account account, DateOnly today) => account is { IsInvestment: true, IsConnected: true } ? account.Balance : Book.BalanceOn(account, today);

    /// <summary>The earliest day with something to review, which may be in a budget that's already over.</summary>
    public DateOnly? FirstToReview(Account account) => account.Use != AccountUse.Budgeted || account.IsRetired ? null
        : Bank.Where(b => b.BankAccount.AccountId == account.Id && IsForReview(b)).Select(b => (DateOnly?)b.Date)
            .Concat(Transactions.Where(t => t.EffectOn(account.Id) != 0 && IsOverdue(t, account)).Select(t => (DateOnly?)t.Date)).Min();

    public int ToReview(Account account) => account.Use != AccountUse.Budgeted || account.IsRetired ? 0
        : Bank.Count(b => b.BankAccount.AccountId == account.Id && IsForReview(b))
          + Transactions.Count(t => t.EffectOn(account.Id) != 0 && IsOverdue(t, account));

    /// <summary>A pending transaction that is almost certainly something already recorded, so it isn't counted twice.</summary>
    public Transaction? RecordedAs(BankTransaction pending) => !pending.IsPending ? null
        : Waiting(pending).FirstOrDefault(t => t.Amount == Math.Abs(pending.Amount));

    /// <summary>What already counts for it. That is also so after the bank corrected the amount, until someone says whether it's still the same one.</summary>
    public Transaction? CountedAs(BankTransaction bank) => RecordedAs(bank)
        ?? (bank is { IsPending: false, IsLeftToPeople: true } ? Waiting(bank).FirstOrDefault(t => t.RecordedAmount is not null && t.Amount == Math.Abs(bank.Amount)) : null);

    /// <summary>What was recorded on the same account and in the same direction, and is still waiting for the bank. Nearest day first.</summary>
    public IEnumerable<Transaction> Waiting(BankTransaction bank, int days = DaysToWait)
    {
        if (bank.BankAccount.AccountId is not { } account) return [];
        return Transactions
            .Where(t => Math.Sign(t.EffectOn(account)) == Math.Sign(bank.Amount) && t.InBank(account) is null && Apart(t.Date, bank.Date) <= days)
            .OrderBy(t => Apart(t.Date, bank.Date));
    }

    /// <summary>
    /// What someone may have recorded already: the same amount, or a name the bank's text also has.
    /// Only ever offered, never linked without a person.
    /// </summary>
    public Transaction? LooksLike(BankTransaction bank)
    {
        var text = RuleText.Clean(bank.Description + " " + bank.Payee);
        var waiting = Waiting(bank).ToList();
        return waiting.Find(t => t.Amount == Math.Abs(bank.Amount))
            ?? waiting.Find(t => new[] { t.Payee?.Name, t.RecurringItem?.Name }.OfType<string>()
                .Any(name => RuleText.Clean(name) is { Length: >= 4 } clean && text.Contains(clean)));
    }

    public static int Apart(DateOnly one, DateOnly other) => Math.Abs(one.DayNumber - other.DayNumber);

    public bool IsSettled(RecurringItem item, DateOnly scheduled) =>
        Transactions.Exists(t => t.RecurringItemId == item.Id && t.Scheduled == scheduled);

    /// <summary>The times an item is due around a day that nobody has recorded.</summary>
    public IEnumerable<Occurrence> Open(RecurringItem item, DateOnly around, int days) =>
        Occurrences.Of(item, Book.CalendarFor(item), around.AddDays(-days), around.AddDays(days))
            // Before the first budget nothing was recorded, so it isn't open. It's history.
            .Where(occurrence => occurrence.Amount > 0 && !(occurrence.Date < Accounts.Find(a => a.Id == (item.FromAccountId ?? item.ToAccountId))?.FirstBudgetStart) && !IsSettled(item, occurrence.Scheduled));

    /// <summary>The next day an item is due, today included. Null if it has no schedule of its own, or has ended.</summary>
    public DateOnly? NextDue(RecurringItem item, DateOnly today) =>
        Occurrences.Of(item, Book.CalendarFor(item), today, today.AddMonths(13)).Where(due => due.Amount > 0 && !IsSettled(item, due.Scheduled)).Select(due => (DateOnly?)due.Date).FirstOrDefault();

    /// <summary>The time a payment on a day was for: the nearest one still open, close enough that it can't be another one.</summary>
    /// <param name="except">A time that is about to be recorded.</param>
    public Occurrence? OpenNear(RecurringItem item, DateOnly day, DateOnly? except = null)
    {
        var repeats = item.TermsOn(day).Schedule.Repeats;
        if (repeats == Repeats.EveryBudget)
        {
            // Any day of the budget is as good as another, so the nearest date says nothing.
            if (Book.CalendarFor(item)?.Containing(day) is not { } budget) return null;
            return Occurrences.Of(item, Book.CalendarFor(item), budget.Start, budget.End)
                .FirstOrDefault(occurrence => occurrence.Amount > 0 && occurrence.Scheduled != except && !IsSettled(item, occurrence.Scheduled));
        }

        var days = repeats switch
        {
            Repeats.Weekly => 3,
            Repeats.EveryTwoWeeks => 6,
            Repeats.EveryFourWeeks => 13,
            Repeats.TwiceAMonth => 7,
            Repeats.Monthly => 14,
            _ => 31,
        };
        return Open(item, day, days).Where(occurrence => occurrence.Scheduled != except).MinBy(occurrence => Apart(occurrence.Date, day));
    }
}
