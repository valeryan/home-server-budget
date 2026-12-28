using System.Security.Cryptography;
using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Rules;
using HomeBudget.Setup;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Bank;

/// <summary>Brings in what the bank has and runs the rules on it. One check at a time.</summary>
public class BankSync(
    IDbContextFactory<BudgetDb> databases, IBankConnector bank, IDataProtectionProvider protection, HomeClock clock,
    BudgetChanges changes, IConfiguration config, ILogger<BankSync> log)
{
    /// <summary>Asked for again each time, because a bank can post something days late.</summary>
    private const int OverlapDays = 14;

    private readonly IDataProtector protector = protection.CreateProtector("Bank connection");
    private readonly SemaphoreSlim one = new(1, 1);
    private readonly int mostPerDay = config.GetValue("Bank:MostRequestsPerDay", 20);

    public bool IsRunning => one.CurrentCount == 0;

    /// <summary>Uses a new setup token, and finds out which accounts it reaches.</summary>
    public Task ConnectAsync(string pasted) => OneAtATimeAsync(async () =>
    {
        if (string.IsNullOrWhiteSpace(pasted)) throw new BankProblem("Paste the setup token from SimpleFIN.");
        var secret = await bank.ConnectAsync(pasted);

        await using var db = await databases.CreateDbContextAsync();
        var connection = await db.BankConnections.SingleOrDefaultAsync()
            ?? db.BankConnections.Add(new BankConnection { ProtectedSecret = "" }).Entity;
        connection.ProtectedSecret = protector.Protect(secret);
        connection.Problem = null;
        // Saved before anything else can go wrong, because the token can't be used twice.
        await db.SaveChangesAsync();
        await CheckAsync(db, connection);
    });

    /// <summary>Checks now, because someone asked. Says why if it can't.</summary>
    public Task CheckNowAsync() => OneAtATimeAsync(async () =>
    {
        await using var db = await databases.CreateDbContextAsync();
        var connection = await db.BankConnections.SingleOrDefaultAsync() ?? throw new BankProblem("The bank isn't connected yet.");
        await CheckAsync(db, connection);
    });

    /// <summary>Checks if it's time to. Returns without doing anything if the bank isn't connected.</summary>
    public async Task CheckIfDueAsync(TimeSpan every)
    {
        await using (var db = await databases.CreateDbContextAsync())
        {
            var connection = await db.BankConnections.AsNoTracking().SingleOrDefaultAsync();
            if (connection is null || clock.Now - connection.LastChecked < every) return;
        }
        await CheckNowAsync();
    }

    /// <summary>Forgets the connection. Everything that was brought in stays.</summary>
    public Task DisconnectAsync() => OneAtATimeAsync(async () =>
    {
        await using var db = await databases.CreateDbContextAsync();
        await db.BankConnections.ExecuteDeleteAsync();
    });

    /// <summary>Ties one of the bank's accounts to one of ours, or to none.</summary>
    public Task UseAccountAsync(int bankAccountId, int? accountId) => OneAtATimeAsync(async () =>
    {
        await using var db = await databases.CreateDbContextAsync();
        var account = await db.BankAccounts.FindAsync(bankAccountId) ?? throw new BankProblem("The bank doesn't list this account any more.");
        if (account.AccountId == accountId) return;
        if (accountId is not null && await db.BankAccounts.AnyAsync(a => a.AccountId == accountId))
            throw new BankProblem("That account is already connected to another one at the bank.");
        if (await db.BankTransactions.AnyAsync(t => t.BankAccountId == bankAccountId && t.TransactionId != null))
            throw new BankProblem("Transactions from this account are already in your budgets, so it has to stay connected as it is.");
        account.AccountId = accountId;
        await db.SaveChangesAsync();
    });

    private async Task OneAtATimeAsync(Func<Task> work)
    {
        if (!await one.WaitAsync(TimeSpan.Zero)) throw new SetupProblem("The bank is being checked right now. Try again in a minute.");
        try
        {
            await work();
        }
        catch (BankProblem problem)
        {
            throw new SetupProblem(problem.Message);
        }
        finally
        {
            one.Release();
            changes.Announce();
        }
    }

    private async Task CheckAsync(BudgetDb db, BankConnection connection)
    {
        try
        {
            var feeds = await ReadAsync(db, connection);
            await SaveAsync(db, connection, feeds);
            log.LogInformation("Checked the bank");
        }
        catch (BankProblem problem)
        {
            db.ChangeTracker.Clear();
            await db.BankConnections.ExecuteUpdateAsync(set => set.SetProperty(c => c.Problem, problem.Message));
            throw;
        }
    }

    private async Task<List<BankFeed>> ReadAsync(BudgetDb db, BankConnection connection)
    {
        string secret;
        try
        {
            secret = protector.Unprotect(connection.ProtectedSecret);
        }
        catch (CryptographicException)
        {
            // Happens after restoring a backup on another server, because the key isn't in the backup.
            throw new BankProblem("The saved bank connection can't be opened. Connect again with a new setup token.");
        }

        var today = clock.Today;
        var used = await db.BankAccounts.Where(a => a.AccountId != null).ToListAsync();
        var oldest = today.AddDays(1 - bank.DaysOfHistory);
        var start = used.Count == 0 ? today
            : used.Min(a => a.LoadedThrough is { } loaded && loaded.AddDays(-OverlapDays) > oldest ? loaded.AddDays(-OverlapDays) : oldest);

        var feeds = new List<BankFeed>();
        for (var end = today.AddDays(1); start < end; start = start.AddDays(bank.DaysPerRequest))
        {
            await CountRequestAsync(db, connection, today);
            var until = start.AddDays(bank.DaysPerRequest);
            feeds.Add(await bank.ReadAsync(secret, start, until < end ? until : end));
        }
        return feeds;
    }

    private async Task CountRequestAsync(BudgetDb db, BankConnection connection, DateOnly today)
    {
        if (connection.RequestDay != today) (connection.RequestDay, connection.RequestCount) = (today, 0);
        if (connection.RequestCount >= mostPerDay)
            throw new BankProblem("The bank has been checked as often as SimpleFIN allows in a day. It will check again tomorrow.");
        connection.RequestCount++;
        await db.SaveChangesAsync();
    }

    private async Task SaveAsync(BudgetDb db, BankConnection connection, List<BankFeed> feeds)
    {
        var known = await db.BankAccounts.Include(a => a.Account).ToDictionaryAsync(a => a.ExternalId);
        // The newest request comes last, so its balance is the one that stays.
        foreach (var from in feeds.SelectMany(feed => feed.Accounts))
        {
            if (!known.TryGetValue(from.Id, out var account))
                known[from.Id] = account = db.BankAccounts.Add(new BankAccount { ExternalId = from.Id, Name = from.Name }).Entity;
            (account.Name, account.Balance) = (from.Name, from.Balance);
            if (account.Account is null) continue;
            account.Account.Balance = from.Balance;
            account.Account.BalanceDate = from.BalanceDate;
            account.LoadedThrough = clock.Today;
        }

        foreach (var group in feeds.SelectMany(feed => feed.Accounts).GroupBy(from => from.Id))
        {
            var account = known[group.Key];
            if (account.Account is null) continue;
            await SaveTransactionsAsync(db, account, group.SelectMany(from => from.Transactions).DistinctBy(from => from.Id).ToList());
        }

        connection.LastChecked = clock.Now;
        var problems = feeds.SelectMany(feed => feed.Problems).Distinct().ToList();
        var missing = known.Values.Where(a => a.AccountId != null && feeds.All(feed => feed.Accounts.All(from => from.Id != a.ExternalId))).Select(a => a.Name);
        problems.AddRange(missing.Select(name => $"The bank didn't send {name} this time."));
        var problem = string.Join(" ", problems);
        connection.Problem = problem.Length == 0 ? null : problem.Length > 500 ? problem[..500] : problem;

        await using var all = await db.Database.BeginTransactionAsync();
        await db.SaveChangesAsync();
        await RuleStore.RunAsync(db);
        await all.CommitAsync();
    }

    private static async Task SaveTransactionsAsync(BudgetDb db, BankAccount account, List<BankFeedTransaction> sent)
    {
        var ids = sent.Select(from => from.Id).ToHashSet();
        var had = await db.BankTransactions.Where(t => t.BankAccountId == account.Id && (t.IsPending || ids.Contains(t.ExternalId))).ToDictionaryAsync(t => t.ExternalId);
        foreach (var from in sent)
        {
            if (!had.TryGetValue(from.Id, out var transaction))
            {
                transaction = db.BankTransactions.Add(new BankTransaction { BankAccount = account, ExternalId = from.Id, Description = "" }).Entity;
            }
            else if (!transaction.IsPending)
            {
                continue;
            }
            (transaction.Date, transaction.Amount, transaction.Description, transaction.Payee, transaction.IsPending) =
                (from.Date, from.Amount, from.Description, from.Payee, from.IsPending);
        }

        // Nothing is ever linked to a pending one. If the bank drops it, or posts it under a new id, it goes.
        db.BankTransactions.RemoveRange(had.Values.Where(t => t.IsPending && !ids.Contains(t.ExternalId)));
    }
}

/// <summary>Checks the bank on a schedule, and soon after starting if one was missed.</summary>
public class ScheduledBankSync(BankSync sync, IConfiguration config, ILogger<ScheduledBankSync> log) : BackgroundService
{
    private readonly TimeSpan every = config.GetValue("Bank:CheckEvery", TimeSpan.FromHours(6));

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            var wait = TimeSpan.FromMinutes(5);
            try
            {
                await sync.CheckIfDueAsync(every);
            }
            catch (SetupProblem problem)
            {
                // Spending shows it too. Waits longer, so a bank that is down doesn't use up the day's requests.
                log.LogWarning("The bank check didn't work: {Problem}", problem.Message);
                wait = TimeSpan.FromHours(2);
            }
            catch (Exception problem)
            {
                log.LogError(problem, "The bank check failed");
                wait = TimeSpan.FromHours(2);
            }
            await Task.Delay(wait, stopping);
        }
    }
}
