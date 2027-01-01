using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Rules;
using HomeBudget.Setup;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Spending;

/// <param name="Price">Before tax.</param>
/// <param name="Rate">In percent, if some lines are taxed more than others. Only how the rates compare matters.</param>
public record LineForm(string? Name, decimal? Price, bool IsTaxed, int? CategoryId, int? FundId, decimal? Rate = null)
{
    /// <summary>How much of the tax it gets, next to the other lines.</summary>
    public decimal TaxWeight => IsTaxed ? (Price ?? 0) * (Rate ?? 1) : 0;
}

/// <param name="BankId">The bank transaction it explains, when it comes from reviewing one.</param>
/// <param name="FromAccountId">For a transfer, null means an account that isn't tracked, which makes it income.</param>
/// <param name="ToAccountId">For a transfer, null means an account that isn't tracked, which makes it an expense.</param>
/// <param name="ItemId">The bill, income or transfer it settles, together with <paramref name="Scheduled"/>.</param>
/// <param name="Lines">How it's split. Null when it isn't.</param>
/// <param name="NewAmount">What to budget for the item from this time on. Null to leave it.</param>
/// <param name="TowardId">For money coming in, the expense category it will be spent on.</param>
/// <param name="Rule">Also save this as a rule.</param>
/// <param name="ReceiptId">The receipt someone checked it against.</param>
/// <param name="CountsOn">A day in the budget someone chose for it. Null if nobody has.</param>
public record TransactionForm(
    int? Id, int? BankId, MoneyType Type, DateOnly? Date, decimal? Amount, int? FromAccountId, int? ToAccountId, string? Payee = null,
    int? CategoryId = null, int? FundId = null, int? ItemId = null, DateOnly? Scheduled = null, string? Notes = null,
    IReadOnlyList<LineForm>? Lines = null, decimal? Tax = null, decimal? NewAmount = null, RuleForm? Rule = null, int? TowardId = null, int? ReceiptId = null, DateOnly? CountsOn = null);

/// <summary>Records and changes spending. Everything it does can be undone with what it returns.</summary>
public class SpendingStore(IDbContextFactory<BudgetDb> databases, HomeClock clock, BudgetChanges changes)
{
    public async Task<SpendingData> LoadAsync()
    {
        await using var db = await databases.CreateDbContextAsync();
        return await SpendingData.LoadAsync(db);
    }

    /// <summary>Records something, changes it, or says what a bank transaction was.</summary>
    /// <param name="user">Who is doing it.</param>
    public Task<Undo> SaveAsync(TransactionForm form, string? user) => ChangeAsync(async (db, undo) =>
    {
        if (form.Date is not { } date) throw new SetupProblem("Enter the date.");
        var transaction = form.Id is { } id ? await FindAsync(db, id) : db.Transactions.Add(new Transaction { RecordedBy = user, RecordedOn = clock.Today }).Entity;
        var bank = form.BankId is { } bankId
            ? await db.BankTransactions.Include(b => b.BankAccount).Include(b => b.Rule).SingleOrDefaultAsync(b => b.Id == bankId) ?? throw Gone()
            : null;
        if (bank is { TransactionId: not null } && bank.TransactionId != form.Id) throw new SetupProblem("Someone else already took care of this one.");
        var inBank = bank is null ? transaction.BankTransactions : [bank];

        // Once the bank has it, its amount is the real one.
        var amount = inBank.Count > 0 ? Math.Abs(inBank[0].Amount) : form.Amount is > 0 and var typed ? typed : throw new SetupProblem("Enter an amount above zero, such as 85 or 1250.50.");
        var (from, to) = form.Type switch
        {
            MoneyType.Expense => (form.FromAccountId, (int?)null),
            MoneyType.Income => (null, form.ToAccountId),
            _ => (form.FromAccountId, form.ToAccountId),
        };
        if (from is null && to is null) throw new SetupProblem("Choose one of your accounts.");
        if (from == to) throw new SetupProblem("From and To need to be different accounts.");

        transaction.Date = date;
        (transaction.FromAccountId, transaction.ToAccountId) = (from, to);
        if (transaction.Amount != amount) (transaction.Amount, transaction.RecordedAmount) = (amount, null);
        if (inBank.Any(b => transaction.EffectOn(b.BankAccount.AccountId ?? 0) != b.Amount))
            throw new SetupProblem("The bank has this as money moving the other way, or on another account. Unlink it first to change that.");

        transaction.Payee = transaction.IsTransfer ? null : await PayeeAsync(db, form.Payee);
        if (transaction.Payee is null) transaction.PayeeId = null;
        transaction.Notes = Notes(form.Notes);
        transaction.IsByHand = true;

        await SettleAsync(db, transaction, form);
        transaction.CountsOn = form.CountsOn ?? await UsualDayAsync(db, transaction);
        await SetLinesAsync(db, transaction, form);
        if (bank is not null) Matcher.Link(bank, transaction);
        if (form.ReceiptId is { } receiptId && await db.Receipts.FindAsync(receiptId) is { } receipt)
        {
            if (!receipt.IsLoose && (receipt.TransactionId is null || receipt.TransactionId != form.Id) && !transaction.BankTransactions.Exists(one => one.Id == receipt.BankTransactionId))
                throw new SetupProblem("Someone else already used this receipt.");
            Attach(receipt, transaction);
        }
        await undo.SaveAsync(db);

        if (form.Rule is null)
        {
            // Someone said it was a transfer, so its other side is known too.
            if (transaction.IsTransfer && inBank.Count > 0) await RuleStore.RunAsync(db, undo);
            return;
        }

        // The rule that got it wrong has to come after the one that gets it right.
        var linked = bank ?? transaction.BankTransactions.FirstOrDefault();
        var existing = linked?.Rule;
        var isSame = existing is not null && form.Rule.Contains is not null && RuleText.Clean(form.Rule.Contains) == existing.Contains;
        // One that a person was asked about anyway can still have a rule that would take the next ones first.
        var before = existing ?? (linked is null ? null : (await SpendingData.LoadAsync(db)).Rules.Find(rule => !rule.IsOff && Matcher.Fits(rule, linked)));
        var rule = await RuleStore.SaveAsync(db, undo, isSame ? existing!.Id : null, form.Rule, before);
        if (linked is not null) linked.Rule = rule;
        await undo.SaveAsync(db);
        await RuleStore.RunAsync(db, undo);
    });

    private async Task SettleAsync(BudgetDb db, Transaction transaction, TransactionForm form)
    {
        if (form.ItemId is not { } itemId)
        {
            (transaction.RecurringItemId, transaction.Scheduled) = (null, null);
            return;
        }

        var item = await db.RecurringItems.Include(i => i.Terms).Include(i => i.Changes).Include(i => i.Extras).AsSplitQuery().SingleOrDefaultAsync(i => i.Id == itemId) ?? throw Gone();
        if (item.Kind == ItemKind.SpendingFund || form.Scheduled is not { } scheduled) throw new SetupProblem("Choose which time it was for.");
        if (!item.TakesFrom(transaction.FromAccountId, transaction.ToAccountId))
            throw new SetupProblem($"{item.Name} is on another account. Choose something on this one, or change the accounts.");
        if (await db.Transactions.AnyAsync(t => t.Id != transaction.Id && t.RecurringItemId == itemId && t.Scheduled == scheduled))
            throw new SetupProblem($"{item.Name} for {Show.Day(scheduled)} is already recorded.");
        (transaction.RecurringItemId, transaction.Scheduled) = (itemId, scheduled);
        if (form.NewAmount is not (> 0 and var now)) return;
        item.ChangeAmount(scheduled, now);
        if (item.ExtraOn(scheduled) is null) foreach (var later in item.Terms.Where(terms => terms.From > scheduled)) later.Amount = now;
        if (item.Changes.Find(c => c.Scheduled == scheduled) is not { Amount: not null } change) return;
        change.Amount = null;
        if (change is { Date: null, Note: null }) item.Changes.Remove(change);
    }

    /// <summary>The day it counts on when nobody chose one. Only some income that comes early has another than its own.</summary>
    private static async Task<DateOnly?> UsualDayAsync(BudgetDb db, Transaction transaction)
    {
        if (transaction is not { RecurringItemId: { } id, Scheduled: { } scheduled, ToAccountId: { } account }) return null;
        var item = await ItemAsync(db, id);
        if (!item.CountsWhenDue) return null;
        var calendar = new BudgetCalendar(await db.Set<BudgetDates>().Where(dates => dates.AccountId == account).ToListAsync());
        return Occurrences.At(item, calendar, scheduled) is { } due ? calendar.CameEarlyFor(transaction.Date, due.Date)?.Start : null;
    }

    /// <summary>Puts something in the budget a day is in, without changing when it really moved.</summary>
    /// <param name="always">Do the same whenever this income comes early.</param>
    public Task<Undo> CountInAsync(int id, DateOnly day, bool always = false) => ChangeAsync(async (db, undo) =>
    {
        var transaction = await FindAsync(db, id);
        (transaction.CountsOn, transaction.IsByHand) = (day, true);
        if (always && transaction.RecurringItemId is { } itemId) (await ItemAsync(db, itemId)).CountsWhenDue = true;
        await undo.SaveAsync(db);
    });

    private static async Task SetLinesAsync(BudgetDb db, Transaction transaction, TransactionForm form)
    {
        var funds = await db.RecurringItems.Where(i => i.Kind == ItemKind.SpendingFund).ToDictionaryAsync(i => i.Id);
        List<SplitLine> lines;
        if (form.Lines is { Count: > 0 } split)
        {
            var tax = form.Tax ?? 0;
            if (split.Any(line => line.Price is not > 0) || tax < 0) throw new SetupProblem("Every line of the split needs an amount.");
            if (tax > 0 && !split.Any(line => line.IsTaxed)) throw new SetupProblem("Mark at least one line as taxed.");
            var shares = Cents.Share(tax, [.. split.Select(line => line.TaxWeight)]);
            lines = [.. split.Select((line, i) => new SplitLine
            {
                Name = string.IsNullOrWhiteSpace(line.Name) ? null : line.Name.Trim(), Amount = line.Price!.Value + shares[i],
                Tax = line.IsTaxed ? shares[i] : null, CategoryId = line.CategoryId, SpendingFundId = line.FundId,
            })];
            var apart = transaction.Amount - lines.Sum(line => line.Amount);
            if (apart != 0) throw new SetupProblem($"The split is {Show.Money(Math.Abs(apart))} {(apart > 0 ? "short" : "too much")}.");
        }
        else
        {
            var item = form.ItemId is { } id ? await db.RecurringItems.FindAsync(id) : null;
            var category = transaction.IsTransfer && form.FundId is null ? null : form.CategoryId ?? item?.CategoryId;
            // A recurring item or a fund already says what it's for, and only money that comes in can be set aside.
            var toward = form.FundId is null && item is null && transaction.ToAccountId is not null ? form.TowardId : null;
            await SetupStore.CheckCategoryAsync(db, toward, isIncome: false);
            if (toward is not null && !transaction.IsTransfer) await SetupStore.CheckCategoryAsync(db, category, isIncome: true);
            lines = transaction.IsTransfer && form.FundId is null && toward is null ? []
                : [new SplitLine { Amount = transaction.Amount, CategoryId = category, SpendingFundId = form.FundId, TowardCategoryId = toward }];
        }

        foreach (var line in lines)
        {
            // Money in can be income or a refund, and only a person knows which.
            if (transaction.FromAccountId is not null) await SetupStore.CheckCategoryAsync(db, line.CategoryId, isIncome: false);
            if (transaction.FromAccountId is not null && line.SpendingFundId is { } fund) line.CategoryId ??= funds.GetValueOrDefault(fund)?.CategoryId;
            if (line.CategoryId is null && !(transaction.IsTransfer && line.TowardCategoryId is not null)) throw new SetupProblem(lines.Count > 1 ? "Choose what each line counts toward." : "Choose a category.");
        }

        // Left alone when nothing about them changed, so an edited note doesn't replace every line.
        static object Parts(SplitLine line) => (line.Name, line.Amount, line.Tax, line.CategoryId, line.SpendingFundId, line.TowardCategoryId);
        if (transaction.Lines.Select(Parts).SequenceEqual(lines.Select(Parts))) return;
        db.SplitLines.RemoveRange(transaction.Lines);
        transaction.Lines.Clear();
        transaction.Lines.AddRange(lines);
    }

    /// <summary>Someone saved with it, so nothing about it is open anymore. One that is still being read stays open.</summary>
    private static void Attach(Receipt receipt, Transaction transaction)
    {
        if (receipt.IsLoose)
        {
            if (transaction.BankTransactions is [var bank, ..]) receipt.BankTransaction = bank;
            else receipt.Transaction = transaction;
        }
        if (receipt.State is ReceiptState.Read or ReceiptState.Failed) receipt.State = ReceiptState.Used;
    }

    /// <summary>Says that a bank transaction is one that was already recorded.</summary>
    public Task<Undo> LinkAsync(int bankId, int transactionId) => ChangeAsync(async (db, undo) =>
    {
        var bank = await db.BankTransactions.Include(b => b.BankAccount).SingleOrDefaultAsync(b => b.Id == bankId) ?? throw Gone();
        var transaction = await FindAsync(db, transactionId);
        if (bank.BankAccount.AccountId is not { } account || bank.TransactionId is not null || transaction.InBank(account) is not null
            || Math.Sign(transaction.EffectOn(account)) != Math.Sign(bank.Amount))
            throw new SetupProblem("Those two can't be the same one.");
        Matcher.Link(bank, transaction);
        await undo.SaveAsync(db);
        // The other side of a transfer may be waiting for this.
        await RuleStore.RunAsync(db, undo);
    });

    /// <summary>Takes back a match. The bank's side goes to review, and rules leave it for a person from then on.</summary>
    public Task<Undo> UnlinkAsync(int id) => ChangeAsync(async (db, undo) =>
    {
        await TakeBackAsync(db, await FindAsync(db, id));
        await undo.SaveAsync(db);
    });

    /// <summary>Removes something that was recorded. If the bank has it, that goes back to review.</summary>
    public Task<Undo> DeleteAsync(int id) => ChangeAsync(async (db, undo) =>
    {
        var transaction = await FindAsync(db, id);
        await RemoveAsync(db, transaction, Release(transaction));
        await undo.SaveAsync(db);
    });

    /// <summary>Undoes a match, for the caller to save. What a person recorded stays, and what a rule made goes.</summary>
    public static async Task TakeBackAsync(BudgetDb db, Transaction transaction)
    {
        var bank = Release(transaction);
        if (!transaction.IsByHand || transaction.RecordedBy is null) await RemoveAsync(db, transaction, bank);
        else if (transaction.RecordedAmount is { } entered)
        {
            transaction.ChangeAmount(entered);
            transaction.RecordedAmount = null;
        }
    }

    private static List<BankTransaction> Release(Transaction transaction)
    {
        var inBank = transaction.BankTransactions.ToList();
        foreach (var bank in inBank)
            (bank.TransactionId, bank.RuleId, bank.IsLeftToPeople) = (null, null, true);
        return inBank;
    }

    /// <summary>A receipt goes with the bank's side, which is still there to be sorted again. Without one it goes too.</summary>
    private static async Task RemoveAsync(BudgetDb db, Transaction transaction, List<BankTransaction> inBank)
    {
        var bankIds = inBank.Select(bank => bank.Id).ToList();
        foreach (var receipt in await db.Receipts.Include(r => r.Lines).Include(r => r.Photo).Where(r => r.TransactionId == transaction.Id || r.BankTransactionId != null && bankIds.Contains(r.BankTransactionId.Value)).ToListAsync())
        {
            // What was read is still good for whatever takes its place.
            if (receipt is { State: ReceiptState.Used, Lines.Count: > 0 }) receipt.State = ReceiptState.Read;
            if (receipt.TransactionId is null) continue;
            if (inBank is [var bank, ..]) (receipt.TransactionId, receipt.BankTransactionId) = (null, bank.Id);
            else db.Receipts.Remove(receipt);
        }
        db.Transactions.Remove(transaction);
    }

    /// <summary>Says that the bank will never send it, so it stops asking.</summary>
    public Task<Undo> KeepWithoutBankAsync(int id) => ChangeAsync(async (db, undo) =>
    {
        (await FindAsync(db, id)).IsKeptWithoutBank = true;
        await undo.SaveAsync(db);
    });

    /// <summary>Changes what is planned for one time an item is due. Everything else about it stays.</summary>
    /// <param name="fromNowOn">Use the amount for every time after this one too.</param>
    public Task<Undo> PlanAsync(int itemId, DateOnly scheduled, decimal amount, DateOnly date, string? note, bool fromNowOn = false) =>
        ChangeAsync(async (db, undo) =>
        {
            if (amount < 0) throw new SetupProblem("Enter an amount of zero or more.");
            var item = await ItemAsync(db, itemId);
            var change = item.ChangeFor(scheduled);
            if (fromNowOn) item.ChangeAmount(scheduled, amount);
            change.Amount = fromNowOn || item.UsualAmount(scheduled) == amount ? null : amount;
            change.Date = date == scheduled ? null : date;
            change.Note = Notes(note);
            if (change is { Amount: null, Date: null, Note: null }) item.Changes.Remove(change);
            await undo.SaveAsync(db);
        });

    /// <summary>Changes a spending fund for one budget, or from that budget on. A weekly fund is shared across its weeks.</summary>
    public Task<Undo> SetFundAsync(int itemId, BudgetPeriod period, decimal? amount, bool fromNowOn) => ChangeAsync(async (db, undo) =>
    {
        if (amount is not >= 0) throw new SetupProblem("Enter an amount of zero or more.");
        var item = await ItemAsync(db, itemId);
        var dates = item.FromAccountId is { } from ? await db.Set<BudgetDates>().Where(d => d.AccountId == from).ToListAsync() : [];
        var times = Occurrences.Of(item, new BudgetCalendar(dates), period.Start, period.End).ToList();
        if (times.Count == 0) throw Gone();
        var parts = Cents.Share(amount.Value, [.. times.Select(_ => 1m)]);
        if (fromNowOn)
        {
            if (amount == 0) throw new SetupProblem("To stop using this fund, give it a last day under Setup, Income and expenses.");
            item.ChangeAmount(times[0].Scheduled, parts[0]);
        }
        foreach (var (time, part) in times.Zip(parts))
        {
            var change = item.ChangeFor(time.Scheduled);
            change.Amount = item.TermsOn(time.Scheduled).Amount == part ? null : part;
            if (change is { Amount: null, Date: null, Note: null }) item.Changes.Remove(change);
        }
        await undo.SaveAsync(db);
    });

    public async Task UndoAsync(Undo undo)
    {
        await using var db = await databases.CreateDbContextAsync();
        await undo.RunAsync(db);
        changes.Announce();
    }

    /// <summary>Finds a payee by name, or adds it. A retired one that is used again comes back.</summary>
    public static async Task<Payee?> PayeeAsync(BudgetDb db, string? name)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name)) return null;
        if (name.Length > 100) throw new SetupProblem("That payee's name is too long. Use 100 characters or fewer.");
        var payee = db.Payees.Local.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? await db.Payees.FirstOrDefaultAsync(p => p.Name == name)
            // The database only knows that A and a are the same letter, not É and é.
            ?? (await db.Payees.OrderBy(p => p.IsRetired).ToListAsync()).Find(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? db.Payees.Add(new Payee { Name = name }).Entity;
        payee.IsRetired = false;
        return payee;
    }

    private async Task<Undo> ChangeAsync(Func<BudgetDb, Undo, Task> change)
    {
        var undo = new Undo();
        await using (var db = await databases.CreateDbContextAsync())
        {
            await using var all = await db.Database.BeginTransactionAsync();
            await change(db, undo);
            await all.CommitAsync();
        }
        changes.Announce();
        return undo;
    }

    private static async Task<Transaction> FindAsync(BudgetDb db, int id) => await db.Transactions
        .Include(t => t.Lines).Include(t => t.Payee).Include(t => t.BankTransactions).ThenInclude(b => b.BankAccount)
        .Include(t => t.BankTransactions).ThenInclude(b => b.Rule).AsSplitQuery().SingleOrDefaultAsync(t => t.Id == id) ?? throw Gone();

    private static async Task<RecurringItem> ItemAsync(BudgetDb db, int id) => await db.RecurringItems
        .Include(i => i.Terms).Include(i => i.Changes).Include(i => i.Extras).AsSplitQuery().SingleOrDefaultAsync(i => i.Id == id) ?? throw Gone();

    private static string? Notes(string? text) => string.IsNullOrWhiteSpace(text) ? null
        : text.Trim() is { Length: <= 1000 } clean ? clean : throw new SetupProblem("That note is too long. Use 1000 characters or fewer.");

    private static SetupProblem Gone() => new("Someone else changed or deleted this. Close it and look again.");
}
