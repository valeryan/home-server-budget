using System.ComponentModel.DataAnnotations;

namespace HomeBudget.Data;

public enum MoneyType { Expense, Income, Transfer }

/// <summary>Says what a bank transaction is. Rules are tried in order, and the first that fits is used.</summary>
public class Rule
{
    public int Id { get; set; }

    [MaxLength(100)]
    public required string Name { get; set; }

    /// <summary>Text to look for in what the bank says. Capitals and extra spaces don't matter.</summary>
    [MaxLength(200)]
    public required string Contains { get; set; }

    public MoneyType Type { get; set; }
    public decimal? SmallestAmount { get; set; }
    public decimal? LargestAmount { get; set; }

    /// <summary>How many days the bank's date can be from the due date of something recurring, or from <see cref="Around"/>. Null for any day.</summary>
    public int? DaysFromDue { get; set; }

    /// <summary>For what isn't recurring in the budget, the day of the year it comes around. The year means nothing.</summary>
    public DateOnly? Around { get; set; }

    public int? PayeeId { get; set; }
    public Payee? Payee { get; set; }

    public int? CategoryId { get; set; }
    public Category? Category { get; set; }

    /// <summary>The bill, income or transfer it settles.</summary>
    public int? RecurringItemId { get; set; }
    public RecurringItem? RecurringItem { get; set; }

    public int? SpendingFundId { get; set; }
    public RecurringItem? SpendingFund { get; set; }

    /// <summary>For money coming in, the expense category it will be spent on.</summary>
    public int? TowardCategoryId { get; set; }
    public Category? TowardCategory { get; set; }

    /// <summary>For a transfer, the account on the other side.</summary>
    public int? OtherAccountId { get; set; }
    public Account? OtherAccount { get; set; }

    /// <summary>Lower goes first.</summary>
    public int Priority { get; set; }

    public bool IsOff { get; set; }
}
