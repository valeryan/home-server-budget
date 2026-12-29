using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Receipts;
using HomeBudget.Suggestions;

namespace HomeBudget.Spending;

/// <summary>The entry a receipt is held against, the way it is on the page right now.</summary>
/// <param name="Who">Who the bank says was paid, or what someone typed.</param>
/// <param name="Payee">What someone typed.</param>
public readonly record struct Purchase(decimal? Amount, DateOnly? Date, string? Who, string? Payee, bool IsInBank, bool CanSplit);

/// <summary>
/// The receipt of an entry while someone works on it, and the split that comes from it. What someone did themselves always stays
/// until they say otherwise, and photos only go when the entry is saved or closed.
/// </summary>
/// <param name="now">The entry as it is now.</param>
/// <param name="fill">Makes the split from a receipt, together with whatever else it fills in.</param>
public class ReceiptDesk(ReceiptStore receipts, Func<Purchase> now, Func<Receipt, SplitDraft> fill)
{
    private readonly List<Receipt> removed = [];

    /// <summary>The split as it was saved, as it was when a reading was asked for, and as it came out of the receipt.</summary>
    private string? saved, asked, filled;
    private int? filledFrom;

    /// <summary>What was read before someone asked for it to be read again.</summary>
    private int[] before = [];
    private bool isAsked, isSettled;
    private (bool IsSettled, bool IsOffered) earlier;

    /// <summary>With what was read from it.</summary>
    public Receipt? Receipt { get; private set; }

    /// <summary>Any more there are, oldest first.</summary>
    public List<Receipt> Others { get; } = [];
    public SplitDraft? Split { get; set; }

    /// <summary>Someone knows better than the comparison.</summary>
    public bool IsAccepted { get; private set; }

    /// <summary>It was read, and there already is a split that someone may want to keep.</summary>
    public bool IsOffered { get; private set; }

    /// <summary>Reading it again gave nothing, so nothing changed.</summary>
    public bool CouldNotReadAgain { get; private set; }

    public Receipt? LastRemoved => removed.LastOrDefault();
    public bool IsFromReceipt => Split is { IsFromReceipt: true } && filledFrom == Receipt?.Id;

    /// <summary>Only while it still has to be checked.</summary>
    public ReceiptMatch? Match => Receipt is not { State: ReceiptState.Read } receipt ? null
        : now() is var entry ? ReceiptMatch.Of(receipt, entry.Amount, entry.Date, entry.Who, entry.IsInBank, entry.Payee) : null;

    /// <summary>It's surely for something else, so nothing is filled in from it unless someone says to.</summary>
    public bool IsRefused => !IsAccepted && !isSettled && Match?.Fit == Fit.Wrong;

    /// <summary>The receipt that saving the entry uses.</summary>
    public int? UsedId => IsRefused ? null : Receipt?.Id;

    public async Task StartAsync(SplitDraft? split, IEnumerable<Receipt> all, Receipt? first)
    {
        (Split, saved) = (split, Print(split));
        Others.AddRange(all);
        if ((first ?? Others.LastOrDefault()) is { } receipt) await LoadAsync(receipt.Id);
    }

    /// <summary>Shows a receipt, or how far along the one that is there has got.</summary>
    public async Task LoadAsync(int id)
    {
        var found = await receipts.FindAsync(id);
        if (Receipt?.Id != id)
        {
            if (Receipt is { } last && !Others.Exists(other => other.Id == last.Id)) Others.Add(last);
            Reset();
        }
        Others.RemoveAll(other => other.Id == id);
        Receipt = found;
        if (found is null) return;
        if (found.IsWaiting)
        {
            (isSettled, IsOffered) = (false, false);
            return;
        }
        if (isAsked && (found.State == ReceiptState.Failed || found.Lines.Select(line => line.Id).SequenceEqual(before)))
        {
            // Nothing new came out, so what was read the first time must not come back over someone's changes.
            (isAsked, CouldNotReadAgain) = (false, found.Lines.Count > 0);
            (isSettled, IsOffered) = earlier;
        }
        if (!Settle() && !IsRefused) Split?.Compare(found);
    }

    /// <summary>
    /// Fills in or offers what was read, once, as soon as nothing speaks against it. The entry can change so that a receipt fits
    /// after all, so this is asked again after every change.
    /// </summary>
    /// <returns>Whether anything changed.</returns>
    public bool Settle()
    {
        if (isSettled || Receipt is not { State: ReceiptState.Read } || !now().CanSplit || IsRefused) return false;
        // Someone who asked for it wants the new split, unless they went on by hand in the meantime.
        if (Split is null || isAsked && Print(Split) == asked) Use();
        else
        {
            Split.Compare(Receipt);
            (isSettled, isAsked, IsOffered) = (true, false, true);
        }
        return true;
    }

    /// <summary>Takes the split from the receipt.</summary>
    public void Use()
    {
        Split = fill(Receipt!);
        (filled, filledFrom) = (Print(Split), Receipt!.Id);
        (isSettled, isAsked, IsOffered) = (true, false, false);
    }

    public void Accept()
    {
        IsAccepted = true;
        Settle();
    }

    /// <summary>Someone's own split is the right one. Until that is saved, the receipt still has to be checked.</summary>
    public async Task KeepMineAsync()
    {
        IsOffered = false;
        if (Print(Split) != saved) return;
        await receipts.FinishAsync(Receipt!.Id);
        await LoadAsync(Receipt.Id);
    }

    public void SplitByHand(SplitDraft split)
    {
        Split = split;
        if (Receipt is not null && !IsRefused) split.Compare(Receipt);
    }

    public async Task ReadAgainAsync()
    {
        var id = Receipt!.Id;
        earlier = (isSettled, IsOffered);
        (asked, before) = (Print(Split), [.. Receipt.Lines.Select(line => line.Id)]);
        (isAsked, isSettled, IsOffered, CouldNotReadAgain) = (true, false, false, false);
        await receipts.ReadAgainAsync(id);
        await LoadAsync(id);
    }

    /// <summary>Takes a receipt off the entry. The photo goes with <see cref="FinishAsync"/>.</summary>
    /// <returns>Whether what it filled in went too, because nobody had changed it.</returns>
    public async Task<bool> RemoveAsync(int id)
    {
        if ((Receipt?.Id == id ? Receipt : Others.Find(other => other.Id == id)) is not { } gone) return false;
        removed.Add(gone);
        Others.RemoveAll(other => other.Id == id);
        var isUntouched = filledFrom == id && Split is not null && Print(Split) == filled;
        if (isUntouched) Split = null;
        if (Receipt?.Id != id)
        {
            // The one in front was only offered because of the split that just went.
            if (isUntouched) (isSettled, IsOffered) = (false, false);
            Settle();
            return isUntouched;
        }
        Reset();
        Receipt = null;
        if (Others.LastOrDefault() is { } next) await LoadAsync(next.Id);
        return isUntouched;
    }

    /// <summary>Puts the one that was removed last back. A newer one stays in front.</summary>
    public async Task PutBackAsync()
    {
        if (LastRemoved is not { } last) return;
        removed.Remove(last);
        if (Receipt is null || Receipt.Id < last.Id) await LoadAsync(last.Id);
        else
        {
            Others.Add(last);
            Others.Sort((one, other) => one.Id.CompareTo(other.Id));
        }
    }

    /// <summary>Deletes the photos that were removed, as part of a change that can be undone.</summary>
    public async Task<Undo> FinishAsync(Undo undo)
    {
        foreach (var receipt in removed) await receipts.RemoveAsync(receipt.Id, undo);
        removed.Clear();
        return undo;
    }

    public bool HasRemoved => removed.Count > 0;

    private void Reset() => (IsAccepted, IsOffered, CouldNotReadAgain, isAsked, isSettled) = (false, false, false, false, false);

    /// <summary>Tells whether someone changed a split.</summary>
    private static string? Print(SplitDraft? split) => split is null ? null
        : FormattableString.Invariant($"{split.Tax ?? 0:0.00}\n") + string.Join('\n', split.Lines.Select(line => FormattableString.Invariant($"{line.Name}\t{line.Price:0.00}\t{line.IsTaxed}\t{line.Rate}\t{line.Toward}")));
}
