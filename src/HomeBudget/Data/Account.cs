using System.ComponentModel.DataAnnotations;

namespace HomeBudget.Data;

public enum AccountType
{
    Checking, Savings, CreditCard, LineOfCredit, Loan,

    /// <summary>Money for later, such as a 401k or an IRA.</summary>
    Retirement,

    /// <summary>An HSA. It grows like the others, and pays for medical costs.</summary>
    HealthSavings,
    Investment,
}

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

    /// <summary>The most a card or line of credit lets someone owe. Null if it isn't known.</summary>
    public decimal? CreditLimit { get; set; }

    public bool IsRetired { get; set; }

    /// <summary>Every set of budget dates this account has used. Each applies until the next one starts.</summary>
    public List<BudgetDates> BudgetDates { get; set; } = [];

    /// <summary>How long the budgets are that its spending funds are for. Null until someone chooses.</summary>
    public BudgetLength? LengthNow => BudgetDates.MaxBy(dates => dates.Start)?.Length;

    /// <summary>What the balance was each time it was updated. The bank doesn't send old balances, so these can't be looked up later.</summary>
    public List<KnownBalance> Balances { get; set; } = [];

    /// <summary>The bank's side of it, when it's connected.</summary>
    public BankAccount? BankAccount { get; set; }

    /// <summary>What goes in and what's expected of it, for an investment account. Null until someone says.</summary>
    public InvestmentPlan? Investment { get; set; }

    public bool IsConnected => BankAccount is not null;

    public DateOnly? FirstBudgetStart => Use == AccountUse.Budgeted && BudgetDates.Count > 0 ? BudgetDates.Min(dates => dates.Start) : null;

    public bool IsDebt => IsDebtType(Type);

    public static bool IsDebtType(AccountType type) =>
        type is AccountType.CreditCard or AccountType.LineOfCredit or AccountType.Loan;

    /// <summary>Its worth changes by itself, and it's never budgeted.</summary>
    public bool IsInvestment => IsInvestmentType(Type);

    public static bool IsInvestmentType(AccountType type) =>
        type is AccountType.Retirement or AccountType.HealthSavings or AccountType.Investment;

    /// <summary>Uses new dates from a day forward. Budgets before that day keep the dates they had.</summary>
    public void ChangeBudgetDates(DateOnly start, BudgetLength length)
    {
        BudgetDates.RemoveAll(dates => dates.Start >= start);
        BudgetDates.Add(new BudgetDates { Start = start, Length = length });
    }
}

/// <summary>An account's balance at the end of a day.</summary>
public class KnownBalance
{
    public int AccountId { get; set; }
    public Account Account { get; set; } = null!;
    public DateOnly Date { get; set; }
    public decimal Balance { get; set; }

    /// <summary>Keeps the balance an account has now, for the caller to save. The last one of a day is the one that stays.</summary>
    public static async Task KeepAsync(BudgetDb db, Account account)
    {
        var known = account.Id == 0 ? null : await db.Balances.FindAsync(account.Id, account.BalanceDate);
        if (known is null) db.Balances.Add(new KnownBalance { Account = account, Date = account.BalanceDate, Balance = account.Balance });
        else known.Balance = account.Balance;
    }
}

public class BudgetDates
{
    public int Id { get; set; }
    public int AccountId { get; set; }
    public DateOnly Start { get; set; }
    public BudgetLength Length { get; set; }
}
