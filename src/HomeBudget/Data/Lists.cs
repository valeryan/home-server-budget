using System.ComponentModel.DataAnnotations;

namespace HomeBudget.Data;

/// <summary>A shared list entry that other things point to. Once it is in use it is retired, not deleted.</summary>
public interface IListEntry
{
    int Id { get; }
    string Name { get; set; }
    bool IsRetired { get; set; }
}

public class Category : IListEntry
{
    public int Id { get; set; }

    [MaxLength(100)]
    public required string Name { get; set; }

    public bool IsIncome { get; set; }
    public bool IsRetired { get; set; }
}

public class Payee : IListEntry
{
    public int Id { get; set; }

    [MaxLength(100)]
    public required string Name { get; set; }

    public bool IsRetired { get; set; }
}
