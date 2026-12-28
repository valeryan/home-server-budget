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

    /// <summary>The answer made no sense. It isn't asked again until someone says so.</summary>
    public bool Failed { get; set; }
}

/// <summary>Someone said that something which looks regular isn't a recurring item, so setup stops asking.</summary>
public class NotRecurring
{
    public int Id { get; set; }

    [MaxLength(600)]
    public required string Key { get; set; }
}
