using HomeBudget.Backups;
using HomeBudget.Bank;
using HomeBudget.Budgeting;
using HomeBudget.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Setup;

/// <summary>Erases the whole budget, so a household can set it up again without setting up the app again.</summary>
public class StartOver(IDbContextFactory<BudgetDb> databases, BankSync sync, BackupStore backups, ILogger<StartOver> log)
{
    /// <summary>What isn't about money. Logins are Identity's own tables, which are never touched.</summary>
    private static readonly Type[] App = [typeof(EmailConnection), typeof(GoogleClient), typeof(DriveConnection), typeof(RecoveryKey), typeof(Invite), typeof(ProfilePicture)];

    /// <summary>How the app gets in to the banks. A page someone is signing in on now counts too.</summary>
    private static readonly Type[] Banks = [typeof(PlaidClient), typeof(BankConnection), typeof(PlaidSignIn)];

    /// <summary>Makes a backup that is never cleaned up, erases everything about money and reads the banks' accounts again.</summary>
    public async Task RunAsync()
    {
        await sync.WithoutChecksAsync(async () =>
        {
            await using var db = await databases.CreateDbContextAsync();
            if (await db.PlaidClients.AnyAsync(client => client.IsPractice)) throw new SetupProblem("End practice first, under Setup, Bank and accounts. That erases everything too.");
            try
            {
                await backups.RunAsync("before-starting-over");
            }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or InvalidDataException or SqliteException)
            {
                throw new SetupProblem($"Nothing was erased, because the backup didn't work: {problem.Message}");
            }
            await EraseAsync(db, keepBanks: true);
        });
        log.LogInformation("Erased the budget to start over");
        try
        {
            if (await AnyBankAsync()) await sync.CheckNowAsync();
        }
        catch (SetupProblem problem)
        {
            // The next check tries again, and the bank page says why.
            log.LogWarning("The banks couldn't be read after starting over: {Problem}", problem.Message);
        }
    }

    private async Task<bool> AnyBankAsync()
    {
        await using var db = await databases.CreateDbContextAsync();
        return await db.BankConnections.AnyAsync();
    }

    /// <summary>Empties every table that isn't about the app itself. New tables are included unless they're listed above.</summary>
    public static async Task EraseAsync(BudgetDb db, bool keepBanks)
    {
        Type[] stays = keepBanks ? [.. App, .. Banks] : App;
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
            // Without its accounts, a bank has to send everything again.
            await db.BankConnections.ExecuteUpdateAsync(set => set.SetProperty(c => c.Cursor, (string?)null).SetProperty(c => c.LastChecked, (DateTimeOffset?)null)
                .SetProperty(c => c.AccountsChosen, false));
            await all.CommitAsync();
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = 1");
            await db.Database.CloseConnectionAsync();
        }
    }
}
