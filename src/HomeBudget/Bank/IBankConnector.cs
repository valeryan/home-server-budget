namespace HomeBudget.Bank;

public record BankFeed(IReadOnlyList<BankFeedAccount> Accounts, IReadOnlyList<string> Problems, IReadOnlyList<string>? Banks = null);

/// <param name="BalanceDate">The day the balance is from. Money owed is negative.</param>
public record BankFeedAccount(string Id, string Name, decimal Balance, DateOnly BalanceDate, IReadOnlyList<BankFeedTransaction> Transactions);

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
