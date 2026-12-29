using HomeBudget.Bank;
using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Rules;
using HomeBudget.Spending;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Cli;

/// <summary>
/// Connects a real bank through Plaid and says how what it sends compares with what the app already has:
/// <c>dotnet HomeBudget.dll try-plaid bank</c>. It never changes the budget. What it prints has no amounts, payees or
/// keys, so it can be shared.
/// </summary>
public static class TryPlaidCommand
{
    public const string Name = "try-plaid";

    private static readonly TimeSpan Usual = TimeSpan.FromSeconds(5);

    /// <summary>How often to ask: for half an hour, which is as long as the page works, and for five minutes.</summary>
    private const int TimesForSignIn = 360, TimesForHistory = 60;

    /// <param name="read">Asks for something secret. Tests answer it themselves.</param>
    /// <param name="pause">How long to wait before asking Plaid again.</param>
    public static async Task<int> RunAsync(IServiceProvider services, string[] args, Func<string, string>? read = null, TimeSpan? pause = null)
    {
        if (args is not ["bank" or "investments" or "check" or "keys"])
        {
            Console.Error.WriteLine($"""
                Usage: {Name} bank          connects a bank or credit union
                       {Name} investments   connects a 401k, HSA or other investments
                       {Name} check         reads the ones that are connected again
                       {Name} keys          changes the keys, and keeps what is connected
                """);
            return 1;
        }

        var between = pause ?? Usual;
        var (plaid, file) = (services.GetRequiredService<Plaid>(), services.GetRequiredService<PlaidTryoutFile>());
        try
        {
            var tryout = file.Read();
            if (tryout is null && args[0] == "check") throw new BankProblem($"Nothing is connected yet. Run \"{Name} bank\" first.");
            if (tryout is null || args[0] == "keys")
            {
                Console.WriteLine("Copy these from https://dashboard.plaid.com/developers/keys. You won't see them as you paste, and they're kept encrypted on this server.");
                var ask = read ?? CreateUserCommand.ReadPassword;
                var keys = new PlaidKeys(ask("Client ID: ").Trim(), ask(plaid.IsTest ? "Sandbox secret: " : "Production secret: ").Trim());
                tryout = tryout is null ? new(keys, []) : tryout with { Keys = keys };
                if (args[0] == "keys")
                {
                    file.Save(tryout);
                    Console.WriteLine("Saved.");
                    return 0;
                }
            }

            // A sign-in that was finished after the last run stopped waiting.
            if (tryout.LinkToken is not null)
            {
                try
                {
                    tryout = await PickUpAsync(plaid, file, tryout) ?? tryout;
                }
                catch (PlaidRefusal)
                {
                    // That page is long gone. What was connected before still works.
                    tryout = Forget(file, tryout);
                }
            }
            if (args[0] != "check")
            {
                if (await ConnectAsync(plaid, file, tryout, args[0] == "bank" ? PlaidKind.Bank : PlaidKind.Investments, between) is not { } connected) return 1;
                tryout = connected;
            }
            if (tryout.Banks.Count == 0) throw new BankProblem($"Nothing is connected yet. Run \"{Name} bank\" first.");

            var data = await LoadAsync(services);
            var today = services.GetRequiredService<HomeClock>().Today;
            var isFine = true;
            foreach (var bank in tryout.Banks)
            {
                Console.WriteLine();
                Console.WriteLine(bank.Bank ?? "A bank without a name");
                try
                {
                    await ReportAsync(plaid, tryout.Keys, bank, data, today, between);
                }
                catch (BankProblem problem)
                {
                    Console.WriteLine($"  Couldn't be read. {problem.Message}");
                    isFine = false;
                }
            }
            Console.WriteLine();
            Console.WriteLine("Your budget wasn't changed. There are no amounts or payees above, so you can share it.");
            return isFine ? 0 : 1;
        }
        catch (Exception problem) when (problem is BankProblem or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(problem.Message);
            return 1;
        }
    }

    private static async Task<PlaidTryout?> ConnectAsync(Plaid plaid, PlaidTryoutFile file, PlaidTryout tryout, PlaidKind kind, TimeSpan between)
    {
        var before = tryout.Banks.Count;
        var (linkToken, page) = await plaid.StartAsync(tryout.Keys, kind);
        // Kept before anyone signs in, so a connection that was made can't be lost.
        tryout = tryout with { LinkToken = linkToken, LinkKind = kind };
        file.Save(tryout);

        if (tryout.Banks.Count > 0)
            Console.WriteLine($"Already connected: {string.Join(", ", tryout.Banks.Select(bank => bank.Bank ?? "a bank without a name"))}. Don't connect one of these again.");
        Console.WriteLine($"""
            Open this page, sign in, and share every account you want to use:

              {page}

            Each bank you connect uses one of the trial's 10 connections for good. The page works for 30 minutes.
            Waiting for you to finish there.
            """);
        for (var times = 0; times < TimesForSignIn; times++)
        {
            await Task.Delay(between);
            try
            {
                if (await PickUpAsync(plaid, file, tryout) is not { } done) continue;
                if (done.Banks.Count > before) return done;
                Console.Error.WriteLine($"No bank was connected. Run \"{Name} {(kind == PlaidKind.Bank ? "bank" : "investments")}\" again for a new page.");
                return null;
            }
            // The connection can drop for a moment in half an hour.
            catch (BankProblem problem) when (problem is not PlaidRefusal) { }
        }
        Console.Error.WriteLine($"Stopped waiting. If you do finish there, run \"{Name} check\" right away.");
        return null;
    }

    /// <summary>Keeps what someone connected on Plaid's page. Null if they aren't done.</summary>
    private static async Task<PlaidTryout?> PickUpAsync(Plaid plaid, PlaidTryoutFile file, PlaidTryout tryout)
    {
        var signIn = await plaid.SeeAsync(tryout.Keys, tryout.LinkToken!);
        if (signIn.Linked.Count == 0)
        {
            if (!signIn.IsOver) return null;
            if (signIn.Problem is not null) Console.Error.WriteLine(signIn.Problem);
            return Forget(file, tryout);
        }

        foreach (var linked in signIn.Linked)
        {
            tryout.Banks.Add(new(await plaid.ExchangeAsync(tryout.Keys, linked.PublicToken), linked.Institution, tryout.LinkKind));
            file.Save(tryout);
        }
        Console.WriteLine($"Connected {string.Join(" and ", signIn.Linked.Select(linked => linked.Institution ?? "the bank"))}.");
        return Forget(file, tryout);
    }

    /// <summary>Done with that page.</summary>
    private static PlaidTryout Forget(PlaidTryoutFile file, PlaidTryout tryout)
    {
        tryout = tryout with { LinkToken = null };
        file.Save(tryout);
        return tryout;
    }

    private static async Task<SpendingData> LoadAsync(IServiceProvider services)
    {
        await using var db = await services.GetRequiredService<IDbContextFactory<BudgetDb>>().CreateDbContextAsync();
        return await SpendingData.LoadAsync(db);
    }

    private static async Task ReportAsync(Plaid plaid, PlaidKeys keys, TriedBank bank, SpendingData data, DateOnly today, TimeSpan between)
    {
        var sent = bank.Kind == PlaidKind.Bank
            ? await ReadHistoryAsync(plaid, keys, bank, between)
            : await plaid.ReadInvestmentsAsync(keys, bank.AccessToken, today.AddYears(-2).AddDays(1), today);
        // Asked for last, because the balances are only as new as the last thing Plaid read.
        foreach (var account in await plaid.AccountsAsync(keys, bank.AccessToken))
        {
            var here = sent.Where(one => one.AccountId == account.Id).ToList();
            foreach (var line in Describe(account, here, data)) Console.WriteLine($"  {line}");
        }
    }

    private static async Task<IReadOnlyList<PlaidTransaction>> ReadHistoryAsync(Plaid plaid, PlaidKeys keys, TriedBank bank, TimeSpan between)
    {
        for (var times = 0; ; times++)
        {
            var update = await plaid.ReadAsync(keys, bank.AccessToken, null);
            if (update.IsComplete) return update.Sent;
            if (times >= TimesForHistory)
            {
                Console.WriteLine($"  Plaid is still collecting older history, so this isn't everything. Run \"{Name} check\" later.");
                return update.Sent;
            }
            if (times == 0) Console.WriteLine("  Waiting for Plaid to collect the history. This can take a few minutes.");
            await Task.Delay(between);
        }
    }

    /// <summary>What one account sends, and how it compares with the app's account that it looks like.</summary>
    public static IEnumerable<string> Describe(PlaidAccount account, IReadOnlyList<PlaidTransaction> sent, SpendingData data)
    {
        yield return $"{account.Name}{(account.LastDigits is null ? "" : $" ending in {account.LastDigits}")} ({account.Type}{(account.Subtype is null ? "" : $", {account.Subtype}")})";
        if (account.Balance is null) yield return "  No balance.";
        if (sent.Count == 0)
        {
            yield return "  No transactions.";
        }
        else
        {
            var pending = sent.Count(one => one.Transaction.IsPending);
            yield return $"  {sent.Count} transactions back to {sent.Min(one => one.Transaction.Date):MMM d, yyyy}{(pending == 0 ? "" : $", {pending} of them pending")}.";
            if (sent.Any(one => one.Kind is not null))
                yield return $"  Kinds: {string.Join(", ", sent.GroupBy(one => one.Kind ?? "none").OrderByDescending(kind => kind.Count()).Select(kind => $"{kind.Key} {kind.Count()}"))}.";
        }

        if (LooksLike(account, sent, data) is not { } ours)
        {
            yield return "  Doesn't look like any account in the app.";
            yield break;
        }
        yield return $"  Looks like {ours.Account!.Name} in the app.{(account.Balance is null ? "" : account.Balance == ours.Balance ? " Same balance." : " The balances differ, which can just mean one is newer.")}";
        if (sent.Count == 0) yield break;

        var had = data.Bank.Where(b => b.BankAccountId == ours.Id && !b.IsPending).ToList();
        var posted = sent.Select(one => one.Transaction).Where(one => !one.IsPending).ToList();
        if (had.Count == 0 || posted.Count == 0) yield break;
        var pairs = HistoryMatch.Pair(had, posted);
        // Only the days both have. Before that one of them has nothing to compare with.
        var (from, to) = (Later(had.Min(b => b.Date), posted.Min(one => one.Date)), Earlier(had.Max(b => b.Date), posted.Max(one => one.Date)));
        var (hadPaired, sentPaired) = (pairs.Select(pair => pair.Had).ToHashSet(), pairs.Select(pair => pair.Sent.Id).ToHashSet());
        yield return $"  From {from:MMM d} to {to:MMM d, yyyy}: {pairs.Count} are in both, {had.Count(b => b.Date >= from && b.Date <= to && !hadPaired.Contains(b))} only in the app, "
            + $"{posted.Count(one => one.Date >= from && one.Date <= to && !sentPaired.Contains(one.Id))} only from Plaid.";
        if (pairs.Count == 0) yield break;
        yield return $"  {pairs.Count(pair => pair.Had.Date == pair.Sent.Date)} of those have the same day, and {pairs.Count(pair => RuleText.Clean(pair.Had.Description) == RuleText.Clean(pair.Sent.Description))} the same wording.";

        var used = data.Rules.Select(rule => (Rule: rule, Fits: pairs.Where(pair => Matcher.Fits(rule, pair.Had)).ToList())).Where(rule => rule.Fits.Count > 0).ToList();
        if (used.Count > 0)
            yield return $"  {used.Count(rule => rule.Fits.All(pair => Matcher.Fits(rule.Rule, Reworded(pair.Had, pair.Sent))))} of {used.Count} rules used here still fit what Plaid writes.";
    }

    /// <summary>The app's account it most likely is: the same last digits, or else the one with the most in common.</summary>
    private static BankAccount? LooksLike(PlaidAccount account, IReadOnlyList<PlaidTransaction> sent, SpendingData data)
    {
        var all = data.Accounts.Select(a => a.BankAccount).OfType<BankAccount>().ToList();
        if (account.LastDigits is { Length: >= 3 } digits && all.Where(a => a.LastDigits is { } ours && (ours.EndsWith(digits, StringComparison.Ordinal) || digits.EndsWith(ours, StringComparison.Ordinal))).ToList() is [var same]) return same;
        // A few can agree by chance, so it takes more than half of what the app has.
        return all.Select(a => (Account: a, Had: data.Bank.Where(b => b.BankAccountId == a.Id && !b.IsPending).ToList()))
            .Select(a => (a.Account, a.Had, Pairs: HistoryMatch.Pair(a.Had, sent.Select(one => one.Transaction)).Count))
            .Where(a => a.Pairs * 2 > a.Had.Count).OrderByDescending(a => a.Pairs).FirstOrDefault().Account;
    }

    private static BankTransaction Reworded(BankTransaction had, BankFeedTransaction sent) => new()
    {
        ExternalId = sent.Id, BankAccount = had.BankAccount, BankAccountId = had.BankAccountId, Date = sent.Date, Amount = sent.Amount, Description = sent.Description, Payee = sent.Payee,
    };

    private static DateOnly Later(DateOnly one, DateOnly other) => one > other ? one : other;
    private static DateOnly Earlier(DateOnly one, DateOnly other) => one < other ? one : other;
}
