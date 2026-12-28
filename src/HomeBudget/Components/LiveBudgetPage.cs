using HomeBudget.Budgeting;
using Microsoft.AspNetCore.Components;

namespace HomeBudget.Components;

/// <summary>A page that reloads whenever a budget changes, in this window or anyone else's.</summary>
public abstract class LiveBudgetPage : ComponentBase, IDisposable
{
    [Inject] protected BudgetStore Store { get; set; } = null!;

    protected abstract Task LoadAsync();

    protected override void OnInitialized() => Store.Changed += ReloadAsync;

    protected override Task OnParametersSetAsync() => LoadAsync();

    private Task ReloadAsync() => InvokeAsync(async () =>
    {
        await LoadAsync();
        StateHasChanged();
    });

    public virtual void Dispose()
    {
        Store.Changed -= ReloadAsync;
        GC.SuppressFinalize(this);
    }
}
