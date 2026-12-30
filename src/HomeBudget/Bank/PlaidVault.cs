using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomeBudget.Budgeting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace HomeBudget.Bank;

/// <param name="Token">What lets the app in. Null once someone ended the connection, or if it was lost. Either way it still counts toward the trial.</param>
/// <param name="From">Which sign-in it came from, so it's found again if the app stopped before the database had it.</param>
/// <param name="IsEnded">Someone ended it, or Plaid doesn't know it any more.</param>
/// <param name="NotFor">The client ID of a Plaid account that it doesn't belong to.</param>
public record KeptBank(string ItemId, string? Token, string? Bank, string? From = null, bool IsEnded = false, string? NotFor = null);

/// <summary>
/// Keeps every real bank connection in one encrypted file next to the database as well. A Plaid trial has 10 for good,
/// so starting over with an empty database must not lose them. Made-up banks aren't kept.
/// </summary>
public class PlaidVault(IConfiguration config, IDataProtectionProvider protection, HomeClock clock, ILogger<PlaidVault> log)
{
    public const string FileName = "plaid-connections.key";

    private bool isLogged;

    private readonly IDataProtector protector = protection.CreateProtector("Kept banks");
    private readonly Lock one = new();
    private readonly string file = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(new SqliteConnectionStringBuilder(config.GetConnectionString("Budget")).DataSource))!, FileName);

    public IReadOnlyList<KeptBank> Read()
    {
        lock (one) return Open();
    }

    /// <summary>Whether there is a file that this server's keys can't open. Then nobody knows how many connections were used.</summary>
    public bool IsLocked()
    {
        lock (one) return Files().Any(path => Open(path) is null);
    }

    /// <summary>Adds a connection, or changes the one with the same id.</summary>
    public void Keep(KeptBank bank)
    {
        lock (one) Write([.. Open().Where(kept => kept.ItemId != bank.ItemId), bank]);
    }

    /// <summary>Adds what another copy had. What is known here already stays, and only gets the way in if it had none.</summary>
    public void Take(IEnumerable<KeptBank> banks)
    {
        lock (one)
        {
            var here = Open();
            foreach (var bank in banks)
            {
                var at = here.FindIndex(kept => kept.ItemId == bank.ItemId);
                if (at < 0) here.Add(bank);
                else here[at] = here[at] with { Token = here[at].Token ?? bank.Token };
            }
            Write(here);
        }
    }

    /// <summary>Fails if nothing can be saved here, so that is known before Plaid hands something over only once.</summary>
    public void CheckCanSave()
    {
        lock (one) Write(Open());
    }

    /// <summary>The file in use first, then any that were put aside. Those may open again once the right keys are back.</summary>
    private IEnumerable<string> Files() => FilesIn(Path.GetDirectoryName(file)!);

    public static IEnumerable<string> FilesIn(string folder) => Directory.GetFiles(folder, $"{FileName}*")
        .Where(path => !path.EndsWith(".new", StringComparison.Ordinal)).OrderBy(path => Path.GetFileName(path) != FileName).ThenByDescending(path => path, StringComparer.Ordinal);

    /// <summary>Every file that opens, put together. A way in from an older one still counts if the newer one has none.</summary>
    private List<KeptBank> Open() => [.. Files().SelectMany(path => Open(path) ?? []).GroupBy(bank => bank.ItemId).Select(same => same.First() with
    {
        Token = same.Select(bank => bank.Token).FirstOrDefault(token => token is not null), IsEnded = same.Any(bank => bank.IsEnded),
    })];

    /// <summary>Null if this server's keys can't open it. It stays where it is, because the right keys may come back.</summary>
    private List<KeptBank>? Open(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<List<KeptBank>>(protector.Unprotect(File.ReadAllText(path))) ?? [];
        }
        catch (Exception problem) when (problem is CryptographicException or JsonException)
        {
            if (!isLogged) log.LogError("The kept bank connections in {File} can't be opened with this server's keys", path);
            isLogged = true;
            return null;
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
        // One that can't be opened is never overwritten.
        if (File.Exists(file) && Open(file) is null) File.Move(file, $"{file}.{clock.Now:yyyyMMdd-HHmmssfff}");
        File.Move(beside, file, overwrite: true);
    }
}
