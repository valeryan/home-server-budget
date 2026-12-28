using HomeBudget.Data;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Budgeting;

/// <summary>Reads and changes budgets, and tells every open page when something changed.</summary>
public class BudgetStore(IDbContextFactory<BudgetDb> dbFactory, IConfiguration config)
{
    public event Func<Task>? Changed;

    /// <summary>The demo's numbers stop on one day, so the demo does too.</summary>
    public DateOnly Today { get; } =
        config.GetValue<DateOnly?>("Demo:Today") ?? DateOnly.FromDateTime(DateTime.Now);

    /// <summary>The budget that starts on a day, or the one for today.</summary>
    public async Task<BudgetPeriod?> LoadAsync(DateOnly? start)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var budgets = await db.Budgets.AsNoTracking()
            .Include(budget => budget.Lines).ThenInclude(line => line.Transactions)
            .OrderBy(budget => budget.Start)
            .ToListAsync();

        BudgetPeriod? period = null, match = null;
        foreach (var budget in budgets)
        {
            period = new BudgetPeriod(budget, period, Today);
            if (start is null ? budget.Start <= Today : budget.Start == start) match = period;
        }

        if (match is not null) match.Next = budgets.FirstOrDefault(budget => budget.Start > match.Start)?.Start;
        return match;
    }

    public async Task<List<BankTransaction>> LoadReviewedAndWaitingAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Transactions.AsNoTracking()
            .Include(transaction => transaction.Line)
            .Where(transaction => transaction.NeededReview)
            .OrderBy(transaction => transaction.Date).ThenBy(transaction => transaction.Id)
            .ToListAsync();
    }

    /// <summary>The lines that a transaction still in review probably belongs to.</summary>
    public async Task<HashSet<int>> LoadLinesWithMatchWaitingAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Transactions
            .Where(transaction => transaction.LineId == null && transaction.SuggestedLineId != null)
            .Select(transaction => transaction.SuggestedLineId!.Value)
            .ToHashSetAsync();
    }

    public async Task<int> CountWaitingAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Transactions.CountAsync(transaction => transaction.LineId == null);
    }

    public Task SetPlannedAsync(int lineId, decimal planned) => ChangeAsync(db => db.Lines
        .Where(line => line.Id == lineId)
        .ExecuteUpdateAsync(line => line.SetProperty(l => l.Planned, planned)));

    public Task AddItemAsync(int budgetId, string name, decimal planned) => ChangeAsync(db =>
    {
        db.Lines.Add(NewItem(budgetId, name, planned));
        return db.SaveChangesAsync();
    });

    /// <summary>Removes something that was added to one budget. Its transactions go back to review.</summary>
    public Task RemoveItemAsync(int lineId) => ChangeAsync(async db =>
    {
        await db.Transactions.Where(transaction => transaction.LineId == lineId).ExecuteUpdateAsync(transaction =>
            transaction.SetProperty(t => t.LineId, (int?)null).SetProperty(t => t.NeededReview, true));
        await db.Lines.Where(line => line.Id == lineId && line.Usual == null).ExecuteDeleteAsync();
    });

    public Task AssignAsync(int transactionId, int lineId) => ChangeAsync(db => db.Transactions
        .Where(transaction => transaction.Id == transactionId)
        .ExecuteUpdateAsync(transaction => transaction.SetProperty(t => t.LineId, lineId)));

    /// <summary>Puts a transaction back in review, along with the unplanned item it may have created.</summary>
    public Task UnassignAsync(int transactionId) => ChangeAsync(async db =>
    {
        var transaction = await db.Transactions.Include(t => t.Line!.Transactions).SingleAsync(t => t.Id == transactionId);
        if (transaction.Line is { Usual: null, Planned: 0m, Transactions.Count: 1 }) db.Remove(transaction.Line);
        transaction.Line = null;
        await db.SaveChangesAsync();
    });

    /// <summary>Counts a transaction as something nobody planned for, as a new item in its budget.</summary>
    public Task AssignToNewItemAsync(int transactionId, int budgetId) => ChangeAsync(async db =>
    {
        var transaction = await db.Transactions.SingleAsync(t => t.Id == transactionId);
        transaction.Line = NewItem(budgetId, transaction.Description, 0m);
        transaction.Line.Account = transaction.Account;
        await db.SaveChangesAsync();
    });

    public Task StartOverAsync() => ChangeAsync(async db =>
    {
        await db.Transactions.ExecuteDeleteAsync();
        await db.Budgets.ExecuteDeleteAsync();
        await DemoData.SeedAsync(db);
    });

    private static BudgetLine NewItem(int budgetId, string name, decimal planned) =>
        new() { BudgetId = budgetId, Name = name, Planned = planned, Kind = LineKind.SpendingLimit };

    private async Task ChangeAsync(Func<BudgetDb, Task> change)
    {
        await using (var db = await dbFactory.CreateDbContextAsync())
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await change(db);
            await transaction.CommitAsync();
        }

        foreach (var listener in Changed?.GetInvocationList().Cast<Func<Task>>() ?? []) await listener();
    }
}
