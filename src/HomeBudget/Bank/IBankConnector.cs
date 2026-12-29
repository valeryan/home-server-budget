using HomeBudget.Data;

namespace HomeBudget.Bank;

/// <param name="Gone">What the bank took back since the last time. Null if the service never says.</param>
/// <param name="IsCollecting">Whether older history is still on its way.</param>
public record BankFeed(
    IReadOnlyList<BankFeedAccount> Accounts, IReadOnlyList<string> Problems, IReadOnlyList<string>? Banks = null, IReadOnlyList<string>? Gone = null, bool IsCollecting = false);

/// <param name="Balance">Money owed is negative. Null if the bank didn't say.</param>
/// <param name="BalanceDate">The day the balance is from.</param>
/// <param name="Type">Null if the service doesn't say.</param>
/// <param name="IsAll">These are all of its transactions, and not only what changed.</param>
/// <param name="IsRead">False if its transactions couldn't be read this time.</param>
/// <param name="IsLoaded">False while its history is still on its way, which the setup guide waits for.</param>
public record BankFeedAccount(string Id, string Name, decimal? Balance, DateOnly BalanceDate, IReadOnlyList<BankFeedTransaction> Transactions, AccountType? Type = null,
    bool IsAll = true, bool IsRead = true, bool IsLoaded = true);

public record BankFeedTransaction(string Id, DateOnly Date, decimal Amount, string Description, string? Payee, bool IsPending);

/// <summary>Reads the bank through a service. Another one can take its place by filling this in.</summary>
public interface IBankConnector
{
    /// <summary>The most days the service gives in one request.</summary>
    int DaysPerRequest { get; }

    /// <summary>How far back the service goes.</summary>
    int DaysOfHistory { get; }

    /// <summary>Turns what someone pasted into the secret that is kept. A setup token works only once.</summary>
    Task<string> ConnectAsync(string pasted, CancellationToken stop = default);

    /// <summary>Reads every account, with its transactions from start up to but not including end.</summary>
    Task<BankFeed> ReadAsync(string secret, DateOnly start, DateOnly end, CancellationToken stop = default);
}

/// <summary>A reason the bank can't be read. The message never holds an address or a key.</summary>
public class BankProblem(string message) : Exception(message);
