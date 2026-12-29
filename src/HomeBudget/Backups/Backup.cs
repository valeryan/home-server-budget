using HomeBudget.Connections;
using HomeBudget.Setup;
using Microsoft.Data.Sqlite;

namespace HomeBudget.Backups;

/// <summary>A whole backup: a copy on this server, and an encrypted one in Google Drive if that's set up.</summary>
public class Backup(BackupStore here, Drive drive)
{
    public async Task RunAsync()
    {
        string file;
        try
        {
            file = await here.RunAsync();
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or InvalidDataException or SqliteException)
        {
            throw new SetupProblem($"The backup didn't work: {problem.Message}");
        }
        await drive.SendAsync(file);
    }
}
