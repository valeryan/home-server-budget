using HomeBudget.Budgeting;

namespace HomeBudget.Suggestions;

/// <summary>Something the AI does in the background. It looks again after every change, and keeps trying while the AI can't be used.</summary>
public abstract class AiWorker(BudgetChanges changes, ILogger log) : BackgroundService
{
    private readonly SemaphoreSlim wake = new(1, 1);
    protected BudgetChanges Changes => changes;

    public abstract bool IsOn { get; }

    /// <summary>What it's waiting for, in words. Null when it's fine.</summary>
    public string? Problem { get; private set; }

    protected abstract TimeSpan BeforeTryingAgain { get; }

    /// <summary>What to tell people when something other than the AI went wrong.</summary>
    protected abstract string Sorry { get; }

    /// <summary>Does everything that waits.</summary>
    public abstract Task RunAsync(CancellationToken stop);

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        if (!IsOn) return;
        changes.Changed += Wake;
        try
        {
            while (true)
            {
                await wake.WaitAsync(stopping);
                try
                {
                    await RunAsync(stopping);
                    continue;
                }
                catch (LabelerProblem problem)
                {
                    log.LogWarning("The AI couldn't be used: {Problem}", problem.Message);
                    Tell($"{problem.Message} It will be tried again in a few minutes.");
                }
                catch (Exception problem) when (problem is not OperationCanceledException)
                {
                    log.LogError(problem, "The AI's work stopped");
                    Tell($"{Sorry} It will be tried again in a few minutes.");
                }
                await Task.Delay(BeforeTryingAgain, stopping);
                Wake();
            }
        }
        finally
        {
            changes.Changed -= Wake;
        }
    }

    private void Wake()
    {
        try
        {
            if (wake.CurrentCount == 0) wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Two changes at once. One look covers both.
        }
    }

    protected void Tell(string? problem)
    {
        if (Problem == problem) return;
        Problem = problem;
        changes.Announce();
    }
}
