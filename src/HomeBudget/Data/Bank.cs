using System.ComponentModel.DataAnnotations;

namespace HomeBudget.Data;

/// <summary>The link to the service that reads the bank. There is at most one.</summary>
public class BankConnection
{
    public int Id { get; set; }

    /// <summary>What the service needs to let us in, encrypted. Whoever has it can read every transaction.</summary>
    [MaxLength(4000)]
    public required string ProtectedSecret { get; set; }

    /// <summary>The last time everything came through.</summary>
    public DateTimeOffset? LastChecked { get; set; }

    /// <summary>Why the last check didn't work, or what the bank wants someone to do.</summary>
    [MaxLength(500)]
    public string? Problem { get; set; }

    /// <summary>The service limits how often it can be asked in a day.</summary>
    public DateOnly RequestDay { get; set; }
    public int RequestCount { get; set; }
}

/// <summary>An account the bank told us about. It is only used once it is tied to one of ours.</summary>
public class BankAccount
{
    public int Id { get; set; }

    [MaxLength(200)]
    public required string ExternalId { get; set; }

    [MaxLength(200)]
    public required string Name { get; set; }

    public decimal Balance { get; set; }

    public int? AccountId { get; set; }
    public Account? Account { get; set; }

    /// <summary>The bank stopped listing it, which also happens when a new connection gives the same account a new id.</summary>
    public bool IsMissing { get; set; }

    /// <summary>The last day whose transactions have been asked for. Null until the first load.</summary>
    public DateOnly? LoadedThrough { get; set; }
}

/// <summary>
/// Exactly what the bank sent. Nobody edits it, so a match can always be undone and rules can always be run again.
/// </summary>
public class BankTransaction
{
    public int Id { get; set; }

    public int BankAccountId { get; set; }
    public BankAccount BankAccount { get; set; } = null!;

    /// <summary>The bank's own id. Two real purchases can share a day, an amount and a description, but never this.</summary>
    [MaxLength(200)]
    public required string ExternalId { get; set; }

    public DateOnly Date { get; set; }

    /// <summary>Negative when money left the account.</summary>
    public decimal Amount { get; set; }

    [MaxLength(500)]
    public required string Description { get; set; }

    /// <summary>The service's guess at a tidy name for whoever was paid.</summary>
    [MaxLength(200)]
    public string? Payee { get; set; }

    /// <summary>The bank hasn't finished it. The wording and amount can still change, and it can disappear.</summary>
    public bool IsPending { get; set; }

    /// <summary>What the household recorded for it. Null while it needs review.</summary>
    public int? TransactionId { get; set; }
    public Transaction? Transaction { get; set; }

    /// <summary>The rule that matched it, or that was made from it.</summary>
    public int? RuleId { get; set; }
    public Rule? Rule { get; set; }

    /// <summary>Someone undid a match here, so rules leave it for a person.</summary>
    public bool IsLeftToPeople { get; set; }

    public bool IsMoneyIn => Amount > 0;

    /// <summary>
    /// A stand-in to count until someone says what it was. The money has moved either way.
    /// </summary>
    public Transaction AsTransaction() => new()
    {
        Date = Date,
        Amount = Math.Abs(Amount),
        FromAccountId = IsMoneyIn ? null : BankAccount.AccountId,
        ToAccountId = IsMoneyIn ? BankAccount.AccountId : null,
        BankTransactions = [this],
    };
}
