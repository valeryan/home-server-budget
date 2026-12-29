using HomeBudget.Backups;
using HomeBudget.Bank;
using HomeBudget.Setup;
using Microsoft.Data.Sqlite;

namespace HomeBudget.Cli;

/// <summary>
/// Puts an encrypted backup in place of the database: <c>dotnet HomeBudget.dll restore FILE</c>. It asks for the
/// recovery key. The app must not be running.
/// </summary>
public static class RestoreCommand
{
    public const string Name = "restore";

    /// <param name="readKey">Asks for the recovery key. Tests answer it themselves.</param>
    public static async Task<int> RunAsync(IConfiguration config, string[] args, Func<string, string>? readKey = null)
    {
        if (args is not [var file] || !File.Exists(file))
        {
            Console.Error.WriteLine(args is [var missing] ? $"There is no file called {missing}." : $"Usage: {Name} FILE");
            return 1;
        }

        var database = Path.GetFullPath(new SqliteConnectionStringBuilder(config.GetConnectionString("Budget")).DataSource);
        var keyFolder = config.GetRequiredSection("DataProtection:KeyPath").Value!;
        var home = Path.GetDirectoryName(database)!;
        var key = (readKey ?? CreateUserCommand.ReadPassword)("Recovery key: ");

        // Next to the database, so the last step is only a rename.
        var opened = Path.Combine(home, "restoring");
        var moved = new List<(string From, string To)>();
        try
        {
            if (Directory.Exists(opened)) Directory.Delete(opened, recursive: true);
            Directory.CreateDirectory(opened);
            var (restored, keys, banks) = await LockedBackup.OpenAsync(await File.ReadAllBytesAsync(file), key, opened);

            // Everything that can fail comes before the old database moves. More keys don't get in its way.
            Directory.CreateDirectory(keyFolder);
            foreach (var from in keys) File.Move(from, Path.Combine(keyFolder, Path.GetFileName(from)), overwrite: true);
            // Beside what is there, because the app reads all of them and none may be lost.
            foreach (var from in banks)
            {
                var to = Path.Combine(home, PlaidVault.FileName);
                File.Move(from, File.Exists(to) ? $"{to}.restored-{Guid.NewGuid():N}" : to);
            }
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(restored, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            string? before = null;
            foreach (var old in new[] { database, $"{database}-wal", $"{database}-shm" }.Where(File.Exists))
            {
                before ??= Directory.CreateDirectory(Path.Combine(home, $"before-restore-{DateTime.UtcNow:yyyyMMdd-HHmmss}")).FullName;
                var to = Path.Combine(before, Path.GetFileName(old));
                File.Move(old, to);
                moved.Add((old, to));
            }
            File.Move(restored, database);

            Console.WriteLine("Restored. Start the app and log in as usual.");
            if (before is not null) Console.WriteLine($"What was there before is in {before}.");
            return 0;
        }
        catch (Exception problem) when (problem is SetupProblem or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(PutBack(moved) ? $"Nothing was restored, and your budget is as it was. {problem.Message}"
                : $"The restore failed. {problem.Message}\nYour old database is safe in {Path.GetDirectoryName(moved[0].To)}. Move the files in it back to {home} before you start the app.");
            return 1;
        }
        finally
        {
            try
            {
                if (Directory.Exists(opened)) Directory.Delete(opened, recursive: true);
            }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Delete {opened} yourself. It holds a copy of the backup that isn't encrypted. {problem.Message}");
            }
        }
    }

    private static bool PutBack(List<(string From, string To)> moved)
    {
        try
        {
            foreach (var (from, to) in moved) File.Move(to, from);
            return true;
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
