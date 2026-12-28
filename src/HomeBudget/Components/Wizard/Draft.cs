using HomeBudget.Budgeting;
using HomeBudget.Data;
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
    public string? Payee { get; set; }
    public int? CategoryId { get; set; }
    public decimal? Amount { get; set; }
    public Repeats Repeats { get; set; }
    public DateOnly? Next { get; set; }

    /// <summary>The recurring item that is there already and this belongs to.</summary>
    public int? ItemId { get; set; }

    public bool IsTransfer => Finding.Suggestion.Type == MoneyType.Transfer;

    /// <summary>Nothing left to choose.</summary>
    public bool IsComplete => ItemId is not null || IsTransfer || CategoryId is not null;

    private void Fill(Finding finding)
    {
        Finding = finding;
        var (pattern, suggestion) = (finding.Pattern, finding.Suggestion);
        Payee = suggestion.Payee;
        Name = suggestion.Type switch
        {
            MoneyType.Transfer => pattern.IsMoneyIn ? $"From {suggestion.Other!.Name}" : $"Transfer to {suggestion.Other!.Name}",
            MoneyType.Income when suggestion.Category is { } category => category.Name,
            _ => suggestion.Payee,
        };
        CategoryId = suggestion.Category?.Id;
        Amount = pattern.Usual;
        Repeats = pattern.Rhythm?.Repeats ?? Repeats.Monthly;
        Next = pattern.Rhythm?.Next ?? pattern.Last.Date.AddMonths(1);
        ItemId = finding.Existing?.Id;
    }

    /// <summary>Matches what is on the page to what is there now, without losing what someone is in the middle of.</summary>
    public static List<Draft> Keep(List<Draft> had, IEnumerable<Finding> now, Func<Finding, Draft> make)
    {
        var before = had.ToDictionary(draft => draft.Key);
        return [.. now.Select(finding =>
        {
            if (!before.TryGetValue(finding.Key, out var draft)) return make(finding);
            if (!draft.IsTouched) return make(finding);
            draft.Finding = finding;
            return draft;
        })];
    }

    /// <summary>What to save. A new item starts counting from the first budget, so nothing older shows up as overdue.</summary>
    public Agreed Agree(DateOnly since)
    {
        var (pattern, suggestion) = (Finding.Pattern, Finding.Suggestion);
        var rule = suggestion.Rule with { Name = Name, Payee = Payee, CategoryId = CategoryId, SpendingLimitId = null, RecurringItemId = null, OtherAccountId = suggestion.Other?.Id };
        if (ItemId is not null) return new(rule, ItemId: ItemId);
        if (Next is not { } next) throw new SetupProblem($"Enter when {Name} is due next.");
        var rhythm = pattern.Rhythm is { } found && found.Repeats == Repeats && found.Next == next ? found : new Rhythm(Repeats, next, Repeats == Repeats.TwiceAMonth ? next.Day > 15 ? next.Day - 15 : next.Day + 15 : null);
        var kind = suggestion.Type switch { MoneyType.Transfer => ItemKind.Transfer, MoneyType.Income => ItemKind.Income, _ => ItemKind.Bill };
        var (from, to) = pattern.IsMoneyIn ? (suggestion.Other?.Id, (int?)pattern.Account.Id) : (pattern.Account.Id, suggestion.Other?.Id);
        return new(rule, new(Name ?? "", kind, Amount, rhythm.From(since), null, null, from, to, CategoryId, null));
    }

    /// <summary>What to save for everyday spending, which has no schedule.</summary>
    public Agreed AgreeEveryday()
    {
        var suggestion = Finding.Suggestion;
        return new(suggestion.Rule with { Name = Payee, Payee = Payee, CategoryId = CategoryId, RecurringItemId = null, SpendingLimitId = CategoryId == suggestion.Category?.Id ? suggestion.Limit?.Id : LimitId, OtherAccountId = suggestion.Other?.Id });
    }

    /// <summary>The spending limit for a category someone picked themselves.</summary>
    public int? LimitId { get; set; }
}
