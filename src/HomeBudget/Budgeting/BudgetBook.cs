using HomeBudget.Data;

namespace HomeBudget.Budgeting;

/// <summary>Something planned in a budget, and what came of it.</summary>
/// <param name="Date">When it's expected. For a spending fund, the first day it applies.</param>
/// <param name="Actual">What was paid, received or spent so far. Null for a bill, income or transfer that hasn't happened.</param>
/// <param name="Remaining">What is still expected to move.</param>
public record BudgetLine(RecurringItem Item, DateOnly Scheduled, DateOnly Date, decimal Planned, decimal? Actual, decimal Remaining, string? Note)
{
    /// <summary>For a spending fund, income and money from other accounts that was put into it. It's part of <see cref="Planned"/>.</summary>
    public decimal Added { get; init; }

    /// <summary>For a service, which visit it is. Its date is an estimate then, until it's charged.</summary>
    public string? Visit { get; init; }
}

/// <summary>Money that came in to be spent on a category that has no fund. It only lasts for one budget.</summary>
/// <param name="Spent">What went to the category, apart from recurring items, which have their own plan.</param>
public record SetAside(Category Category, decimal Added, decimal Spent)
{
    /// <summary>What is still expected to go out for it.</summary>
    public decimal Remaining => Math.Max(0, Added - Math.Max(0, Spent));
}

/// <param name="StartingBalance">The account's balance as the budget begins. Money owed is negative.</param>
/// <param name="MoneyIn">Everything that came in, plus what is still expected to.</param>
/// <param name="MoneyOut">Everything that went out, plus what is still expected to.</param>
/// <param name="Late">From the budget before: due by its last day, and still not paid or received.</param>
/// <param name="IsOver">The balance is known past the last day, so nothing more is expected.</param>
public record Budget(
    BudgetPeriod Period, decimal StartingBalance, decimal MoneyIn, decimal MoneyOut,
    IReadOnlyList<BudgetLine> Lines, IReadOnlyList<BudgetLine> Late, bool IsOver)
{
    public IReadOnlyList<SetAside> SetAside { get; init; } = [];

    /// <summary>What should be in the account when the budget ends, or what was in it.</summary>
    public decimal ExpectedLeft => StartingBalance + MoneyIn - MoneyOut;
}

/// <summary>
/// All the money math. Works out any budget from the accounts, recurring items and transactions it is given,
/// without touching the database. Accounts never mix: something on one account can't change another's budget
/// unless money moves between them.
/// </summary>
public class BudgetBook(
    IEnumerable<Account> accounts, IReadOnlyCollection<RecurringItem> items, IReadOnlyCollection<Transaction> transactions)
{
    private readonly Dictionary<int, Account> accounts = accounts.ToDictionary(account => account.Id);
    private readonly Dictionary<(int Account, BudgetPeriod Period), Budget> worked = [];

    public BudgetCalendar? CalendarOf(int? accountId) =>
        accountId is { } id && accounts.TryGetValue(id, out var account) && account.Use == AccountUse.Budgeted && account.BudgetDates.Count > 0
            ? new BudgetCalendar(account.BudgetDates)
            : null;

    /// <summary>The budgets an item follows: those of the account it leaves, or else of the one it reaches.</summary>
    public BudgetCalendar? CalendarFor(RecurringItem item) => CalendarOf(item.FromAccountId) ?? CalendarOf(item.ToAccountId);

    /// <summary>The budget a day falls in. Null if the account isn't budgeted or its budgets start later.</summary>
    public Budget? On(int accountId, DateOnly day) =>
        CalendarOf(accountId) is { } calendar && calendar.Containing(day) is { } period ? Work(accounts[accountId], calendar, period) : null;

    private Budget Work(Account account, BudgetCalendar calendar, BudgetPeriod period)
    {
        // Oldest first, so looking years ahead doesn't nest a call for every budget on the way.
        var pending = new Stack<BudgetPeriod>();
        for (BudgetPeriod? next = period; next is { } p && !worked.ContainsKey((account.Id, p)); next = calendar.Before(p))
        {
            pending.Push(p);
            if (p.Start <= account.BalanceDate) break;
        }

        while (pending.TryPop(out var next)) worked[(account.Id, next)] = WorkOne(account, calendar, next);
        return worked[(account.Id, period)];
    }

    private Budget WorkOne(Account account, BudgetCalendar calendar, BudgetPeriod period)
    {
        var moved = transactions.Where(t => period.Contains(t.BudgetDay) && t.EffectOn(account.Id) != 0).ToList();
        var lines = AllLines(account.Id, period, moved);
        var isOver = period.End < account.BalanceDate;

        // Later budgets already carry on from one that counts everything as paid. The one the balance is in doesn't.
        List<BudgetLine> late = !isOver && period.Start <= account.BalanceDate && calendar.Before(period) is { } before
            ? [.. AllLines(account.Id, before, []).Where(line => line.Item.Kind != ItemKind.SpendingFund && line.Remaining > 0)]
            : [];

        List<BudgetLine> expected = isOver ? [] : [.. lines, .. late];
        var moneyIn = moved.Sum(t => Math.Max(0, Cash(t, account)))
            + expected.Where(line => line.Item.ToAccountId == account.Id).Sum(line => line.Remaining);
        var moneyOut = moved.Sum(t => Math.Max(0, -Cash(t, account)))
            + expected.Where(line => line.Item.FromAccountId == account.Id).Sum(line => line.Remaining);
        var setAside = ForCategories(account.Id, period, moved);
        if (!isOver) moneyOut += setAside.Sum(aside => aside.Remaining);
        return new Budget(period, StartingBalance(account, calendar, period), moneyIn, moneyOut, lines, late, isOver) { SetAside = setAside };
    }

    /// <summary>The fund on an account that covers a category in a budget, which takes whatever is set aside for the category.</summary>
    public RecurringItem? FundFor(int accountId, BudgetPeriod period, int categoryId) => items.FirstOrDefault(item => item.Kind == ItemKind.SpendingFund
        && item.FromAccountId == accountId && item.Covers(categoryId) && Occurrences.Of(item, CalendarFor(item), period.Start, period.End).Any());

    private List<SetAside> ForCategories(int accountId, BudgetPeriod period, List<Transaction> moved) =>
        [.. moved.Where(t => t.ToAccountId == accountId).SelectMany(t => t.Lines).Where(line => line.TowardCategory is not null)
            .GroupBy(line => line.TowardCategory!).Where(group => FundFor(accountId, period, group.Key.Id) is null)
            .Select(group => new SetAside(group.Key, group.Sum(line => line.Amount), moved.Where(t => t.RecurringItemId is null)
                .Sum(t => -Math.Sign(t.EffectOn(accountId)) * t.Lines.Where(line => line.CategoryId == group.Key.Id && line.SpendingFundId is null).Sum(line => line.Amount))))
            .OrderBy(aside => aside.Category.Name)];

    private List<BudgetLine> AllLines(int accountId, BudgetPeriod period, List<Transaction> moved) =>
        [.. items
            .Where(item => item.FromAccountId == accountId || item.ToAccountId == accountId)
            .SelectMany(item => LinesFor(item, accountId, period, moved))
            .OrderBy(line => line.Date).ThenBy(line => line.Item.Name)];

    /// <summary>What a transaction does to an account's real balance, now or once the bank has it.</summary>
    public static decimal Cash(Transaction transaction, Account account) =>
        account.IsConnected && transaction.IsKeptWithoutBank && transaction.InBank(account.Id) is null ? 0 : transaction.EffectOn(account.Id);

    /// <summary>
    /// Whether the known balance already includes a transaction. A connected account's balance has only what the
    /// bank finished, so something recorded ahead of the bank still has to come off it.
    /// </summary>
    private static bool IsInBalance(Transaction transaction, Account account) =>
        account.IsConnected ? transaction.InBank(account.Id) is { IsPending: false } : transaction.Date <= account.BalanceDate;

    private IEnumerable<BudgetLine> LinesFor(RecurringItem item, int accountId, BudgetPeriod period, List<Transaction> moved)
    {
        var expected = Occurrences.Of(item, CalendarFor(item), period.Start, period.End).ToList();
        if (expected.Count == 0) return [];

        if (item.Kind == ItemKind.SpendingFund)
        {
            // A weekly fund in a two-week budget is one fund of twice the size.
            var setAside = expected.Sum(occurrence => occurrence.Amount);
            // Money coming back, such as a refund, frees up the fund again.
            bool IsFor(SplitLine line) => line.SpendingFundId == item.Id
                || line.TowardCategoryId is { } category && item.Covers(category) && FundFor(accountId, period, category) == item;
            var toward = moved.SelectMany(t => t.Lines.Where(line => IsFor(line) && (line.TowardCategoryId is null || t.ToAccountId == accountId)).Select(line => (Transaction: t, Line: line))).ToLookup(one => one.Transaction.SetsAside(one.Line, accountId));
            var spent = toward[false].Sum(one => -Math.Sign(one.Transaction.EffectOn(accountId)) * one.Line.Amount);
            var added = toward[true].Sum(one => one.Line.Amount);
            setAside += added;
            var note = string.Join(" ", expected.Select(occurrence => occurrence.Note).OfType<string>());
            return [new(item, expected[0].Scheduled, expected[0].Date, setAside, spent, Math.Max(0, setAside - spent), note == "" ? null : note) { Added = added }];
        }

        return expected.Select(occurrence =>
        {
            // Paid is paid, even if the money moved in the budget before or after this one.
            var paid = transactions.Where(t => t.RecurringItemId == item.Id && t.Scheduled == occurrence.Scheduled).ToList();
            return new BudgetLine(item, occurrence.Scheduled, occurrence.Date, occurrence.Amount,
                paid.Count > 0 ? paid.Sum(t => t.Amount) : null,
                paid.Count > 0 ? 0 : occurrence.Amount,
                occurrence.Note) { Visit = occurrence.Visit };
        });
    }

    /// <summary>
    /// A budget that has begun works back from the known balance. A later one carries on from what the
    /// budget before it should leave.
    /// </summary>
    private decimal StartingBalance(Account account, BudgetCalendar calendar, BudgetPeriod period)
    {
        if (period.Start > account.BalanceDate && calendar.Before(period) is { } before)
            return worked[(account.Id, before)].ExpectedLeft;

        return BalanceOn(account, period.Start.AddDays(-1), t => t.BudgetDay);
    }

    /// <summary>What an account had at the end of a day that isn't after today, working from its known balance.</summary>
    public decimal BalanceOn(Account account, DateOnly day) => BalanceOn(account, day, t => t.Date);

    /// <param name="when">Which day of a transaction to go by.</param>
    private decimal BalanceOn(Account account, DateOnly day, Func<Transaction, DateOnly> when) =>
        // Take off what the balance has from later days, and add what it doesn't have yet from earlier.
        account.Balance + transactions.Sum(t => (IsInBalance(t, account), when(t) <= day) switch
        {
            (true, false) => -Cash(t, account),
            (false, true) => Cash(t, account),
            _ => 0,
        });

    /// <summary>
    /// What an account really had at the end of a past day. Works back from the nearest balance that was kept, because
    /// interest and fees on a loan don't always show up as transactions.
    /// </summary>
    public decimal BalanceWas(Account account, DateOnly day)
    {
        // Someone who types in a balance now and then only knows it from that day on.
        if (!account.IsConnected && account.Balances.Where(known => known.Date <= day).MaxBy(known => known.Date) is { } typed)
            return typed.Balance + transactions.Where(t => t.Date > typed.Date && t.Date <= day).Sum(t => t.EffectOn(account.Id));
        if (account.Balances.Where(known => known.Date >= day && known.Date < account.BalanceDate).MinBy(known => known.Date) is not { } known)
            return BalanceOn(account, day);
        return known.Balance - transactions.Where(t => t.Date > day && t.Date <= known.Date && (!account.IsConnected || IsInBalance(t, account)))
            .Sum(t => t.EffectOn(account.Id));
    }
}
