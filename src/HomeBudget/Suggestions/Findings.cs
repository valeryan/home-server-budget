using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Rules;
using HomeBudget.Spending;

namespace HomeBudget.Suggestions;

/// <summary>Something in an account's history that no rule covers, with what it probably is.</summary>
/// <param name="Existing">A recurring item someone already added that seems to be the same thing.</param>
public record Finding(Pattern Pattern, Suggestion Suggestion, RecurringItem? Existing, bool IsBill)
{
    public string Key => Pattern.Key;

    /// <summary>Sure enough to be checked before anyone looks. Someone still has to press the button.</summary>
    public bool IsLikely => Existing is not null || Pattern is { Rhythm: not null, Seen.Count: > 2 } && (IsBill || Pattern.Other is not null);
}

/// <summary>What the setup guide still has to ask about one account. Worked out from what is saved, so it can be left and picked up at any time.</summary>
public class Findings
{
    private readonly SpendingData data;
    private readonly Suggester suggester;
    private readonly Account account;

    public Findings(SpendingData data, Account account)
    {
        (this.data, this.account, suggester) = (data, account, new Suggester(data));
        var rules = data.Rules.Where(rule => !rule.IsOff).ToList();
        foreach (var pattern in suggester.All.Where(pattern => pattern.Account == account && !rules.Exists(rule => Matcher.Fits(rule, pattern.Last))))
        {
            var suggestion = suggester.For(pattern);
            var isRecurring = !data.NotRecurring.Contains(pattern.Key) && IsRecurring(pattern);
            var finding = new Finding(pattern, suggestion, isRecurring ? suggester.AlreadyThere(pattern, suggestion) : null, suggester.LabelFor(pattern)?.IsBill == true);
            if (pattern.IsMoneyIn && pattern.Other is null)
            {
                if (isRecurring) Income.Add(finding);
            }
            // The side that sends the money is enough. The other one is matched to it.
            else if (isRecurring && !(pattern.IsMoneyIn && pattern.Other!.IsConnected)) Recurring.Add(finding);
            else if (!pattern.IsMoneyIn) Everyday.Add(finding);
        }
        Income.Sort((one, other) => other.Pattern.Total.CompareTo(one.Pattern.Total));
    }

    /// <summary>Deposits that come on a schedule, the largest first.</summary>
    public List<Finding> Income { get; } = [];

    /// <summary>Bills, and regular transfers.</summary>
    public List<Finding> Recurring { get; } = [];

    public List<Finding> Everyday { get; } = [];

    private bool IsRecurring(Pattern pattern)
    {
        if (pattern.IsMoneyIn || pattern.Other is not null) return pattern.Rhythm is not null;
        // Groceries can happen to be weekly. A changing amount only makes a bill if the AI agrees or can't say.
        return suggester.LabelFor(pattern) is { Failed: false } label ? label.IsBill || pattern is { Rhythm: not null, IsSteady: true, Seen.Count: > 2 }
            : pattern is { Rhythm: not null, Seen.Count: > 2 };
    }

    /// <summary>What a category of everyday spending comes to in each budget, going by the whole history.</summary>
    /// <param name="chosen">The category picked on the page for something that isn't saved yet.</param>
    public decimal Average(int categoryId, BudgetLength length, Func<Finding, int?> chosen)
    {
        var bank = data.Bank.Where(b => b.BankAccount.AccountId == account.Id && !b.IsPending).ToList();
        if (bank.Count == 0) return 0;
        var days = bank.Max(b => b.Date).DayNumber - bank.Min(b => b.Date).DayNumber + 1;
        var open = Everyday.Where(finding => chosen(finding) == categoryId).SelectMany(finding => finding.Pattern.Seen).ToHashSet();
        var rules = data.Rules.Where(rule => !rule.IsOff).ToList();
        var total = bank.Where(b => !b.IsMoneyIn && (open.Contains(b)
            || rules.Find(rule => Matcher.Fits(rule, b)) is { Type: MoneyType.Expense, RecurringItemId: null } rule && rule.CategoryId == categoryId)).Sum(b => -b.Amount);
        var budget = length switch { BudgetLength.OneWeek => 7m, BudgetLength.TwoWeeks => 14, BudgetLength.FourWeeks => 28, BudgetLength.TwiceAMonth => 15.2m, _ => 30.4m };
        return total / Math.Max(days, budget) * budget;
    }
}
