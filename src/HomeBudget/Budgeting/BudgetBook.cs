using HomeBudget.Data;

namespace HomeBudget.Budgeting;

/// <summary>Something planned in a budget, and what came of it.</summary>
/// <param name="Date">When it's expected. For a spending limit, the first day it applies.</param>
/// <param name="Actual">What was paid, received or spent so far. Null for a bill, income or transfer that hasn't happened.</param>
/// <param name="Remaining">What is still expected to move.</param>
public record BudgetLine(RecurringItem Item, DateOnly Scheduled, DateOnly Date, decimal Planned, decimal? Actual, decimal Remaining, string? Note);

/// <param name="StartingBalance">The account's balance as the budget begins. Money owed is negative.</param>
/// <param name="MoneyIn">Everything that came in, plus what is still expected to.</param>
/// <param name="MoneyOut">Everything that went out, plus what is still expected to.</param>
public record Budget(BudgetPeriod Period, decimal StartingBalance, decimal MoneyIn, decimal MoneyOut, IReadOnlyList<BudgetLine> Lines)
{
    /// <summary>What should be in the account when the budget ends.</summary>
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
        var moved = transactions.Where(t => period.Contains(t.Date) && t.EffectOn(account.Id) != 0).ToList();
        var lines = items
            .Where(item => item.FromAccountId == account.Id || item.ToAccountId == account.Id)
            .SelectMany(item => LinesFor(item, account.Id, period, moved))
            .OrderBy(line => line.Date).ThenBy(line => line.Item.Name)
            .ToList();

        var moneyIn = moved.Sum(t => Math.Max(0, t.EffectOn(account.Id)))
            + lines.Where(line => line.Item.ToAccountId == account.Id).Sum(line => line.Remaining);
        var moneyOut = moved.Sum(t => Math.Max(0, -t.EffectOn(account.Id)))
            + lines.Where(line => line.Item.FromAccountId == account.Id).Sum(line => line.Remaining);
        return new Budget(period, StartingBalance(account, calendar, period), moneyIn, moneyOut, lines);
    }

    private IEnumerable<BudgetLine> LinesFor(RecurringItem item, int accountId, BudgetPeriod period, List<Transaction> moved)
    {
        var expected = Occurrences.Of(item, CalendarFor(item), period.Start, period.End).ToList();
        if (expected.Count == 0) return [];

        if (item.Kind == ItemKind.SpendingLimit)
        {
            // A weekly limit in a two-week budget is one limit of twice the size.
            var limit = expected.Sum(occurrence => occurrence.Amount);
            // Money coming back, such as a refund, frees up the limit again.
            var spent = moved.Sum(t => -Math.Sign(t.EffectOn(accountId))
                * t.Lines.Where(line => line.SpendingLimitId == item.Id).Sum(line => line.Amount));
            var note = string.Join(" ", expected.Select(occurrence => occurrence.Note).OfType<string>());
            return [new(item, expected[0].Scheduled, expected[0].Date, limit, spent, Math.Max(0, limit - spent), note == "" ? null : note)];
        }

        return expected.Select(occurrence =>
        {
            // Paid is paid, even if the money moved in the budget before or after this one.
            var paid = transactions.Where(t => t.RecurringItemId == item.Id && t.Scheduled == occurrence.Scheduled).ToList();
            return new BudgetLine(item, occurrence.Scheduled, occurrence.Date, occurrence.Amount,
                paid.Count > 0 ? paid.Sum(t => t.Amount) : null,
                paid.Count > 0 ? 0 : occurrence.Amount,
                occurrence.Note);
        });
    }

    /// <summary>
    /// A budget that has begun counts back from the known balance. A later one carries on from what the
    /// budget before it should leave.
    /// </summary>
    private decimal StartingBalance(Account account, BudgetCalendar calendar, BudgetPeriod period)
    {
        if (period.Start <= account.BalanceDate)
            return account.Balance - Moved(account.Id, period.Start, account.BalanceDate);
        if (calendar.Before(period) is { } before)
            return worked[(account.Id, before)].ExpectedLeft;
        return account.Balance + Moved(account.Id, account.BalanceDate.AddDays(1), period.Start.AddDays(-1));
    }

    private decimal Moved(int accountId, DateOnly start, DateOnly end) =>
        transactions.Where(t => t.Date >= start && t.Date <= end).Sum(t => t.EffectOn(accountId));
}
