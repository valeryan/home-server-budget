using System.ComponentModel.DataAnnotations;

namespace HomeBudget.Data;

public enum BudgetItemKind
{
    Income,
    Bill,
    SpendingLimit,
}

public class BudgetItem
{
    public int Id { get; set; }

    [MaxLength(100)]
    public required string Name { get; set; }

    public BudgetItemKind Kind { get; set; }

    public decimal Planned { get; set; }

    public decimal Actual { get; set; }

    public int SortOrder { get; set; }
}
