namespace HomeBudget.Setup;

/// <summary>The starting list from the setup wizard plan.</summary>
public static class SuggestedCategories
{
    private static readonly string[] Expenses =
    [
        "Groceries", "Dining", "Household", "Home and Yard", "Housing", "Utilities", "Fuel", "Car", "Subscriptions",
        "Entertainment", "Allowance", "Pets", "Health", "Personal Care", "Kids and School", "Insurance", "Giving",
        "Debt Payments", "Fees and Interest", "Other",
    ];

    private static readonly string[] Income = ["Paycheck", "Bonus", "Family Payments", "Refunds", "Gifts", "Other"];

    public static IEnumerable<(string Name, bool IsIncome)> All =>
        Expenses.Select(name => (name, false)).Concat(Income.Select(name => (name, true)));
}
