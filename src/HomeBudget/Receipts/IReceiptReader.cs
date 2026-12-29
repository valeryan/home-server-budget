namespace HomeBudget.Receipts;

/// <param name="Mark">The letter next to the item, which on many receipts tells food from the rest.</param>
/// <param name="Code">The letter after the price, which on many receipts tells how it's taxed.</param>
public record ReadItem(string Name, decimal Price, string Mark = "", string Code = "");

/// <param name="Rate">In percent.</param>
public record PrintedTax(decimal Rate, decimal Amount);

/// <summary>A receipt as the AI read it. Any of it can be wrong, but the numbers have to agree with each other.</summary>
public record ReadReceipt(string? Store, DateOnly? Date, IReadOnlyList<ReadItem> Items, decimal? Subtotal, IReadOnlyList<PrintedTax> Taxes, decimal? Total)
{
    /// <summary>There is no receipt in the picture, or nothing on it can be made out.</summary>
    public static readonly ReadReceipt Nothing = new(null, null, [], null, [], null);

    public decimal Sum => Items.Sum(item => item.Price);

    /// <summary>The total less the subtotal, because the small print of the tax lines is misread more often than those two.</summary>
    public decimal? Tax
    {
        get
        {
            var printed = Taxes.Sum(tax => tax.Amount);
            if (Total is not { } total) return null;
            return Sum + printed != total && Subtotal is { } subtotal && subtotal <= total ? total - subtotal : printed;
        }
    }

    public bool AddsUp => Items.Count > 0 && Total is { } total && Sum + Tax == total;

    /// <summary>How far the items are from the total.</summary>
    public decimal Off => Total is { } total ? Math.Abs(total - Sum - (Tax ?? 0)) : decimal.MaxValue;
}

/// <summary>Reads photos of receipts. The rest of the app doesn't know which AI does it.</summary>
public interface IReceiptReader
{
    /// <summary>False when no AI is set up. Receipts can still be kept, and split by hand.</summary>
    bool IsOn { get; }

    Task PrepareAsync(Action<string> progress, CancellationToken stop);

    /// <summary>Null when the answer can't be used.</summary>
    /// <param name="again">The first answer didn't add up, so the same one isn't wanted.</param>
    Task<ReadReceipt?> ReadAsync(byte[] photo, bool again, CancellationToken stop);

    /// <summary>The category that fits each item best, in the same order. Null for one it has no answer for.</summary>
    Task<IReadOnlyList<string?>> SortAsync(string? store, IReadOnlyList<(string Name, decimal Price)> items, IReadOnlyList<string> categories, CancellationToken stop);

    /// <summary>Whether the store on a receipt is the one that was paid. Null when it can't tell.</summary>
    /// <param name="paid">What the bank says, or the payee someone typed.</param>
    Task<bool?> IsSameStoreAsync(string store, string paid, CancellationToken stop);
}
