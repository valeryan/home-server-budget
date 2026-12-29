using System.Security.Cryptography;
using HomeBudget.Budgeting;
using HomeBudget.Connections;
using HomeBudget.Data;
using HomeBudget.Rules;
using HomeBudget.Setup;
using HomeBudget.Spending;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Bank;

/// <summary>Brings in what the bank has and runs the rules on it. One check at a time.</summary>
public class BankSync(
    IDbContextFactory<BudgetDb> databases, IBankConnector bank, Plaid plaid, Secrets secrets, IDataProtectionProvider protection, HomeClock clock,
    BudgetChanges changes, IConfiguration config, ILogger<BankSync> log)
{
    /// <summary>Asked for again each time, because a bank can post something days late.</summary>
    private const int OverlapDays = 14;

    /// <summary>What Plaid sends for years back is more than the app has a use for.</summary>
    private const int DaysFromPlaid = 365;

    /// <summary>After this long without anything from the bank, someone should know.</summary>
    private const int DaysOfSilence = 4;

    /// <summary>What a connection's secret is encrypted for.</summary>
    public const string Purpose = "Bank connection";

    private readonly IDataProtector protector = protection.CreateProtector(Purpose);
    private readonly SemaphoreSlim one = new(1, 1);
    private readonly int mostPerDay = config.GetValue("Bank:MostRequestsPerDay", 20);

    public bool IsRunning => one.CurrentCount == 0;

    /// <summary>Uses a new setup token, and finds out which accounts it reaches.</summary>
    public Task ConnectAsync(string pasted) => OneAtATimeAsync(async () =>
    {
        if (string.IsNullOrWhiteSpace(pasted)) throw new BankProblem("Paste the setup token from SimpleFIN.");
        var secret = await bank.ConnectAsync(pasted);

        await using var db = await databases.CreateDbContextAsync();
        if (await db.PlaidClients.AnyAsync(client => client.IsPractice)) throw new BankProblem("End practice first. That erases the made-up banks.");
        var connection = await db.BankConnections.SingleOrDefaultAsync(c => c.Service == BankService.SimpleFin)
            ?? db.BankConnections.Add(new BankConnection { ProtectedSecret = "", Added = clock.Now }).Entity;
        connection.ProtectedSecret = protector.Protect(secret);
        connection.Problem = null;
        // Saved before anything else can go wrong, because the token can't be used twice.
        await db.SaveChangesAsync();
        try
        {
            await CheckAsync(db, connection);
        }
        catch (BankProblem problem)
        {
            throw new BankProblem($"The token worked and the connection is saved, so you don't need another one. The accounts couldn't be read yet, though. Press Check now in a few minutes. {problem.Message}");
        }
    });

    /// <summary>Checks every bank now, because someone asked. Says why if one can't be read, after trying the others.</summary>
    public Task CheckNowAsync() => OneAtATimeAsync(() => CheckAsync(_ => true));

    /// <summary>Checks one bank, after whatever is being checked now.</summary>
    public Task CheckAsync(int connectionId) => OneAtATimeAsync(() => CheckAsync(connection => connection.Id == connectionId), wait: true);

    /// <summary>Checks the banks that it's time for. Returns without doing anything if there are none.</summary>
    public async Task CheckIfDueAsync(TimeSpan every)
    {
        await using (var db = await databases.CreateDbContextAsync())
        {
            if (!(await db.BankConnections.AsNoTracking().ToListAsync()).Exists(IsDue)) return;
        }
        await OneAtATimeAsync(() => CheckAsync(IsDue));

        bool IsDue(BankConnection connection)
        {
            // One that didn't work waits, so a bank that is down isn't asked all the time.
            if (connection.Problem is not null && clock.Now - connection.LastTried < TimeSpan.FromHours(2)) return false;
            if (connection.LastChecked is not { } last || clock.Now - last >= every) return true;
            // The first history comes in minutes, and someone is probably waiting for it.
            var isNew = clock.Now - connection.Added < TimeSpan.FromHours(2);
            return connection.IsCollecting && clock.Now - last >= TimeSpan.FromMinutes(isNew ? 1 : 30);
        }
    }

    private async Task CheckAsync(Func<BankConnection, bool> which)
    {
        List<BankConnection> all;
        await using (var before = await databases.CreateDbContextAsync()) all = await before.BankConnections.AsNoTracking().OrderBy(c => c.Id).ToListAsync();
        if (all.Count == 0) throw new BankProblem("The bank isn't connected yet.");
        var problems = new List<string>();
        foreach (var id in all.Where(which).Select(connection => connection.Id))
        {
            await using var db = await databases.CreateDbContextAsync();
            if (await db.BankConnections.FindAsync(id) is not { } connection) continue;
            var name = connection.Name;
            try
            {
                await CheckAsync(db, connection);
            }
            catch (BankProblem problem)
            {
                problems.Add(all.Count == 1 ? problem.Message : $"{name}: {problem.Message}");
            }
            catch (Exception problem)
            {
                // The other banks still get their turn, and this one waits before it's tried again.
                const string message = "Something went wrong while reading this bank. The next check will try again.";
                log.LogError(problem, "A bank check failed");
                problems.Add(all.Count == 1 ? message : $"{name}: {message}");
                await KeepProblemAsync(id, message, needsSignIn: false);
            }
        }
        if (problems.Count > 0) throw new BankProblem(string.Join(" ", problems));
    }

    /// <summary>Forgets a connection. Everything that was brought in stays, and another connection to the same bank can carry on with it.</summary>
    public Task ForgetAsync(int connectionId) => OneAtATimeAsync(async () =>
    {
        await using var db = await databases.CreateDbContextAsync();
        await using var all = await db.Database.BeginTransactionAsync();
        await db.BankAccounts.Where(a => a.ConnectionId == connectionId).ExecuteUpdateAsync(set => set.SetProperty(a => a.IsMissing, true).SetProperty(a => a.ConnectionId, (int?)null));
        await db.PlaidSignIns.Where(s => s.ConnectionId == connectionId).ExecuteDeleteAsync();
        await db.BankConnections.Where(c => c.Id == connectionId).ExecuteDeleteAsync();
        await all.CommitAsync();
    }, wait: true);

    /// <summary>Does something no check may run through.</summary>
    public Task WithoutChecksAsync(Func<Task> work) => OneAtATimeAsync(work, wait: true);

    /// <summary>
    /// Ties one of the bank's accounts to one of ours, or to none. If ours was tied to one the bank no longer lists, this
    /// one takes its place and everything that was brought in stays.
    /// </summary>
    public Task UseAccountAsync(int bankAccountId, int? accountId) => OneAtATimeAsync(async () =>
    {
        await using var db = await databases.CreateDbContextAsync();
        await UseAccountAsync(db, bankAccountId, accountId);
    });

    /// <summary>
    /// Uses one of the bank's accounts for something, or for nothing. Not using it only sets ours aside, so changing
    /// your mind brings back its name, its dates and everything that was sorted.
    /// </summary>
    /// <param name="sameAs">Ours that it really is, if someone said so. Otherwise it gets one of its own.</param>
    public Task ChooseAsync(int bankAccountId, AccountUse? use, int? sameAs = null) => OneAtATimeAsync(async () =>
    {
        await using var db = await databases.CreateDbContextAsync();
        await using var all = await db.Database.BeginTransactionAsync();
        var from = await db.BankAccounts.Include(a => a.Account).SingleOrDefaultAsync(a => a.Id == bankAccountId)
            ?? throw new BankProblem("The bank doesn't list this account any more.");
        if (use is not { } wanted)
        {
            if (from.AccountId is { } old) await SetupStore.RetireAccountAsync(db, old, true);
            await all.CommitAsync();
            return;
        }

        var account = from.Account;
        if (account is null)
        {
            var (full, brief) = (from.Name, from.ShortName);
            var named = await db.Accounts.Include(a => a.BankAccount).Where(a => a.Name == full || a.Name == brief).ToListAsync();
            account = sameAs is { } id ? await db.Accounts.FindAsync(id) ?? throw new BankProblem("Someone else deleted that account. Open the list again.")
                : named.Find(a => a.BankAccount is null);
            if (account is null)
            {
                var name = named.Exists(a => a.Name == brief) ? full : brief;
                if (named.Exists(a => a.Name == name)) throw new BankProblem($"There is already an account called {name}.");
                account = db.Accounts.Add(new Account
                {
                    Name = name.Length > 100 ? name[..100] : name, Type = from.LikelyType, Balance = from.Balance, BalanceDate = clock.Today,
                }).Entity;
                await KnownBalance.KeepAsync(db, account);
                await db.SaveChangesAsync();
            }
            await UseAccountAsync(db, bankAccountId, account.Id);
        }
        // The bank's own long name was only ever filled in for them.
        else if (account.Name == from.Name && !await db.Accounts.AnyAsync(a => a.Name == from.ShortName)) account.Name = from.ShortName;
        SetupStore.CheckUse(account.Type, wanted);
        (account.Use, account.IsRetired) = (wanted, false);
        await db.SaveChangesAsync();
        await all.CommitAsync();
    });

    /// <summary>Someone is done choosing what to use, so the setup guide can move on.</summary>
    public async Task SetAccountsChosenAsync()
    {
        await using var db = await databases.CreateDbContextAsync();
        await db.BankConnections.ExecuteUpdateAsync(set => set.SetProperty(c => c.AccountsChosen, true));
    }

    private static async Task UseAccountAsync(BudgetDb db, int bankAccountId, int? accountId)
    {
        var account = await db.BankAccounts.FindAsync(bankAccountId) ?? throw new BankProblem("The bank doesn't list this account any more.");
        if (account.AccountId == accountId) return;
        if (accountId is not null && await db.BankAccounts.SingleOrDefaultAsync(a => a.AccountId == accountId) is { } before)
        {
            if (!before.IsMissing || account.AccountId is not null) throw new BankProblem("That account is already connected to another one at the bank.");
            await using var all = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync() : null;
            db.BankAccounts.Remove(account);
            await db.SaveChangesAsync();
            (before.ExternalId, before.Name, before.Balance, before.IsMissing) = (account.ExternalId, account.Name, account.Balance, false);
            (before.ConnectionId, before.SaidType, before.HasAll) = (account.ConnectionId, account.SaidType, false);
            await db.SaveChangesAsync();
            if (all is not null) await all.CommitAsync();
            return;
        }
        if (await db.BankTransactions.AnyAsync(t => t.BankAccountId == bankAccountId && t.TransactionId != null))
            throw new BankProblem("Transactions from this account are already in your budgets, so it has to stay connected as it is.");
        account.AccountId = accountId;
        await db.SaveChangesAsync();
    }

    private async Task OneAtATimeAsync(Func<Task> work, bool wait = false)
    {
        if (!await one.WaitAsync(wait ? Timeout.InfiniteTimeSpan : TimeSpan.Zero)) throw new SetupProblem("The bank is being checked right now. Try again in a minute.");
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
            connection.LastTried = clock.Now;
            var feeds = connection.Service == BankService.Plaid ? [await ReadPlaidAsync(db, connection)] : await ReadAsync(db, connection);
            await SaveAsync(db, connection, feeds);
            log.LogInformation("Checked the bank");
        }
        catch (BankProblem problem)
        {
            await KeepProblemAsync(connection.Id, problem.Message, problem is PlaidRefusal { NeedsSignIn: true });
            throw;
        }
    }

    /// <summary>Only says what went wrong. Whatever the check had changed so far isn't saved.</summary>
    private async Task KeepProblemAsync(int connectionId, string problem, bool needsSignIn)
    {
        await using var db = await databases.CreateDbContextAsync();
        var now = clock.Now;
        await db.BankConnections.Where(c => c.Id == connectionId).ExecuteUpdateAsync(set => set.SetProperty(c => c.Problem, problem)
            .SetProperty(c => c.LastTried, now).SetProperty(c => c.NeedsSignIn, needsSignIn));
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
        var used = await db.BankAccounts.Where(a => a.Account != null && !a.Account.IsRetired).ToListAsync();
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

    private async Task<BankFeed> ReadPlaidAsync(BudgetDb db, BankConnection connection)
    {
        PlaidKeys keys;
        string token;
        try
        {
            keys = await PlaidBanks.KeysAsync(db, secrets);
            token = protector.Unprotect(connection.ProtectedSecret);
        }
        catch (CryptographicException)
        {
            throw new BankProblem("The saved bank connection can't be opened with this server's keys. Disconnect it, and add the bank again.");
        }
        catch (SetupProblem problem)
        {
            throw new BankProblem(problem.Message);
        }

        var today = clock.Today;
        var item = await plaid.ItemAsync(keys, token);
        if (item.Error is not null) throw new PlaidRefusal(item.Error);
        var accounts = await plaid.AccountsAsync(keys, token);
        var used = await db.BankAccounts.Where(a => a.ConnectionId == connection.Id && a.Account != null && !a.Account.IsRetired).ToDictionaryAsync(a => a.ExternalId);
        var (isNew, needsSignIn, isCollecting) = (clock.Now - connection.Added < TimeSpan.FromDays(2), false, false);
        var oldest = today.AddDays(1 - DaysFromPlaid);
        var problems = new List<string>();

        // Each kind is read by itself, so a bank that refuses one still brings in the other.
        var cash = accounts.Where(account => used.ContainsKey(account.Id) && !account.IsInvestment).ToList();
        var (sent, gone, isCashRead, isCashLoaded, isAllCash) = (new List<PlaidTransaction>(), new List<string>(), true, true, NeedsAll(cash));
        if (cash.Count > 0)
        {
            try
            {
                // Everything doesn't say what is gone, only the changes do.
                if (isAllCash && connection.Cursor is not null) gone.AddRange((await plaid.ReadAsync(keys, token, connection.Cursor)).Removed);
                var update = await plaid.ReadAsync(keys, token, isAllCash ? null : connection.Cursor);
                sent.AddRange(update.Sent.Where(one => one.Transaction.Date >= oldest));
                gone.AddRange(update.Removed);
                (connection.Cursor, isCashLoaded, isCollecting) = (update.Cursor, update.IsComplete, !update.IsComplete);
            }
            catch (BankProblem problem)
            {
                gone.Clear();
                (isCashRead, isCashLoaded) = (false, IsForGood(problem));
                Refused(problem, "The transactions couldn't be read.");
            }
        }

        var plans = accounts.Where(account => used.ContainsKey(account.Id) && account.IsInvestment).ToList();
        var (arePlansRead, areAllPlans) = (true, NeedsAll(plans));
        if (plans.Count > 0)
        {
            try
            {
                var moves = await plaid.ReadInvestmentsAsync(keys, token, areAllPlans || isNew ? oldest : today.AddDays(-2 * OverlapDays), today);
                sent.AddRange(moves);
                // Plaid can start with only the last month, and doesn't say so.
                isCollecting |= clock.Now - connection.Added < TimeSpan.FromMinutes(30) && !moves.Any(one => one.Transaction.Date < today.AddDays(-35));
            }
            catch (BankProblem problem)
            {
                arePlansRead = false;
                Refused(problem, "What happened in the investment accounts couldn't be read.");
            }
        }

        var updated = item.LastUpdate is { } last ? DateOnly.FromDateTime(clock.AtHome(last).DateTime) : today;
        if (updated > today) updated = today;
        if (updated < today.AddDays(-DaysOfSilence)) problems.Add($"Plaid hasn't got anything new from the bank since {updated:MMM d}.");
        connection.NeedsSignIn = needsSignIn || item.Ends is { } ends && ends < clock.Now.AddDays(14);
        if (connection.NeedsSignIn && !needsSignIn) problems.Add($"The bank wants someone to sign in again by {clock.AtHome(item.Ends!.Value):MMM d}.");
        var byAccount = sent.ToLookup(one => one.AccountId, one => one.Transaction);
        return new([.. accounts.Select(account => new BankFeedAccount(account.Id, NameOf(account), account.Balance, updated, [.. byAccount[account.Id]], account.Kind,
                account.IsInvestment ? areAllPlans : isAllCash, account.IsInvestment ? arePlansRead : isCashRead,
                // Nothing in the setup guide reads what happened in an investment account.
                account.IsInvestment || isCashLoaded))],
            problems, connection.Banks, gone, isCollecting);

        // One that wasn't in use has missed what came before the cursor.
        bool NeedsAll(List<PlaidAccount> some) => some.Exists(account => !used[account.Id].HasAll);

        void Refused(BankProblem problem, string what)
        {
            isCollecting |= problem is PlaidRefusal { Code: "PRODUCT_NOT_READY" };
            needsSignIn |= problem is PlaidRefusal { NeedsSignIn: true };
            if (problem is not PlaidRefusal { Code: "PRODUCT_NOT_READY" }) problems.Add($"{what} {problem.Message}");
        }

        // Then there is nothing to wait for.
        static bool IsForGood(BankProblem problem) => problem is PlaidRefusal { NeedsSignIn: false, Code: not "PRODUCT_NOT_READY" } refusal && !refusal.Code.StartsWith("INSTITUTION_", StringComparison.Ordinal);
    }

    /// <summary>With the last digits the way banks write them, so two with the same name can be told apart.</summary>
    private static string NameOf(PlaidAccount account) =>
        account.LastDigits is { Length: >= 2 and <= 6 } digits && digits.All(char.IsAsciiDigit) && !account.Name.Contains(digits, StringComparison.Ordinal)
            ? $"{(account.Name.Length > 180 ? account.Name[..180] : account.Name)} ({digits})" : account.Name;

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
        await using var all = await db.Database.BeginTransactionAsync();
        var known = await db.BankAccounts.Include(a => a.Account).Where(a => a.ConnectionId == connection.Id || a.ConnectionId == null).ToDictionaryAsync(a => a.ExternalId);
        var isCollecting = feeds.Exists(feed => feed.IsCollecting);
        // The newest request comes last, so its balance is the one that stays.
        foreach (var from in feeds.SelectMany(feed => feed.Accounts))
        {
            if (!known.TryGetValue(from.Id, out var account))
                known[from.Id] = account = db.BankAccounts.Add(new BankAccount { ExternalId = from.Id, Name = from.Name }).Entity;
            (account.Connection, account.Name, account.SaidType) = (connection, from.Name, from.Type);
            account.Balance = from.Balance ?? account.Balance;
            account.HasAll = account.IsUsed && (from.IsRead || account.HasAll);
            if (!account.IsUsed) continue;
            if (from.Balance is { } balance)
            {
                account.Account!.Balance = balance;
                account.Account.BalanceDate = from.BalanceDate;
                await KnownBalance.KeepAsync(db, account.Account);
            }
            // The setup guide waits for all of the history, but not for longer than a day.
            if (from.IsLoaded || clock.Now - connection.Added > TimeSpan.FromDays(1)) account.LoadedThrough = clock.Today;
        }

        // Only Plaid says what is gone, and corrects what it sent before.
        var gone = feeds.Exists(feed => feed.Gone is not null) ? feeds.SelectMany(feed => feed.Gone ?? []).ToHashSet() : null;
        foreach (var group in feeds.SelectMany(feed => feed.Accounts).GroupBy(from => from.Id))
        {
            var account = known[group.Key];
            if (gone is not null)
            {
                await CorrectAsync(db, account, account.IsUsed ? [.. group.SelectMany(from => from.Transactions)] : [], gone, clock.Today.AddDays(1 - DaysFromPlaid));
                await db.SaveChangesAsync();
            }
            if (account.IsUsed && group.All(from => from.IsRead))
                await SaveTransactionsAsync(db, account, group.SelectMany(from => from.Transactions).DistinctBy(from => from.Id).ToList(), group.All(from => from.IsAll));
        }

        foreach (var account in known.Values.Where(a => a.Connection == connection)) account.IsMissing = feeds.All(feed => feed.Accounts.All(from => from.Id != account.ExternalId));
        connection.LastChecked = clock.Now;
        connection.IsCollecting = isCollecting;
        var banks = string.Join('\n', feeds.SelectMany(feed => feed.Banks ?? []).Distinct());
        if (banks.Length is > 0 and <= 500) connection.BankNames = banks;
        var problems = feeds.SelectMany(feed => feed.Problems).Distinct().ToList();
        var missing = known.Values.Where(a => a is { IsUsed: true, IsMissing: true } && a.Connection == connection).Select(a => a.Account!.Name).Order().ToList();
        if (missing.Count > 0)
            problems.Add(connection.Service == BankService.Plaid
                ? $"The bank didn't send {string.Join(", ", missing)}. If it wasn't shared, press Change accounts under Setup, Bank and accounts."
                : $"The bank didn't send {string.Join(", ", missing)}. If you just connected with a new token, say which one each is under Setup, Bank and accounts.");
        var problem = string.Join(" ", problems);
        connection.Problem = problem.Length == 0 ? null : problem.Length > 500 ? problem[..500] : problem;

        await db.SaveChangesAsync();
        await RuleStore.RunAsync(db);
        await all.CommitAsync();
    }

    /// <summary>
    /// A new connection can give the same transactions new ids. One that has no match by id takes the place of one we
    /// had that the bank no longer sends, if the day, amount and wording are the same. Each takes one place, so two
    /// real purchases that look identical stay two.
    /// </summary>
    private static void KeepIds(List<BankFeedTransaction> sent, Dictionary<string, BankTransaction> had)
    {
        var ids = sent.Select(from => from.Id).ToHashSet();
        var left = had.Values.Where(t => !t.IsPending && !ids.Contains(t.ExternalId))
            .ToLookup(t => (t.Date, t.Amount, RuleText.Clean(t.Description))).ToDictionary(group => group.Key, group => new Queue<BankTransaction>(group.OrderBy(t => t.Id)));
        foreach (var from in sent.Where(from => !from.IsPending && !had.ContainsKey(from.Id)).ToList())
        {
            if (!left.TryGetValue((from.Date, from.Amount, RuleText.Clean(from.Description)), out var same) || !same.TryDequeue(out var kept)) continue;
            had.Remove(kept.ExternalId);
            kept.ExternalId = from.Id;
            had[from.Id] = kept;
        }
    }

    private static async Task SaveTransactionsAsync(BudgetDb db, BankAccount account, List<BankFeedTransaction> sent, bool isAll)
    {
        var ids = sent.Select(from => from.Id).ToHashSet();
        var since = sent.Count == 0 ? DateOnly.MaxValue : sent.Min(from => from.Date);
        var had = await db.BankTransactions.Where(t => t.BankAccountId == account.Id && (t.IsPending || t.Date >= since || ids.Contains(t.ExternalId))).ToDictionaryAsync(t => t.ExternalId);
        // With only the changes, one that isn't sent again is still there, so a look-alike is another purchase.
        if (isAll) KeepIds(sent, had);
        foreach (var from in sent)
        {
            if (!had.TryGetValue(from.Id, out var transaction))
            {
                transaction = db.BankTransactions.Add(new BankTransaction { BankAccount = account, ExternalId = from.Id, Description = "" }).Entity;
            }
            else if (!transaction.IsPending)
            {
                // Only the spacing between words can differ, from before that was kept.
                if (RuleText.Clean(transaction.Description) == RuleText.Clean(from.Description)) transaction.Description = from.Description;
                continue;
            }
            Fill(transaction, from);
        }

        // Nothing is ever linked to a pending one. If the bank drops it, or posts it under a new id, it goes.
        if (isAll) db.BankTransactions.RemoveRange(had.Values.Where(t => t.IsPending && !ids.Contains(t.ExternalId)));
    }

    private static void Fill(BankTransaction transaction, BankFeedTransaction from) =>
        (transaction.Date, transaction.Amount, transaction.Description, transaction.Payee, transaction.IsPending) =
            (from.Date, from.Amount, from.Description, from.Payee, from.IsPending);

    /// <summary>
    /// Changes what the bank sent before and has corrected or taken back. A new one that stands for one that is gone takes
    /// its place, with everything that was recorded for it.
    /// </summary>
    /// <param name="oldest">Nothing before this day is sent, so nothing before it can be replaced.</param>
    private static async Task CorrectAsync(BudgetDb db, BankAccount account, List<BankFeedTransaction> sent, HashSet<string> gone, DateOnly oldest)
    {
        if (sent.Count == 0 && gone.Count == 0) return;
        var posted = sent.Where(from => !from.IsPending).DistinctBy(from => from.Id).ToDictionary(from => from.Id);
        var ids = sent.Select(from => from.Id).ToHashSet();
        var had = (await db.BankTransactions.Where(t => t.BankAccountId == account.Id).Include(t => t.Receipts)
            .Include(t => t.Transaction!.Lines).Include(t => t.Transaction!.BankTransactions).AsSplitQuery().ToListAsync()).ToDictionary(t => t.ExternalId);

        var lost = had.Values.Where(t => gone.Contains(t.ExternalId) && !ids.Contains(t.ExternalId) && t.Date >= oldest).ToList();
        var added = posted.Values.Where(from => !had.ContainsKey(from.Id)).ToList();
        // The surest ones first.
        Func<BankTransaction, BankFeedTransaction, bool>[] likely =
        [
            (old, now) => old.Amount == now.Amount && old.Date == now.Date && IsSameText(old, now),
            (old, now) => old.Amount == now.Amount && IsSameText(old, now),
            (old, now) => old.Amount == now.Amount,
            (old, now) => Math.Sign(old.Amount) == Math.Sign(now.Amount) && IsSameText(old, now),
        ];
        foreach (var isLikely in likely)
        {
            foreach (var old in lost.Where(t => !t.IsPending).OrderBy(t => t.Id).ToList())
            {
                var now = added.Where(from => SpendingData.Apart(from.Date, old.Date) <= Matcher.TransferDays && isLikely(old, from)).MinBy(from => SpendingData.Apart(from.Date, old.Date));
                if (now is null) continue;
                lost.Remove(old);
                added.Remove(now);
                old.ExternalId = now.Id;
                Correct(old, now);
            }
        }

        foreach (var transaction in had.Values.Where(t => !t.IsPending))
            if (posted.TryGetValue(transaction.ExternalId, out var from)) Correct(transaction, from);

        foreach (var old in lost)
        {
            if (old.Transaction is { } recorded)
            {
                // It's waiting for the bank again, and goes to review if nothing comes.
                recorded.BankTransactions.Remove(old);
                if (recorded.BankTransactions.Count == 0 && recorded.RecordedAmount is { } entered)
                {
                    recorded.ChangeAmount(entered);
                    recorded.RecordedAmount = null;
                }
                foreach (var receipt in old.Receipts.ToList()) (receipt.BankTransaction, receipt.BankTransactionId, receipt.Transaction) = (null, null, recorded);
            }
            db.BankTransactions.Remove(old);
        }

        static bool IsSameText(BankTransaction old, BankFeedTransaction now) => RuleText.Clean(old.Description) == RuleText.Clean(now.Description);
    }

    /// <summary>The bank's amount wins. If it's another one than before, someone has to agree that it's still the same thing.</summary>
    private static void Correct(BankTransaction transaction, BankFeedTransaction from)
    {
        if (transaction.Transaction is { } recorded && from.Amount != transaction.Amount)
        {
            var (amount, isSameWay) = (Math.Abs(from.Amount), Math.Sign(from.Amount) == Math.Sign(transaction.Amount));
            // The other side of a transfer can have changed it already.
            if (!isSameWay || recorded.Amount != amount)
            {
                if (isSameWay)
                {
                    recorded.RecordedAmount ??= recorded.Amount;
                    recorded.ChangeAmount(amount);
                }
                recorded.BankTransactions.Remove(transaction);
                (transaction.Transaction, transaction.TransactionId, transaction.RuleId, transaction.IsLeftToPeople) = (null, null, null, true);
            }
        }
        Fill(transaction, from);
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
            // Often, because a new bank's history comes in minutes. A bank that didn't work isn't due again for a while.
            var wait = TimeSpan.FromMinutes(1);
            try
            {
                await sync.CheckIfDueAsync(every);
            }
            catch (SetupProblem problem)
            {
                // Spending shows it too.
                log.LogWarning("The bank check didn't work: {Problem}", problem.Message);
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
