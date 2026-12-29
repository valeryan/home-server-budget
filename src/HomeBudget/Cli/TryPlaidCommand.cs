using HomeBudget.Bank;
using HomeBudget.Budgeting;

namespace HomeBudget.Cli;

/// <summary>
/// Connects a real bank through Plaid and says what Plaid can read there: <c>dotnet HomeBudget.dll try-plaid bank</c>.
/// It never touches the budget. What it says about a bank has no amounts, names or numbers, so that part can be shared.
/// </summary>
public static class TryPlaidCommand
{
    public const string Name = "try-plaid";

    private static readonly TimeSpan Usual = TimeSpan.FromSeconds(5);

    /// <summary>How often to ask: for half an hour, which is as long as the page works, and for five minutes.</summary>
    private const int TimesForSignIn = 360, TimesForHistory = 60;

    /// <summary>Plaid can start with about a month of investment history and add the rest later, without saying so.</summary>
    private const int DaysAtFirst = 35;

    private static readonly IReadOnlySet<string> Useful = new HashSet<string> { "transactions", "investments", "liabilities" };

    /// <param name="read">Asks for something secret. Tests answer it themselves.</param>
    /// <param name="pause">How long to wait before asking Plaid again.</param>
    public static async Task<int> RunAsync(IServiceProvider services, string[] args, Func<string, string>? read = null, TimeSpan? pause = null)
    {
        if (args is not (["bank" or "investments" or "check" or "keys"] or ["find", _, ..]))
        {
            Console.Error.WriteLine($"""
                Usage: {Name} find NAME     says whether Plaid knows a bank, without connecting it
                       {Name} bank          connects a bank, credit union or card
                       {Name} investments   connects a 401k, HSA or other investments
                       {Name} check         reads the ones that are connected again
                       {Name} keys          changes the keys, and keeps what is connected
                """);
            return 1;
        }

        var between = pause ?? Usual;
        var (plaid, file, time) = (services.GetRequiredService<Plaid>(), services.GetRequiredService<PlaidTryoutFile>(), services.GetRequiredService<TimeProvider>());
        try
        {
            using var only = file.Lock();
            var tryout = file.Read();
            if (tryout is null && args[0] == "check") throw new BankProblem($"Nothing is connected yet. Run \"{Name} bank\" first.");
            if (tryout is null || args[0] == "keys")
            {
                Console.WriteLine("Copy these from https://dashboard.plaid.com/developers/keys. You won't see them as you paste, and they're kept encrypted on this server.");
                var ask = read ?? CreateUserCommand.ReadPassword;
                var keys = new PlaidKeys(ask("Client ID: ").Trim(), ask(plaid.IsTest ? "Sandbox secret: " : "Production secret: ").Trim());
                tryout = tryout is null ? new(keys, [], []) : tryout with { Keys = keys };
                if (args[0] == "keys")
                {
                    file.Save(tryout);
                    Console.WriteLine("Saved.");
                    return 0;
                }
            }
            if (args[0] == "find") return await FindAsync(plaid, file, tryout, string.Join(' ', args[1..]));

            // A sign-in that was finished after an earlier run stopped waiting. Then this run doesn't use up another connection.
            var before = tryout.Banks.Count;
            await PickUpAsync(plaid, file, tryout, time);
            if (args[0] != "check")
            {
                if (tryout.Banks.Count > before) Console.WriteLine($"That was from an earlier page, so no new one was made. To connect another, run \"{Name} {args[0]}\" again.");
                else if (!await ConnectAsync(plaid, file, tryout, args[0] == "bank" ? PlaidKind.Bank : PlaidKind.Investments, time, between)) return 1;
            }
            if (tryout.Banks.Count == 0) throw new BankProblem($"Nothing is connected yet. Run \"{Name} bank\" first.");

            Console.WriteLine();
            Console.WriteLine("---- From here on there are no amounts, names or numbers, so you can share it ----");
            var today = services.GetRequiredService<HomeClock>().Today;
            var isFine = true;
            foreach (var bank in tryout.Banks)
            {
                Console.WriteLine();
                Console.WriteLine(bank.Bank ?? "A bank without a name");
                try
                {
                    await ReportAsync(plaid, tryout.Keys, bank, today, between);
                }
                catch (BankProblem problem)
                {
                    Console.WriteLine($"  Couldn't be read. {problem.Message}");
                    isFine = false;
                }
            }
            return isFine ? 0 : 1;
        }
        catch (Exception problem) when (problem is BankProblem or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(problem.Message);
            return 1;
        }
    }

    private static async Task<int> FindAsync(Plaid plaid, PlaidTryoutFile file, PlaidTryout tryout, string name)
    {
        var found = await plaid.FindAsync(tryout.Keys, name);
        // The keys work, so nobody has to paste them again.
        file.Save(tryout);
        if (found.Count == 0) Console.WriteLine($"Plaid doesn't know a bank called {name}.");
        foreach (var bank in found)
            Console.WriteLine($"{bank.Name}: {(!bank.CanConnect ? "can't be connected any more" : bank.Products.Where(Useful.Contains).Order().ToList() is { Count: > 0 } can ? string.Join(", ", can) : "nothing this app needs")}");
        return found.Count == 0 ? 1 : 0;
    }

    /// <summary>Whether something was connected.</summary>
    private static async Task<bool> ConnectAsync(Plaid plaid, PlaidTryoutFile file, PlaidTryout tryout, PlaidKind kind, TimeProvider time, TimeSpan between)
    {
        var before = tryout.Banks.Count;
        var (linkToken, page) = await plaid.StartAsync(tryout.Keys, kind);
        // Kept before anyone signs in, so a connection that was made can't be lost.
        tryout.SignIns.Add(new(linkToken, kind, time.GetUtcNow()));
        file.Save(tryout);

        if (tryout.Banks.Count > 0)
            Console.WriteLine($"Already connected: {string.Join(", ", tryout.Banks.Select(bank => bank.Bank ?? "a bank without a name"))}. Don't connect one of these again.");
        Console.WriteLine($"""
            Open this page, sign in, and share every account you want to use. Keep the address to yourself:

              {page}

            {(plaid.IsTest ? "These banks are made up, so this doesn't use up a connection." : "Each bank you connect uses one of the trial's 10 connections for good.")} The page works for 30 minutes.
            Keep this window open. It's waiting for you to finish there.
            """);
        for (var times = 0; times < TimesForSignIn; times++)
        {
            await Task.Delay(between);
            try
            {
                var left = await PickUpAsync(plaid, file, tryout, time);
                if (tryout.Banks.Count > before) return true;
                if (tryout.SignIns.Any(signIn => signIn.LinkToken == linkToken) && !left.ContainsKey(linkToken)) continue;
                if (left.GetValueOrDefault(linkToken) is { } problem) Console.Error.WriteLine(problem);
                Console.Error.WriteLine($"No bank was connected. Run \"{Name} {(kind == PlaidKind.Bank ? "bank" : "investments")}\" again for a new page.");
                return false;
            }
            // The internet can drop for a moment in half an hour.
            catch (BankProblem outage) when (outage is not PlaidRefusal) { }
        }
        Console.Error.WriteLine($"Stopped waiting. If you do finish there, run \"{Name} check\" within 30 minutes, or the connection is lost.");
        return false;
    }

    /// <summary>Keeps what someone connected on any of Plaid's pages. Returns the pages that someone left without connecting anything, with what went wrong.</summary>
    private static async Task<Dictionary<string, string?>> PickUpAsync(Plaid plaid, PlaidTryoutFile file, PlaidTryout tryout, TimeProvider time)
    {
        var left = new Dictionary<string, string?>();
        foreach (var open in tryout.SignIns.ToList())
        {
            PlaidSignIn signIn;
            try
            {
                signIn = await plaid.SeeAsync(tryout.Keys, open.LinkToken);
            }
            // Only this says the page itself is gone. With anything else, such as wrong keys, there may still be a connection to pick up.
            catch (PlaidRefusal problem) when (problem.Code == "INVALID_LINK_TOKEN")
            {
                Forget(file, tryout, open);
                continue;
            }

            foreach (var linked in signIn.Linked)
            {
                try
                {
                    var access = await plaid.ExchangeAsync(tryout.Keys, linked.PublicToken);
                    // The same one again, if the last run stopped halfway.
                    tryout.Banks.RemoveAll(bank => bank.ItemId == access.ItemId);
                    tryout.Banks.Add(new(access.Token, access.ItemId, linked.Institution, open.Kind));
                    file.Save(tryout);
                    Console.WriteLine($"Connected {linked.Institution ?? "the bank"}.");
                }
                catch (PlaidRefusal problem) when (problem.Code == "INVALID_PUBLIC_TOKEN")
                {
                    Console.Error.WriteLine($"{linked.Institution ?? "A bank"}: {problem.Message}");
                }
            }
            if (signIn is { IsOver: true, Linked.Count: 0 }) left[open.LinkToken] = signIn.Problem;
            // Someone who left can still go back to the page.
            if (signIn.Linked.Count > 0 || open.IsOver(time.GetUtcNow())) Forget(file, tryout, open);
        }
        return left;
    }

    private static void Forget(PlaidTryoutFile file, PlaidTryout tryout, OpenSignIn open)
    {
        tryout.SignIns.Remove(open);
        file.Save(tryout);
    }

    private static async Task ReportAsync(Plaid plaid, PlaidKeys keys, TriedBank bank, DateOnly today, TimeSpan between)
    {
        var (sent, moved) = bank.Kind == PlaidKind.Bank
            ? (await ReadHistoryAsync(plaid, keys, bank, between), (IReadOnlyList<PlaidInvestment>)[])
            : ([], await ReadInvestmentsAsync(plaid, keys, bank, today, between));
        // Asked for last, because the balances are only as new as the last thing Plaid read.
        foreach (var account in await plaid.AccountsAsync(keys, bank.AccessToken))
        {
            foreach (var line in Describe(account, [.. sent.Where(one => one.AccountId == account.Id).Select(one => one.Transaction)], [.. moved.Where(one => one.AccountId == account.Id)]))
                Console.WriteLine($"  {line}");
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

    private static async Task<IReadOnlyList<PlaidInvestment>> ReadInvestmentsAsync(Plaid plaid, PlaidKeys keys, TriedBank bank, DateOnly today, TimeSpan between)
    {
        for (var times = 0; ; times++)
        {
            try
            {
                var sent = await plaid.ReadInvestmentsAsync(keys, bank.AccessToken, today.AddYears(-2).AddDays(1), today);
                if (sent.Any(one => one.Date < today.AddDays(-DaysAtFirst))) return sent;
                if (times >= TimesForHistory)
                {
                    Console.WriteLine($"  Nothing older than a month arrived. Plaid may still be collecting it, so run \"{Name} check\" later.");
                    return sent;
                }
            }
            catch (PlaidRefusal problem) when (problem.Code == "PRODUCT_NOT_READY" && times < TimesForHistory) { }
            if (times == 0) Console.WriteLine("  Waiting for Plaid to collect the history. This can take a few minutes.");
            await Task.Delay(between);
        }
    }

    /// <summary>What one account sends, without the name it has at the bank, because that can hold a person's name or a number.</summary>
    public static IEnumerable<string> Describe(PlaidAccount account, IReadOnlyList<BankFeedTransaction> sent, IReadOnlyList<PlaidInvestment> moved)
    {
        yield return $"{(account.Subtype is null ? account.Type : $"{account.Subtype} ({account.Type})")}: {(account.Balance is null ? "no balance" : "has a balance")}";
        var days = sent.Select(one => one.Date).Concat(moved.Select(one => one.Date)).ToList();
        if (days.Count == 0)
        {
            yield return "  No transactions.";
            yield break;
        }
        var pending = sent.Count(one => one.IsPending);
        yield return $"  {days.Count} transactions from {days.Min():MMM d, yyyy} to {days.Max():MMM d, yyyy}{(pending == 0 ? "" : $", {pending} of them pending")}.";
        // Which way a kind goes decides how it has to be read, and banks don't agree on that.
        foreach (var kind in moved.GroupBy(one => one.Kind).OrderByDescending(kind => kind.Count()).ThenBy(kind => kind.Key, StringComparer.Ordinal))
            yield return $"  {kind.Key}: {kind.Count(one => one.Amount > 0)} above zero, {kind.Count(one => one.Amount < 0)} below, {kind.Count(one => one.Amount == 0)} zero, {kind.Count(one => one.Amount is null)} without an amount";
    }
}
