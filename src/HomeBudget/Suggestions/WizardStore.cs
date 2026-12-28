using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Rules;
using HomeBudget.Setup;
using HomeBudget.Spending;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Suggestions;

/// <summary>Something found in the history that a person agreed to.</summary>
/// <param name="Item">A recurring item to add. Null when it's everyday spending, or belongs to one that is there.</param>
/// <param name="ItemId">The recurring item it belongs to, when that is there already. The item itself isn't changed.</param>
public record Agreed(RuleForm Rule, ItemForm? Item = null, int? ItemId = null);

/// <summary>A limit to add, for each budget of an account.</summary>
public record NewLimit(int AccountId, int CategoryId, string Name, decimal? Amount, DateOnly Start);

/// <summary>Saves what the setup guide finds. It only ever adds, so whatever was set up by hand stays as it is.</summary>
public class WizardStore(IDbContextFactory<BudgetDb> databases, BudgetChanges changes)
{
    /// <summary>Saves all of it or none, then sorts everything once.</summary>
    public async Task<Undo> AcceptAsync(IReadOnlyList<Agreed> agreed, IReadOnlyList<NewLimit>? limits = null)
    {
        var undo = new Undo();
        await using (var db = await databases.CreateDbContextAsync())
        {
            await using var all = await db.Database.BeginTransactionAsync();
            var added = new Dictionary<int, int>();
            foreach (var limit in limits ?? [])
            {
                var item = await PutAsync(db, new(limit.Name, ItemKind.SpendingLimit, limit.Amount, new Schedule { Repeats = Repeats.EveryBudget, First = limit.Start },
                    null, null, limit.AccountId, null, limit.CategoryId, null));
                await undo.SaveAsync(db);
                added[limit.CategoryId] = item.Id;
            }

            foreach (var one in agreed)
            {
                var form = one.Rule with { RecurringItemId = one.ItemId };
                if (one.Item is { } item)
                {
                    var saved = await PutAsync(db, item);
                    saved.Payee = saved.Kind == ItemKind.Transfer ? null : await SpendingStore.PayeeAsync(db, one.Rule.Payee);
                    await undo.SaveAsync(db);
                    form = form with { RecurringItemId = saved.Id };
                }
                else if (one.ItemId is null && form is { Type: MoneyType.Expense, SpendingLimitId: null, CategoryId: { } category } && added.TryGetValue(category, out var limit))
                {
                    form = form with { SpendingLimitId = limit };
                }

                // The same text for a certain amount is more exact, so it has to be tried first.
                var contains = RuleText.Clean(form.Contains);
                var general = form.SmallestAmount is null ? null
                    : await db.Rules.OrderBy(rule => rule.Priority).FirstOrDefaultAsync(rule => rule.Contains == contains && rule.SmallestAmount == null && rule.LargestAmount == null);
                await RuleStore.SaveAsync(db, undo, null, form, before: general);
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

    /// <summary>Remembers that something isn't a recurring item, or forgets it.</summary>
    public async Task SetNotRecurringAsync(string key, bool isNot)
    {
        await using var db = await databases.CreateDbContextAsync();
        await db.NotRecurring.Where(answer => answer.Key == key).ExecuteDeleteAsync();
        if (isNot) db.NotRecurring.Add(new() { Key = key });
        await db.SaveChangesAsync();
        changes.Announce();
    }
}
