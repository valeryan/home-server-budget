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

/// <summary>
/// A setup page the guide can send people to. Only pages read the address. Blazor ends the connection if a part of a
/// page that does is added or removed while the address changes.
/// </summary>
public abstract class GuidedPage : SetupPage
{
    /// <summary>The step of the setup guide someone came from, so they end up back there and not somewhere new.</summary>
    [SupplyParameterFromQuery] protected int? Guide { get; set; }

    /// <summary>Which account the guide was on.</summary>
    [SupplyParameterFromQuery(Name = "account")] protected int? GuideAccount { get; set; }

    protected string BackTo(string page) => Guide is >= 1 and <= 7 ? $"setup/guide/{Guide}{(GuideAccount is { } id ? $"?account={id}" : "")}" : page;
}
