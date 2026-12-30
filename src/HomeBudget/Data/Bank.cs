using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using HomeBudget.Rules;

namespace HomeBudget.Data;

/// <summary>One bank that Plaid reads for the app.</summary>
public class BankConnection
{
    public int Id { get; set; }

    /// <summary>What Plaid needs to let us in, encrypted. Whoever has it can read every transaction.</summary>
    [MaxLength(4000)]
    public required string ProtectedSecret { get; set; }

    /// <summary>The bank's name. Null if Plaid hasn't said. There can be several, one on each line.</summary>
    [MaxLength(500)]
    public string? BankNames { get; set; }

    public IReadOnlyList<string> Banks => BankNames?.Split('\n') ?? [];

    /// <summary>The last time everything came through.</summary>
    public DateTimeOffset? LastChecked { get; set; }

    /// <summary>Why the last check didn't work, or what the bank wants someone to do.</summary>
    [MaxLength(500)]
    public string? Problem { get; set; }

    /// <summary>Someone went through the accounts it reaches and moved on, so the setup guide can too.</summary>
    public bool AccountsChosen { get; set; }

    /// <summary>When it was made. Null if that was before the app kept track.</summary>
    public DateTimeOffset? Added { get; set; }

    /// <summary>The last time it was checked, also if that didn't work.</summary>
    public DateTimeOffset? LastTried { get; set; }

    /// <summary>The bank stopped letting Plaid in, and only a person can fix that.</summary>
    public bool NeedsSignIn { get; set; }

    /// <summary>Plaid's own name for the connection.</summary>
    [MaxLength(200)]
    public required string ItemId { get; set; }

    /// <summary>How far Plaid's changes have been read.</summary>
    [MaxLength(1000)]
    public string? Cursor { get; set; }

    /// <summary>Plaid is still getting the first history from the bank.</summary>
    public bool IsCollecting { get; set; }

    public List<BankAccount> Accounts { get; set; } = [];

    public string Name => Banks.Count == 0 ? "Your bank" : string.Join(", ", Banks);
}

/// <summary>What Plaid knows this app by. There is at most one.</summary>
public class PlaidClient
{
    public int Id { get; set; }

    [MaxLength(200)]
    public required string ClientId { get; set; }

    [MaxLength(2000)]
    public required string ProtectedSecret { get; set; }

    /// <summary>For Plaid's made-up banks. Everything in the budget is practice too then, and gets erased before real banks.</summary>
    public bool IsPractice { get; set; }
}

/// <summary>A page at Plaid that someone may still finish on. It's kept until Plaid has forgotten it, so a finished sign-in can't be missed.</summary>
public class PlaidSignIn
{
    public int Id { get; set; }

    [MaxLength(2000)]
    public required string ProtectedLinkToken { get; set; }

    public DateTimeOffset Started { get; set; }

    /// <summary>The bank that is being signed in to again. Null for a new one.</summary>
    public int? ConnectionId { get; set; }
    public BankConnection? Connection { get; set; }

    /// <summary>Someone closed the page without connecting anything. They can still go back to it.</summary>
    public bool IsLeft { get; set; }

    [MaxLength(500)]
    public string? Problem { get; set; }

    /// <summary>Plaid's page works for half an hour.</summary>
    public DateTimeOffset PageEnds => Started.AddMinutes(30);

    /// <summary>Plaid remembers what came of it for six hours after that.</summary>
    public DateTimeOffset Ends => Started.AddHours(7);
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

    /// <summary>What reaches it. Null once that was disconnected.</summary>
    public int? ConnectionId { get; set; }
    public BankConnection? Connection { get; set; }

    /// <summary>What Plaid says it is. Null for one from before that.</summary>
    public AccountType? SaidType { get; set; }

    /// <summary>Everything up to its connection's cursor was brought in. Not so if it wasn't in use for a while.</summary>
    public bool HasAll { get; set; }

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
        SaidType is { } said ? said
        : CanBeInvestment && HealthSavings().IsMatch(Name) ? AccountType.HealthSavings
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

    /// <summary>
    /// Which one here this probably is under a new id. That happens when a bank is added again, or when Plaid can't match an
    /// account up any more. Null if none or several could be. Only ever suggested, because names and digits can repeat.
    /// </summary>
    public BankAccount? LikelySame(IEnumerable<BankAccount> all)
    {
        if (AccountId is not null) return null;
        var before = all.Where(CanReplace).ToList();
        return before.Where(old => old.Name == Name).ToList() is [var named] ? named
            : LastDigits is not null && before.Where(old => old.LastDigits == LastDigits && old.LikelyType == LikelyType).ToList() is [var alike] ? alike : null;
    }

    /// <summary>Whether this can take the place of one in use. A connection that still works keeps its own accounts, unless the same bank was added again.</summary>
    public bool CanReplace(BankAccount old) => old.AccountId is not null && (old.IsMissing
        || old.ConnectionId < ConnectionId && (old.Connection is { NeedsSignIn: true } || old.Connection?.BankNames is { } bank && bank == Connection?.BankNames));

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

    /// <summary>Plaid's guess at a tidy name for whoever was paid.</summary>
    [MaxLength(200)]
    public string? Payee { get; set; }

    /// <summary>The payee, or whoever the bank's own words name. Worked out each time, so what the bank sent stays as it was.</summary>
    public string? Who => string.IsNullOrWhiteSpace(Payee) ? RuleText.NameIn(Description) : Payee.Trim();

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
