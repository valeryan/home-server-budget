using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Rules;
using HomeBudget.Setup;
using HomeBudget.Spending;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Suggestions;

/// <summary>Something found in the history that a person agreed to.</summary>
/// <param name="Item">A recurring item to add. Null when it's everyday spending, or belongs to one that is there.</param>
/// <param name="Fund">The new fund its purchases count toward.</param>
/// <param name="ItemId">The recurring item it belongs to, when that is there already. The item itself isn't changed.</param>
/// <param name="Seen">What it was found as. Needed when it's planned on another account than it was paid from so far.</param>
public record Agreed(RuleForm Rule, ItemForm? Item = null, int? ItemId = null, NewFund? Fund = null, IReadOnlyList<string>? AlsoTexts = null, Pattern? Seen = null);

/// <summary>A fund to add, for each budget of an account.</summary>
/// <param name="Categories">What it covers, the main one first.</param>
public record NewFund(int AccountId, IReadOnlyList<int> Categories, string Name, decimal? Amount, DateOnly Start);

/// <summary>Saves what the setup guide finds. It only ever adds, so whatever was set up by hand stays as it is.</summary>
public class WizardStore(IDbContextFactory<BudgetDb> databases, BudgetChanges changes)
{
    /// <summary>Saves all of it or none, then sorts everything once.</summary>
    /// <param name="ask">The keys of what a person wants to look at each time.</param>
    public async Task<Undo> AcceptAsync(IReadOnlyList<Agreed> agreed, IReadOnlyList<NewFund>? funds = null, IReadOnlyList<string>? ask = null)
    {
        var undo = new Undo();
        await using (var db = await databases.CreateDbContextAsync())
        {
            await using var all = await db.Database.BeginTransactionAsync();
            var added = new Dictionary<NewFund, int>(ReferenceEqualityComparer.Instance);
            foreach (var fund in funds ?? [])
            {
                if (fund.Categories.Count == 0) throw new SetupProblem($"Choose a category for {fund.Name}.");
                var item = await PutAsync(db, new(fund.Name, ItemKind.SpendingFund, fund.Amount, new Schedule { Repeats = Repeats.EveryBudget, First = fund.Start },
                    null, null, fund.AccountId, null, fund.Categories[0], null, [.. fund.Categories.Skip(1)]));
                await undo.SaveAsync(db);
                added[fund] = item.Id;
            }
            foreach (var key in ask ?? []) await AnswerAsync(db, key, PatternKind.AskEachTime);

            foreach (var one in agreed)
            {
                var form = one.Rule with { RecurringItemId = one.ItemId };
                if (one.Item is { } item)
                {
                    var saved = await PutAsync(db, item);
                    saved.Payee = saved.Kind == ItemKind.Transfer ? null : await SpendingStore.PayeeAsync(db, one.Rule.Payee);
                    await undo.SaveAsync(db);
                    // Nothing is due without a schedule, so its rule only says what the money was.
                    if (item.Schedule.Repeats != Repeats.NoSchedule) form = form with { RecurringItemId = saved.Id };
                }
                else if (one.Fund is { } fund)
                {
                    form = form with { SpendingFundId = added[fund] };
                }

                // Its history stays where it was, so it isn't found there again.
                if (one.Seen is { IsMoneyIn: false } seen && form.RecurringItemId is { } id
                    && await db.RecurringItems.AnyAsync(planned => planned.Id == id && planned.FromAccountId != seen.Account.Id)) await AnswerAsync(db, seen.Key, PatternKind.Elsewhere);

                // The same text for a certain amount is more exact, so it has to be tried first.
                var contains = RuleText.Clean(form.Contains);
                var general = form.SmallestAmount is null ? null
                    : await db.Rules.OrderBy(rule => rule.Priority).FirstOrDefaultAsync(rule => rule.Contains == contains && rule.SmallestAmount == null && rule.LargestAmount == null);
                await RuleStore.SaveAsync(db, undo, null, form, before: general);
                foreach (var text in one.AlsoTexts ?? []) await RuleStore.SaveAsync(db, undo, null, form with { Contains = text.Length > 200 ? text[..200] : text }, before: null);
            }
            await RuleStore.RunAsync(db, undo);
            await all.CommitAsync();
        }
        changes.Announce();
        return undo;
    }

    private static async Task<RecurringItem> PutAsync(BudgetDb db, ItemForm form)
    {
        var name = form.Name.Trim();
        if (await db.RecurringItems.AnyAsync(item => item.Name.ToLower() == name.ToLower() && item.Kind == form.Kind
                && item.FromAccountId == form.FromAccountId && item.ToAccountId == form.ToAccountId))
            throw new SetupProblem($"You already have {name} on this account. Choose it for this one, or give this one another name.");
        return await SetupStore.PutItemAsync(db, null, form);
    }

    /// <summary>Remembers what someone said about something in the history, or forgets it.</summary>
    public async Task AnswerAsync(IReadOnlyList<string> keys, PatternKind? kind)
    {
        await using (var db = await databases.CreateDbContextAsync())
        {
            foreach (var key in keys) await AnswerAsync(db, key, kind);
            await db.SaveChangesAsync();
        }
        changes.Announce();
    }

    private static async Task AnswerAsync(BudgetDb db, string key, PatternKind? kind)
    {
        var had = await db.PatternAnswers.SingleOrDefaultAsync(answer => answer.Key == key);
        if (kind is not { } said) { if (had is not null) db.PatternAnswers.Remove(had); }
        else if (had is not null) had.Kind = said;
        else db.PatternAnswers.Add(new() { Key = key, Kind = said });
    }
}
