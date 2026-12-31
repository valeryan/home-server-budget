using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Setup;
using HomeBudget.Spending;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Rules;

/// <param name="Payee">A name. A new one is added to the list.</param>
/// <param name="DaysFromDue">How close it has to be to the due date of something recurring, or to <paramref name="Around"/>.</param>
/// <param name="Around">For anything else, the day of the year it comes around.</param>
public record RuleForm(
    string? Name, string? Contains, MoneyType Type, decimal? SmallestAmount = null, decimal? LargestAmount = null, string? Payee = null,
    int? CategoryId = null, int? RecurringItemId = null, int? SpendingFundId = null, int? OtherAccountId = null, int? TowardCategoryId = null,
    int? DaysFromDue = null, DateOnly? Around = null);

/// <param name="Waiting">Need review now, so the rule would sort them.</param>
/// <param name="Sorted">Already sorted, or from before the first budget. Saving leaves them alone.</param>
/// <param name="Left">The bank writes the same for these, but the amount or the date isn't right.</param>
public record RulePreview(IReadOnlyList<BankTransaction> Waiting, IReadOnlyList<BankTransaction> Sorted, IReadOnlyList<BankTransaction> Left);

/// <summary>Saves rules and runs them.</summary>
public class RuleStore(IDbContextFactory<BudgetDb> databases, BudgetChanges changes)
{
    /// <summary>Runs every rule on whatever the bank sent that nothing explains yet.</summary>
    public static async Task RunAsync(BudgetDb db, Undo? undo = null)
    {
        var matcher = new Matcher(await SpendingData.LoadAsync(db));
        matcher.Run();
        db.Transactions.AddRange(matcher.Added);
        await (undo ?? new Undo()).SaveAsync(db);
    }

    /// <summary>What a rule would match, without saving it.</summary>
    public async Task<RulePreview> PreviewAsync(RuleForm form)
    {
        if (RuleText.Clean(form.Contains).Length < 3) return new([], [], []);
        await using var db = await databases.CreateDbContextAsync();
        return Preview(await SpendingData.LoadAsync(db), form);
    }

    /// <summary>The same, when everything is loaded already.</summary>
    public static RulePreview Preview(SpendingData data, RuleForm form)
    {
        var rule = new Rule
        {
            Name = "", Contains = form.Contains!, Type = form.Type, SmallestAmount = form.SmallestAmount, LargestAmount = form.LargestAmount, DaysFromDue = form.DaysFromDue, Around = form.Around,
            RecurringItem = data.Items.Find(item => item.Id == form.RecurringItemId), OtherAccountId = form.OtherAccountId,
        };
        var anything = new Rule { Name = "", Contains = rule.Contains, Type = rule.Type, RecurringItem = rule.RecurringItem, OtherAccountId = rule.OtherAccountId };
        var same = data.Bank.Where(b => !b.IsPending && Matcher.CanSort(b) && Matcher.Fits(anything, b)).Reverse().ToList();
        var fits = same.Where(b => Matcher.Fits(rule, b)).ToList();
        return new([.. fits.Where(SpendingData.IsForReview)], [.. fits.Where(b => !SpendingData.IsForReview(b))], [.. same.Except(fits)]);
    }

    public async Task<int> SaveAsync(int? id, RuleForm form)
    {
        await using var db = await databases.CreateDbContextAsync();
        await using var all = await db.Database.BeginTransactionAsync();
        var rule = await SaveAsync(db, new Undo(), id, form, before: null);
        await RunAsync(db);
        await all.CommitAsync();
        changes.Announce();
        return rule.Id;
    }

    /// <summary>
    /// Adds or changes a rule. What it sorted by itself goes back to being unsorted, so the new version can sort it
    /// again. Anything a person touched stays as it is.
    /// </summary>
    /// <param name="before">A rule the new one has to come ahead of, because that one got it wrong.</param>
    public static async Task<Rule> SaveAsync(BudgetDb db, Undo undo, int? id, RuleForm form, Rule? before)
    {
        var contains = RuleText.Clean(form.Contains);
        if (contains.Length < 3) throw new SetupProblem("Enter at least 3 letters of what the bank says.");
        if (contains.Length > 200) throw new SetupProblem("That's too long to look for. Use the part that stays the same each time.");
        if (form.DaysFromDue is < 0 or > 31) throw new SetupProblem("Choose between 0 and 31 days from the due date.");
        if (form is { RecurringItemId: null, Around: not null, DaysFromDue: > 14 }) throw new SetupProblem("Choose between 0 and 14 days from the date.");
        if (form.SmallestAmount > form.LargestAmount) throw new SetupProblem("The smallest amount is more than the largest one.");

        var item = form.RecurringItemId is { } itemId ? await db.RecurringItems.FindAsync(itemId) ?? throw Gone() : null;
        var type = item?.Kind switch
        {
            ItemKind.Bill => MoneyType.Expense,
            ItemKind.Income => MoneyType.Income,
            ItemKind.Transfer => MoneyType.Transfer,
            ItemKind.SpendingFund => throw new SetupProblem("A spending fund isn't one payment. Choose it under \"Count it toward\" instead."),
            _ => form.Type,
        };
        if (item is null && type == MoneyType.Transfer && form.OtherAccountId is null) throw new SetupProblem("Choose the account the money moves to or from.");
        var category = type == MoneyType.Transfer && form.SpendingFundId is null ? null : form.CategoryId ?? item?.CategoryId;
        await SetupStore.CheckCategoryAsync(db, type == MoneyType.Income ? null : category, isIncome: false);
        if (form.SpendingFundId is { } fundId && type != MoneyType.Income)
            category ??= (await db.RecurringItems.FindAsync(fundId) ?? throw Gone()).CategoryId;
        var toward = type == MoneyType.Expense || item is not null || form.SpendingFundId is not null ? null : form.TowardCategoryId;
        await SetupStore.CheckCategoryAsync(db, toward, isIncome: false);
        if (toward is not null && type == MoneyType.Income) await SetupStore.CheckCategoryAsync(db, category, isIncome: true);
        if (type != MoneyType.Transfer && category is null) throw new SetupProblem("Choose a category for the rule.");

        var rule = id is null
            ? db.Rules.Add(new Rule { Name = "", Contains = "" }).Entity
            : await db.Rules.FindAsync(id) ?? throw Gone();
        rule.Name = string.IsNullOrWhiteSpace(form.Name) ? item?.Name ?? form.Payee?.Trim() ?? contains : form.Name.Trim();
        if (rule.Name.Length > 100) rule.Name = rule.Name[..100];
        (rule.Contains, rule.Type, rule.SmallestAmount, rule.LargestAmount) = (contains, type, form.SmallestAmount, form.LargestAmount);
        rule.Payee = type == MoneyType.Transfer ? null : await SpendingStore.PayeeAsync(db, form.Payee);
        if (rule.Payee is null) rule.PayeeId = type == MoneyType.Transfer ? null : item?.PayeeId;
        rule.CategoryId = category;
        rule.TowardCategoryId = toward;
        rule.RecurringItemId = item?.Id;
        rule.Around = item is null && form.DaysFromDue is not null ? form.Around : null;
        rule.DaysFromDue = item is null && rule.Around is null ? null : form.DaysFromDue;
        rule.SpendingFundId = item is null ? form.SpendingFundId : null;
        rule.OtherAccountId = type == MoneyType.Transfer && item is null ? form.OtherAccountId : null;

        if (id is null)
        {
            var rules = await db.Rules.OrderBy(r => r.Priority).ThenBy(r => r.Id).ToListAsync();
            rules.Remove(rule);
            var place = before is null ? -1 : rules.FindIndex(r => r.Id == before.Id);
            rules.Insert(place < 0 ? rules.Count : place, rule);
            Number(rules);
        }
        else
        {
            await ReleaseAsync(db, rule.Id);
        }
        await undo.SaveAsync(db);
        return rule;
    }

    private static async Task ReleaseAsync(BudgetDb db, int ruleId)
    {
        var made = await db.Transactions.Include(t => t.Lines).Include(t => t.BankTransactions)
            .Where(t => !t.IsByHand && t.BankTransactions.Any(b => b.RuleId == ruleId)).AsSplitQuery().ToListAsync();
        foreach (var transaction in made)
        {
            foreach (var bank in transaction.BankTransactions.ToList()) (bank.TransactionId, bank.RuleId) = (null, null);
            db.Transactions.Remove(transaction);
        }
    }

    public Task TurnAsync(int id, bool off) => ChangeAsync(async db =>
    {
        (await db.Rules.FindAsync(id) ?? throw Gone()).IsOff = off;
        await db.SaveChangesAsync();
        if (!off) await RunAsync(db);
    });

    /// <summary>Moves a rule one place up or down.</summary>
    public Task MoveAsync(int id, int by) => ChangeAsync(async db =>
    {
        var rules = await db.Rules.OrderBy(r => r.Priority).ThenBy(r => r.Id).ToListAsync();
        var place = rules.FindIndex(r => r.Id == id);
        if (place < 0) throw Gone();
        if (place + by < 0 || place + by >= rules.Count) return;
        (rules[place], rules[place + by]) = (rules[place + by], rules[place]);
        Number(rules);
        await db.SaveChangesAsync();
    });

    /// <summary>Removes a rule. Everything it sorted stays sorted.</summary>
    public Task DeleteAsync(int id) => ChangeAsync(async db =>
    {
        await db.BankTransactions.Where(b => b.RuleId == id).ExecuteUpdateAsync(set => set.SetProperty(b => b.RuleId, (int?)null));
        await db.Rules.Where(r => r.Id == id).ExecuteDeleteAsync();
    });

    private async Task ChangeAsync(Func<BudgetDb, Task> change)
    {
        await using var db = await databases.CreateDbContextAsync();
        await using var all = await db.Database.BeginTransactionAsync();
        await change(db);
        await all.CommitAsync();
        changes.Announce();
    }

    private static void Number(List<Rule> rules)
    {
        for (var i = 0; i < rules.Count; i++) rules[i].Priority = i;
    }

    private static SetupProblem Gone() => new("Someone else deleted this. Go back and open the list again.");
}
