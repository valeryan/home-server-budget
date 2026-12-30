using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Rules;
using HomeBudget.Spending;

namespace HomeBudget.Suggestions;

/// <summary>Something in an account's history that no rule covers, with what it probably is.</summary>
/// <param name="Existing">A recurring item someone already added that seems to be the same thing.</param>
/// <param name="IsPast">It stopped, or it only came once, so there may be nothing to expect.</param>
/// <param name="Newest">The last day there is any history for. What is due next comes after it.</param>
/// <param name="IsMove">The bank's words say it went to a debt or an account that isn't connected here, so it isn't shopping.</param>
public record Finding(Pattern Pattern, Suggestion Suggestion, RecurringItem? Existing, bool IsBill, bool IsRecurring = true, bool AsksEachTime = false, bool IsPast = false, bool IsMove = false, DateOnly Newest = default)
{
    public string Key => Pattern.Key;

    /// <summary>Sure enough to be checked before anyone looks. Someone still has to press the button.</summary>
    public bool IsLikely => Existing is not null || !IsPast && !AsksEachTime && !Pattern.MayBeOwnMoney && Pattern.Rhythm is not null
        && (Pattern.Times > 2 && (IsBill || Pattern.Other is not null)
            // The same amount on schedule this often isn't shopping, whatever the AI makes of the name.
            || Pattern is { Times: > 3, IsSteady: true }
            || Suggestion.IsPayment && RuleText.AccountEnding(Pattern.Last.Description) is not null);

    /// <summary>Why it isn't likely enough, for whoever decides.</summary>
    public string? Doubt => IsLikely ? null
        : IsPast ? Pattern.Seen.Count == 1 ? $"It only came once, on {Show.FullDay(Pattern.Last.Date)}." : $"The last one was on {Show.FullDay(Pattern.Last.Date)}."
        : AsksEachTime && IsRecurring ? $"The bank writes the same for {(Pattern.Other is null ? "other payments" : "transfers to other accounts")}."
        : Pattern.Rhythm is null ? "It doesn't come on a steady schedule yet." : Pattern.Times < 3 ? "It only came twice so far." : Pattern.MayBeOwnMoney ? "It could be your own money." : Pattern.IsMoneyIn ? null : "It could be ordinary shopping.";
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
        foreach (var found in Patterns.Together(mine.Where(pattern => !rules.Exists(rule => Matcher.Fits(rule, pattern.Last))).Select(pattern => Uncovered(pattern, rules))))
        {
            // A note someone typed can be on transfers to other accounts too, so no rule can go by it.
            var clear = found.Other is null ? [found.Text] : new[] { found.Text }.Concat(found.AlsoTexts ?? []).Where(text => !suggester.Mixed(found, text).Any()).ToList();
            var pattern = clear.Count == 0 ? found : found with { Text = clear[0], AlsoTexts = found.AlsoTexts is null ? null : clear[1..] };
            var suggestion = suggester.For(pattern);
            var answer = data.Answers.TryGetValue(pattern.Key, out var said) ? said : (PatternKind?)null;
            // Planned on another account, for as long as its rule is there.
            if (answer == PatternKind.Elsewhere && rules.Exists(rule => rule.RecurringItem is not null && Matcher.FitsAnywhere(rule, pattern.Last))) continue;
            if (answer == PatternKind.Elsewhere) answer = PatternKind.Recurring;
            var isRecurring = answer is null ? IsRecurring(pattern) && !IsLeftOver(pattern) : answer == PatternKind.Recurring;
            var apart = suggester.Apart(pattern, isRecurring);
            if (apart is not null) suggestion = suggestion with { Markers = apart };
            var existing = isRecurring ? suggester.AlreadyThere(pattern, suggestion) : null;
            var finding = new Finding(pattern, suggestion, existing, suggester.LabelFor(pattern)?.IsBill == true, isRecurring, answer == PatternKind.AskEachTime || (clear.Count == 0 || isRecurring && pattern is { NamesNobody: true, Smallest: null }) && (apart is null || !isRecurring),
                isRecurring && existing is null && answer is null && IsPast(pattern), pattern is { Other: null, IsMoneyIn: false } && (RuleText.IsMove($"{pattern.Last.Description} {suggestion.Payee}") || suggestion.Category?.Name == "Debt Payments"), newest);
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

    /// <summary>Without the payments a rule already takes, such as those of a bill beside others at the same company.</summary>
    private static Pattern Uncovered(Pattern pattern, List<Rule> rules)
    {
        var left = pattern.Seen.Where(bank => !rules.Exists(rule => Matcher.Fits(rule, bank))).ToList();
        return left.Count == pattern.Seen.Count ? pattern : Patterns.Timed(pattern with { Seen = left, Rhythm = null, Run = 0 });
    }

    /// <summary>What remains of a service once every amount that repeats is on its own.</summary>
    private bool IsLeftOver(Pattern pattern) => pattern is { Smallest: null, Rhythm: null }
        && suggester.All.Any(other => other.Account == account && other.IsMoneyIn == pattern.IsMoneyIn && other.Text == pattern.Text && other.Smallest is not null);

    /// <summary>Long enough after it was due that it isn't just late. One without a schedule gets a month and a half.</summary>
    private bool IsPast(Pattern pattern) => pattern.Rhythm is not { } rhythm ? pattern.Seen.Count == 1 || pattern.Last.Date.AddDays(45) < newest
        : rhythm.Next.AddDays(rhythm.Repeats switch { Repeats.Weekly => 7, < Repeats.Monthly => 10, Repeats.Monthly => 15, _ => 45 }) < newest;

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
