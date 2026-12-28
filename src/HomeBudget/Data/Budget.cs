using System.ComponentModel.DataAnnotations;

namespace HomeBudget.Data;

public class Budget
{
    public int Id { get; set; }
    public DateOnly Start { get; set; }
    public DateOnly End { get; set; }
    public List<BudgetLine> Lines { get; set; } = [];
}

public enum LineKind
{
    Income,

    /// <summary>Paid once, when it's due.</summary>
    Bill,

    /// <summary>The most to spend across several purchases.</summary>
    SpendingLimit,
}

public enum Account
{
    Checking,
    Heloc,
}

public class BudgetLine
{
    public int Id { get; set; }
    public int BudgetId { get; set; }
    public Budget Budget { get; set; } = null!;

    [MaxLength(100)]
    public required string Name { get; set; }

    public LineKind Kind { get; set; }

    /// <summary>Where the money comes from. A bill on the HELOC never counts against checking.</summary>
    public Account Account { get; set; }

    /// <summary>The amount every budget starts with. Null for something added to this budget only.</summary>
    public decimal? Usual { get; set; }

    public decimal Planned { get; set; }
    public DateOnly? Due { get; set; }

    /// <summary>The line that pays the HELOC back out of checking.</summary>
    public bool PaysHeloc { get; set; }

    [MaxLength(40)]
    public string Icon { get; set; } = "receipt";

    public List<BankTransaction> Transactions { get; set; } = [];

    public decimal Actual => Transactions.Sum(transaction => transaction.Amount);
    public decimal Left => Planned - Actual;
    public bool IsOver => Kind != LineKind.Income && Actual > Planned;

    /// <summary>What this line should come to by the end of the budget. Overspending counts in full.</summary>
    public decimal Expected => Kind == LineKind.SpendingLimit
        ? Math.Max(Planned, Actual)
        : Transactions.Count > 0 ? Actual : Planned;
}

/// <summary>A purchase, payment, deposit or transfer that came from the bank.</summary>
public class BankTransaction
{
    public int Id { get; set; }
    public DateOnly Date { get; set; }

    [MaxLength(200)]
    public required string Description { get; set; }

    public decimal Amount { get; set; }
    public Account Account { get; set; }
    public bool IsMoneyIn { get; set; }

    /// <summary>The line it counts toward. Null until someone has reviewed it.</summary>
    public int? LineId { get; set; }
    public BudgetLine? Line { get; set; }

    public int? SuggestedLineId { get; set; }

    [MaxLength(200)]
    public string? Reason { get; set; }

    /// <summary>True when a person had to confirm it, rather than it being matched automatically.</summary>
    public bool NeededReview { get; set; }
}
