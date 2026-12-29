using HomeBudget.Budgeting;

namespace HomeBudget.Backups;

/// <summary>Backs up once a night, and on starting if a night was missed.</summary>
public class NightlyBackup(BackupStore backups, Backup backup, HomeClock clock, IConfiguration config, ILogger<NightlyBackup> log) : BackgroundService
{
    private readonly TimeOnly at = config.GetRequiredSection("Backup:Time").Get<TimeOnly>();

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        if (backups.Latest is not { } latest || clock.Now - latest > TimeSpan.FromDays(1)) await TryAsync();

        while (!stopping.IsCancellationRequested)
        {
            await Task.Delay(clock.Until(at), stopping);
            await TryAsync();
            // Past the minute it was due, so a timer that fires a moment early can't run it twice.
            await Task.Delay(TimeSpan.FromMinutes(1), stopping);
        }
    }

    private async Task TryAsync()
    {
        try
        {
            await backup.RunAsync();
        }
        catch (Exception problem)
        {
            // Tomorrow's still has to run, so one bad night can't stop the rest. Setup shows how old the last one is.
            log.LogError(problem, "The backup failed");
        }
    }
}
