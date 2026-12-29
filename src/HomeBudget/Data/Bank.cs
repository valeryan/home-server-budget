using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;

namespace HomeBudget.Data;

/// <summary>The link to the service that reads the bank. There is at most one.</summary>
public class BankConnection
{
    public int Id { get; set; }

    /// <summary>What the service needs to let us in, encrypted. Whoever has it can read every transaction.</summary>
    [MaxLength(4000)]
    public required string ProtectedSecret { get; set; }

    /// <summary>The banks it reaches, one on each line. Null if the service hasn't said.</summary>
    [MaxLength(500)]
    public string? BankNames { get; set; }

    public IReadOnlyList<string> Banks => BankNames?.Split('\n') ?? [];

    /// <summary>The last time everything came through.</summary>
    public DateTimeOffset? LastChecked { get; set; }

    /// <summary>Why the last check didn't work, or what the bank wants someone to do.</summary>
    [MaxLength(500)]
    public string? Problem { get; set; }

    /// <summary>The service limits how often it can be asked in a day.</summary>
    public DateOnly RequestDay { get; set; }
    public int RequestCount { get; set; }

    /// <summary>Someone went through the accounts it reaches and moved on, so the setup guide can too.</summary>
    public bool AccountsChosen { get; set; }
}

/// <summary>An account the bank told us about. It is only used while it is tied to one of ours that isn't retired.</summary>
public partial class BankAccount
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

    public bool IsUsed => Account is { IsRetired: false };

    /// <summary>The name without the hidden account number some banks add, such as "Checking" for "Checking (XXXX1234)".</summary>
    public string ShortName => HiddenNumber().Match(Name) is { Success: true, Index: > 0 } found ? Name[..found.Index] : Name;

    /// <summary>The digits of the account number that the bank shows, if it does.</summary>
    public string? LastDigits => HiddenNumber().Match(Name) is { Success: true, Index: > 0 } found ? found.Groups["end"].Value : null;

    /// <summary>A loan from a 401k names the plan too, and nobody owes money on an investment account.</summary>
    private bool CanBeInvestment => Balance >= 0 && !Name.Contains("loan", StringComparison.OrdinalIgnoreCase) && !Name.Contains("mortgage", StringComparison.OrdinalIgnoreCase)
        && !Name.Contains("check", StringComparison.OrdinalIgnoreCase);

    /// <summary>A guess from what the bank says, which people can change.</summary>
    /// <remarks>An HSA often has a card, but "Ira" on a card or a line of credit is somebody's name.</remarks>
    public AccountType LikelyType =>
        CanBeInvestment && HealthSavings().IsMatch(Name) ? AccountType.HealthSavings
        : Card().IsMatch(Name) ? AccountType.CreditCard
        : CreditLine().IsMatch(Name) ? AccountType.LineOfCredit
        : CanBeInvestment && Retirement().IsMatch(Name) ? AccountType.Retirement
        : Balance < 0 && !Name.Contains("check", StringComparison.OrdinalIgnoreCase) && !Name.Contains("sav", StringComparison.OrdinalIgnoreCase) ? AccountType.Loan
        : Name.Contains("sav", StringComparison.OrdinalIgnoreCase) ? AccountType.Savings
        : AccountType.Checking;

    /// <summary>What an account like this is usually wanted for. Only ever suggested.</summary>
    public AccountUse LikelyUse => LikelyType switch
    {
        AccountType.Checking => AccountUse.Budgeted,
        AccountType.Savings or AccountType.Retirement or AccountType.HealthSavings or AccountType.Investment => AccountUse.BalanceOnly,
        _ => AccountUse.Payoff,
    };

    [GeneratedRegex(@"\s*\([Xx*•.\s-]*(?<end>\d{2,6})\)\s*$|\s+[Xx*•.]{2,}-?(?<end>\d{2,6})\s*$")]
    private static partial Regex HiddenNumber();

    [GeneratedRegex(@"\b(hsa|health savings)\b", RegexOptions.IgnoreCase)]
    private static partial Regex HealthSavings();

    [GeneratedRegex(@"\b(401\s?\(?k\)?|403\s?\(?b\)?|roth|ira|retirement)(?!\w)", RegexOptions.IgnoreCase)]
    private static partial Regex Retirement();

    [GeneratedRegex(@"\b(card|visa|mastercard|amex)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Card();

    [GeneratedRegex(@"\b(heloc|loc|line of credit)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CreditLine();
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

    public List<Receipt> Receipts { get; set; } = [];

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
