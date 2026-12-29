using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Rules;
using HomeBudget.Setup;
using HomeBudget.Suggestions;

namespace HomeBudget.Components.Wizard;

/// <summary>A finding as it's being looked at. Follows the suggestion until someone changes it.</summary>
public class Draft
{
    public Draft(Finding finding) => Fill(finding);

    public Finding Finding { get; private set; } = null!;
    public string Key => Finding.Key;

    public bool IsOn { get; set; }

    /// <summary>Someone typed something, so a new suggestion can't replace it.</summary>
    public bool IsTouched { get; set; }

    public string? Name { get; set; }
    /// <summary>What the page called it, to tell it from others with one payee.</summary>
    public string? Suggested { get; set; }
    public bool IsNamed => Name != Suggested;

    public string? Payee { get; set; }
    public int? CategoryId { get; set; }
    public decimal? Amount { get; set; }
    public Repeats Repeats { get; set; }
    public DateOnly? Next { get; set; }

    /// <summary>The account it's planned on, which someone can choose. For income, the one it reaches.</summary>
    public int AccountId { get; set; }
    public bool IsElsewhere => AccountId != Finding.Pattern.Account.Id;

    /// <summary>Shown with everything that can be changed.</summary>
    public bool IsOpen { get; set; }

    /// <summary>The recurring item that is there already and this belongs to.</summary>
    public int? ItemId { get; set; }

    public bool IsTransfer => Finding.Suggestion.Type == MoneyType.Transfer;

    public bool IsPayment => Finding.Suggestion.IsPayment;

    /// <summary>Nothing left to choose.</summary>
    public bool IsComplete => ItemId is not null || IsTransfer || CategoryId is not null;

    private void Fill(Finding finding)
    {
        Finding = finding;
        var (pattern, suggestion) = (finding.Pattern, finding.Suggestion);
        Payee = suggestion.Payee ?? (suggestion.Type == MoneyType.Expense ? pattern.Last.Who : null);
        Name = suggestion.Type switch
        {
            MoneyType.Transfer => pattern.IsMoneyIn && !suggestion.IsPayment ? $"From {suggestion.Other!.Name}" : Show.MoveTo(suggestion.To),
            MoneyType.Income when suggestion.Category is { } category => category.Name,
            // A fee names nobody, and still needs something to go by.
            _ => Payee ?? RuleText.MoveName(pattern.Last.Description, pattern.IsMoneyIn) ?? RuleText.Readable(pattern.Text),
        };
        Suggested = Name;
        CategoryId = suggestion.Category?.Id;
        Amount = pattern.Usual;
        Repeats = pattern.Rhythm?.Repeats ?? (suggestion.Type switch { MoneyType.Income => Repeats.NoSchedule, MoneyType.Transfer when pattern.Seen.Count > 2 => Repeats.EveryBudget, _ => Repeats.Monthly });
        Next = pattern.Rhythm?.Next ?? pattern.Last.Date.AddMonths(1);
        // Something that came once in the history can only be expected a year later.
        if (finding.IsPast && pattern is { Seen.Count: 1, IsMoneyIn: false }) (Repeats, Next) = (Repeats.Yearly, pattern.Last.Date.AddYears(1));
        // One that stopped or was skipped would still be due in the past.
        else if (Next <= finding.Newest && (finding.IsPast || pattern.Rhythm is null) && Repeats is not (Repeats.NoSchedule or Repeats.EveryBudget))
            Next = (pattern.Rhythm ?? new Rhythm(Repeats, Next.Value, OtherDay(Repeats, Next.Value))).From(finding.Newest.AddDays(1)).First;
        AccountId = pattern.Account.Id;
        ItemId = finding.Existing?.Id;
    }

    /// <summary>Matches what is on the page to what is there now, without losing what someone is in the middle of.</summary>
    public static List<Draft> Keep(List<Draft> had, IEnumerable<Finding> now, Func<Finding, Draft> make)
    {
        var before = had.ToDictionary(draft => draft.Key);
        return [.. now.Select(finding =>
        {
            if (!before.TryGetValue(finding.Key, out var draft)) return make(finding);
            if (!draft.IsTouched)
            {
                var again = make(finding);
                again.IsOpen = draft.IsOpen;
                return again;
            }
            draft.Finding = finding;
            return draft;
        })];
    }

    /// <summary>What to save. A new item starts counting from a day, such as the first budget.</summary>
    public Agreed Agree(DateOnly since) => Describe(since) with { AlsoTexts = Finding.Pattern.AlsoTexts, Seen = Finding.Pattern };

    private Agreed Describe(DateOnly since)
    {
        var (pattern, suggestion) = (Finding.Pattern, Finding.Suggestion);
        var rule = suggestion.Rule with { Name = Name, Payee = Payee, CategoryId = CategoryId, SpendingFundId = null, RecurringItemId = null, OtherAccountId = suggestion.Other?.Id, TowardCategoryId = null };
        if (ItemId is not null) return new(rule, ItemId: ItemId);
        if (Repeats == Repeats.NoSchedule) return new(rule, new(Name ?? "", ItemKind.Income, null, new Schedule { Repeats = Repeats, First = since }, null, null, null, AccountId, CategoryId, null));
        if (Repeats == Repeats.EveryBudget) return new(rule, new(Name ?? "", ItemKind.Transfer, Amount, new Schedule { Repeats = Repeats, First = since }, null, null,
            pattern.IsMoneyIn ? suggestion.Other?.Id : AccountId, pattern.IsMoneyIn ? AccountId : suggestion.Other?.Id, null, null));
        if (Next is not { } next) throw new SetupProblem($"Enter when {Name} is due next.");
        var rhythm = pattern.Rhythm is { } found && found.Repeats == Repeats && found.Next == next ? found : new Rhythm(Repeats, next, OtherDay(Repeats, next));
        var kind = suggestion.Type switch { MoneyType.Transfer => ItemKind.Transfer, MoneyType.Income => ItemKind.Income, _ => ItemKind.Bill };
        var (from, to) = pattern.IsMoneyIn ? (suggestion.Other?.Id, (int?)AccountId) : (AccountId, suggestion.Other?.Id);
        return new(rule, new(Name ?? "", kind, Amount, rhythm.From(since), null, null, from, to, CategoryId, null));
    }

    /// <summary>The second day of something that comes twice a month, when only one is known.</summary>
    public static int? OtherDay(Repeats repeats, DateOnly day) => repeats != Repeats.TwiceAMonth ? null : day.Day > 15 ? day.Day - 15 : day.Day + 15;
}
