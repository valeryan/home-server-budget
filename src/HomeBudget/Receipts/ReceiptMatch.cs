using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Suggestions;

namespace HomeBudget.Receipts;

/// <summary>How sure it is that a receipt is for the purchase it was added to.</summary>
public enum Fit { Good, Doubtful, Wrong }

/// <param name="Reasons">What doesn't agree, as sentences.</param>
public record ReceiptMatch(Fit Fit, IReadOnlyList<string> Reasons)
{
    /// <summary>The bank can take a few days, and once in a while a register's clock is ahead.</summary>
    private const int MostDaysBefore = 7, MostDaysAfter = 1;

    /// <summary>
    /// The total has to be different and also the store or the day before it's surely the wrong one. A tip, cash back or a second
    /// card changes only the total, and another name with the exact total can still be right.
    /// </summary>
    /// <param name="who">The one who was paid, by the name on the page.</param>
    /// <param name="payee">The payee someone chose, which counts for more than what the AI made of the bank's text.</param>
    public static ReceiptMatch Of(Receipt receipt, decimal? amount, DateOnly? date, string? who, bool isInBank, string? payee = null)
    {
        List<string> reasons = [];
        var isOtherTotal = receipt.Total is { } total && amount is { } paid && total != paid;
        if (isOtherTotal) reasons.Add($"It comes to {Show.Money(receipt.Total!.Value)}, and {(isInBank ? "the bank has" : "you have")} {Show.Money(amount!.Value)}.");
        var isOtherStore = receipt is { IsOtherStore: true, Store: { } store } && !new[] { who, payee }.OfType<string>().Any(name => Suggester.IsSame(name, store));
        if (isOtherStore) reasons.Add($"It's from {receipt.Store}, and this was {(string.IsNullOrWhiteSpace(who) ? "somewhere else" : who)}.");
        var isOtherDay = receipt.Date is { } bought && date is { } day && (day.DayNumber - bought.DayNumber) is > MostDaysBefore or < -MostDaysAfter;
        if (isOtherDay) reasons.Add($"It's from {Show.FullDay(receipt.Date!.Value)}, and this was {Show.FullDay(date!.Value)}.");
        // One that isn't for anything yet has nothing to be wrong about. The entry is made from it.
        return new(reasons.Count == 0 ? Fit.Good : isOtherTotal && (isOtherStore || isOtherDay) && !receipt.IsLoose ? Fit.Wrong : Fit.Doubtful, reasons);
    }

    /// <summary>For a receipt that nobody has checked, together with what it was added to.</summary>
    public static bool IsWrong(Receipt receipt) => receipt.State == ReceiptState.Read && (receipt.BankTransaction, receipt.Transaction) switch
    {
        ({ } bank, _) => Of(receipt, Math.Abs(bank.Amount), bank.Date, bank.Payee, true, bank.Transaction?.Payee?.Name).Fit == Fit.Wrong,
        (_, { } entry) => Of(receipt, entry.Amount, entry.Date, entry.Payee?.Name, false).Fit == Fit.Wrong,
        _ => false,
    };
}
