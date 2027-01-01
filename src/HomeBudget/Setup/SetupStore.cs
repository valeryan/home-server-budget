using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Rules;
using HomeBudget.Spending;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Setup;

public record AccountForm(
    string Name, AccountType Type, AccountUse Use, decimal? Balance, DateOnly BalanceDate, decimal? InterestRate,
    DateOnly? BudgetStart, BudgetLength BudgetLength, bool HasDatesLater = false);

/// <param name="Payee">Who it is, by name. One that isn't known yet is added.</param>
/// <param name="KeepsPayee">Nobody touched the payee, so it stays, even if it has another name by now.</param>
/// <param name="MoreCategories">What else counts toward a spending fund. Null to leave them as they are.</param>
/// <param name="From">When the amount and schedule start to apply. Null to use them from the item's first day.</param>
public record ItemForm(
    string Name, ItemKind Kind, decimal? Amount, Schedule Schedule, DateOnly? From, DateOnly? EndsOn,
    int? FromAccountId, int? ToAccountId, int? CategoryId, string? Payee, IReadOnlyList<int>? MoreCategories = null, bool KeepsPayee = false, bool? CountsWhenDue = null, IReadOnlyList<ExtraForm>? Extras = null);

/// <summary>Something a service does once a season. A null id adds one.</summary>
public record ExtraForm(int? Id, string? Name, int Month, decimal? Amount);

/// <summary>Reads and saves everything on the setup pages.</summary>
public class SetupStore(IDbContextFactory<BudgetDb> databases)
{
    public async Task<T> ReadAsync<T>(Func<BudgetDb, Task<T>> read)
    {
        await using var db = await databases.CreateDbContextAsync();
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTrackingWithIdentityResolution;
        return await read(db);
    }

    // Accounts

    public Task<List<Account>> AccountsAsync() => ReadAsync(db =>
        db.Accounts.Include(a => a.BudgetDates).Include(a => a.BankAccount).OrderBy(a => a.Name).ToListAsync());

    public async Task<BudgetBook> BookAsync()
    {
        await using var db = await databases.CreateDbContextAsync();
        return (await SpendingData.LoadAsync(db)).Book;
    }

    public async Task<int> SaveAccountAsync(int? id, AccountForm form)
    {
        await using var db = await databases.CreateDbContextAsync();
        var name = Clean(form.Name);
        if (form.Balance is not { } balance) throw new SetupProblem("Enter the balance as an amount, such as 1250.50.");
        CheckRate(form.InterestRate);
        CheckUse(form.Type, form.Use);
        if (await db.Accounts.AnyAsync(a => a.Name == name && a.Id != id))
            throw new SetupProblem($"There is already an account called {name}.");

        var account = id is null
            ? db.Accounts.Add(new Account { Name = name }).Entity
            : await db.Accounts.Include(a => a.BudgetDates).Include(a => a.BankAccount).SingleOrDefaultAsync(a => a.Id == id) ?? throw Gone();
        account.Name = name;
        account.Type = form.Type;
        account.Use = form.Use;
        // The bank keeps a connected account's balance.
        if (!account.IsConnected) (account.Balance, account.BalanceDate) = (balance, form.BalanceDate);
        await KnownBalance.KeepAsync(db, account);
        account.InterestRate = form.InterestRate;

        if (form is { Use: AccountUse.Budgeted, HasDatesLater: false })
        {
            if (form.BudgetStart is not { } start) throw new SetupProblem("Choose the day a budget starts.");
            var latest = account.BudgetDates.MaxBy(dates => dates.Start);
            if (latest is null || latest.Start != start || latest.Length != form.BudgetLength)
                account.ChangeBudgetDates(start, form.BudgetLength);
        }

        await db.SaveChangesAsync();
        return account.Id;
    }

    /// <summary>
    /// Sets when the budgets of some accounts start, all of them or none. What the bank sent can be sorted from then
    /// on, so the rules run too.
    /// </summary>
    /// <param name="funds">New amounts for spending funds, for a budget of another length.</param>
    public async Task SetBudgetDatesAsync(IReadOnlyList<(int AccountId, DateOnly Start, BudgetLength Length)> dates, IReadOnlyDictionary<int, decimal>? funds = null)
    {
        if (funds?.Values.Any(amount => amount <= 0) == true) throw new SetupProblem("Enter an amount above zero for each fund.");
        await using var db = await databases.CreateDbContextAsync();
        await using var all = await db.Database.BeginTransactionAsync();
        foreach (var (id, start, length) in dates)
        {
            var account = await db.Accounts.Include(a => a.BudgetDates).SingleOrDefaultAsync(a => a.Id == id) ?? throw Gone();
            CheckUse(account.Type, AccountUse.Budgeted);
            account.Use = AccountUse.Budgeted;
            var hadDates = account.BudgetDates.Count > 0;
            var latest = account.BudgetDates.MaxBy(one => one.Start);
            if (latest is null || latest.Start != start || latest.Length != length) account.ChangeBudgetDates(start, length);
            foreach (var fund in await db.RecurringItems.Include(i => i.Terms).Where(i => i.Kind == ItemKind.SpendingFund && i.FromAccountId == id).ToListAsync())
                if (funds?.TryGetValue(fund.Id, out var amount) == true) fund.ChangeAmount(hadDates ? start : fund.Terms.Min(terms => terms.From), amount);
        }
        await db.SaveChangesAsync();
        await RuleStore.RunAsync(db);
        await all.CommitAsync();
    }

    /// <summary>Changes only what an account is used for. Budget dates can come later, and any it had stay for next time.</summary>
    public async Task SetUseAsync(int id, AccountUse use)
    {
        await using var db = await databases.CreateDbContextAsync();
        var account = await db.Accounts.FindAsync(id) ?? throw Gone();
        CheckUse(account.Type, use);
        (account.Use, account.IsRetired) = (use, false);
        await db.SaveChangesAsync();
    }

    /// <summary>Changes what describes an account, without touching its use or dates.</summary>
    /// <param name="balance">What it's worth, for one kept by hand. The bank keeps the others, so it's left out there.</param>
    public async Task DescribeAccountAsync(int id, string name, AccountType type, decimal? interestRate, decimal? limit = null, (decimal Amount, DateOnly Day)? balance = null)
    {
        await using var db = await databases.CreateDbContextAsync();
        name = Clean(name);
        CheckRate(interestRate);
        if (await db.Accounts.AnyAsync(a => a.Name == name && a.Id != id)) throw new SetupProblem($"There is already an account called {name}.");
        if (limit <= 0) throw new SetupProblem("Enter a credit limit above zero, or leave it empty.");
        var account = await db.Accounts.Include(a => a.BankAccount).SingleOrDefaultAsync(a => a.Id == id) ?? throw Gone();
        CheckUse(type, account.Use);
        (account.Name, account.Type, account.InterestRate, account.CreditLimit) = (name, type, interestRate, limit);
        if (balance is { } now && !account.IsConnected)
        {
            (account.Balance, account.BalanceDate) = now;
            await KnownBalance.KeepAsync(db, account);
        }
        await db.SaveChangesAsync();
    }

    /// <summary>Saves what goes into an investment account and what someone expects of it.</summary>
    public async Task SaveInvestmentAsync(InvestmentPlan plan, DateOnly today)
    {
        const string below = "Amounts can't be below zero.", share = "Enter a percentage between 0 and 100.";
        foreach (var (amount, field) in new[] { (plan.Pay, nameof(plan.Pay)), (plan.Amount, nameof(plan.Amount)), (plan.Employer, nameof(plan.Employer)), (plan.Spends, nameof(plan.Spends)) })
            if (amount < 0) throw new SetupProblem(below, field);
        foreach (var (percent, field) in new[] { (plan.Percent, nameof(plan.Percent)), (plan.MatchUpTo, nameof(plan.MatchUpTo)), (plan.Invested, nameof(plan.Invested)) })
            if (percent is < 0 or > 100) throw new SetupProblem(share, field);
        if (plan.Percent is not null && plan.Pay is not > 0) throw new SetupProblem("Enter your pay before anything is taken out, so the percentage can be worked out.", nameof(plan.Pay));
        if (plan.MatchRate is null != plan.MatchUpTo is null)
            throw new SetupProblem("Enter both parts of the match, such as 50% of what you put in, up to 6% of your pay.", plan.MatchRate is null ? nameof(plan.MatchRate) : nameof(plan.MatchUpTo));
        if (plan.MatchRate is < 0 or > 1000) throw new SetupProblem("Enter how much your employer adds as a percentage, such as 50 or 100.", nameof(plan.MatchRate));
        if (plan.Growth is < 0 or > 20) throw new SetupProblem("Enter the yearly growth as a percentage between 0 and 20.", nameof(plan.Growth));
        foreach (var (at, loan) in plan.Loans.Index())
        {
            if (string.IsNullOrWhiteSpace(loan.Name)) throw new SetupProblem("Enter the loan ID, or any name.", nameof(loan.Name), at);
            loan.Name = Clean(loan.Name);
            if (loan is { Borrowed: null, BorrowedOn: not null } or { Borrowed: <= 0 }) throw new SetupProblem("Enter the loan amount.", nameof(loan.Borrowed), at);
            if (loan.InterestRate is < 0 or > 100) throw new SetupProblem("Enter the interest rate as a percentage between 0 and 100.", nameof(loan.InterestRate), at);
            // One that's paid off still explains why money left the account.
            var isPaidOff = loan is { Owed: 0, Borrowed: not null };
            if (loan.Payment < 0 || loan.Payment == 0 && !isPaidOff) throw new SetupProblem("Enter the payment amount.", nameof(loan.Payment), at);
            if (loan.Owed <= 0 && !isPaidOff) throw new SetupProblem("Enter the balance remaining. If it's paid off, enter 0, with the loan amount.", nameof(loan.Owed), at);
            if (loan.OwedOn > today) throw new SetupProblem($"The day {loan.Name} was owed can't be in the future.", nameof(loan.Owed), at);
            if (loan.BorrowedOn > today) throw new SetupProblem("The day you got it can't be in the future.", nameof(loan.BorrowedOn), at);
            if (LoanPayback.Of(loan, plan, today).PaidOff is null) throw new SetupProblem("These payments don't cover the interest. Check the amounts.", nameof(loan.Payment), at);
        }
        if (plan.Until <= today.Year || plan.Until > today.Year + InvestmentPlan.MostYears) throw new SetupProblem($"Choose a year from {today.Year + 1} to {today.Year + InvestmentPlan.MostYears}.", nameof(plan.Until));
        await using var db = await databases.CreateDbContextAsync();
        if (await db.Accounts.FindAsync(plan.AccountId) is not { IsInvestment: true }) throw Gone();
        if (await db.InvestmentPlans.Include(one => one.Loans).SingleOrDefaultAsync(one => one.AccountId == plan.AccountId) is { } saved)
        {
            db.Entry(saved).CurrentValues.SetValues(plan);
            saved.Loans = plan.Loans;
        }
        else db.InvestmentPlans.Add(plan);
        await db.SaveChangesAsync();
    }

    /// <summary>Says no to a budget for an investment account, wherever someone asks for one.</summary>
    public static void CheckUse(AccountType type, AccountUse use)
    {
        if (use == AccountUse.Budgeted && Account.IsInvestmentType(type)) throw new SetupProblem("An investment account can't have a budget. Choose Balance only, or another type.");
    }

    private static void CheckRate(decimal? rate)
    {
        if (rate is < 0 or > 100) throw new SetupProblem("Enter the interest rate as a percentage between 0 and 100.");
    }

    public async Task RetireAccountAsync(int id, bool retired)
    {
        await using var db = await databases.CreateDbContextAsync();
        await RetireAccountAsync(db, id, retired);
    }

    public static async Task RetireAccountAsync(BudgetDb db, int id, bool retired)
    {
        var account = await db.Accounts.FindAsync(id) ?? throw Gone();
        if (retired)
        {
            var using_ = await db.RecurringItems
                .Where(i => i.EndsOn == null && (i.FromAccountId == id || i.ToAccountId == id)).Select(i => i.Name).ToListAsync();
            if (using_.Count > 0)
                throw new SetupProblem($"{account.Name} is still used by {string.Join(", ", using_)}. End or move those first.");
        }
        account.IsRetired = retired;
        await db.SaveChangesAsync();
    }

    public async Task DeleteAccountAsync(int id)
    {
        await using var db = await databases.CreateDbContextAsync();
        if (await db.RecurringItems.AnyAsync(i => i.FromAccountId == id || i.ToAccountId == id)
            || await db.Transactions.AnyAsync(t => t.FromAccountId == id || t.ToAccountId == id)
            || await db.Rules.AnyAsync(r => r.OtherAccountId == id))
            throw new SetupProblem("This account has been used, so it can be retired but not deleted.");
        if (await db.BankAccounts.AnyAsync(a => a.AccountId == id))
            throw new SetupProblem("This account is connected to the bank. Stop using it under Setup, Bank and accounts first.");
        await db.Accounts.Where(a => a.Id == id).ExecuteDeleteAsync();
    }

    // Recurring items

    public Task<List<RecurringItem>> ItemsAsync() => ReadAsync(db => db.RecurringItems
        .Include(i => i.Terms).Include(i => i.Changes).Include(i => i.Extras).Include(i => i.MoreCategories).ThenInclude(more => more.Category)
        .Include(i => i.FromAccount).Include(i => i.ToAccount).Include(i => i.Category).Include(i => i.Payee)
        .OrderBy(i => i.Name).AsSplitQuery().ToListAsync());

    public async Task<int> SaveItemAsync(int? id, ItemForm form)
    {
        await using var db = await databases.CreateDbContextAsync();
        var item = await PutItemAsync(db, id, form);
        await db.SaveChangesAsync();
        return item.Id;
    }

    /// <summary>Adds or changes an item, for the caller to save.</summary>
    public static async Task<RecurringItem> PutItemAsync(BudgetDb db, int? id, ItemForm form)
    {
        var name = Clean(form.Name);
        if (form.Amount is not > 0 && form is not { Kind: ItemKind.Income, Schedule.Repeats: Repeats.NoSchedule, Amount: null }) throw new SetupProblem("Enter an amount above zero, such as 85 or 1250.50.");
        CheckSchedule(form.Schedule);
        if (form.EndsOn is { } last && last < form.Schedule.First)
            throw new SetupProblem("The last day is before the first one.");

        var (from, to) = form.Kind switch
        {
            ItemKind.Income => ((int?)null, form.ToAccountId),
            ItemKind.Transfer => (form.FromAccountId, form.ToAccountId),
            _ => (form.FromAccountId, null),
        };
        if (form.Kind != ItemKind.Income && from is null) throw new SetupProblem("Choose the account it comes from.");
        if (form.Kind is ItemKind.Income or ItemKind.Transfer && to is null) throw new SetupProblem("Choose the account it goes to.");
        if (from is not null && from == to) throw new SetupProblem("A payment or transfer needs two different accounts.");
        if (form.Kind != ItemKind.Transfer)
        {
            if (form.CategoryId is null) throw new SetupProblem("Choose a category.");
            foreach (var category in (form.MoreCategories ?? []).Prepend(form.CategoryId.Value)) await CheckCategoryAsync(db, category, form.Kind == ItemKind.Income);
        }

        if (form.Schedule.Repeats == Repeats.NoSchedule && form.Kind != ItemKind.Income) throw new SetupProblem("Choose how often it comes.");
        if (form.Schedule.Repeats == Repeats.Service && form.Kind != ItemKind.Bill) throw new SetupProblem("Only an expense can be charged by the visit.");
        if (form.Schedule.Repeats == Repeats.EveryBudget &&
            !await db.Accounts.AnyAsync(a => (a.Id == from || a.Id == to) && a.Use == AccountUse.Budgeted))
            throw new SetupProblem("\"Every budget\" needs an account with a budget. Choose another schedule, or budget the account first.");

        var item = id is null
            ? db.RecurringItems.Add(new RecurringItem { Name = name, Kind = form.Kind }).Entity
            : await db.RecurringItems.Include(i => i.Terms).Include(i => i.Extras).Include(i => i.MoreCategories).Include(i => i.Payee).SingleOrDefaultAsync(i => i.Id == id) ?? throw Gone();
        if (item.Kind != form.Kind) throw new SetupProblem("An item can't change type. End this one and add another.");

        item.Name = name;
        item.FromAccountId = from;
        item.ToAccountId = to;
        item.CategoryId = form.Kind == ItemKind.Transfer ? null : form.CategoryId;
        if (form.MoreCategories is { } more)
        {
            var wanted = form.Kind == ItemKind.SpendingFund ? more.Where(category => category != form.CategoryId).ToHashSet() : [];
            item.MoreCategories.RemoveAll(had => !wanted.Contains(had.CategoryId));
            item.MoreCategories.AddRange(wanted.Where(category => !item.MoreCategories.Exists(had => had.CategoryId == category)).Select(category => new FundCategory { CategoryId = category }));
        }
        var payee = form.Kind is ItemKind.Bill or ItemKind.Income ? form.Payee?.Trim() : null;
        if (id is null || !form.KeepsPayee)
        {
            // Typing the same one again leaves it retired, if it is.
            if (string.IsNullOrEmpty(payee)) (item.Payee, item.PayeeId) = (null, null);
            else if (!string.Equals(item.Payee?.Name, payee, StringComparison.OrdinalIgnoreCase)) item.Payee = await SpendingStore.PayeeAsync(db, payee);
        }
        item.EndsOn = form.EndsOn;
        if (form.CountsWhenDue is { } waits) item.CountsWhenDue = waits && form.Kind == ItemKind.Income;
        if (form.Extras is { } extras) PutExtras(item, form.Schedule.Repeats == Repeats.Service ? extras : [], form.Schedule);
        item.ChangeTerms(form.From ?? form.Schedule.First, form.Amount ?? 0, form.Schedule);
        return item;
    }

    private static void PutExtras(RecurringItem item, IReadOnlyList<ExtraForm> extras, Schedule plan)
    {
        item.Extras.RemoveAll(had => !extras.Any(extra => extra.Id == had.Id));
        foreach (var form in extras)
        {
            var name = Clean(form.Name ?? "");
            if (form.Amount is not (> 0 and var amount)) throw new SetupProblem($"Enter a price above zero for {name}.");
            if (!IsInSeason(plan, form.Month)) throw new SetupProblem($"{name} is outside the season. Choose a month in it.");
            if (item.Extras.Find(had => had.Id == form.Id && form.Id is not null) is { } extra) (extra.Name, extra.Month, extra.Amount) = (name, form.Month, amount);
            else item.Extras.Add(new() { Name = name, Month = form.Month, Amount = amount });
        }
    }

    public static bool IsInSeason(Schedule plan, int month) => plan is { FromMonth: { } from, ToMonth: { } to } && (from <= to ? month >= from && month <= to : month >= from || month <= to);

    /// <summary>Income and expenses each have their own categories.</summary>
    public static async Task CheckCategoryAsync(BudgetDb db, int? id, bool isIncome)
    {
        if (id is null || await db.Categories.FindAsync(id) is not { } category || category.IsIncome == isIncome) return;
        throw new SetupProblem(isIncome ? $"{category.Name} is an expense category. Choose an income category." : $"{category.Name} is an income category. Choose an expense category.");
    }

    public async Task DeleteItemAsync(int id)
    {
        await using var db = await databases.CreateDbContextAsync();
        if (await db.Transactions.AnyAsync(t => t.RecurringItemId == id) || await db.SplitLines.AnyAsync(l => l.SpendingFundId == id))
            throw new SetupProblem("This has transactions, so it can be ended but not deleted.");
        if (await db.Rules.Where(r => r.RecurringItemId == id || r.SpendingFundId == id).Select(r => r.Name).FirstOrDefaultAsync() is { } rule)
            throw new SetupProblem($"The rule {rule} uses this. Change or delete the rule first.");
        await db.RecurringItems.Where(i => i.Id == id).ExecuteDeleteAsync();
    }

    private static void CheckSchedule(Schedule schedule)
    {
        if (schedule.Repeats == Repeats.Service)
        {
            if (schedule is not { FromMonth: >= 1 and <= 12, ToMonth: >= 1 and <= 12 }) throw new SetupProblem("Choose the first and last month of the season.");
            var season = Service.Seasons(schedule, new(2027, 1, 1), new(2028, 1, 1)).First();
            // Any closer and it's something that comes every week.
            if (schedule.Visits is not >= 1 || (season.End.DayNumber - season.Start.DayNumber + 1) / schedule.Visits < 7) throw new SetupProblem("Enter how many visits there are in the season, at most one a week.");
        }
        if (schedule.Repeats != Repeats.TwiceAMonth) return;
        var first = schedule.OnLastDay ? 31 : schedule.First.Day;
        // Closer together, both could land on the last day of February.
        if (schedule.SecondDay is not (>= 1 and <= 31) || Math.Abs(first - schedule.SecondDay.Value) < 5)
            throw new SetupProblem("The two days of the month need to be at least 5 days apart.");
    }

    // Categories and payees

    public Task<List<Category>> CategoriesAsync() => ReadAsync(db => db.Categories.OrderBy(c => c.Name).ToListAsync());

    public Task<List<Payee>> PayeesAsync() => ReadAsync(db => db.Payees.OrderBy(p => p.Name).ToListAsync());

    /// <summary>The ids that something points to. Anything else can be deleted outright.</summary>
    public Task<HashSet<int>> UsedCategoriesAsync() => ReadAsync(async db => (await db.RecurringItems.Select(i => i.CategoryId)
        .Union(db.SplitLines.Select(l => l.CategoryId)).Union(db.SplitLines.Select(l => l.TowardCategoryId)).Union(db.Rules.Select(r => r.CategoryId)).Union(db.Rules.Select(r => r.TowardCategoryId)).Union(db.Set<FundCategory>().Select(more => (int?)more.CategoryId)).Where(id => id != null).Select(id => id!.Value).ToListAsync()).ToHashSet());

    public Task<HashSet<int>> UsedPayeesAsync() => ReadAsync(async db => (await db.RecurringItems.Select(i => i.PayeeId)
        .Union(db.Transactions.Select(t => t.PayeeId)).Union(db.Rules.Select(r => r.PayeeId)).Where(id => id != null).Select(id => id!.Value).ToListAsync()).ToHashSet());

    public async Task<int> SaveCategoryAsync(int? id, string name, bool isIncome)
    {
        await using var db = await databases.CreateDbContextAsync();
        name = Clean(name);
        if (await db.Categories.AnyAsync(c => c.Name == name && c.IsIncome == isIncome && c.Id != id))
            throw new SetupProblem($"There is already a category called {name}. Merge them instead.");
        var category = id is null
            ? db.Categories.Add(new Category { Name = name, IsIncome = isIncome }).Entity
            : await db.Categories.FindAsync(id) ?? throw Gone();
        category.Name = name;
        await db.SaveChangesAsync();
        return category.Id;
    }

    public async Task<int> SavePayeeAsync(int? id, string name)
    {
        await using var db = await databases.CreateDbContextAsync();
        name = Clean(name);
        if ((await db.Payees.ToListAsync()).Exists(p => p.Id != id && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new SetupProblem($"There is already a payee called {name}. Merge them instead.");
        var payee = id is null ? db.Payees.Add(new Payee { Name = name }).Entity : await db.Payees.FindAsync(id) ?? throw Gone();
        payee.Name = name;
        await db.SaveChangesAsync();
        return payee.Id;
    }

    public async Task RetireAsync<T>(int id, bool retired) where T : class, IListEntry
    {
        await using var db = await databases.CreateDbContextAsync();
        (await db.Set<T>().FindAsync(id) ?? throw Gone()).IsRetired = retired;
        await db.SaveChangesAsync();
    }

    public async Task DeleteCategoryAsync(int id)
    {
        await using var db = await databases.CreateDbContextAsync();
        if (await db.RecurringItems.AnyAsync(i => i.CategoryId == id) || await db.SplitLines.AnyAsync(l => l.CategoryId == id || l.TowardCategoryId == id)
            || await db.Rules.AnyAsync(r => r.CategoryId == id || r.TowardCategoryId == id) || await db.Set<FundCategory>().AnyAsync(more => more.CategoryId == id))
            throw new SetupProblem("This category is in use, so it can be retired but not deleted.");
        await db.Categories.Where(c => c.Id == id).ExecuteDeleteAsync();
    }

    public async Task DeletePayeeAsync(int id)
    {
        await using var db = await databases.CreateDbContextAsync();
        if (await db.RecurringItems.AnyAsync(i => i.PayeeId == id) || await db.Transactions.AnyAsync(t => t.PayeeId == id)
            || await db.Rules.AnyAsync(r => r.PayeeId == id))
            throw new SetupProblem("This payee is in use, so it can be retired but not deleted.");
        await db.Payees.Where(p => p.Id == id).ExecuteDeleteAsync();
    }

    /// <summary>Moves everything from one category to another, then removes the first.</summary>
    public async Task MergeCategoryAsync(int id, int into)
    {
        await using var db = await databases.CreateDbContextAsync();
        await using var all = await db.Database.BeginTransactionAsync();
        var from = await db.Categories.FindAsync(id) ?? throw Gone();
        var target = await db.Categories.FindAsync(into) ?? throw Gone();
        if (id == into || from.IsIncome != target.IsIncome) throw new SetupProblem("Choose a different category of the same type.");
        await db.RecurringItems.Where(i => i.CategoryId == id).ExecuteUpdateAsync(set => set.SetProperty(i => i.CategoryId, into));
        // A fund that already covers the other one doesn't need it twice.
        var more = db.Set<FundCategory>();
        await more.Where(m => m.CategoryId == id && more.Any(other => other.RecurringItemId == m.RecurringItemId && other.CategoryId == into)).ExecuteDeleteAsync();
        await more.Where(m => m.CategoryId == id).ExecuteUpdateAsync(set => set.SetProperty(m => m.CategoryId, into));
        await more.Where(m => m.CategoryId == into && db.RecurringItems.Any(i => i.Id == m.RecurringItemId && i.CategoryId == into)).ExecuteDeleteAsync();
        await db.SplitLines.Where(l => l.CategoryId == id).ExecuteUpdateAsync(set => set.SetProperty(l => l.CategoryId, into));
        await db.Rules.Where(r => r.CategoryId == id).ExecuteUpdateAsync(set => set.SetProperty(r => r.CategoryId, into));
        await db.SplitLines.Where(l => l.TowardCategoryId == id).ExecuteUpdateAsync(set => set.SetProperty(l => l.TowardCategoryId, into));
        await db.Rules.Where(r => r.TowardCategoryId == id).ExecuteUpdateAsync(set => set.SetProperty(r => r.TowardCategoryId, into));
        await db.Labels.Where(l => l.CategoryId == id).ExecuteUpdateAsync(set => set.SetProperty(l => l.CategoryId, into));
        await db.Set<ReceiptLine>().Where(l => l.CategoryId == id).ExecuteUpdateAsync(set => set.SetProperty(l => l.CategoryId, into));
        await db.Categories.Where(c => c.Id == id).ExecuteDeleteAsync();
        await all.CommitAsync();
    }

    /// <summary>Moves everything from one payee to another, then removes the first.</summary>
    public async Task MergePayeeAsync(int id, int into)
    {
        await using var db = await databases.CreateDbContextAsync();
        await using var all = await db.Database.BeginTransactionAsync();
        if (id == into) throw new SetupProblem("Choose a different payee.");
        if (await db.Payees.CountAsync(p => p.Id == id || p.Id == into) != 2) throw Gone();
        await db.RecurringItems.Where(i => i.PayeeId == id).ExecuteUpdateAsync(set => set.SetProperty(i => i.PayeeId, into));
        await db.Transactions.Where(t => t.PayeeId == id).ExecuteUpdateAsync(set => set.SetProperty(t => t.PayeeId, into));
        await db.Rules.Where(r => r.PayeeId == id).ExecuteUpdateAsync(set => set.SetProperty(r => r.PayeeId, into));
        await db.Payees.Where(p => p.Id == id).ExecuteDeleteAsync();
        await all.CommitAsync();
    }

    /// <summary>Adds the suggested categories that aren't there yet.</summary>
    public async Task AddSuggestedCategoriesAsync()
    {
        await using var db = await databases.CreateDbContextAsync();
        var have = (await db.Categories.ToListAsync()).Select(c => (c.IsIncome, c.Name.ToLowerInvariant())).ToHashSet();
        db.Categories.AddRange(SuggestedCategories.All.Where(c => !have.Contains((c.IsIncome, c.Name.ToLowerInvariant())))
            .Select(c => new Category { Name = c.Name, IsIncome = c.IsIncome }));
        await db.SaveChangesAsync();
    }

    private static string Clean(string? name) =>
        name?.Trim() switch
        {
            null or "" => throw new SetupProblem("Enter a name."),
            { Length: > 100 } => throw new SetupProblem("That name is too long. Use 100 characters or fewer."),
            var clean => clean,
        };

    private static SetupProblem Gone() => new("Someone else deleted this. Go back and open the list again.");
}
