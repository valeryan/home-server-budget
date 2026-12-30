using HomeBudget.Data;

namespace HomeBudget.Bank;

/// <summary>What one connection has.</summary>
/// <param name="Gone">What the bank took back since the last time.</param>
/// <param name="IsCollecting">Whether older history is still on its way.</param>
public record BankFeed(
    IReadOnlyList<BankFeedAccount> Accounts, IReadOnlyList<string> Problems, IReadOnlyList<string> Banks, IReadOnlyList<string> Gone, bool IsCollecting);

/// <param name="Balance">Money owed is negative. Null if the bank didn't say.</param>
/// <param name="BalanceDate">The day the balance is from.</param>
/// <param name="IsAll">These are all of its transactions, and not only what changed.</param>
/// <param name="IsRead">False if its transactions couldn't be read this time.</param>
/// <param name="IsLoaded">False while its history is still on its way, which the setup guide waits for.</param>
public record BankFeedAccount(string Id, string Name, decimal? Balance, DateOnly BalanceDate, IReadOnlyList<BankFeedTransaction> Transactions, AccountType Type,
    bool IsAll, bool IsRead, bool IsLoaded);

public record BankFeedTransaction(string Id, DateOnly Date, decimal Amount, string Description, string? Payee, bool IsPending);

/// <summary>A reason the bank can't be read. The message never holds an address or a key.</summary>
public class BankProblem(string message) : Exception(message);
