using System.ComponentModel.DataAnnotations;

namespace HomeBudget.Data;

/// <summary>What the AI made of something the bank wrote. Only ever a suggestion, so it is kept apart from everything real.</summary>
public class Label
{
    public int Id { get; set; }

    /// <summary>The part of the bank's text that stays the same, which is also what a rule would look for.</summary>
    [MaxLength(500)]
    public required string Text { get; set; }

    [MaxLength(100)]
    public string? Payee { get; set; }

    public int? CategoryId { get; set; }
    public Category? Category { get; set; }

    /// <summary>Something that comes on a schedule, not everyday spending.</summary>
    public bool IsBill { get; set; }

    /// <summary>Which instructions the AI had. An answer from older ones is used until there is a new one.</summary>
    public int Version { get; set; }

    /// <summary>The answer made no sense. It isn't asked again until someone says so.</summary>
    public bool Failed { get; set; }
}

public enum PatternKind
{
    /// <summary>It looks regular, and isn't.</summary>
    NotRecurring,

    /// <summary>It comes on a schedule, even if the history doesn't show it.</summary>
    Recurring,

    /// <summary>It can be for different things, so each one waits for a person.</summary>
    AskEachTime,

    /// <summary>It's planned on another account than it was paid from.</summary>
    Elsewhere,
}

/// <summary>What someone said about something in the bank's history, so the setup guide doesn't suggest otherwise again.</summary>
public class PatternAnswer
{
    public int Id { get; set; }

    [MaxLength(600)]
    public required string Key { get; set; }

    public PatternKind Kind { get; set; }
}
