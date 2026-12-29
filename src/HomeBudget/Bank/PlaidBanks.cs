using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using HomeBudget.Backups;
using HomeBudget.Budgeting;
using HomeBudget.Connections;
using HomeBudget.Data;
using HomeBudget.Setup;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Bank;

/// <summary>What the bank page needs to know about Plaid.</summary>
/// <param name="Used">How many of a trial's connections this app has used, also ones that were ended.</param>
/// <param name="Problem">Why the last page couldn't be opened.</param>
/// <param name="Kept">Banks from before the database was emptied, which can be used again.</param>
/// <param name="IsLocked">Some kept banks can't be opened with this server's keys, so more may have been used.</param>
public record PlaidState(PlaidClient? Client, IReadOnlyList<PlaidSignIn> Waiting, int Used, IReadOnlyList<KeptBank> Kept, bool CanPractice, string? Problem, bool IsLocked = false);

/// <summary>Adds banks through Plaid. People sign in on Plaid's own page, and this picks up what came of it.</summary>
public class PlaidBanks(
    IDbContextFactory<BudgetDb> databases, Plaid plaid, PlaidVault vault, Secrets secrets, IDataProtectionProvider protection, BankSync sync,
    BackupStore backups, HomeClock clock, BudgetChanges changes, ILogger<PlaidBanks> log)
{
    /// <summary>A trial has this many connections for good.</summary>
    public const int MostInTrial = 10;

    private readonly IDataProtector protector = protection.CreateProtector(BankSync.Purpose);
    private readonly SemaphoreSlim one = new(1, 1), wake = new(0, 1);

    /// <summary>Handed over by Plaid but not in the database yet, by the public token.</summary>
    private readonly ConcurrentDictionary<string, PlaidAccess> unsaved = [];

    /// <summary>What was already logged, because an open page is looked at every few seconds.</summary>
    private readonly HashSet<(int, string)> logged = [];
    private volatile string? startProblem;

    public async Task<PlaidState> FindAsync()
    {
        await using var db = await databases.CreateDbContextAsync();
        var client = await db.PlaidClients.AsNoTracking().SingleOrDefaultAsync();
        var here = await db.BankConnections.AsNoTracking().ToListAsync();
        var waiting = await db.PlaidSignIns.AsNoTracking().ToListAsync();
        var kept = vault.Read();
        return new(client, [.. waiting.Where(signIn => signIn.PageEnds > clock.Now || (signIn.Problem is not null && signIn.PageEnds.AddMinutes(30) > clock.Now)).OrderByDescending(signIn => signIn.Started)],
            kept.Count, client?.IsPractice == true ? [] : [.. kept.Where(bank => bank is { Token: not null, IsEnded: false } && here.All(connection => connection.ItemId != bank.ItemId))],
            here.Count == 0 && await IsEmptyAsync(db), startProblem, vault.IsLocked());
    }

    /// <summary>Whether nobody has set anything up yet, because ending practice erases all of it.</summary>
    private static async Task<bool> IsEmptyAsync(BudgetDb db) => !await db.Accounts.AnyAsync() && !await db.Categories.AnyAsync() && !await db.Rules.AnyAsync()
        && !await db.RecurringItems.AnyAsync() && !await db.Payees.AnyAsync() && !await db.Transactions.AnyAsync() && !await db.Receipts.AnyAsync();

    /// <summary>Keeps the keys, once Plaid accepts them.</summary>
    public Task SaveKeysAsync(string? clientId, string? secret, bool isPractice) => OneAtATimeAsync(async () =>
    {
        var keys = new PlaidKeys(clientId?.Trim() ?? "", secret?.Trim() ?? "", isPractice);
        if (keys.ClientId.Length is 0 or > 200 || keys.Secret.Length is 0 or > 200) throw new BankProblem("Paste both the client ID and the secret.");
        await using var db = await databases.CreateDbContextAsync();
        var client = await db.PlaidClients.SingleOrDefaultAsync();
        var here = await db.BankConnections.ToListAsync();
        if (isPractice && client?.IsPractice != true && (here.Count > 0 || !await IsEmptyAsync(db)))
            throw new BankProblem("Practice only works before anything is set up here, because it all gets erased afterwards.");
        if (client?.IsPractice == true && !isPractice) throw new BankProblem("End practice first. That erases the made-up banks.");
        await plaid.CheckAsync(keys);
        // Keys of another Plaid account work too, but can't open the banks that are here or pick up one that is being added.
        if (client is not null && (client.ClientId != keys.ClientId || client.IsPractice != keys.IsPractice))
        {
            await CheckOpensAsync(keys, here);
            await LeaveSignInsAsync(db);
        }
        foreach (var connection in here.Where(c => c.Service == BankService.Plaid && Open(c) is null))
            if (TokenOf(connection) is { } token) connection.ProtectedSecret = protector.Protect(token);
        client ??= db.PlaidClients.Add(new PlaidClient { ClientId = "", ProtectedSecret = "" }).Entity;
        (client.ClientId, client.ProtectedSecret, client.IsPractice) = (keys.ClientId, secrets.Protect(keys.Secret), isPractice);
        await db.SaveChangesAsync();
    });

    /// <summary>One bank that opens is enough, because others may have been ended. With none that can be tried, there's nothing to lose.</summary>
    private async Task CheckOpensAsync(PlaidKeys keys, List<BankConnection> here)
    {
        PlaidRefusal? refused = null;
        foreach (var token in here.Where(c => c.Service == BankService.Plaid).Select(TokenOf).OfType<string>())
        {
            try
            {
                await plaid.ItemAsync(keys, token);
                return;
            }
            catch (PlaidRefusal problem)
            {
                refused = problem;
            }
        }
        if (refused is not null) throw refused;
    }

    /// <summary>Other keys can't see what came of a page that was opened with these, so each has to be over first.</summary>
    private async Task LeaveSignInsAsync(BudgetDb db)
    {
        var open = await db.PlaidSignIns.ToListAsync();
        if (open.Where(signIn => signIn.PageEnds > clock.Now).MaxBy(signIn => signIn.Started) is { } last)
            throw new BankProblem($"A Plaid page is still open for signing in, and only the keys from before can pick that up. Finish there first, or wait until {clock.AtHome(last.PageEnds):h:mm tt}.");
        foreach (var signIn in open.Where(signIn => signIn.Ends > clock.Now && signIn.ConnectionId is null && signIn.Problem is null))
        {
            var isOver = false;
            try
            {
                isOver = (await plaid.SeeAsync(await KeysAsync(db), secrets.Open(signIn.ProtectedLinkToken, "The sign-in"))).Linked.Count == 0;
            }
            catch (Exception problem) when (problem is BankProblem or SetupProblem)
            {
                log.LogWarning("A bank sign-in couldn't be looked at before changing the keys: {Problem}", problem.Message);
            }
            if (!isOver) throw new BankProblem($"A bank that was just added is still being picked up, and only the keys from before can do that. Try again in a few minutes. If nothing was added, this works after {clock.AtHome(signIn.Ends):h:mm tt}.");
        }
        db.PlaidSignIns.RemoveRange(open);
    }

    /// <summary>What lets the app in to a bank, from the database or else from the kept file. Null if neither can be opened.</summary>
    private string? TokenOf(BankConnection connection) => Open(connection) ?? vault.Read().FirstOrDefault(kept => kept.ItemId == connection.ItemId)?.Token;

    private string? Open(BankConnection connection)
    {
        try
        {
            return protector.Unprotect(connection.ProtectedSecret);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private const string CannotOpen = "This bank's connection can't be opened with this server's keys.";

    /// <summary>Makes a page at Plaid to sign in on, and returns its address. Whoever has that address can finish the sign-in, so it isn't kept.</summary>
    /// <param name="connectionId">A bank to sign in to again, or to share other accounts of. Null adds one.</param>
    public async Task<string> StartAsync(bool investments, int? connectionId)
    {
        await using var db = await databases.CreateDbContextAsync();
        var keys = await KeysAsync(db);
        var connection = connectionId is null ? null
            : await db.BankConnections.SingleOrDefaultAsync(c => c.Id == connectionId && c.Service == BankService.Plaid) ?? throw new SetupProblem("That bank isn't connected any more.");
        try
        {
            var (linkToken, page) = connection is null ? await plaid.StartAsync(keys, investments) : await plaid.RepairAsync(keys, TokenOf(connection) ?? throw new BankProblem(CannotOpen));
            // Kept before anyone signs in, so a connection that was made can't be missed.
            db.PlaidSignIns.Add(new PlaidSignIn { ProtectedLinkToken = secrets.Protect(linkToken), Started = clock.Now, ConnectionId = connectionId });
            await db.SaveChangesAsync();
            startProblem = null;
            Wake();
            changes.Announce();
            return page;
        }
        catch (BankProblem problem)
        {
            startProblem = problem.Message;
            changes.Announce();
            throw new SetupProblem(problem.Message);
        }
    }

    /// <summary>Waits until a sign-in was started, or for this long.</summary>
    public Task<bool> WaitAsync(TimeSpan most, CancellationToken stop) => wake.WaitAsync(most, stop);

    private void Wake()
    {
        lock (logged)
        {
            if (wake.CurrentCount == 0) wake.Release();
        }
    }

    /// <summary>
    /// Picks up what came of every open page. Returns how long to wait before looking again. One that goes wrong doesn't
    /// hold up the others, and none is forgotten before Plaid has forgotten it too.
    /// </summary>
    public async Task<TimeSpan> PickUpAsync(CancellationToken stop = default)
    {
        await one.WaitAsync(stop);
        var added = new List<int>();
        var isNews = false;
        try
        {
            List<PlaidSignIn> open;
            await using (var db = await databases.CreateDbContextAsync(stop)) open = await db.PlaidSignIns.AsNoTracking().ToListAsync(stop);
            // The newest first, because its 30 minutes are the ones still running.
            foreach (var signIn in open.OrderByDescending(signIn => signIn.Started))
            {
                try
                {
                    var (isChanged, connections) = await PickUpAsync(signIn, stop);
                    isNews |= isChanged;
                    added.AddRange(connections);
                }
                catch (Exception problem) when (problem is BankProblem or SetupProblem)
                {
                    if (logged.Add((signIn.Id, problem.Message))) log.LogWarning("A bank sign-in couldn't be picked up yet: {Problem}", problem.Message);
                }
                catch (Exception problem) when (!stop.IsCancellationRequested)
                {
                    if (logged.Add((signIn.Id, problem.Message))) log.LogError(problem, "A bank sign-in couldn't be picked up yet");
                }
            }
        }
        finally
        {
            one.Release();
        }
        if (isNews) changes.Announce();
        foreach (var id in added)
        {
            try
            {
                await sync.CheckAsync(id);
            }
            catch (SetupProblem problem)
            {
                // The connection is saved, and its page says why too.
                log.LogWarning("A new bank couldn't be read yet: {Problem}", problem.Message);
            }
        }

        await using var after = await databases.CreateDbContextAsync(stop);
        var newest = (await after.PlaidSignIns.Select(signIn => signIn.Started).ToListAsync(stop)).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
        return clock.Now - newest < TimeSpan.FromMinutes(45) ? TimeSpan.FromSeconds(4) : TimeSpan.FromMinutes(5);
    }

    private async Task<(bool IsChanged, List<int> Connections)> PickUpAsync(PlaidSignIn open, CancellationToken stop)
    {
        await using var db = await databases.CreateDbContextAsync(stop);
        if (await db.PlaidSignIns.FindAsync([open.Id], stop) is not { } signIn) return (false, []);
        PlaidSession seen;
        var keys = await KeysAsync(db);
        try
        {
            seen = await plaid.SeeAsync(keys, secrets.Open(signIn.ProtectedLinkToken, "The sign-in"), stop);
        }
        catch (Exception problem) when (problem is BankProblem or SetupProblem && clock.Now > signIn.Ends)
        {
            db.PlaidSignIns.Remove(signIn);
            await db.SaveChangesAsync(stop);
            return (true, []);
        }

        if (signIn.ConnectionId is { } again && seen.IsFinished)
        {
            // Signing in again keeps the connection and its token.
            db.PlaidSignIns.Remove(signIn);
            await db.SaveChangesAsync(stop);
            return (true, [again]);
        }
        if (signIn.ConnectionId is null && seen.Linked.Count > 0)
        {
            var (added, isLost, before) = (new List<int>(), false, signIn.Problem);
            foreach (var linked in seen.Linked)
            {
                PlaidAccess access;
                var from = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(linked.PublicToken)));
                try
                {
                    // Plaid hands it over only once, so first find out that it can be saved.
                    if (!keys.IsPractice) vault.CheckCanSave();
                    // The app may have stopped after keeping it and before the database had it.
                    access = unsaved.TryGetValue(linked.PublicToken, out var kept) ? kept
                        : !keys.IsPractice && vault.Read().FirstOrDefault(bank => bank.From == from) is { Token: { } token } found ? new(token, found.ItemId)
                        : unsaved[linked.PublicToken] = await plaid.ExchangeAsync(keys, linked.PublicToken, stop);
                }
                catch (PlaidRefusal problem) when (problem.Code == "INVALID_PUBLIC_TOKEN")
                {
                    isLost = true;
                    signIn.Problem = $"{linked.Bank ?? "The bank"}: {problem.Message}";
                    await db.SaveChangesAsync(stop);
                    continue;
                }
                if (!keys.IsPractice) vault.Keep(new(access.ItemId, access.Token, linked.Bank, from));
                var isNew = !await db.BankConnections.AnyAsync(c => c.ItemId == access.ItemId, stop);
                var connection = New(access.ItemId, access.Token, linked.Bank);
                if (isNew) db.BankConnections.Add(connection);
                // Together, so stopping in between can't leave the sign-in behind to be tried again.
                if (linked == seen.Linked[^1] && !isLost) db.PlaidSignIns.Remove(signIn);
                await db.SaveChangesAsync(stop);
                unsaved.TryRemove(linked.PublicToken, out _);
                if (isNew) added.Add(connection.Id);
            }
            if (added.Count > 0) log.LogInformation("Added a bank");
            if (clock.Now > signIn.Ends) await ForgetAsync(db, signIn, stop);
            return (added.Count > 0 || signIn.Problem != before, added);
        }
        if (clock.Now > signIn.Ends)
        {
            await ForgetAsync(db, signIn, stop);
            return (true, []);
        }
        if (signIn.IsLeft == seen.IsLeft && (seen.Problem is null || signIn.Problem == seen.Problem)) return (false, []);
        (signIn.IsLeft, signIn.Problem) = (seen.IsLeft, seen.Problem);
        await db.SaveChangesAsync(stop);
        return (true, []);
    }

    private static async Task ForgetAsync(BudgetDb db, PlaidSignIn signIn, CancellationToken stop)
    {
        if (db.Entry(signIn).State == EntityState.Detached) return;
        db.PlaidSignIns.Remove(signIn);
        await db.SaveChangesAsync(stop);
    }

    private BankConnection New(string itemId, string token, string? bank) => new()
    {
        Service = BankService.Plaid, ItemId = itemId, ProtectedSecret = protector.Protect(token), BankNames = bank, Added = clock.Now, IsCollecting = true,
    };

    /// <summary>
    /// Uses the banks from before the database was emptied. That takes none of the trial's connections. Returns what is
    /// wrong with the ones that don't work, if others do.
    /// </summary>
    public async Task<string?> UseKeptAsync()
    {
        var (added, problems) = (new List<int>(), new List<string>());
        await OneAtATimeAsync(async () =>
        {
            await using var db = await databases.CreateDbContextAsync();
            var keys = await KeysAsync(db);
            if (keys.IsPractice) throw new BankProblem("End practice first. That erases the made-up banks.");
            var here = await db.BankConnections.Select(c => c.ItemId).ToListAsync();
            var unknown = new List<KeptBank>();
            foreach (var kept in vault.Read().Where(bank => bank is { Token: not null, IsEnded: false } && !here.Contains(bank.ItemId)))
            {
                var name = kept.Bank ?? "One bank";
                try
                {
                    await plaid.ItemAsync(keys, kept.Token!);
                }
                catch (PlaidRefusal problem) when (problem.Code == "ITEM_NOT_FOUND")
                {
                    vault.Keep(kept with { IsEnded = true });
                    problems.Add($"{name} was ended at Plaid, so it has to be added again.");
                    continue;
                }
                catch (BankProblem problem)
                {
                    if (problem is PlaidRefusal { Code: "INVALID_ACCESS_TOKEN" }) unknown.Add(kept);
                    problems.Add($"{name}: {problem.Message}");
                    continue;
                }
                var connection = db.BankConnections.Add(New(kept.ItemId, kept.Token!, kept.Bank)).Entity;
                await db.SaveChangesAsync();
                added.Add(connection.Id);
            }
            // The keys open others, so it isn't the keys. Without that, the right keys may still open these.
            if (added.Count > 0) foreach (var kept in unknown) vault.Keep(kept with { IsEnded = true });
            if (added.Count == 0 && problems.Count > 0) throw new BankProblem(string.Join(" ", problems));
        });
        foreach (var id in added)
        {
            try
            {
                await sync.CheckAsync(id);
            }
            catch (SetupProblem problem)
            {
                // The page says why next to its name.
                log.LogWarning("A bank that was used again couldn't be read yet: {Problem}", problem.Message);
            }
        }
        return problems.Count == 0 ? null : string.Join(" ", problems);
    }

    /// <summary>Ends a connection for good. What was brought in stays.</summary>
    public Task DisconnectAsync(int connectionId) => OneAtATimeAsync(async () =>
    {
        await using var db = await databases.CreateDbContextAsync();
        var connection = await db.BankConnections.SingleOrDefaultAsync(c => c.Id == connectionId && c.Service == BankService.Plaid);
        if (connection is null) return;
        var keys = await KeysAsync(db);
        var token = TokenOf(connection) ?? throw new BankProblem($"{CannotOpen} So Plaid can't be told to end it.");
        try
        {
            await plaid.RemoveAsync(keys, token);
        }
        // Already ended there.
        catch (PlaidRefusal problem) when (problem.Code is "ITEM_NOT_FOUND") { }
        if (!keys.IsPractice) vault.Keep(new(connection.ItemId!, null, connection.BankNames));
        await sync.ForgetAsync(connectionId);
    });

    /// <summary>Takes a bank out of the app without telling Plaid, for when Plaid can't be told. What lets the app in stays in the kept file.</summary>
    public Task RemoveHereAsync(int connectionId) => OneAtATimeAsync(async () =>
    {
        await using var db = await databases.CreateDbContextAsync();
        var connection = await db.BankConnections.SingleOrDefaultAsync(c => c.Id == connectionId && c.Service == BankService.Plaid);
        if (connection is null) return;
        var isPractice = await db.PlaidClients.AnyAsync(client => client.IsPractice);
        if (!isPractice && vault.Read().All(kept => kept.ItemId != connection.ItemId)) vault.Keep(new(connection.ItemId!, Open(connection), connection.BankNames));
        await sync.ForgetAsync(connectionId);
    });

    /// <summary>
    /// Ends practice. Everything in the budget came from made-up banks then, so all of it goes. Logins, email and Google
    /// stay as they are. A backup is made first.
    /// </summary>
    public Task EndPracticeAsync() => OneAtATimeAsync(async () =>
    {
        await using var db = await databases.CreateDbContextAsync();
        if (await db.PlaidClients.SingleOrDefaultAsync() is not { IsPractice: true } || await db.BankConnections.AnyAsync(c => c.Service != BankService.Plaid))
            throw new BankProblem("This isn't practice, so nothing was erased.");
        await backups.RunAsync();
        await sync.WithoutChecksAsync(async () =>
        {
            Type[] stays = [typeof(EmailConnection), typeof(GoogleClient), typeof(DriveConnection), typeof(RecoveryKey), typeof(Invite), typeof(ProfilePicture)];
            var tables = db.Model.GetEntityTypes().Where(type => type.ClrType.Assembly == typeof(BudgetDb).Assembly && !stays.Contains(type.ClrType))
                .Select(type => type.GetTableName()).OfType<string>().Distinct().ToList();
            await db.Database.OpenConnectionAsync();
            // Everything that points to something else goes with it, so the order doesn't matter.
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = 0");
            try
            {
                await using var all = await db.Database.BeginTransactionAsync();
#pragma warning disable EF1002 // The names come from the model.
                foreach (var table in tables) await db.Database.ExecuteSqlRawAsync($"DELETE FROM \"{table}\"");
#pragma warning restore EF1002
                await all.CommitAsync();
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = 1");
                await db.Database.CloseConnectionAsync();
            }
        });
        log.LogInformation("Ended practice and erased the made-up budget");
    });

    private Task<PlaidKeys> KeysAsync(BudgetDb db) => KeysAsync(db, secrets);

    /// <summary>The keys, for whoever reads a bank.</summary>
    public static async Task<PlaidKeys> KeysAsync(BudgetDb db, Secrets secrets)
    {
        var client = await db.PlaidClients.AsNoTracking().SingleOrDefaultAsync() ?? throw new SetupProblem("Add your Plaid keys first, under Setup, Bank and accounts.");
        try
        {
            return new(client.ClientId, secrets.Open(client.ProtectedSecret, "The Plaid secret"), client.IsPractice);
        }
        catch (SetupProblem)
        {
            throw new SetupProblem("The saved Plaid secret can't be opened any more. Change the keys under Setup, Bank and accounts.");
        }
    }

    private async Task OneAtATimeAsync(Func<Task> work)
    {
        await one.WaitAsync();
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
}

/// <summary>Picks up finished sign-ins in the background, so closing the page or restarting the app can't lose one.</summary>
public class PlaidPickUp(PlaidBanks banks, ILogger<PlaidPickUp> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            var wait = TimeSpan.FromSeconds(30);
            try
            {
                wait = await banks.PickUpAsync(stopping);
            }
            catch (Exception problem) when (!stopping.IsCancellationRequested)
            {
                log.LogError(problem, "Bank sign-ins couldn't be looked for");
            }
            await banks.WaitAsync(wait, stopping);
        }
    }
}

public static class PlaidPages
{
    /// <summary>Opens Plaid's page in the tab the form was sent from, so no browser blocks it.</summary>
    public static void MapPlaid(this WebApplication app) => app.MapPost("/setup/bank/sign-in", async ([Microsoft.AspNetCore.Mvc.FromForm] string? kind,
        [Microsoft.AspNetCore.Mvc.FromForm] int? connection, PlaidBanks banks, HttpContext http) =>
    {
        try
        {
            var page = await banks.StartAsync(kind == "investments", connection);
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            http.Response.Headers.CacheControl = "no-store";
            return Results.Redirect(page);
        }
        catch (SetupProblem)
        {
            // The page says why.
            return Results.LocalRedirect("/setup/bank");
        }
    });
}
