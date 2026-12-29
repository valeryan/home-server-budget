using System.Security.Cryptography;
using HomeBudget.Backups;
using HomeBudget.Bank;
using HomeBudget.Budgeting;
using HomeBudget.Connections;
using HomeBudget.Data;
using HomeBudget.Setup;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Cli;

/// <summary>
/// Takes over the Plaid keys and bank connections of another copy of this app: <c>dotnet HomeBudget.dll take-banks FOLDER</c>.
/// FOLDER is that copy's data folder. It's only read, so it can be mounted read-only. Neither copy may be running.
/// The secrets go from one encryption key to the other in memory, and nothing prints them.
/// </summary>
public static class TakeBanksCommand
{
    public const string Name = "take-banks";

    public static async Task<int> RunAsync(IServiceProvider services, string[] args)
    {
        if (args is not [var folder] || !File.Exists(Path.Combine(folder, "budget.db")) || !Directory.Exists(Path.Combine(folder, "keys")))
        {
            Console.Error.WriteLine($"Usage: {Name} FOLDER\nFOLDER is the data folder of the other copy, with its budget.db and keys.");
            return 1;
        }
        try
        {
            Console.WriteLine(await TakeAsync(services, folder));
            return 0;
        }
        catch (Exception problem) when (problem is SetupProblem or BankProblem)
        {
            Console.Error.WriteLine($"Nothing was taken over. {problem.Message}");
            return 1;
        }
        catch (Exception problem) when (problem is CryptographicException or SqliteException or IOException or UnauthorizedAccessException)
        {
            // Its own message could quote what was read.
            Console.Error.WriteLine($"Nothing was taken over, because the other copy couldn't be read. ({problem.GetType().Name})");
            return 1;
        }
    }

    private static async Task<string> TakeAsync(IServiceProvider services, string folder)
    {
        var (keys, banks) = await ReadAsync(services, folder);
        await using var db = await services.GetRequiredService<IDbContextFactory<BudgetDb>>().CreateDbContextAsync();
        var client = await db.PlaidClients.SingleOrDefaultAsync();
        if (client is { IsPractice: true }) throw new SetupProblem("This app is in practice. End that first, under Setup, Bank and accounts.");
        if (client is not null && client.ClientId != keys.ClientId) throw new SetupProblem("This app already uses the keys of another Plaid account.");

        var plaid = services.GetRequiredService<Plaid>();
        await plaid.CheckAsync(keys);
        var (usable, working) = (banks.Where(bank => bank is { Token: not null, IsEnded: false }).ToList(), 0);
        foreach (var bank in usable)
        {
            try
            {
                await plaid.ItemAsync(keys, bank.Token!);
                working++;
            }
            catch (PlaidRefusal)
            {
                // It still comes along, because the bank page can say more about it.
            }
        }

        // The connections first. They can't be typed in again, and the keys can.
        var vault = services.GetRequiredService<PlaidVault>();
        foreach (var bank in banks) vault.Keep(bank);
        client ??= db.PlaidClients.Add(new PlaidClient { ClientId = keys.ClientId, ProtectedSecret = "" }).Entity;
        client.ProtectedSecret = services.GetRequiredService<Secrets>().Protect(keys.Secret);
        await db.SaveChangesAsync();
        return $"Took over the Plaid keys and {usable.Count} banks. Plaid answers for {working} of them, and no new connection was used.\n"
            + "Start this app and press \"Use them again\" under Setup, Bank and accounts. Don't start the other copy again.";
    }

    private static async Task<(PlaidKeys Keys, List<KeptBank> Banks)> ReadAsync(IServiceProvider services, string folder)
    {
        var protection = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(folder, "keys")), builder => builder.SetApplicationName("HomeBudget").DisableAutomaticKeyGeneration());
        var from = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Budget"] = $"Data Source={Path.Combine(folder, "budget.db")}" }).Build();
        var vault = new PlaidVault(from, protection, services.GetRequiredService<HomeClock>(), services.GetRequiredService<ILogger<PlaidVault>>());
        if (vault.IsLocked()) throw new SetupProblem("The other copy's connections can't be opened with the keys in its folder.");
        var banks = vault.Read().ToDictionary(bank => bank.ItemId);

        // SQLite wants to write beside a database, and the folder may be read-only.
        var opened = Directory.CreateTempSubdirectory("home-budget-banks-");
        try
        {
            foreach (var name in new[] { "budget.db", "budget.db-wal" }.Where(name => File.Exists(Path.Combine(folder, name)))) File.Copy(Path.Combine(folder, name), Path.Combine(opened.FullName, name));
            await using var connection = new SqliteConnection($"Data Source={Path.Combine(opened.FullName, "budget.db")};Pooling=False");
            await connection.OpenAsync();
            PlaidKeys? keys = null;
            await foreach (var row in RowsAsync("SELECT ClientId, ProtectedSecret FROM PlaidClients WHERE IsPractice = 0")) keys = new(row[0]!, new Secrets(protection).Open(row[1]!, "The Plaid secret"));
            if (keys is null) throw new SetupProblem("The other copy has no keys for real banks.");
            // Every bank is in the kept file, but one that isn't must not be lost.
            var protector = protection.CreateProtector(BankSync.Purpose);
            await foreach (var row in RowsAsync("SELECT ItemId, ProtectedSecret, BankNames FROM BankConnections WHERE ItemId IS NOT NULL"))
                if (banks.GetValueOrDefault(row[0]!)?.Token is null) banks[row[0]!] = new(row[0]!, protector.Unprotect(row[1]!), row[2]);
            return (keys, [.. banks.Values]);

            async IAsyncEnumerable<string?[]> RowsAsync(string sql)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync()) yield return [.. Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? null : reader.GetString(i))];
            }
        }
        finally
        {
            opened.Delete(recursive: true);
        }
    }
}
