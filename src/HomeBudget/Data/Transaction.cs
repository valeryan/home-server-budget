using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace HomeBudget.Data;

/// <summary>Money that moved, as the household recorded it.</summary>
public class Transaction
{
    public int Id { get; set; }
    public DateOnly Date { get; set; }

    /// <summary>
    /// A day in the budget it counts in, when that isn't the one it moved in, such as a paycheck that came before a holiday.
    /// The same day as <see cref="Date"/> means someone chose to leave it. Null if nobody has said.
    /// </summary>
    public DateOnly? CountsOn { get; set; }

    /// <summary>The day that decides its budget. Real balances go by <see cref="Date"/>.</summary>
    [NotMapped]
    public DateOnly BudgetDay => CountsOn ?? Date;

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

    /// <summary>The bank's side of it. A transfer between two connected accounts has one from each.</summary>
    public List<BankTransaction> BankTransactions { get; set; } = [];

    /// <summary>What someone entered, when the bank's amount turned out to be different and replaced it.</summary>
    public decimal? RecordedAmount { get; set; }

    /// <summary>A person recorded or changed it, so rules leave it alone.</summary>
    public bool IsByHand { get; set; }

    [MaxLength(256)]
    public string? RecordedBy { get; set; }

    public DateOnly? RecordedOn { get; set; }

    /// <summary>Someone checked that the bank will never send it, such as spending from cash.</summary>
    public bool IsKeptWithoutBank { get; set; }

    /// <summary>How the amount is divided. The lines add up to <see cref="Amount"/>.</summary>
    public List<SplitLine> Lines { get; set; } = [];

    /// <summary>The ones added before the bank had it. The others are with the bank's side.</summary>
    public List<Receipt> OwnReceipts { get; set; } = [];

    /// <summary>Oldest first.</summary>
    [NotMapped]
    public IEnumerable<Receipt> Receipts => OwnReceipts.Concat(BankTransactions.SelectMany(bank => bank.Receipts)).OrderBy(receipt => receipt.Id);

    /// <summary>How much it raises or lowers an account's balance.</summary>
    public decimal EffectOn(int accountId) =>
        (ToAccountId == accountId ? Amount : 0) - (FromAccountId == accountId ? Amount : 0);

    public bool IsTransfer => FromAccountId is not null && ToAccountId is not null;

    /// <summary>Money going into a debt pays it down. Between other accounts it's only moved.</summary>
    public bool IsPayment => IsTransfer && ToAccount?.IsDebt == true;

    /// <summary>
    /// Whether a line sets money that came into an account aside for a fund or an expense category. Income and money
    /// moved in can. A refund is in an expense category itself, and only takes something off what was spent.
    /// </summary>
    public bool SetsAside(SplitLine line, int accountId) => ToAccountId == accountId
        && (line.TowardCategoryId is not null || line.SpendingFundId is not null && (IsTransfer || line.Category is { IsIncome: true }));

    /// <summary>Money coming back for something that was bought, rather than money earned.</summary>
    public bool IsRefund => FromAccountId is null && Lines.Exists(line => line.Category is { IsIncome: false });

    public BankTransaction? InBank(int accountId) => BankTransactions.Find(bank => bank.BankAccount.AccountId == accountId);

    /// <summary>Changes the amount and keeps the lines adding up to it, each with the share it had.</summary>
    public void ChangeAmount(decimal amount)
    {
        if (Lines.Count > 0)
        {
            var parts = Budgeting.Cents.Share(amount, [.. Lines.Select(line => line.Amount)]);
            for (var i = 0; i < parts.Length; i++) Lines[i].Amount = parts[i];
        }
        Amount = amount;
    }
}

public class SplitLine
{
    public int Id { get; set; }
    public int TransactionId { get; set; }

    /// <summary>With its share of the tax.</summary>
    public decimal Amount { get; set; }

    /// <summary>What it was, for a line of a split.</summary>
    [MaxLength(100)]
    public string? Name { get; set; }

    /// <summary>The part of the amount that is tax. Null if the line isn't taxed.</summary>
    public decimal? Tax { get; set; }

    public int? CategoryId { get; set; }
    public Category? Category { get; set; }

    /// <summary>The spending fund it uses up or adds to, if any.</summary>
    public int? SpendingFundId { get; set; }
    public RecurringItem? SpendingFund { get; set; }

    /// <summary>For money coming in, the expense category it will be spent on. Null if it goes into a fund or isn't for anything yet.</summary>
    public int? TowardCategoryId { get; set; }
    public Category? TowardCategory { get; set; }
}
