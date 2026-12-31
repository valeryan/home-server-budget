using HomeBudget.Data;
using HomeBudget.Spending;

namespace HomeBudget.Rules;

/// <summary>
/// Runs the rules on what the bank sent. It only ever adds a transaction or links to one a person recorded, and
/// nothing is linked unless a rule or a person said what it is.
/// </summary>
public class Matcher(SpendingData data)
{
    /// <summary>The two sides of a transfer can reach the banks a few days apart.</summary>
    public const int TransferDays = 5;

    /// <summary>What it recorded, for the caller to save.</summary>
    public List<Transaction> Added { get; } = [];

    public void Run()
    {
        var open = data.Bank.Where(b => b is { IsPending: false, TransactionId: null, Transaction: null, IsLeftToPeople: false }
            && CanSort(b)).OrderBy(b => b.Date).ThenBy(b => b.Id).ToList();
        foreach (var bank in open)
        {
            if (Pair(bank) || !SpendingData.IsForReview(bank)) continue;
            foreach (var rule in data.Rules.Where(rule => !rule.IsOff && Fits(rule, bank)).Take(1)) Apply(rule, bank);
        }

        // The other side of a transfer may have come first, before anything said that it was one.
        foreach (var bank in open.Where(b => b.Transaction is null)) Pair(bank);
    }

    /// <summary>Rules sort what is on accounts in use, but nothing on an investment account, which isn't part of a budget.</summary>
    public static bool CanSort(BankTransaction bank) => bank.BankAccount is { AccountId: not null, Account: not { IsInvestment: true } };

    /// <summary>Whether a rule describes a bank transaction. A bill on one account is never settled from another without a person.</summary>
    public static bool Fits(Rule rule, BankTransaction bank) => FitsAnywhere(rule, bank)
        && (rule.RecurringItem is not { } item || (bank.IsMoneyIn ? item.ToAccountId : item.FromAccountId) == bank.BankAccount.AccountId);

    /// <summary>The same, whichever account its bill or transfer is planned on.</summary>
    public static bool FitsAnywhere(Rule rule, BankTransaction bank)
    {
        var amount = Math.Abs(bank.Amount);
        if (amount < rule.SmallestAmount || amount > rule.LargestAmount || bank.Amount == 0) return false;
        if (rule.Type == MoneyType.Expense && bank.IsMoneyIn || rule.Type == MoneyType.Income && !bank.IsMoneyIn) return false;
        if (rule.Type == MoneyType.Transfer && rule.OtherAccountId == bank.BankAccount.AccountId) return false;

        return Says(bank, rule.Contains) && IsInTime(rule.RecurringItem, rule.DaysFromDue, bank.Date)
            && (rule.Around is not { } around || rule.DaysFromDue is not { } days || DaysFromYearly(around, bank.Date) <= days);
    }

    /// <summary>Whether a day is close enough to when something is due. One without due dates can come any day.</summary>
    public static bool IsInTime(RecurringItem? item, int? days, DateOnly day) => item is null || days is null || !(DaysFromDue(item, day) > days);

    /// <summary>How far a day is from the nearest time a day of the year comes around, which can be in the year before or after.</summary>
    public static int DaysFromYearly(DateOnly around, DateOnly day) =>
        Enumerable.Range(-1, 3).Min(years => SpendingData.Apart(around.AddYears(day.Year + years - around.Year), day));

    /// <summary>How far a day is from the nearest time an item is due, moved ones too. Null if it has no due dates of its own.</summary>
    public static int? DaysFromDue(RecurringItem item, DateOnly day) => item.TermsOn(day).Schedule.DaysFrom(day) is not { } usual ? null
        : item.Changes.Select(change => change.Date).OfType<DateOnly>().Select(moved => SpendingData.Apart(moved, day)).Append(usual).Min();

    /// <summary>Whether what the bank sent has some text in it.</summary>
    public static bool Says(BankTransaction bank, string text)
    {
        var pattern = RuleText.Clean(text);
        return RuleText.Clean(bank.Description).Contains(pattern) || RuleText.Clean(bank.Payee).Contains(pattern);
    }

    /// <summary>Links the second side of a transfer whose first side is already matched.</summary>
    private bool Pair(BankTransaction bank)
    {
        var transfer = data.Waiting(bank, TransferDays)
            .FirstOrDefault(t => t.IsTransfer && t.BankTransactions.Count > 0 && t.Amount == Math.Abs(bank.Amount));
        if (transfer is null) return false;
        Link(bank, transfer);
        bank.Rule = transfer.BankTransactions[0].Rule;
        return true;
    }

    private void Apply(Rule rule, BankTransaction bank)
    {
        var made = Describe(rule, bank);
        if (rule.RecurringItem is { } item)
        {
            var recorded = data.Waiting(bank, 20).FirstOrDefault(t => t.RecurringItemId == item.Id);
            if (recorded is null)
            {
                // It already happened this time, or isn't due. That's worth a person's look.
                if (data.OpenNear(item, bank.Date, amount: made.Amount) is not { } occurrence) return;
                (made.RecurringItemId, made.RecurringItem, made.Scheduled) = (item.Id, item, occurrence.Scheduled);
                if (item.CountsWhenDue) made.CountsOn = data.Book.CalendarFor(item)?.CameEarlyFor(bank.Date, occurrence.Date)?.Start;
            }
            else made = recorded;
        }
        else
        {
            made = data.Waiting(bank).FirstOrDefault(t => t.RecurringItemId is null && t.Amount == made.Amount
                && (made.IsTransfer ? t.FromAccountId == made.FromAccountId && t.ToAccountId == made.ToAccountId : !t.IsTransfer && t.PayeeId == made.PayeeId))
                ?? made;
        }

        if (!data.Transactions.Contains(made))
        {
            data.Transactions.Add(made);
            Added.Add(made);
        }
        // The visits after this one are expected later or sooner now.
        if (made.RecurringItem is { } settled) data.Place(settled);
        Link(bank, made);
        bank.Rule = rule;
    }

    /// <summary>What a rule says a bank transaction was.</summary>
    private static Transaction Describe(Rule rule, BankTransaction bank)
    {
        var account = bank.BankAccount.AccountId;
        var isTransfer = rule.Type == MoneyType.Transfer;
        // A rule for a recurring transfer leaves the other account to the transfer itself.
        var other = !isTransfer ? null : rule.OtherAccountId ?? (bank.IsMoneyIn ? rule.RecurringItem?.FromAccountId : rule.RecurringItem?.ToAccountId);
        var made = new Transaction
        {
            Date = bank.Date,
            Amount = Math.Abs(bank.Amount),
            FromAccountId = !bank.IsMoneyIn ? account : other,
            ToAccountId = bank.IsMoneyIn ? account : other,
            PayeeId = isTransfer ? null : rule.PayeeId,
            Payee = isTransfer ? null : rule.Payee,
        };
        if (rule.CategoryId is not null || rule.SpendingFundId is not null || rule.TowardCategoryId is not null)
        {
            made.Lines.Add(new SplitLine
            {
                Amount = made.Amount, CategoryId = rule.CategoryId, Category = rule.Category,
                SpendingFundId = rule.SpendingFundId, SpendingFund = rule.SpendingFund,
                TowardCategoryId = rule.TowardCategoryId, TowardCategory = rule.TowardCategory,
            });
        }
        return made;
    }

    /// <summary>Ties a bank transaction to what was recorded. The bank's amount wins, and what was entered is remembered.</summary>
    public static void Link(BankTransaction bank, Transaction transaction)
    {
        bank.Transaction = transaction;
        if (!transaction.BankTransactions.Contains(bank)) transaction.BankTransactions.Add(bank);
        transaction.IsKeptWithoutBank = false;
        var amount = Math.Abs(bank.Amount);
        if (amount == transaction.Amount) return;
        transaction.RecordedAmount ??= transaction.Amount;
        transaction.ChangeAmount(amount);
    }
}
