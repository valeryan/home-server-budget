using System.Globalization;

namespace HomeBudget.Spending;

/// <summary>
/// The budget someone is looking at, so going to another page and back doesn't lose it. The address of Overview and Spending
/// decides what they show. This only remembers it for the links to them. Kept for each open browser tab.
/// </summary>
public class ChosenBudget
{
    /// <summary>A day in the chosen budget. Null follows today's.</summary>
    public DateOnly? Day { get; private set; }
    public int? Account { get; private set; }

    public event Action? Changed;

    public string Overview
    {
        get
        {
            string[] parts = [.. new[] { OnDay, Account is { } id ? $"account={id.ToString(CultureInfo.InvariantCulture)}" : "" }.Where(part => part != "")];
            return parts.Length == 0 ? "" : "?" + string.Join("&", parts);
        }
    }

    public string Spending => Account is { } id ? SpendingFor(id) : "spending" + Query;

    /// <summary>Another account's budget at the same time.</summary>
    public string SpendingFor(int account) => $"spending/{account.ToString(CultureInfo.InvariantCulture)}{Query}";

    public void Choose(DateOnly? day, int? account)
    {
        if ((Day, Account) == (day, account)) return;
        (Day, Account) = (day, account);
        Changed?.Invoke();
    }

    private string OnDay => Day is { } day ? $"on={day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}" : "";
    private string Query => Day is null ? "" : "?" + OnDay;
}
