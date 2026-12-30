using System.Text.RegularExpressions;
using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Rules;
using HomeBudget.Spending;

namespace HomeBudget.Suggestions;

public enum SuggestedBy
{
    /// <summary>Nothing to go on yet.</summary>
    Nobody,

    /// <summary>The same thing was sorted by a person before.</summary>
    LastTime,

    /// <summary>The dates, amounts or account numbers give it away.</summary>
    Pattern,

    Ai,
}

/// <summary>The amounts and the days from a due date that tell one payment from others the bank writes the same way.</summary>
public record Markers(decimal? Smallest = null, decimal? Largest = null, int? Days = null);

/// <summary>What something from the bank probably was, and the rule that would say so next time. Nothing happens until a person agrees.</summary>
/// <param name="Due">The bill, income or transfer it seems to settle.</param>
/// <param name="Other">For a transfer, the other account.</param>
/// <param name="Toward">For money coming in, the expense category it will be spent on.</param>
/// <param name="Bank">The one it's about, when that is known.</param>
/// <param name="Markers">What a rule needs besides the bank's text to tell it from other payments.</param>
public partial record Suggestion(
    Pattern Pattern, SuggestedBy By, MoneyType Type, string Reason, string? Payee = null, Category? Category = null,
    RecurringItem? Fund = null, Occurrence? Due = null, Account? Other = null, Category? Toward = null, Markers? Markers = null, BankTransaction? Bank = null)
{
    /// <summary>It settles something that is planned on another account, so no rule can say so next time.</summary>
    public bool IsElsewhere => !Pattern.IsMoneyIn && Due is { Item.FromAccountId: { } planned } && planned != Pattern.Account.Id;

    /// <summary>For a transfer, where the money goes.</summary>
    public Account? To => Type != MoneyType.Transfer ? null : Pattern.IsMoneyIn ? Pattern.Account : Other;
    public bool IsPayment => To?.IsDebt == true;

    /// <summary>Money back for something that was bought, so it's in an expense category.</summary>
    public bool IsRefund => Type == MoneyType.Income && Category is { IsIncome: false };

    /// <summary>Whether there is enough to save as it is.</summary>
    public bool IsComplete => Type == MoneyType.Transfer ? Other is not null : Category is not null;

    /// <summary>The service it was paid through, when nothing says who was really paid.</summary>
    public string? Service => Type == MoneyType.Expense ? RuleText.PaymentService(Payee, Pattern.Text) : null;

    /// <summary>One receipt there can be for several funds, so it takes a person to say that it's all one thing.</summary>
    public bool SellsManyThings => Type == MoneyType.Expense && ManyThings().IsMatch(RuleText.Clean($"{Payee} {Pattern.Text}"));

    [GeneratedRegex(@"\b(WAL-?MART|WM SUPERCENTER|TARGET|COSTCO|SAM'?S CLUB|SAM S CLUB|AMAZON|AMZN|MEIJER|FRED MEYER|BJ'?S WHOLESALE|DOLLAR (GENERAL|TREE)|FAMILY DOLLAR|FIVE BELOW|BIG LOTS|KMART|EBAY)\b")]
    private static partial Regex ManyThings();

    /// <summary>How well it fits the time something was due, in words.</summary>
    public string WhyDue
    {
        get
        {
            if (Due is not { } due || Bank is null) return Reason;
            var paid = Math.Abs(Bank.Amount);
            var apart = Bank.Date.DayNumber - due.Date.DayNumber;
            var days = Math.Abs(apart) == 1 ? "1 day" : $"{Math.Abs(apart)} days";
            var when = apart == 0 ? $"on the day it was due, {Show.Day(due.Date)}" : apart > 0 ? $"{days} after it was due on {Show.Day(due.Date)}" : $"{days} before it was due on {Show.Day(due.Date)}";
            return paid == due.Amount ? $"Same amount, and {when}."
                : $"It's {Show.Money(paid)}, and you budgeted {Show.Money(due.Amount)}. It came {when}. To budget the new amount from now on, press Change.";
        }
    }

    public RuleForm Rule => new(Due?.Item.Name ?? Payee, Pattern.Text.Length > 200 ? Pattern.Text[..200] : Pattern.Text, Type, Markers?.Smallest ?? Pattern.Smallest, Markers?.Largest ?? Pattern.Largest,
        Payee, Category?.Id, Due?.Item.Id, Fund?.Id, Due is null ? Other?.Id : null, Toward?.Id, Due is null ? null : Markers?.Days);

    public TransactionForm For(BankTransaction bank, bool asRule) => new(null, bank.Id, Type, bank.Date, null,
        bank.IsMoneyIn ? Other?.Id : bank.BankAccount.AccountId, bank.IsMoneyIn ? bank.BankAccount.AccountId : Other?.Id,
        Payee, Category?.Id, Fund?.Id, Due?.Item.Id, Due?.Scheduled, Rule: asRule ? Rule : null, TowardId: Toward?.Id);
}

/// <summary>Puts together what the history shows, what people said before and what the AI thinks.</summary>
public class Suggester
{
    private readonly SpendingData data;
    private readonly Dictionary<string, Label> labels;
    private readonly Dictionary<BankTransaction, Pattern> patterns = [];

    public Suggester(SpendingData data)
    {
        this.data = data;
        labels = data.Labels.ToDictionary(label => label.Text);
        All = Patterns.Find(data);
        foreach (var pattern in All) foreach (var bank in pattern.Seen) patterns[bank] = pattern;
    }

    public IReadOnlyList<Pattern> All { get; }

    private IReadOnlyList<Pattern>? bills;

    /// <summary>The same, with a bill that got a new price, new wording or another account put back together. The latest one stands for all of it.</summary>
    public IReadOnlyList<Pattern> Bills => bills ??= Join();

    private List<Pattern> Join()
    {
        var all = All.OrderBy(pattern => pattern.Seen[0].Date).ToList();
        var names = new Dictionary<Pattern, string?>(ReferenceEqualityComparer.Instance);
        string? NameOf(Pattern pattern) => names.TryGetValue(pattern, out var name) ? name : names[pattern] = For(pattern).Payee;
        bool IsOne(Pattern old, Pattern now) => old.Account == now.Account && old.Text == now.Text || now.Other is not null
            || NameOf(old) is { } was && NameOf(now) is { } name && IsSame(was, name);
        static decimal Change(Pattern old, Pattern now) => Math.Abs(Math.Abs(old.Last.Amount) - Math.Abs(now.Seen[0].Amount));

        for (var i = 0; i < all.Count; i++)
        {
            var now = all[i];
            var fits = all.Where(old => old != now && Patterns.Follows(old, now) is not null && IsOne(old, now)).OrderBy(old => Change(old, now)).ThenByDescending(old => old.Last.Date).ToList();
            // One service takes many payments, so each old one goes with whatever is closest to it.
            if (fits.Find(old => !all.Exists(other => other != now && other != old && Change(old, other) < Change(old, now) && Patterns.Follows(old, other) is not null && IsOne(old, other))) is not { } before) continue;
            var rhythm = Patterns.Follows(before, now);
            var one = before.Account == now.Account
                ? now with { Seen = [.. before.Seen, .. now.Seen], Rhythm = rhythm, Run = before.Recent.Count + now.Seen.Count, Before = before.Before }
                : now with { Rhythm = rhythm, Run = now.Seen.Count, Before = before };
            names[one] = NameOf(now);
            all[i] = one;
            all.Remove(before);
            // Everything after the one that left moved up, and this one may go back further.
            i = -1;
        }
        return [.. all.OrderBy(pattern => pattern.Text)];
    }

    /// <summary>
    /// The amounts a rule needs when its text is also part of what the bank writes for something else on the account, such as two policies with
    /// one insurer, or the note on transfers to two accounts. Null when the text is enough, or no amounts can tell them apart.
    /// </summary>
    /// <param name="isRecurring">A bill whose text names nobody, such as rent paid by check, always needs its amounts. The next check can be for anything.</param>
    public Markers? Apart(Pattern pattern, bool isRecurring)
    {
        if (pattern.Other is null && pattern is not { Smallest: null, IsMoneyIn: false }) return null;
        var others = pattern.Other is not null ? new[] { pattern.Text }.Concat(pattern.AlsoTexts ?? []).SelectMany(text => Mixed(pattern, text)).Select(bank => Math.Abs(bank.Amount)).ToList() : Bills.Where(other => other != pattern && !other.IsMoneyIn && other.Account == pattern.Account && !other.Seen.Contains(pattern.Last)
            && Matcher.Says(other.Last, pattern.Text)).SelectMany(other => other.Recent).Select(bank => Math.Abs(bank.Amount)).ToList();
        if (others.Count == 0 && !(isRecurring && pattern.NamesNobody)) return null;
        var amounts = pattern.IsSteady ? [pattern.Usual] : pattern.Recent.Select(bank => Math.Abs(bank.Amount)).ToList();
        foreach (var part in new[] { 0.25m, 0.1m, 0.05m, 0 })
        {
            var (low, high) = (decimal.Round(amounts.Min() * (1 - part), 2), decimal.Round(amounts.Max() * (1 + part), 2));
            if (!others.Exists(other => other >= low && other <= high)) return new(low, high);
        }
        return null;
    }

    /// <summary>What a rule that looks for a text would also take, though it went to or came from another account than this transfer.</summary>
    public IEnumerable<BankTransaction> Mixed(Pattern transfer, string text)
    {
        // Banks send different lengths of history, so what is older than the other account's may only be missing its other side.
        var start = data.Bank.Where(bank => bank.BankAccount.AccountId == transfer.Other!.Id).Select(bank => bank.Date).DefaultIfEmpty().Min();
        return All.Where(other => other.Account != transfer.Other && other.Other != transfer.Other)
            .SelectMany(other => other.Seen.Where(bank => other.Other is not null || bank.Date >= start)).Where(bank => Matcher.Says(bank, text));
    }

    /// <summary>The AI can take "Internet Transfer" for an internet bill, so it has no say in what the bank calls a transfer to an account.</summary>
    public Label? LabelFor(Pattern pattern) => pattern.IsMoneyIn || RuleText.IsTransferOut(pattern.Last.Description) ? null : labels.GetValueOrDefault(pattern.Text);

    public Suggestion For(BankTransaction bank)
    {
        var pattern = patterns.GetValueOrDefault(bank)
            ?? new Pattern(bank.BankAccount.Account!, bank.IsMoneyIn, RuleText.Suggest(bank.Description, bank.Payee), [bank]);
        var suggestion = For(pattern);
        return FindDue(bank, suggestion) is { } due ? Settling(suggestion with { Markers = MarkersFor(bank, due.Item), Bank = bank }, due) : suggestion;
    }

    /// <summary>The same, when a person already said which bill, income or transfer it is.</summary>
    public Suggestion For(BankTransaction bank, Occurrence due)
    {
        var suggestion = For(bank);
        var (type, other) = due.Item.Kind switch
        {
            ItemKind.Transfer => (MoneyType.Transfer, bank.IsMoneyIn ? due.Item.FromAccount : due.Item.ToAccount),
            ItemKind.Income => (MoneyType.Income, null),
            _ => (MoneyType.Expense, (Account?)null),
        };
        return Settling(suggestion with { Type = type, Other = other, Markers = MarkersFor(bank, due.Item), Bank = bank }, due);
    }

    /// <summary>The item has a rule for this text, but the amount or the day isn't what it looks for.</summary>
    private bool JustMissed(BankTransaction bank, RecurringItem item) =>
        data.Rules.Where(rule => !rule.IsOff && rule.RecurringItemId == item.Id && Matcher.Says(bank, rule.Contains)).ToList() is { Count: > 0 } known
        && !known.Exists(rule => Matcher.FitsAnywhere(rule, bank));

    /// <summary>
    /// What a rule for a recurring item needs when the bank writes the same for other payments too, as it does for
    /// everything paid through PayPal. Nothing when the text alone is enough.
    /// </summary>
    /// <param name="text">What the rule looks for, if it isn't the usual part.</param>
    public Markers MarkersFor(BankTransaction bank, RecurringItem item, string? text = null)
    {
        if (item.Kind == ItemKind.Transfer) return new();
        var pattern = patterns.GetValueOrDefault(bank);
        if (text is null && pattern?.Smallest is not null) return new(pattern.Smallest, pattern.Largest);
        text ??= RuleText.Suggest(bank.Description, bank.Payee);
        var amount = Math.Abs(bank.Amount);
        // A bill that changes every month is still one bill, if it keeps to a schedule.
        var others = data.Bank.Where(b => b != bank && b.BankAccountId == bank.BankAccountId && b.IsMoneyIn == bank.IsMoneyIn && Matcher.Says(b, text)
            && b.Transaction?.RecurringItemId != item.Id && !(pattern?.Rhythm is not null && pattern.Seen.Contains(b))).ToList();
        if (others.All(other => Patterns.AreAlike([Math.Abs(other.Amount), amount]))) return new();

        // The due date is one more thing to go by, unless this one came nowhere near it.
        var usual = item.TermsOn(bank.Date).Schedule.Repeats switch { Repeats.Weekly => 2, Repeats.EveryTwoWeeks => 3, _ => 5 };
        var days = Matcher.DaysFromDue(item, bank.Date) is <= 10 and var apart ? Math.Max(usual, apart) : (int?)null;
        var near = others.Where(other => Matcher.IsInTime(item, days, other.Date)).Select(other => Math.Abs(other.Amount)).ToList();
        // As wide as it can be for a price change, without reaching one of the others.
        foreach (var part in days is null ? new[] { 0.1m } : [0.25m, 0.1m])
        {
            var (low, high) = (decimal.Round(amount * (1 - part), 2), decimal.Round(amount * (1 + part), 2));
            if (amount >= 10 && days is not null) (low, high) = (decimal.Floor(low), decimal.Ceiling(high));
            if (!near.Exists(other => other >= low && other <= high)) return new(low, high, days);
        }
        return new(amount, amount, days);
    }

    /// <summary>The same without looking for the bill it pays, because there may not be one yet.</summary>
    public Suggestion For(Pattern pattern)
    {
        if (pattern.Other is { } other)
            return new(pattern, SuggestedBy.Pattern, MoneyType.Transfer, $"{pattern.Reason} {((pattern.IsMoneyIn ? pattern.Account : other) is { IsDebt: true } debt ? $"It looks like a payment on {debt.Name}." : "It looks like money moved between your accounts.")}", Other: other);

        var type = pattern.IsMoneyIn ? MoneyType.Income : MoneyType.Expense;
        // One sorted payment through a service says nothing about the next, unless it's the same amount each time.
        var isAnything = !pattern.IsMoneyIn && pattern.Smallest is null && pattern.Rhythm is null && RuleText.PaymentService(LabelFor(pattern)?.Payee ?? pattern.Last.Payee, pattern.Text) is not null;
        if (!isAnything && LastTime(pattern) is { } before)
        {
            return new(pattern, SuggestedBy.LastTime, type, $"You sorted one like it this way on {Show.Day(before.Date)}. {pattern.Reason}",
                before.Payee?.Name, before.Lines[0].Category, before.Lines[0].SpendingFund is { } fund && IsOpen(fund, pattern) ? fund : null,
                Toward: before.Lines[0].TowardCategory is { IsRetired: false } toward ? toward : null);
        }

        // A store that sends money back is refunding what was bought there.
        if (pattern.IsMoneyIn && pattern.Rhythm is null && All.FirstOrDefault(other => !other.IsMoneyIn && other.Other is null && other.Text == pattern.Text && other.Account == pattern.Account) is { } purchases
            && For(purchases) is { Category: not null } bought)
            return new(pattern, SuggestedBy.Pattern, type, $"You've bought things there, so it looks like a refund. {pattern.Reason}", bought.Payee, bought.Category, bought.Fund);

        var label = LabelFor(pattern);
        var name = label?.Payee ?? pattern.Last.Who;
        var payee = name is null ? null : data.Payees.Find(p => !p.IsRetired && IsSame(p.Name, name))?.Name ?? name;
        var category = pattern.IsMoneyIn ? IncomeCategory(pattern) : isAnything ? null : label?.Category is { IsRetired: false } known ? known : null;
        var by = label is { Failed: false } ? SuggestedBy.Ai : category is not null ? SuggestedBy.Pattern : SuggestedBy.Nobody;
        return new(pattern, by, type, pattern.Reason, payee, category, FundFor(pattern, category));
    }

    /// <summary>The spending fund for a category, if it's clear which one.</summary>
    public RecurringItem? FundFor(Pattern pattern, Category? category) => category is null || pattern.IsMoneyIn ? null
        : data.Items.Where(item => item.Kind == ItemKind.SpendingFund && item.Covers(category.Id) && IsOpen(item, pattern)).ToList() is [var only] ? only : null;

    private static bool IsOpen(RecurringItem fund, Pattern pattern) =>
        fund.FromAccountId == pattern.Account.Id && (fund.EndsOn is null || fund.EndsOn >= pattern.Last.Date);

    private Transaction? LastTime(Pattern pattern) => data.Bank
        .Where(b => b.Transaction is { IsByHand: true, IsTransfer: false, RecurringItemId: null, Lines: [{ Category.IsRetired: false }] }
            && b.IsMoneyIn == pattern.IsMoneyIn && RuleText.Suggest(b.Description, b.Payee) == pattern.Text)
        .MaxBy(b => b.Date)?.Transaction;

    /// <summary>Deposits are few and easy to tell apart, so they need no AI.</summary>
    private Category? IncomeCategory(Pattern pattern)
    {
        // A tenant's rent and money from someone's own savings can both say "transfer", so only a person can tell.
        if (pattern.MayBeOwnMoney) return null;
        var name = pattern.Rhythm is { Repeats: <= Repeats.Monthly } && pattern.Seen.Count > 2 ? "Paycheck"
            : pattern.Last.Description.Contains("refund", StringComparison.OrdinalIgnoreCase) || All.Any(other => !other.IsMoneyIn && other.Text == pattern.Text) ? "Refunds"
            : null;
        return data.Categories.Find(c => c is { IsIncome: true, IsRetired: false } && c.Name == name);
    }

    // Bills and other things that were expected

    private static Suggestion Settling(Suggestion suggestion, Occurrence due) => suggestion with
    {
        By = suggestion.By == SuggestedBy.Nobody ? SuggestedBy.Pattern : suggestion.By, Due = due, Fund = null, Toward = null, Payee = due.Item.Payee?.Name ?? suggestion.Payee, Category = due.Item.Category ?? suggestion.Category,
        Reason = $"It looks like {due.Item.Name}, {Show.Money(due.Amount)}, due {Show.Day(due.Date)}{(due.Item.FromAccount is { } planned && !suggestion.Pattern.IsMoneyIn && planned != suggestion.Pattern.Account ? $", which you planned to pay from {planned.Name}" : "")}. {suggestion.Pattern.Reason}",
    };

    private Occurrence? FindDue(BankTransaction bank, Suggestion suggestion)
    {
        var account = bank.BankAccount.AccountId;
        var amount = Math.Abs(bank.Amount);
        var text = RuleText.Clean($"{bank.Description} {bank.Payee}");
        var due = data.Items
            .Where(item => item.Kind == (suggestion.Type switch { MoneyType.Transfer => ItemKind.Transfer, MoneyType.Income => ItemKind.Income, _ => ItemKind.Bill }))
            .Select(item => (Item: item, Due: data.OpenNear(item, bank.Date))).Where(found => found.Due is not null)
            .OrderBy(found => Math.Abs(found.Due!.Amount - amount)).ToList();
        if (due.Find(found => (bank.IsMoneyIn ? found.Item.ToAccountId : found.Item.FromAccountId) == account && Fits(found.Item, found.Due!)).Due is { } here) return here;
        // A new price or a late payment can be outside what its rule allows. The rule's text still says what it was.
        if (due.Find(found => (bank.IsMoneyIn ? found.Item.ToAccountId : found.Item.FromAccountId) == account && SpendingData.Apart(found.Due!.Date, bank.Date) <= (found.Due.Amount == amount ? 14 : 7)
            && Math.Abs(found.Due.Amount - amount) <= found.Due.Amount * 0.4m && JustMissed(bank, found.Item)).Due is { } changed) return changed;

        // Someone may have paid it from another account this time. Its own rule has to know it, because an amount alone says little there.
        return bank.IsMoneyIn ? null : due.Find(found => found.Item.FromAccountId != account && found.Item.TakesFrom(account, suggestion.Other?.Id)
            && data.Rules.Exists(rule => !rule.IsOff && rule.RecurringItemId == found.Item.Id && Matcher.FitsAnywhere(rule, bank))).Due;

        bool Fits(RecurringItem item, Occurrence due)
        {
            var apart = Math.Abs(due.Amount - amount);
            var isClose = apart <= Math.Max(1, due.Amount * 0.05m);
            if (suggestion.Type == MoneyType.Transfer) return isClose && (bank.IsMoneyIn ? item.FromAccountId : item.ToAccountId) == suggestion.Other?.Id;
            var isNamed = new[] { item.Name, item.Payee?.Name }.OfType<string>().Any(name =>
                suggestion.Payee is { } payee && IsSame(name, payee) || RuleText.Clean(name) is { Length: >= 5 } clean && text.Contains(clean));
            // The exact amount within days of the due date says more than a category the AI guessed.
            return isNamed ? apart <= due.Amount * 0.4m
                : isClose && (suggestion.Type == MoneyType.Income || item.CategoryId == suggestion.Category?.Id && suggestion.Category is not null
                    || apart == 0 && SpendingData.Apart(due.Date, bank.Date) <= 5);
        }
    }

    /// <summary>A recurring item someone already added that seems to be this, and has no rule yet.</summary>
    public RecurringItem? AlreadyThere(Pattern pattern, Suggestion suggestion)
    {
        var kind = suggestion.Type switch { MoneyType.Transfer => ItemKind.Transfer, MoneyType.Income => ItemKind.Income, _ => ItemKind.Bill };
        var usual = pattern.Usual;
        var text = RuleText.Clean($"{pattern.Last.Description} {pattern.Last.Payee}");
        return data.Items
            .Where(item => item.Kind == kind && (pattern.IsMoneyIn ? item.ToAccountId : item.FromAccountId) == pattern.Account.Id
                && !data.Rules.Exists(rule => rule.RecurringItemId == item.Id)
                && (kind != ItemKind.Transfer || (pattern.IsMoneyIn ? item.FromAccountId : item.ToAccountId) == pattern.Other?.Id))
            .Select(item => (Item: item, Terms: item.Terms.MaxBy(terms => terms.From)!))
            .Where(one =>
            {
                var apart = Math.Abs(one.Terms.Amount - usual);
                var isNamed = new[] { one.Item.Name, one.Item.Payee?.Name }.OfType<string>().Any(name =>
                    suggestion.Payee is { } payee && IsSame(name, payee) || RuleText.Clean(name) is { Length: >= 5 } clean && text.Contains(clean));
                if (isNamed) return apart <= usual * 0.4m;
                // Someone may have named it "Power" and rounded the amount, so the day it's due has to agree.
                return pattern.Rhythm is { } rhythm && rhythm.IsLike(one.Terms.Schedule)
                    && (apart <= Math.Max(1, usual * 0.05m) || apart <= usual * 0.25m && one.Item.CategoryId == suggestion.Category?.Id && suggestion.Category is not null);
            })
            .OrderBy(one => Math.Abs(one.Terms.Amount - usual)).FirstOrDefault().Item;
    }

    /// <summary>Whether two names are the same payee, apart from punctuation, spaces and an ending such as "Supercenter".</summary>
    public static bool IsSame(string one, string other)
    {
        var (a, b) = (Letters(one), Letters(other));
        if (a == b) return a.Length > 0;
        var (shorter, longer) = one.Length < other.Length ? (one, other) : (other, one);
        return Letters(shorter).Length >= 5 && longer.StartsWith(shorter + " ", StringComparison.OrdinalIgnoreCase);
    }

    private static string Letters(string name) => string.Concat(name.Where(char.IsLetterOrDigit)).ToUpperInvariant();
}
