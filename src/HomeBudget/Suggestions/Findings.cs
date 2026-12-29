using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Rules;
using HomeBudget.Spending;

namespace HomeBudget.Suggestions;

/// <summary>Something in an account's history that no rule covers, with what it probably is.</summary>
/// <param name="Existing">A recurring item someone already added that seems to be the same thing.</param>
/// <param name="IsPast">It stopped, or it only came once, so there may be nothing to expect.</param>
/// <param name="IsHabit">It keeps coming, just not on set days: a donation someone sometimes skips, or a transfer whenever pay arrives.</param>
/// <param name="Newest">The last day there is any history for. What is due next comes after it.</param>
/// <param name="IsMove">The bank's words say it went to a debt or an account that isn't connected here, so it isn't shopping.</param>
public record Finding(Pattern Pattern, Suggestion Suggestion, RecurringItem? Existing, bool IsBill, bool IsRecurring = true, bool AsksEachTime = false, bool IsPast = false, bool IsMove = false, bool IsHabit = false, DateOnly Newest = default)
{
    public string Key => Pattern.Key;

    /// <summary>Sure enough to be checked before anyone looks. Someone still has to press the button.</summary>
    public bool IsLikely => Existing is not null || IsHabit && (IsBill || Pattern.Other is not null) || !IsPast && Pattern.Rhythm is not null
        && (Pattern.Times > 2 && (IsBill || Pattern.Other is not null)
            // The same amount on schedule this often isn't shopping, whatever the AI makes of the name.
            || Pattern is { Times: > 3, IsSteady: true }
            || Suggestion.IsPayment && RuleText.AccountEnding(Pattern.Last.Description) is not null);

    /// <summary>Why it isn't likely enough, for whoever decides.</summary>
    public string? Doubt => IsLikely ? null
        : IsPast ? Pattern.Seen.Count == 1 ? $"It only came once, on {Show.FullDay(Pattern.Last.Date)}." : $"The last one was on {Show.FullDay(Pattern.Last.Date)}."
        : IsHabit ? "It's the same amount each time, but not on set days."
        : Pattern.Rhythm is null ? "It doesn't come on a steady schedule yet." : Pattern.Times < 3 ? "It only came twice so far." : "It could be ordinary shopping.";
}

/// <summary>What the setup guide still has to ask about one account. Worked out from what is saved, so it can be left and picked up at any time.</summary>
public class Findings
{
    private readonly SpendingData data;
    private readonly Suggester suggester;
    private readonly Account account;

    /// <summary>The last day the bank sent anything for the account. Nothing can be missing after it.</summary>
    private readonly DateOnly newest;

    public Findings(SpendingData data, Account account)
    {
        (this.data, this.account, suggester) = (data, account, new Suggester(data));
        var rules = data.Rules.Where(rule => !rule.IsOff).ToList();
        newest = data.Bank.Where(b => b.BankAccount.AccountId == account.Id && !b.IsPending).Select(b => b.Date).DefaultIfEmpty().Max();
        var mine = suggester.Bills.Where(pattern => pattern.Account == account).ToList();
        foreach (var pattern in Patterns.Together(mine.Where(pattern => !rules.Exists(rule => Matcher.Fits(rule, pattern.Last)))))
        {
            var suggestion = suggester.For(pattern);
            if (suggester.Apart(pattern) is { } apart) suggestion = suggestion with { Markers = apart };
            var answer = data.Answers.TryGetValue(pattern.Key, out var said) ? said : (PatternKind?)null;
            // Planned on another account, for as long as its rule is there.
            if (answer == PatternKind.Elsewhere && rules.Exists(rule => rule.RecurringItem is not null && Matcher.FitsAnywhere(rule, pattern.Last))) continue;
            if (answer == PatternKind.Elsewhere) answer = PatternKind.Recurring;
            var isRecurring = answer is null ? (IsRecurring(pattern) || IsEveryBudget(pattern) || IsHabit(pattern)) && !IsLeftOver(pattern) : answer == PatternKind.Recurring;
            var isHabit = isRecurring && (IsEveryBudget(pattern) || IsHabit(pattern));
            var existing = isRecurring ? suggester.AlreadyThere(pattern, suggestion) : null;
            var finding = new Finding(pattern, suggestion, existing, suggester.LabelFor(pattern)?.IsBill == true, isRecurring, answer == PatternKind.AskEachTime,
                isRecurring && existing is null && answer is null && !isHabit && IsPast(pattern), pattern is { Other: null, IsMoneyIn: false } && (RuleText.IsMove($"{pattern.Last.Description} {suggestion.Payee}") || suggestion.Category?.Name == "Debt Payments"), isHabit, newest);
            if (pattern.IsMoneyIn && pattern.Other is null)
            {
                if (answer is null && (RuleText.IsOwnMove(pattern.Last.Description) || string.IsNullOrWhiteSpace(pattern.Last.Payee) && RuleText.IsOwnMoney(pattern.Last.Description))) continue;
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

    /// <summary>Long enough after it was due that it isn't just late. One without a schedule gets a month and a half.</summary>
    private bool IsPast(Pattern pattern) => pattern.Rhythm is not { } rhythm ? pattern.Seen.Count == 1 || pattern.Last.Date.AddDays(45) < newest
        : rhythm.Next.AddDays(rhythm.Repeats switch { Repeats.Weekly => 7, < Repeats.Monthly => 10, Repeats.Monthly => 15, _ => 45 }) < newest;

    /// <summary>A transfer that comes about once in each budget, such as whenever pay arrives, but on no set day.</summary>
    private bool IsEveryBudget(Pattern pattern)
    {
        if (pattern is not { Other: not null, Rhythm: null, Seen.Count: > 5 } || account.LengthNow is not { } length || pattern.Last.Date.AddDays(45) < newest) return false;
        var days = (double)DaysIn(length);
        var recent = pattern.Seen.TakeLast(12).Select(bank => bank.Date.DayNumber).ToList();
        var gaps = recent.Zip(recent.Skip(1), (one, next) => next - one).ToList();
        return gaps.All(gap => gap >= days * 0.5 && gap <= days * 1.75) && Math.Abs(gaps.Average() - days) <= days * 0.2;
    }

    /// <summary>The same amount many times without a schedule, for a bill or beside other amounts at the same place. It can be skipped for a while, so only a long silence ends it.</summary>
    private bool IsHabit(Pattern pattern)
    {
        if (pattern is not { Other: null, IsMoneyIn: false, Rhythm: null, IsSteady: true }) return false;
        if (!(pattern.Smallest is not null && Patterns.IsNowAndThen(pattern.Seen)) && !(pattern.Seen.Count > 7 && suggester.LabelFor(pattern)?.IsBill == true)) return false;
        var longest = pattern.Seen.Zip(pattern.Seen.Skip(1), (one, next) => next.Date.DayNumber - one.Date.DayNumber).Max();
        return newest.DayNumber - pattern.Last.Date.DayNumber <= Math.Clamp(longest * 5 / 2, 45, 120);
    }

    private bool IsRecurring(Pattern pattern)
    {
        if (pattern.IsMoneyIn || pattern.Other is not null) return pattern.Rhythm is not null;
        // Several on one day are purchases, whatever the AI says.
        if (pattern.Seen.Count > 1 && pattern.Seen[0].Date == pattern.Last.Date) return false;
        // Groceries can happen to be weekly. A changing amount only makes a bill if the AI agrees or can't say.
        return suggester.LabelFor(pattern) is { Failed: false } label ? label.IsBill || pattern is { Rhythm: not null, IsSteady: true, Times: > 2 }
            : pattern is { Rhythm: not null, Times: > 2 };
    }

    private static decimal DaysIn(BudgetLength length) => length switch { BudgetLength.OneWeek => 7m, BudgetLength.TwoWeeks => 14, BudgetLength.FourWeeks => 28, BudgetLength.TwiceAMonth => 15.2m, _ => 30.4m };

    /// <summary>What an amount spent over the whole history comes to in each budget.</summary>
    public decimal PerBudget(decimal total, BudgetLength length)
    {
        var bank = data.Bank.Where(b => b.BankAccount.AccountId == account.Id && !b.IsPending).ToList();
        if (bank.Count == 0) return 0;
        // No further back than what the total was added up from.
        var days = Math.Min(bank.Max(b => b.Date).DayNumber - bank.Min(b => b.Date).DayNumber, Patterns.DaysToLookAt) + 1;
        var budget = DaysIn(length);
        return total / Math.Max(days, budget) * budget;
    }

    /// <summary>What the history has for a fund, going by the rules that count toward it.</summary>
    public decimal SortedInto(RecurringItem fund)
    {
        var rules = data.Rules.Where(rule => !rule.IsOff).ToList();
        return data.Bank.Where(b => b.BankAccount.AccountId == account.Id && b is { IsPending: false, IsMoneyIn: false } && b.Date >= newest.AddDays(-Patterns.DaysToLookAt)
            && rules.Find(rule => Matcher.Fits(rule, b))?.SpendingFundId == fund.Id).Sum(b => -b.Amount);
    }
}
