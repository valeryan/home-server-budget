using System.ComponentModel.DataAnnotations;

namespace HomeBudget.Data;

public enum AccountType { Checking, Savings, CreditCard, LineOfCredit, Loan }

public enum AccountUse
{
    /// <summary>Has budgets and a spending page of its own.</summary>
    Budgeted,

    /// <summary>Only shows what is owed and when it will be paid off.</summary>
    Payoff,

    BalanceOnly,
}

public enum BudgetLength { OneWeek, TwoWeeks, FourWeeks, TwiceAMonth, OneMonth }

public class Account
{
    public int Id { get; set; }

    [MaxLength(100)]
    public required string Name { get; set; }

    public AccountType Type { get; set; }
    public AccountUse Use { get; set; }

    /// <summary>What the account is worth at the end of <see cref="BalanceDate"/>. Money owed is negative.</summary>
    public decimal Balance { get; set; }

    public DateOnly BalanceDate { get; set; }

    /// <summary>Yearly interest as a percentage, such as 8.125.</summary>
    public decimal? InterestRate { get; set; }

    public bool IsRetired { get; set; }

    /// <summary>Every set of budget dates this account has used. Each applies until the next one starts.</summary>
    public List<BudgetDates> BudgetDates { get; set; } = [];

    /// <summary>The bank's side of it, when it's connected.</summary>
    public BankAccount? BankAccount { get; set; }

    public bool IsConnected => BankAccount is not null;

    public DateOnly? FirstBudgetStart => Use == AccountUse.Budgeted && BudgetDates.Count > 0 ? BudgetDates.Min(dates => dates.Start) : null;

    public bool IsDebt => IsDebtType(Type);

    public static bool IsDebtType(AccountType type) =>
        type is AccountType.CreditCard or AccountType.LineOfCredit or AccountType.Loan;

    /// <summary>Uses new dates from a day forward. Budgets before that day keep the dates they had.</summary>
    public void ChangeBudgetDates(DateOnly start, BudgetLength length)
    {
        BudgetDates.RemoveAll(dates => dates.Start >= start);
        BudgetDates.Add(new BudgetDates { Start = start, Length = length });
    }
}

public class BudgetDates
{
    public int Id { get; set; }
    public int AccountId { get; set; }
    public DateOnly Start { get; set; }
    public BudgetLength Length { get; set; }
}
