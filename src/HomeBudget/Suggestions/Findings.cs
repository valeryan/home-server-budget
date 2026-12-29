using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Rules;
using HomeBudget.Spending;

namespace HomeBudget.Suggestions;

/// <summary>Something in an account's history that no rule covers, with what it probably is.</summary>
/// <param name="Existing">A recurring item someone already added that seems to be the same thing.</param>
public record Finding(Pattern Pattern, Suggestion Suggestion, RecurringItem? Existing, bool IsBill, bool IsRecurring = true, bool AsksEachTime = false)
{
    public string Key => Pattern.Key;

    /// <summary>Sure enough to be checked before anyone looks. Someone still has to press the button.</summary>
    public bool IsLikely => Existing is not null || Pattern is { Rhythm: not null, Seen.Count: > 2 } && (IsBill || Pattern.Other is not null);

    /// <summary>Why it isn't likely enough, for whoever decides.</summary>
    public string? Doubt => IsLikely ? null : Pattern.Rhythm is null ? "It doesn't come on a steady schedule yet." : Pattern.Seen.Count < 3 ? "It only came twice so far." : "It could be ordinary shopping.";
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
        var mine = suggester.All.Where(pattern => pattern.Account == account).ToList();
        foreach (var pattern in Patterns.Together(mine.Where(pattern => !rules.Exists(rule => Matcher.Fits(rule, pattern.Last)))))
        {
            var suggestion = suggester.For(pattern);
            var answer = data.Answers.TryGetValue(pattern.Key, out var said) ? said : (PatternKind?)null;
            // Planned on another account, for as long as its rule is there.
            if (answer == PatternKind.Elsewhere && rules.Exists(rule => rule.RecurringItem is not null && Matcher.FitsAnywhere(rule, pattern.Last))) continue;
            if (answer == PatternKind.Elsewhere) answer = PatternKind.Recurring;
            var isRecurring = answer is null ? IsRecurring(pattern) && !IsLeftOver(pattern) : answer == PatternKind.Recurring;
            var finding = new Finding(pattern, suggestion, isRecurring ? suggester.AlreadyThere(pattern, suggestion) : null, suggester.LabelFor(pattern)?.IsBill == true, isRecurring, answer == PatternKind.AskEachTime);
            if (pattern.IsMoneyIn && pattern.Other is null)
            {
                if (answer is null && RuleText.IsOwnMove(pattern.Last.Description)) continue;
                if (isRecurring) Income.Add(finding);
                else if (answer is null && pattern.Seen.Count > 1 && suggestion.Category is null) MoreIncome.Add(finding);
            }
            // The side that sends the money is enough. The other one is matched to it.
            else if (isRecurring && !(pattern.IsMoneyIn && pattern.Other!.IsConnected)) Recurring.Add(finding);
            else if (!pattern.IsMoneyIn) Everyday.Add(finding);
        }
        Income.Sort((one, other) => other.Pattern.Total.CompareTo(one.Pattern.Total));
    }

    /// <summary>Deposits that come on a schedule, the largest first.</summary>
    public List<Finding> Income { get; } = [];

    /// <summary>Other deposits that came more than once.</summary>
    public List<Finding> MoreIncome { get; } = [];

    /// <summary>Bills, and regular transfers.</summary>
    public List<Finding> Recurring { get; } = [];

    /// <summary>Everything else that was paid for, which is what spending funds are made from.</summary>
    public List<Finding> Everyday { get; } = [];

    /// <summary>What remains of a service once every amount that repeats is on its own.</summary>
    private bool IsLeftOver(Pattern pattern) => pattern is { Smallest: null, Rhythm: null }
        && suggester.All.Any(other => other.Account == account && other.IsMoneyIn == pattern.IsMoneyIn && other.Text == pattern.Text && other.Smallest is not null);

    private bool IsRecurring(Pattern pattern)
    {
        if (pattern.IsMoneyIn || pattern.Other is not null) return pattern.Rhythm is not null;
        // Groceries can happen to be weekly. A changing amount only makes a bill if the AI agrees or can't say.
        return suggester.LabelFor(pattern) is { Failed: false } label ? label.IsBill || pattern is { Rhythm: not null, IsSteady: true, Seen.Count: > 2 }
            : pattern is { Rhythm: not null, Seen.Count: > 2 };
    }

    /// <summary>What an amount spent over the whole history comes to in each budget.</summary>
    public decimal PerBudget(decimal total, BudgetLength length)
    {
        var bank = data.Bank.Where(b => b.BankAccount.AccountId == account.Id && !b.IsPending).ToList();
        if (bank.Count == 0) return 0;
        var days = bank.Max(b => b.Date).DayNumber - bank.Min(b => b.Date).DayNumber + 1;
        var budget = length switch { BudgetLength.OneWeek => 7m, BudgetLength.TwoWeeks => 14, BudgetLength.FourWeeks => 28, BudgetLength.TwiceAMonth => 15.2m, _ => 30.4m };
        return total / Math.Max(days, budget) * budget;
    }

    /// <summary>What the history has for a fund, going by the rules that count toward it.</summary>
    public decimal SortedInto(RecurringItem fund)
    {
        var rules = data.Rules.Where(rule => !rule.IsOff).ToList();
        return data.Bank.Where(b => b.BankAccount.AccountId == account.Id && b is { IsPending: false, IsMoneyIn: false }
            && rules.Find(rule => Matcher.Fits(rule, b))?.SpendingFundId == fund.Id).Sum(b => -b.Amount);
    }
}
