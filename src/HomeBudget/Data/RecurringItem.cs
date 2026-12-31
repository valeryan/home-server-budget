using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using HomeBudget.Budgeting;

namespace HomeBudget.Data;

public enum ItemKind
{
    /// <summary>Paid once each time it's due.</summary>
    Bill,

    /// <summary>An amount set aside for each budget, which purchases use up. Works like an envelope of cash.</summary>
    SpendingFund,

    Income,
    Transfer,
}

/// <summary>Something that is expected to happen again and again.</summary>
public class RecurringItem
{
    public int Id { get; set; }

    [MaxLength(100)]
    public required string Name { get; set; }

    public ItemKind Kind { get; set; }

    /// <summary>Where the money leaves. Null for income.</summary>
    public int? FromAccountId { get; set; }
    public Account? FromAccount { get; set; }

    /// <summary>Where the money arrives. Only income and transfers have one.</summary>
    public int? ToAccountId { get; set; }
    public Account? ToAccount { get; set; }

    /// <summary>Money going into a debt pays it down. Between other accounts it's only moved.</summary>
    public bool IsPayment => Kind == ItemKind.Transfer && ToAccount?.IsDebt == true;

    public int? CategoryId { get; set; }
    public Category? Category { get; set; }

    /// <summary>What else counts toward a spending fund, besides its main category.</summary>
    public List<FundCategory> MoreCategories { get; set; } = [];

    /// <summary>Whether something in a category belongs to this, going by the category alone.</summary>
    public bool Covers(int? categoryId) => categoryId is not null && (CategoryId == categoryId || MoreCategories.Exists(more => more.CategoryId == categoryId));

    /// <summary>Whether money moving between these accounts can settle it. A bill can be paid from another account than planned, and still be paid.</summary>
    public bool TakesFrom(int? from, int? to) => to == ToAccountId && from is null == FromAccountId is null;

    public int? PayeeId { get; set; }
    public Payee? Payee { get; set; }

    /// <summary>For income: when it comes early, it counts in the budget it was due in.</summary>
    public bool CountsWhenDue { get; set; }

    /// <summary>The last day it can happen. Null while it is still going.</summary>
    public DateOnly? EndsOn { get; set; }

    /// <summary>Every amount and schedule it has had. Each applies until the next one takes over.</summary>
    public List<RecurringTerms> Terms { get; set; } = [];

    public List<OneTimeChange> Changes { get; set; } = [];

    /// <summary>For a service, what it does once a season besides its regular visits.</summary>
    public List<ServiceExtra> Extras { get; set; } = [];

    /// <summary>For a service, when each visit is expected, worked out from what was charged. See <see cref="Service.Place"/>.</summary>
    [NotMapped]
    public Dictionary<DateOnly, DateOnly> Places { get; set; } = [];

    /// <summary>The extra that a time it's due is for. Null for anything else.</summary>
    public ServiceExtra? ExtraOn(DateOnly scheduled) => Occurrences.VisitsOf(this, scheduled, scheduled).FirstOrDefault()?.Extra;

    /// <summary>What a time it's due costs without a one-time change.</summary>
    public decimal UsualAmount(DateOnly scheduled) => ExtraOn(scheduled)?.Amount ?? TermsOn(scheduled).Amount;

    /// <summary>The amount and schedule on a day, or the first ones if it hadn't started yet.</summary>
    public RecurringTerms TermsOn(DateOnly day) =>
        Terms.Where(terms => terms.From <= day).MaxBy(terms => terms.From) ?? Terms.MinBy(terms => terms.From)!;

    /// <summary>What was decided last, even if it only starts with a later budget.</summary>
    public RecurringTerms LatestTerms => Terms.MaxBy(terms => terms.From)!;

    /// <summary>Uses a new amount and schedule from a day forward. Anything before that day stays as it was.</summary>
    public void ChangeTerms(DateOnly from, decimal amount, Schedule schedule)
    {
        Terms.RemoveAll(terms => terms.From >= from);
        if (Terms.MaxBy(terms => terms.From) is { } current && current.Amount == amount && current.Schedule == schedule)
            return;
        Terms.Add(new RecurringTerms { From = from, Amount = amount, Schedule = schedule });
    }

    /// <summary>Uses a new amount from a day forward, on the same schedule. A change already planned for later still happens.</summary>
    public void ChangeAmount(DateOnly from, decimal amount)
    {
        if (ExtraOn(from) is { } extra)
        {
            extra.Amount = amount;
            return;
        }
        var current = TermsOn(from);
        if (current.Amount == amount) return;
        // A fund covers its whole budget, so it can change from a day before its first terms begin.
        if (current.From >= from) (current.From, current.Amount) = (from, amount);
        else Terms.Add(new RecurringTerms { From = from, Amount = amount, Schedule = current.Schedule });
    }

    /// <summary>The day someone moved a time to, or else the one its schedule puts it on.</summary>
    public DateOnly DaySet(DateOnly scheduled) => Changes.Find(change => change.Scheduled == scheduled)?.Date ?? scheduled;

    /// <summary>The one-time change for an occurrence, added if there isn't one.</summary>
    public OneTimeChange ChangeFor(DateOnly scheduled)
    {
        var change = Changes.Find(c => c.Scheduled == scheduled);
        if (change is null) Changes.Add(change = new OneTimeChange { Scheduled = scheduled });
        return change;
    }
}

/// <summary>One more category that a spending fund covers.</summary>
public class FundCategory
{
    public int RecurringItemId { get; set; }
    public int CategoryId { get; set; }
    public Category? Category { get; set; }
}

public class RecurringTerms
{
    public int Id { get; set; }
    public int RecurringItemId { get; set; }
    public DateOnly From { get; set; }
    public decimal Amount { get; set; }
    public required Schedule Schedule { get; set; }
}

/// <summary>Something a service does once a season for its own price, such as aerating a lawn.</summary>
public class ServiceExtra
{
    public int Id { get; set; }
    public int RecurringItemId { get; set; }

    [MaxLength(100)]
    public required string Name { get; set; }

    /// <summary>About when, from 1 to 12.</summary>
    public int Month { get; set; }
    public decimal Amount { get; set; }
}

/// <summary>A different amount, date or note for one time an item happens.</summary>
public class OneTimeChange
{
    public int Id { get; set; }
    public int RecurringItemId { get; set; }

    /// <summary>The day the schedule puts it on, which is how the occurrence is found.</summary>
    public DateOnly Scheduled { get; set; }

    public decimal? Amount { get; set; }
    public DateOnly? Date { get; set; }

    [MaxLength(1000)]
    public string? Note { get; set; }
}
