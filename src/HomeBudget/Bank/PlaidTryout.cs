using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace HomeBudget.Bank;

/// <param name="Bank">The name, if Plaid said.</param>
public record TriedBank(string AccessToken, string? Bank, PlaidKind Kind);

/// <summary>What trying Plaid needs to remember. A connection made this way counts toward the trial, so it's kept to be used for real.</summary>
public record PlaidTryout(PlaidKeys Keys, List<TriedBank> Banks, string? LinkToken = null, PlaidKind LinkKind = PlaidKind.Bank);

/// <summary>Keeps that in one encrypted file next to the database, so trying it changes nothing in the database.</summary>
public class PlaidTryoutFile(IConfiguration config, IDataProtectionProvider protection, Plaid plaid)
{
    private readonly IDataProtector protector = protection.CreateProtector("Trying Plaid");

    /// <summary>The sandbox has its own, because its keys and banks mean nothing outside it.</summary>
    private string File => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(new SqliteConnectionStringBuilder(config.GetConnectionString("Budget")).DataSource))!,
        plaid.IsTest ? "plaid-sandbox.key" : "plaid-tryout.key");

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
        System.IO.File.WriteAllText(beside, protector.Protect(JsonSerializer.Serialize(tryout)));
        if (!OperatingSystem.IsWindows()) System.IO.File.SetUnixFileMode(beside, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        System.IO.File.Move(beside, File, overwrite: true);
    }
}
