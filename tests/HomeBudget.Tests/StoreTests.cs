using HomeBudget.Backups;
using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Setup;
using HomeBudget.Spending;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static HomeBudget.Tests.Make;

namespace HomeBudget.Tests;

/// <summary>Saves to a real SQLite file made by the app's own migrations.</summary>
public sealed class StoreTests : IDisposable, IDbContextFactory<BudgetDb>
{
    private readonly string folder = Directory.CreateTempSubdirectory("home-budget-").FullName;
    private readonly SetupStore store;

    public StoreTests()
    {
        store = new SetupStore(this);
        using var db = CreateDbContext();
        db.Database.Migrate();
    }

    private string Database => $"Data Source={Path.Combine(folder, "budget.db")};Pooling=False";

    public BudgetDb CreateDbContext() => new(new DbContextOptionsBuilder<BudgetDb>().UseSqlite(Database).Options);

    public void Dispose() => Directory.Delete(folder, recursive: true);

    private static AccountForm Budgeted(string name = "Checking", decimal balance = 1234.56m, string start = "2027-01-01",
        BudgetLength length = BudgetLength.TwoWeeks) =>
        new(name, AccountType.Checking, AccountUse.Budgeted, balance, D("2026-12-31"), 8.125m, D(start), length);

    private async Task<ItemForm> BillAsync(int account, decimal amount = 80, string? from = null) => new(
        "Power", ItemKind.Bill, amount, On(Repeats.Monthly, "2027-01-10"), from is null ? null : D(from), null, account, null,
        (await store.CategoriesAsync()).FirstOrDefault()?.Id ?? await store.SaveCategoryAsync(null, "Utilities", false), null);

    [Fact]
    public async Task Everything_saved_comes_back_exactly_and_gives_a_budget()
    {
        var account = await store.SaveAccountAsync(null, Budgeted());
        await store.SaveItemAsync(null, await BillAsync(account, 80.07m));

        var saved = (await store.AccountsAsync()).Single();
        Assert.Equal((1234.56m, 8.125m), (saved.Balance, saved.InterestRate));
        var budget = (await store.BookAsync()).On(account, D("2027-01-05"))!;
        Assert.Equal(1234.56m - 80.07m, budget.ExpectedLeft);
    }

    [Fact]
    public async Task An_investment_plan_is_replaced_whole_and_goes_with_its_account()
    {
        var id = await store.SaveAccountAsync(null, new("Work 401k", AccountType.Retirement, AccountUse.BalanceOnly, 1000, D("2026-12-31"), null, null, BudgetLength.TwoWeeks));
        InvestmentPlan Plan(params string[] loans) => new() { AccountId = id, Pay = 2000, Percent = 6.5m, Until = 2046,
            Loans = [.. loans.Select(name => new InvestmentLoan { Name = name, Owed = 500, OwedOn = D("2026-12-31"), Payment = 50 })] };
        await store.SaveInvestmentAsync(Plan("Roof", "Car"), D("2027-01-01"));
        await store.SaveInvestmentAsync(Plan("Car"), D("2027-01-01"));
        await using (var db = CreateDbContext())
        {
            var saved = (await SpendingData.LoadAsync(db)).Accounts.Single().Investment!;
            Assert.Equal((6.5m, "Car"), (saved.Percent, saved.Loans.Single().Name));
        }

        await Assert.ThrowsAsync<SetupProblem>(() => store.SetUseAsync(id, AccountUse.Budgeted));
        var tooLittle = Plan("Car");
        (tooLittle.Loans[0].Payment, tooLittle.Loans[0].InterestRate) = (0.01m, 20);
        await Assert.ThrowsAsync<SetupProblem>(() => store.SaveInvestmentAsync(tooLittle, D("2027-01-01")));

        // Nothing owed only makes sense when it's known what was borrowed.
        var paidOff = Plan("Car");
        (paidOff.Loans[0].Owed, paidOff.Loans[0].Payment) = (0, 0);
        await Assert.ThrowsAsync<SetupProblem>(() => store.SaveInvestmentAsync(paidOff, D("2027-01-01")));
        (paidOff.Loans[0].Borrowed, paidOff.Loans[0].BorrowedOn) = (2000, D("2026-12-10"));
        await store.SaveInvestmentAsync(paidOff, D("2027-01-01"));

        // The form goes to the field a problem is about.
        async Task RefusesAsync(string field, int? at, Action<InvestmentPlan> change)
        {
            var plan = Plan("Roof", "Car");
            change(plan);
            var problem = await Assert.ThrowsAsync<SetupProblem>(() => store.SaveInvestmentAsync(plan, D("2027-01-01")));
            Assert.Equal((field, at), (problem.Field, problem.At));
        }
        await RefusesAsync("Pay", null, plan => plan.Pay = 0);
        await RefusesAsync("MatchUpTo", null, plan => plan.MatchRate = 50);
        await RefusesAsync("Until", null, plan => plan.Until = 2026);
        await RefusesAsync("Name", 1, plan => plan.Loans[1].Name = " ");
        await RefusesAsync("Payment", 0, plan => plan.Loans[0].Payment = 0);
        await RefusesAsync("Owed", 1, plan => plan.Loans[1].Owed = 0);

        await store.DeleteAccountAsync(id);
        await using var after = CreateDbContext();
        Assert.Empty(after.InvestmentPlans);
    }

    [Fact]
    public async Task Changing_a_bill_or_the_budget_dates_leaves_the_past_alone()
    {
        var account = await store.SaveAccountAsync(null, Budgeted());
        var bill = await store.SaveItemAsync(null, await BillAsync(account));
        await store.SaveItemAsync(bill, await BillAsync(account, 95, "2027-02-01"));
        await store.SaveAccountAsync(account, Budgeted(start: "2027-02-01", length: BudgetLength.OneMonth));

        var book = await store.BookAsync();
        Assert.Equal((new BudgetPeriod(D("2027-01-01"), D("2027-01-14")), 80m),
            (book.On(account, D("2027-01-10"))!.Period, book.On(account, D("2027-01-10"))!.MoneyOut));
        Assert.Equal((new BudgetPeriod(D("2027-02-01"), D("2027-02-28")), 95m),
            (book.On(account, D("2027-02-10"))!.Period, book.On(account, D("2027-02-10"))!.MoneyOut));
    }

    [Fact]
    public async Task An_items_payee_is_picked_or_added_by_name()
    {
        var account = await store.SaveAccountAsync(null, Budgeted());
        var form = await BillAsync(account);
        var bill = await store.SaveItemAsync(null, form with { Payee = " Amazon " });
        var amazon = (await store.PayeesAsync()).Single();
        Assert.Equal("Amazon", amazon.Name);

        // The same name in other letters is the same payee.
        await store.SaveItemAsync(null, form with { Name = "Other", Payee = "AMAZON" });
        Assert.All(await store.ItemsAsync(), item => Assert.Equal(amazon.Id, item.PayeeId));
        Assert.Single(await store.PayeesAsync());

        // Saving something else about the item doesn't bring a retired payee back. Picking it anew does.
        await store.RetireAsync<Payee>(amazon.Id, true);
        await store.SaveItemAsync(bill, form with { Name = "Renamed", Payee = "Amazon" });
        Assert.True((await store.PayeesAsync()).Single().IsRetired);
        await store.SaveItemAsync(bill, form with { Payee = "" });
        Assert.Null((await store.ItemsAsync()).Single(item => item.Id == bill).PayeeId);
        await store.SaveItemAsync(bill, form with { Payee = "Amazon" });
        Assert.False((await store.PayeesAsync()).Single().IsRetired);
    }

    [Fact]
    public async Task Saving_an_item_keeps_a_payee_that_was_renamed_meanwhile()
    {
        var account = await store.SaveAccountAsync(null, Budgeted());
        var form = await BillAsync(account) with { Payee = "Old name" };
        var bill = await store.SaveItemAsync(null, form);
        var payee = (await store.PayeesAsync()).Single().Id;
        await store.SavePayeeAsync(payee, "New name");

        // The form still has the old name, but nobody typed it.
        await store.SaveItemAsync(bill, form with { Amount = 12, KeepsPayee = true });
        Assert.Equal((payee, "New name"), ((await store.ItemsAsync()).Single().PayeeId, (await store.PayeesAsync()).Single().Name));
    }

    [Fact]
    public async Task A_payee_with_accents_is_found_in_other_letters()
    {
        var account = await store.SaveAccountAsync(null, Budgeted());
        var form = await BillAsync(account);
        await store.SaveItemAsync(null, form with { Payee = "Café Río" });
        await store.SaveItemAsync(null, form with { Name = "Other", Payee = "CAFÉ RÍO" });
        Assert.Equal("Café Río", (await store.PayeesAsync()).Single().Name);

        // The list of payees doesn't take it twice either. The same one can still get other letters.
        await Assert.ThrowsAsync<SetupProblem>(() => store.SavePayeeAsync(null, "CAFÉ RÍO"));
        await store.SavePayeeAsync((await store.PayeesAsync()).Single().Id, "CAFÉ Río");
    }

    [Fact]
    public async Task Merging_moves_everything_and_removes_the_old_one()
    {
        var account = await store.SaveAccountAsync(null, Budgeted());
        await store.SaveItemAsync(null, await BillAsync(account));
        var old = (await store.CategoriesAsync()).Single().Id;
        var kept = await store.SaveCategoryAsync(null, "Home", false);
        await store.MergeCategoryAsync(old, kept);

        Assert.Equal([kept], (await store.CategoriesAsync()).Select(c => c.Id));
        Assert.Equal(kept, (await store.ItemsAsync()).Single().CategoryId);
    }

    [Fact]
    public async Task Things_in_use_cannot_be_deleted_or_doubled()
    {
        var account = await store.SaveAccountAsync(null, Budgeted());
        await store.SaveItemAsync(null, await BillAsync(account));
        var category = (await store.CategoriesAsync()).Single().Id;

        await Assert.ThrowsAsync<SetupProblem>(() => store.DeleteCategoryAsync(category));
        await Assert.ThrowsAsync<SetupProblem>(() => store.DeleteAccountAsync(account));
        await Assert.ThrowsAsync<SetupProblem>(() => store.RetireAccountAsync(account, true));
        await Assert.ThrowsAsync<SetupProblem>(() => store.SaveCategoryAsync(null, " utilities ", false));
        await Assert.ThrowsAsync<SetupProblem>(() => store.SaveAccountAsync(null, Budgeted("CHECKING")));
    }

    [Fact]
    public async Task Suggested_categories_can_be_added_twice_without_doubling()
    {
        await store.SaveCategoryAsync(null, "groceries", false);
        await store.AddSuggestedCategoriesAsync();
        await store.AddSuggestedCategoriesAsync();
        Assert.Equal(26, (await store.CategoriesAsync()).Count);
    }

    [Fact]
    public async Task Every_budget_needs_an_account_with_a_budget()
    {
        var account = await store.SaveAccountAsync(null, Budgeted() with { Use = AccountUse.BalanceOnly });
        var form = await BillAsync(account) with { Schedule = On(Repeats.EveryBudget, "2027-01-01") };
        await Assert.ThrowsAsync<SetupProblem>(() => store.SaveItemAsync(null, form));
    }

    [Fact]
    public async Task A_backup_can_be_opened_and_old_ones_are_removed()
    {
        await store.SaveAccountAsync(null, Budgeted());
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Budget"] = Database, ["Backup:Folder"] = Path.Combine(folder, "backups"), ["Backup:Keep"] = "2",
            ["TimeZone"] = "America/Chicago",
        }).Build();
        var backups = new BackupStore(config, new HomeClock(TimeProvider.System, config), NullLogger<BackupStore>.Instance);

        Assert.Null(backups.Latest);
        var first = await backups.RunAsync();
        await Task.Delay(5);
        await backups.RunAsync();
        await Task.Delay(5);
        var last = await backups.RunAsync();

        Assert.False(File.Exists(first));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(folder, "backups")).Length);
        await using var copy = new BudgetDb(new DbContextOptionsBuilder<BudgetDb>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = last, Pooling = false }.ToString()).Options);
        Assert.Equal(1234.56m, (await copy.Accounts.SingleAsync()).Balance);
    }
}
