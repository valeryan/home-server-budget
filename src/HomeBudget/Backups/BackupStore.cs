using HomeBudget.Budgeting;
using Microsoft.Data.Sqlite;

namespace HomeBudget.Backups;

/// <summary>Makes complete copies of the database while the app keeps running.</summary>
public class BackupStore(IConfiguration config, HomeClock clock, ILogger<BackupStore> log)
{
    private const string Nightly = "budget";

    private readonly string folder = config.GetRequiredSection("Backup:Folder").Value!;
    private readonly int keep = config.GetValue("Backup:Keep", 30);
    private readonly string database = new SqliteConnectionStringBuilder(config.GetConnectionString("Budget")).DataSource;
    private readonly SemaphoreSlim oneAtATime = new(1);

    /// <summary>When the newest backup was made. Null if there isn't one.</summary>
    public DateTimeOffset? Latest => Files().FirstOrDefault() is { } file ? clock.AtHome(file.LastWriteTimeUtc) : null;

    /// <summary>Copies the database, checks the copy can be read, and only then removes the oldest ones.</summary>
    /// <param name="name">What the file's name starts with. Only the nightly kind is ever removed.</param>
    public async Task<string> RunAsync(string name = Nightly)
    {
        await oneAtATime.WaitAsync();
        var unfinished = Path.Combine(folder, "unfinished.db");
        try
        {
            Directory.CreateDirectory(folder);
            File.Delete(unfinished);
            await QueryAsync(database, "VACUUM INTO $file", ("$file", unfinished));

            if (!await IsWholeAsync(unfinished))
                throw new InvalidDataException("The backup was damaged while it was being made.");
            // It holds the logins, so nobody else on the server should be able to read it.
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(unfinished, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            var finished = Path.Combine(folder, $"{name}-{clock.Now:yyyyMMdd-HHmmss-fff}.db");
            File.Move(unfinished, finished);
            foreach (var old in Files().Skip(keep)) old.Delete();
            log.LogInformation("Backed up the database to {File}", finished);
            return finished;
        }
        finally
        {
            File.Delete(unfinished);
            oneAtATime.Release();
        }
    }

    /// <summary>Whether a copy can be read from start to end, and has a budget in it.</summary>
    public static async Task<bool> IsWholeAsync(string file)
    {
        try
        {
            return await QueryAsync(file, "PRAGMA integrity_check") is "ok"
                && await QueryAsync(file, "SELECT COUNT(*) FROM __EFMigrationsHistory") is > 0L;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    private IEnumerable<FileInfo> Files() => Directory.Exists(folder)
        ? new DirectoryInfo(folder).GetFiles($"{Nightly}-*.db").OrderByDescending(file => file.LastWriteTimeUtc)
        : [];

    private static async Task<object?> QueryAsync(string file, string sql, params (string Name, string Value)[] values)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file, Mode = SqliteOpenMode.ReadWrite, Pooling = false,
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        return await command.ExecuteScalarAsync();
    }
}
