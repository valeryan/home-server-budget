using HomeBudget.Spending;
using static HomeBudget.Tests.Make;

namespace HomeBudget.Tests;

public class ChosenBudgetTests
{
    [Fact]
    public void Links_keep_the_chosen_budget_until_someone_goes_back_to_today()
    {
        var chosen = new ChosenBudget();
        Assert.Equal(("", "spending"), (chosen.Overview, chosen.Spending));

        chosen.Choose(D("2027-01-15"), 3);
        Assert.Equal(("?on=2027-01-15&account=3", "spending/3?on=2027-01-15"), (chosen.Overview, chosen.Spending));
        Assert.Equal("spending/7?on=2027-01-15", chosen.SpendingFor(7));

        chosen.Choose(null, 3);
        Assert.Equal(("?account=3", "spending/3"), (chosen.Overview, chosen.Spending));
    }

    [Fact]
    public void Links_are_only_told_when_the_choice_changes()
    {
        var (chosen, times) = (new ChosenBudget(), 0);
        chosen.Changed += () => times++;
        chosen.Choose(D("2027-01-15"), 3);
        chosen.Choose(D("2027-01-15"), 3);
        Assert.Equal(1, times);
    }
}
