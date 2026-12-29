using System.ComponentModel.DataAnnotations;

namespace HomeBudget.Data;

public enum ReceiptState
{
    /// <summary>Only the photo is wanted, such as for a bill.</summary>
    Kept,

    /// <summary>The AI hasn't read it yet.</summary>
    Waiting,

    /// <summary>It was used before, and someone wants it read again.</summary>
    Again,

    /// <summary>It has been read, and nobody has checked it.</summary>
    Read,

    /// <summary>The AI couldn't make anything of it.</summary>
    Failed,

    /// <summary>Someone checked it and saved.</summary>
    Used,
}

/// <summary>A photo of a receipt and what was read from it. Until someone saves with it, that is only a suggestion.</summary>
public class Receipt
{
    public int Id { get; set; }

    [MaxLength(256)]
    public string? AddedBy { get; set; }

    public DateOnly AddedOn { get; set; }

    public ReceiptState State { get; set; }

    /// <summary>
    /// What the bank sent for it. Once the bank has something, the receipt stays with that, because what is recorded can be
    /// removed and sorted again. With neither this nor a transaction, it still waits for someone to use it.
    /// </summary>
    public int? BankTransactionId { get; set; }
    public BankTransaction? BankTransaction { get; set; }

    public int? TransactionId { get; set; }
    public Transaction? Transaction { get; set; }

    [MaxLength(100)]
    public string? Store { get; set; }

    /// <summary>The AI is certain that this store isn't the one that was paid. Null when it can't tell.</summary>
    public bool? IsOtherStore { get; set; }

    public DateOnly? Date { get; set; }
    public decimal? Total { get; set; }

    /// <summary>All of the tax, which is the total less what the items come to.</summary>
    public decimal? Tax { get; set; }

    public List<ReceiptLine> Lines { get; set; } = [];

    /// <summary>Kept apart, because most of the time only the rest is needed.</summary>
    public ReceiptPhoto? Photo { get; set; }

    public bool IsLoose => BankTransactionId is null && TransactionId is null;

    public bool IsWaiting => State is ReceiptState.Waiting or ReceiptState.Again;

    /// <summary>Someone still has to do something with it.</summary>
    public bool IsOpen => IsLoose || IsWaiting || State is ReceiptState.Read or ReceiptState.Failed;
}

/// <summary>A JPEG, made smaller by the browser before it was sent.</summary>
public class ReceiptPhoto
{
    public const int Biggest = 6_000_000;

    [Key]
    public int ReceiptId { get; set; }

    public required byte[] Content { get; set; }
}

public class ReceiptLine
{
    public int Id { get; set; }
    public int ReceiptId { get; set; }

    /// <summary>Where it is on the receipt, from the top.</summary>
    public int Position { get; set; }

    /// <summary>As the store prints it.</summary>
    [MaxLength(100)]
    public required string Name { get; set; }

    /// <summary>Before tax.</summary>
    public decimal Price { get; set; }

    /// <summary>In percent. Zero if it isn't taxed, and null if the receipt doesn't tell.</summary>
    public decimal? TaxRate { get; set; }

    public int? CategoryId { get; set; }
    public Category? Category { get; set; }
}
