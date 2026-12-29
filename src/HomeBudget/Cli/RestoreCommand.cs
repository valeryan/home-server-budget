using HomeBudget.Backups;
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

    public static async Task<int> RunAsync(IConfiguration config, string[] args)
    {
        if (args is not [var file] || !File.Exists(file))
        {
            Console.Error.WriteLine(args is [var missing] ? $"There is no file called {missing}." : $"Usage: {Name} FILE");
            return 1;
        }

        var database = Path.GetFullPath(new SqliteConnectionStringBuilder(config.GetConnectionString("Budget")).DataSource);
        var keyFolder = config.GetRequiredSection("DataProtection:KeyPath").Value!;
        var home = Path.GetDirectoryName(database)!;
        var key = CreateUserCommand.ReadPassword("Recovery key: ");

        // Next to the database, so the last step is only a rename.
        var opened = Directory.CreateDirectory(Path.Combine(home, "restoring"));
        try
        {
            opened.Delete(recursive: true);
            opened.Create();
            var (restored, keys) = await LockedBackup.OpenAsync(await File.ReadAllBytesAsync(file), key, opened.FullName);

            string? before = null;
            foreach (var old in new[] { database, $"{database}-wal", $"{database}-shm" }.Where(File.Exists))
            {
                before ??= Directory.CreateDirectory(Path.Combine(home, $"before-restore-{DateTime.UtcNow:yyyyMMdd-HHmmss}")).FullName;
                File.Move(old, Path.Combine(before, Path.GetFileName(old)));
            }
            Directory.CreateDirectory(keyFolder);
            foreach (var from in keys) File.Move(from, Path.Combine(keyFolder, Path.GetFileName(from)), overwrite: true);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(restored, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(restored, database);

            Console.WriteLine("Restored. Start the app and log in as usual.");
            if (before is not null) Console.WriteLine($"What was there before is in {before}.");
            return 0;
        }
        catch (SetupProblem problem)
        {
            Console.Error.WriteLine($"Nothing was changed. {problem.Message}");
            return 1;
        }
        finally
        {
            opened.Delete(recursive: true);
        }
    }
}
