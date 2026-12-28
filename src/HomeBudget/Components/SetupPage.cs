using HomeBudget.Budgeting;
using HomeBudget.Setup;
using Microsoft.AspNetCore.Components;

namespace HomeBudget.Components;

/// <summary>What the setup pages share: loading, and saving with a message when something is wrong.</summary>
public abstract class SetupPage : ComponentBase
{
    [Inject] protected SetupStore Store { get; set; } = null!;
    [Inject] protected NavigationManager Navigation { get; set; } = null!;
    [Inject] protected HomeClock Clock { get; set; } = null!;

    protected string? Problem { get; set; }
    protected string? Done { get; set; }
    protected bool IsSaving { get; private set; }

    /// <summary>Runs a save. Shows the reason if it's refused, and ignores a second press while it's still running.</summary>
    protected async Task<bool> TryAsync(Func<Task> save, string? done = null)
    {
        if (IsSaving) return false;
        IsSaving = true;
        Problem = Done = null;
        try
        {
            await save();
            Done = done;
            return true;
        }
        catch (SetupProblem problem)
        {
            Problem = problem.Message;
            return false;
        }
        finally
        {
            IsSaving = false;
        }
    }
}
