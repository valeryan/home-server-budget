using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomeBudget.Budgeting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace HomeBudget.Bank;

/// <param name="Token">What lets the app in. Null once someone ended the connection, which still counts toward the trial.</param>
public record KeptBank(string ItemId, string? Token, string? Bank);

/// <summary>
/// Keeps every real bank connection in one encrypted file next to the database as well. A Plaid trial has 10 for good,
/// so starting over with an empty database must not lose them. Made-up banks aren't kept.
/// </summary>
public class PlaidVault(IConfiguration config, IDataProtectionProvider protection, HomeClock clock, ILogger<PlaidVault> log)
{
    private readonly IDataProtector protector = protection.CreateProtector("Kept banks");
    private readonly Lock one = new();
    private readonly string file = Path.Combine(
        Path.GetDirectoryName(Path.GetFullPath(new SqliteConnectionStringBuilder(config.GetConnectionString("Budget")).DataSource))!, "plaid-connections.key");

    public IReadOnlyList<KeptBank> Read()
    {
        lock (one) return Open();
    }

    /// <summary>Adds a connection, or changes the one with the same id.</summary>
    public void Keep(KeptBank bank)
    {
        lock (one) Write([.. Open().Where(kept => kept.ItemId != bank.ItemId), bank]);
    }

    /// <summary>Fails if nothing can be saved here, so that is known before Plaid hands something over only once.</summary>
    public void CheckCanSave()
    {
        lock (one) Write(Open());
    }

    private List<KeptBank> Open()
    {
        if (!File.Exists(file)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<KeptBank>>(protector.Unprotect(File.ReadAllText(file))) ?? [];
        }
        catch (Exception problem) when (problem is CryptographicException or JsonException)
        {
            // Another server's keys may still open it, so it's put aside and not overwritten.
            var aside = $"{file}.{clock.Now:yyyyMMdd-HHmmss}";
            File.Move(file, aside);
            log.LogError("The kept bank connections can't be opened with this server's keys. They were moved to {File}", aside);
            return [];
        }
    }

    private void Write(List<KeptBank> banks)
    {
        // Written beside it first, so a full disk can't leave half a file where the connections were.
        var beside = $"{file}.new";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(beside, options))
        {
            stream.Write(Encoding.UTF8.GetBytes(protector.Protect(JsonSerializer.Serialize(banks))));
            // On the disk itself, so losing power right after can't lose a connection.
            stream.Flush(flushToDisk: true);
        }
        File.Move(beside, file, overwrite: true);
    }
}
