using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace HomeBudget.Bank;

/// <param name="Bank">The name, if Plaid said.</param>
public record TriedBank(string AccessToken, string ItemId, string? Bank, PlaidKind Kind);

/// <summary>A page someone may still finish a sign-in on, or already did.</summary>
public record OpenSignIn(string LinkToken, PlaidKind Kind, DateTimeOffset Started)
{
    /// <summary>The page works for half an hour, and Plaid remembers what came of it for six more.</summary>
    public bool IsOver(DateTimeOffset now) => now - Started > TimeSpan.FromHours(7);
}

/// <summary>What trying Plaid needs to remember. A connection made this way counts toward the trial, so it's kept to be used for real.</summary>
public record PlaidTryout(PlaidKeys Keys, List<TriedBank> Banks, List<OpenSignIn> SignIns);

/// <summary>Keeps that in one encrypted file next to the database, so trying it changes nothing in the database.</summary>
public class PlaidTryoutFile(IConfiguration config, IDataProtectionProvider protection, Plaid plaid)
{
    private readonly IDataProtector protector = protection.CreateProtector("Trying Plaid");

    /// <summary>The sandbox has its own, because its keys and banks mean nothing outside it.</summary>
    private string File => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(new SqliteConnectionStringBuilder(config.GetConnectionString("Budget")).DataSource))!,
        plaid.IsTest ? "plaid-sandbox.key" : "plaid-tryout.key");

    /// <summary>Two runs at once would overwrite what the other one connected, so the second one is turned away.</summary>
    public IDisposable Lock()
    {
        try
        {
            return new FileStream($"{File}.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException) when (Directory.Exists(Path.GetDirectoryName(File)))
        {
            throw new BankProblem("This is already running somewhere else. Finish or stop that one first. If its window is gone, it stops by itself within 40 minutes.");
        }
    }

    public PlaidTryout? Read()
    {
        if (!System.IO.File.Exists(File)) return null;
        try
        {
            return JsonSerializer.Deserialize<PlaidTryout>(protector.Unprotect(System.IO.File.ReadAllText(File)));
        }
        catch (Exception problem) when (problem is CryptographicException or JsonException)
        {
            throw new BankProblem($"{File} can't be opened with this server's keys. If you moved the app here, bring /data/keys over too.");
        }
    }

    public void Save(PlaidTryout tryout)
    {
        // Written beside it first, so a full disk can't leave half a file where the connections were.
        var beside = $"{File}.new";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(beside, options))
        {
            stream.Write(Encoding.UTF8.GetBytes(protector.Protect(JsonSerializer.Serialize(tryout))));
            // On the disk itself, so losing power right after can't lose a connection.
            stream.Flush(flushToDisk: true);
        }
        System.IO.File.Move(beside, File, overwrite: true);
    }
}
