namespace HomeBudget.Budgeting;

/// <summary>Tells every open page that something was saved, so two people see the same thing.</summary>
public class BudgetChanges(ILogger<BudgetChanges> log)
{
    public event Action? Changed;

    public void Announce()
    {
        foreach (var listener in Changed?.GetInvocationList() ?? [])
        {
            try
            {
                ((Action)listener)();
            }
            catch (Exception problem)
            {
                // One page that is closing can't keep the others from hearing about it.
                log.LogWarning(problem, "A page couldn't be told about a change");
            }
        }
    }
}
