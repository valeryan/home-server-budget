using System.ComponentModel.DataAnnotations;

namespace HomeBudget.Data;

/// <summary>Money that moved, as the household recorded it.</summary>
public class Transaction
{
    public int Id { get; set; }
    public DateOnly Date { get; set; }

    /// <summary>Always positive. The accounts say which way it went.</summary>
    public decimal Amount { get; set; }

    /// <summary>Null for income.</summary>
    public int? FromAccountId { get; set; }
    public Account? FromAccount { get; set; }

    /// <summary>Null for spending. A transfer has both accounts and no payee.</summary>
    public int? ToAccountId { get; set; }
    public Account? ToAccount { get; set; }

    public int? PayeeId { get; set; }
    public Payee? Payee { get; set; }

    [MaxLength(1000)]
    public string? Notes { get; set; }

    /// <summary>The bill, income or transfer it settles, together with <see cref="Scheduled"/>.</summary>
    public int? RecurringItemId { get; set; }
    public RecurringItem? RecurringItem { get; set; }

    /// <summary>Which time it settles: the day the item's schedule put it on, even if it was paid on another day.</summary>
    public DateOnly? Scheduled { get; set; }

    /// <summary>How the amount is divided. The lines add up to <see cref="Amount"/>.</summary>
    public List<SplitLine> Lines { get; set; } = [];

    /// <summary>How much it raises or lowers an account's balance.</summary>
    public decimal EffectOn(int accountId) =>
        (ToAccountId == accountId ? Amount : 0) - (FromAccountId == accountId ? Amount : 0);
}

public class SplitLine
{
    public int Id { get; set; }
    public int TransactionId { get; set; }
    public decimal Amount { get; set; }

    public int? CategoryId { get; set; }
    public Category? Category { get; set; }

    /// <summary>The spending limit it uses up, if any.</summary>
    public int? SpendingLimitId { get; set; }
    public RecurringItem? SpendingLimit { get; set; }
}
