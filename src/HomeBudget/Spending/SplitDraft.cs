using HomeBudget.Budgeting;
using HomeBudget.Data;

namespace HomeBudget.Spending;

/// <summary>What a line of a split counts toward. The category says what it was, and the fund is what it uses up.</summary>
public readonly record struct Toward(int? FundId, int? CategoryId)
{
    public bool IsChosen => FundId is not null || CategoryId is not null;

    /// <summary>As the value of a choice on the page.</summary>
    public override string ToString() => IsChosen ? $"{FundId}:{CategoryId}" : "";

    public static Toward Parse(string? text) => text?.Split(':') is [var fund, var category]
        ? new(int.TryParse(fund, out var fundId) ? fundId : null, int.TryParse(category, out var categoryId) ? categoryId : null) : default;

    /// <summary>A category's own fund is nearly always the right one, if it's clear which.</summary>
    /// <remarks>When several cover it, the one it's the main category of comes first.</remarks>
    public static Toward For(int? category, IEnumerable<RecurringItem> funds)
    {
        List<RecurringItem> covering = [.. funds.Where(fund => fund.Covers(category))];
        if (covering.Count > 1) covering.RemoveAll(fund => fund.CategoryId != category);
        return category is null ? default : new(covering is [var only] ? only.Id : null, category);
    }

    /// <summary>The same thing paid from another account, which has funds of its own. What someone kept out of a fund stays out.</summary>
    public Toward MovedTo(IReadOnlyList<RecurringItem> funds, IReadOnlyList<RecurringItem> before)
    {
        var fund = FundId;
        if (fund is null ? For(CategoryId, before).FundId is not null : funds.Any(one => one.Id == fund)) return this;
        return For(CategoryId, funds);
    }
}

public class DraftLine
{
    public string? Name { get; set; }
    public decimal? Price { get; set; }
    public bool IsTaxed { get; set; } = true;

    /// <summary>In percent. Null when nobody has said, and then it's taxed like the ones with the highest rate.</summary>
    public decimal? Rate { get; set; }

    /// <summary>The rate was worked back from tax in whole cents, so it's only close.</summary>
    public bool IsAbout { get; set; }

    public Toward Toward { get; set; }
}

/// <summary>A split while someone works on it, from a receipt, from what was saved before, or by hand.</summary>
public class SplitDraft
{
    private IReadOnlyList<ReceiptLine> read = [];

    /// <summary>When all of the tax was shared by price, the one rate that comes to, in percent. Whole cents make it only close.</summary>
    private decimal? common;

    public List<DraftLine> Lines { get; init; } = [];
    public decimal? Tax { get; set; }
    public bool IsFromReceipt { get; private init; }

    /// <summary>The different tax rates on the receipt, highest first.</summary>
    public IReadOnlyList<decimal> Rates { get; private set; } = [];

    /// <summary>What each line gets of the tax, as it will be saved.</summary>
    public decimal[] Shares => Cents.Share(Tax ?? 0, [.. Forms.Select(form => form.TaxWeight)]);

    public IReadOnlyList<LineForm> Forms => [.. Lines.Select(line => new LineForm(line.Name, line.Price, line.IsTaxed, line.Toward.CategoryId, line.Toward.FundId, RateOf(line)))];

    /// <summary>How much of an amount isn't in the split yet. Below zero when it has too much.</summary>
    public decimal MissingFrom(decimal? amount) => (amount ?? 0) - Lines.Sum(line => line.Price ?? 0) - (Tax ?? 0);

    /// <summary>What was saved, if it's more than an amount and a category.</summary>
    public static SplitDraft? Of(Transaction saved)
    {
        if (saved.Lines.Count < 2 && !saved.Lines.Exists(line => line.Name is not null || line.Tax is not null)) return null;
        var tax = saved.Lines.Sum(line => line.Tax ?? 0);
        var byPrice = Cents.Share(tax, [.. saved.Lines.Select(line => line.Tax is null ? 0 : line.Amount - line.Tax.Value)]);
        var isByPrice = saved.Lines.Select(line => line.Tax ?? 0).SequenceEqual(byPrice);
        var taxed = saved.Lines.Where(line => line.Tax is not null).Sum(line => line.Amount - line.Tax!.Value);
        return new SplitDraft
        {
            Tax = tax, common = isByPrice && tax > 0 && taxed > 0 ? tax / taxed * 100 : null,
            Lines = [.. saved.Lines.Select(line => new DraftLine
            {
                Name = line.Name, Price = line.Amount - (line.Tax ?? 0), IsTaxed = line.Tax is not null, Toward = new(line.SpendingFundId, line.CategoryId),
                // Worked back from the cents, so that saving again gives every line exactly the tax it had.
                Rate = isByPrice || line.Tax is not { } share || line.Amount == share ? null : share / (line.Amount - share) * 100, IsAbout = true,
            })],
        };
    }

    /// <param name="funds">The spending funds it can use.</param>
    public static SplitDraft From(Receipt receipt, IReadOnlyList<RecurringItem> funds)
    {
        var draft = new SplitDraft
        {
            IsFromReceipt = true, Tax = receipt.Tax,
            Lines = [.. receipt.Lines.Select(line => new DraftLine
            {
                Name = line.Name, Price = line.Price, IsTaxed = line.TaxRate != 0, Rate = line.TaxRate > 0 ? line.TaxRate : null, Toward = Toward.For(line.CategoryId, funds),
            })],
        };
        draft.Compare(receipt);
        return draft;
    }

    /// <summary>Takes the choice of tax rates from a receipt, and leaves the lines alone.</summary>
    public void Compare(Receipt receipt)
    {
        read = receipt.Lines;
        Rates = [.. read.Select(line => line.TaxRate).OfType<decimal>().Where(rate => rate > 0).Distinct().OrderDescending()];
    }

    private decimal? RateOf(DraftLine line) => line.Rate ?? (Rates.Count > 0 ? common is { } about ? Rates.MinBy(rate => Math.Abs(rate - about)) : Rates[0] : Lines.Max(other => other.Rate));

    /// <summary>
    /// Which of the receipt's rates a line has. On something cheap, tax in whole cents can look like another rate, so the
    /// receipt is asked first.
    /// </summary>
    public decimal ShownRate(DraftLine line)
    {
        var rate = RateOf(line) ?? Rates[0];
        if (!line.IsAbout && Rates.Contains(rate)) return rate;
        return read.FirstOrDefault(one => one.Name == line.Name && one.Price == line.Price)?.TaxRate is > 0 and var printed && Math.Abs(printed - rate) * line.Price!.Value <= 1
            ? printed : Rates.MinBy(one => Math.Abs(one - rate));
    }

    /// <param name="rate">Null for no tax.</param>
    public static void ChangeRate(DraftLine line, decimal? rate) => (line.IsTaxed, line.Rate, line.IsAbout) = (rate is not null, rate ?? line.Rate, false);
}
