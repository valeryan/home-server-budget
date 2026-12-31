using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using HomeBudget.Bank;
using HomeBudget.Budgeting;
using HomeBudget.Components.Wizard;
using HomeBudget.Connections;
using HomeBudget.Data;
using HomeBudget.Rules;
using HomeBudget.Setup;
using HomeBudget.Spending;
using HomeBudget.Suggestions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static HomeBudget.Tests.Make;

namespace HomeBudget.Tests;

/// <summary>
/// The bank, the rules and recording, all together on a real database. Two-week budgets from December 18, 2026,
/// seen from noon on December 28.
/// </summary>
public sealed class BankTests : IDisposable, IDbContextFactory<BudgetDb>
{
    private sealed class Noon : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 28, 18, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>What the bank has, sent the way Plaid does.</summary>
    private sealed record Holds(string Id, string Name, decimal Balance, BankFeedTransaction[] Transactions);

    /// <summary>A bank whose answers the test decides. Plaid's other answers are in PlaidTests.</summary>
    private sealed class FakeBank : HttpMessageHandler
    {
        private readonly List<Dictionary<string, JsonObject>> told = [];

        public List<Holds> Accounts { get; } = [];

        /// <summary>Plaid's code for why the bank can't be read.</summary>
        public string? Refuses { get; set; }

        public void Sends(string account, decimal balance, params BankFeedTransaction[] transactions)
        {
            Accounts.RemoveAll(a => a.Id == account);
            Accounts.Add(new(account, $"Bank {account}", balance, transactions));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            var asked = JsonNode.Parse(await request.Content!.ReadAsStringAsync(stop))!;
            Assert.Equal("the secret", (string?)asked["access_token"]);
            if (Refuses is not null) return new(HttpStatusCode.BadRequest) { Content = new StringContent($$"""{"error_code":"{{Refuses}}"}""") };
            JsonObject answer = request.RequestUri!.AbsolutePath switch
            {
                "/item/get" => new() { ["item"] = new JsonObject { ["item_id"] = "item-1" } },
                "/accounts/get" => new() { ["accounts"] = new JsonArray([.. Accounts.Select(a => new JsonObject
                {
                    ["account_id"] = a.Id, ["name"] = a.Name, ["type"] = a.Balance < 0 ? "loan" : "depository", ["balances"] = new JsonObject { ["current"] = Math.Abs(a.Balance) },
                })]) },
                _ => Changes((string?)asked["cursor"]),
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(answer.ToJsonString()) };
        }

        /// <summary>Only a pending one can go away by not being sent any more.</summary>
        private JsonObject Changes(string? cursor)
        {
            Dictionary<string, JsonObject> now = Accounts.SelectMany(a => a.Transactions.Select(t => new JsonObject
            {
                ["transaction_id"] = t.Id, ["account_id"] = a.Id, ["date"] = t.Date.ToString("yyyy-MM-dd"), ["amount"] = -t.Amount,
                ["original_description"] = t.Description, ["merchant_name"] = t.Payee, ["pending"] = t.IsPending,
            })).ToDictionary(t => (string)t["transaction_id"]!);
            var before = cursor is null ? [] : told[int.Parse(cursor)];
            told.Add(now);
            return new()
            {
                ["added"] = new JsonArray([.. now.Where(one => !JsonNode.DeepEquals(before.GetValueOrDefault(one.Key), one.Value)).Select(one => one.Value.DeepClone())]), ["modified"] = new JsonArray(),
                ["removed"] = new JsonArray([.. before.Where(one => (bool)one.Value["pending"]! && !now.ContainsKey(one.Key)).Select(one => new JsonObject { ["transaction_id"] = one.Key })]),
                ["next_cursor"] = $"{told.Count - 1}", ["has_more"] = false, ["transactions_update_status"] = "HISTORICAL_UPDATE_COMPLETE",
            };
        }
    }

    private readonly string folder = Directory.CreateTempSubdirectory("home-budget-").FullName;
    private readonly Noon time = new();
    private readonly FakeBank bank = new();
    private readonly BankSync sync;
    private readonly Secrets secrets;
    private readonly IDataProtector protector;
    private readonly SetupStore setup;
    private readonly SpendingStore spending;
    private readonly RuleStore rules;
    private int checking, savings, groceries, utilities, pay;

    public BankTests()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["TimeZone"] = "America/Chicago" }).Build();
        var clock = new HomeClock(time, config);
        var changes = new BudgetChanges(NullLogger<BudgetChanges>.Instance);
        (setup, spending, rules) = (new(this), new(this, clock, changes), new(this, changes));
        var protection = new EphemeralDataProtectionProvider();
        (secrets, protector) = (new(protection), protection.CreateProtector(BankSync.Purpose));
        sync = new(this, new Plaid(bank), secrets, protection, clock, changes, NullLogger<BankSync>.Instance);
        using var db = CreateDbContext();
        db.Database.Migrate();
    }

    public BudgetDb CreateDbContext() => new(new DbContextOptionsBuilder<BudgetDb>()
        .UseSqlite($"Data Source={Path.Combine(folder, "budget.db")};Pooling=False").Options);

    public void Dispose() => Directory.Delete(folder, recursive: true);

    private static BankFeedTransaction Sent(string id, string date, decimal amount, string text, string? payee = null, bool pending = false) =>
        new(id, D(date), amount, text, payee, pending);

    /// <summary>What signing in on Plaid's page leaves behind.</summary>
    private async Task SignInAsync()
    {
        await using (var db = CreateDbContext())
        {
            db.PlaidClients.Add(new() { ClientId = "the client", ProtectedSecret = secrets.Protect("the Plaid secret") });
            db.BankConnections.Add(new() { ItemId = "item-1", ProtectedSecret = protector.Protect("the secret"), Added = time.Now });
            await db.SaveChangesAsync();
        }
        await sync.CheckNowAsync();
    }

    /// <summary>A checking account with budgets and a savings account, both connected.</summary>
    private async Task ConnectAsync(params BankFeedTransaction[] transactions)
    {
        checking = await setup.SaveAccountAsync(null, new("Checking", AccountType.Checking, AccountUse.Budgeted, 0, D("2026-12-18"), null, D("2026-12-18"), BudgetLength.TwoWeeks));
        savings = await setup.SaveAccountAsync(null, new("Savings", AccountType.Savings, AccountUse.BalanceOnly, 0, D("2026-12-18"), null, null, BudgetLength.TwoWeeks));
        groceries = await setup.SaveCategoryAsync(null, "Groceries", false);
        utilities = await setup.SaveCategoryAsync(null, "Utilities", false);
        pay = await setup.SaveCategoryAsync(null, "Pay", true);
        bank.Sends("C", 1000, transactions);
        if (bank.Accounts.All(a => a.Id != "S")) bank.Sends("S", 500);
        await SignInAsync();
        await using var db = CreateDbContext();
        await sync.ChooseAsync((await db.BankAccounts.SingleAsync(a => a.ExternalId == "C")).Id, AccountUse.Budgeted, checking);
        await sync.ChooseAsync((await db.BankAccounts.SingleAsync(a => a.ExternalId == "S")).Id, AccountUse.BalanceOnly, savings);
        await sync.CheckNowAsync();
    }

    private async Task<int> BillAsync(string name, decimal amount, string due) => await setup.SaveItemAsync(null,
        new(name, ItemKind.Bill, amount, On(Repeats.Monthly, due), null, null, checking, null, utilities, null));

    private async Task<AccountView> ViewAsync(string day = "2026-12-28")
    {
        var data = await spending.LoadAsync();
        return AccountView.On(data, data.Accounts.Single(a => a.Id == checking), D(day), D("2026-12-28"))!;
    }

    private async Task<BankTransaction> BankAsync(string id) => (await spending.LoadAsync()).Bank.Single(b => b.ExternalId == id);

    private RuleForm Shop(string contains = "corner market") => new("Market", contains, MoneyType.Expense, Payee: "Corner Market", CategoryId: groceries);

    // Bringing it in


    [Fact]
    public async Task Look_alikes_with_their_own_ids_are_both_kept()
    {
        await ConnectAsync(Sent("1", "2026-12-20", -20, "SHOP"), Sent("2", "2026-12-20", -20, "SHOP"));
        Assert.Equal(2, (await ViewAsync()).Lines.Count(line => line.State == LineState.NeedsReview));
    }

    [Theory]
    [InlineData("p1")]
    [InlineData("a new id")]
    public async Task A_pending_one_becomes_the_posted_one_whether_or_not_its_id_changes(string postedId)
    {
        await ConnectAsync(Sent("p1", "2026-12-28", -30, "PENDING CORNER MARKET", pending: true));
        await rules.SaveAsync(null, Shop());
        var before = await ViewAsync();
        Assert.Equal(LineState.Pending, before.Lines.Single().State);
        Assert.Equal(970, before.Budget.ExpectedLeft);

        bank.Sends("C", 968.50m, Sent(postedId, "2026-12-28", -31.50m, "CORNER MARKET 0412"));
        await sync.CheckNowAsync();
        var after = await ViewAsync();
        Assert.Equal((LineState.Matched, "Corner Market"), after.Lines.Select(line => (line.State, line.Name)).Single());
        Assert.Equal(968.50m, after.Budget.ExpectedLeft);
        Assert.Single((await spending.LoadAsync()).Bank);
    }


    [Fact]
    public async Task A_failed_check_changes_nothing_but_the_message()
    {
        await ConnectAsync(Sent("1", "2026-12-20", -20, "SHOP"));
        bank.Refuses = "INSTITUTION_DOWN";
        bank.Sends("C", 5, Sent("2", "2026-12-21", -99, "SHOP"));
        Assert.Contains("The bank isn't answering", (await Assert.ThrowsAsync<SetupProblem>(sync.CheckNowAsync)).Message);
        var data = await spending.LoadAsync();
        Assert.Equal((Plaid.Explain("INSTITUTION_DOWN"), 1, 1000m), (data.Connections.Single().Problem, data.Bank.Count, data.Accounts.Single(a => a.Id == checking).Balance));

        bank.Refuses = null;
        await sync.CheckNowAsync();
        Assert.Null((await spending.LoadAsync()).Connections.Single().Problem);
    }


    [Fact]
    public async Task The_way_in_to_the_bank_is_not_readable_in_the_database()
    {
        await ConnectAsync();
        Assert.DoesNotContain("secret", (await spending.LoadAsync()).Connections.Single().ProtectedSecret);
        Assert.DoesNotContain("the secret", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(Path.Combine(folder, "budget.db"))));
    }

    // Choosing what to use

    private async Task<int> SeenAsync(string id)
    {
        await using var db = CreateDbContext();
        return (await db.BankAccounts.SingleAsync(a => a.ExternalId == id)).Id;
    }

    [Fact]
    public async Task Choosing_a_use_adds_the_account_and_changing_it_keeps_it()
    {
        bank.Accounts.Add(new("X", "Everyday Checking (XXXXXXX1234)", 250, [Sent("1", "2026-12-20", -20, "SHOP")]));
        bank.Accounts.Add(new("L", "Truck", -9000, []));
        await SignInAsync();
        Assert.Empty(await setup.AccountsAsync());

        await sync.ChooseAsync(await SeenAsync("X"), AccountUse.Budgeted);
        await sync.ChooseAsync(await SeenAsync("L"), AccountUse.Payoff);
        var accounts = await setup.AccountsAsync();
        Assert.Equal([("Everyday Checking", AccountType.Checking, AccountUse.Budgeted), ("Truck", AccountType.Loan, AccountUse.Payoff)], accounts.Select(a => (a.Name, a.Type, a.Use)));
        // Its dates come later, and until then it just has no budgets.
        Assert.Empty((await spending.LoadAsync()).Budgeted);

        await setup.DescribeAccountAsync(accounts[0].Id, "House money", AccountType.Checking, null);
        await sync.ChooseAsync(await SeenAsync("X"), AccountUse.BalanceOnly);
        var after = (await setup.AccountsAsync()).Single(a => a.Type == AccountType.Checking);
        Assert.Equal((accounts[0].Id, "House money", AccountUse.BalanceOnly), (after.Id, after.Name, after.Use));
    }

    [Fact]
    public async Task An_account_that_is_not_used_brings_nothing_in_until_it_is_used_again()
    {
        await ConnectAsync(Sent("1", "2026-12-20", -20, "SHOP"));
        await sync.ChooseAsync(await SeenAsync("C"), null);
        bank.Sends("C", 700, Sent("1", "2026-12-20", -20, "SHOP"), Sent("2", "2026-12-27", -30, "SHOP"));
        await sync.CheckNowAsync();
        var data = await spending.LoadAsync();
        Assert.Equal(["1"], data.Bank.Select(b => b.ExternalId));
        Assert.Equal(1000, data.Accounts.Single(a => a.Id == checking).Balance);
        Assert.Empty(data.Budgeted);

        await sync.ChooseAsync(await SeenAsync("C"), AccountUse.Budgeted);
        await sync.CheckNowAsync();
        data = await spending.LoadAsync();
        Assert.Equal(2, data.Bank.Count);
        Assert.Equal((checking, D("2026-12-18"), 700m), (data.Budgeted.Single().Id, data.Budgeted.Single().FirstBudgetStart!.Value, data.Budgeted.Single().Balance));
    }

    [Fact]
    public async Task An_account_with_bills_says_so_instead_of_being_dropped()
    {
        await ConnectAsync();
        await BillAsync("Power", 80, "2026-12-30");
        var refused = await Assert.ThrowsAsync<SetupProblem>(async () => await sync.ChooseAsync(await SeenAsync("C"), null));
        Assert.Contains("Power", refused.Message);
        Assert.Contains((await spending.LoadAsync()).Accounts, a => a.Id == checking && !a.IsRetired);
    }

    [Fact]
    public async Task Choosing_a_use_can_carry_on_an_account_from_before()
    {
        await ConnectAsync(Sent("1", "2026-12-20", -20, "SHOP"));
        bank.Accounts.RemoveAll(a => a.Id == "C");
        bank.Sends("C2", 900, Sent("n1", "2026-12-20", -20, "SHOP"));
        await sync.CheckNowAsync();
        await sync.ChooseAsync(await SeenAsync("C2"), AccountUse.Budgeted, checking);
        await sync.CheckNowAsync();
        var data = await spending.LoadAsync();
        Assert.Equal("n1", data.Bank.Single().ExternalId);
        Assert.Equal(2, data.Accounts.Count);
        Assert.Null(data.Connections.Single().Problem);
    }

    [Theory]
    [InlineData("Everyday Checking (XXXXXXX1234)", "Everyday Checking", "1234")]
    [InlineData("Home Equity LOC ...4321", "Home Equity LOC", "4321")]
    [InlineData("Rainy Day Savings", "Rainy Day Savings", null)]
    [InlineData("2018 Truck", "2018 Truck", null)]
    [InlineData("ACME 401(K) PLAN", "ACME 401(K) PLAN", null)]
    public void The_hidden_number_is_told_from_the_name(string name, string brief, string? digits)
    {
        var account = new BankAccount { ExternalId = "1", Name = name };
        Assert.Equal((brief, digits), (account.ShortName, account.LastDigits));
    }

    [Fact]
    public async Task An_investment_account_never_gets_a_budget()
    {
        await ConnectAsync();
        var plan = await setup.SaveAccountAsync(null, new("Work plan", AccountType.Retirement, AccountUse.BalanceOnly, 900, D("2026-12-18"), null, null, BudgetLength.TwoWeeks));
        bank.Sends("N", 1000, Sent("n1", "2026-12-20", -60, "CONTRIBUTION"));
        await sync.CheckNowAsync();
        await Assert.ThrowsAsync<SetupProblem>(async () => await sync.ChooseAsync(await SeenAsync("N"), AccountUse.Budgeted, plan));
        await Assert.ThrowsAsync<SetupProblem>(() => setup.SetBudgetDatesAsync([(plan, D("2026-12-18"), BudgetLength.TwoWeeks)]));
        await using (var db = CreateDbContext())
        {
            Assert.Null((await db.BankAccounts.SingleAsync(a => a.ExternalId == "N")).AccountId);
            Assert.Equal(AccountUse.BalanceOnly, (await db.Accounts.SingleAsync(a => a.Id == plan)).Use);
        }

        await sync.ChooseAsync(await SeenAsync("N"), AccountUse.BalanceOnly, plan);
        await sync.CheckNowAsync();
        var preview = await rules.PreviewAsync(new RuleForm("Any", "CONTRIBUTION", MoneyType.Expense));
        Assert.Empty(preview.Waiting.Concat(preview.Sorted).Concat(preview.Left));
    }

    // Connecting again

    private async Task ReconnectAsync()
    {
        await sync.CheckNowAsync();
        await using var db = CreateDbContext();
        await sync.ChooseAsync((await db.BankAccounts.SingleAsync(a => a.ExternalId == "C2")).Id, AccountUse.Budgeted, checking);
        await sync.CheckNowAsync();
    }

    [Fact]
    public async Task A_new_connection_with_new_ids_brings_nothing_in_twice()
    {
        await ConnectAsync(Sent("1", "2026-12-20", -20, "CORNER MARKET 1"), Sent("2", "2026-12-20", -20, "CORNER MARKET 1"),
            Sent("3", "2026-12-22", -9, "KIOSK"), Sent("p", "2026-12-27", -4, "HOLD", pending: true), Sent("old", "2026-10-10", -5, "KIOSK"));
        var sorted = await spending.SaveAsync(new(null, (await BankAsync("1")).Id, MoneyType.Expense, D("2026-12-20"), null, checking, null, "Corner Market", groceries, Notes: "For the party"), "Robin");

        bank.Accounts.RemoveAll(a => a.Id == "C");
        // A third one that looks just like the first two is new, so it comes in.
        bank.Sends("C2", 900, Sent("n1", "2026-12-20", -20, "CORNER  MARKET 1"), Sent("n2", "2026-12-20", -20, "CORNER MARKET 1"), Sent("n5", "2026-12-20", -20, "CORNER MARKET 1"),
            Sent("n3", "2026-12-22", -9, "KIOSK"), Sent("n4", "2026-12-27", -4, "HOLD", pending: true));
        await ReconnectAsync();

        var data = await spending.LoadAsync();
        Assert.Equal(["n1", "n2", "n3", "n4", "n5", "old"], data.Bank.Select(b => b.ExternalId).Order());
        Assert.Equal("For the party", data.Bank.Single(b => b.ExternalId == "n1").Transaction!.Notes);
        Assert.Equal(900, data.Accounts.Single(a => a.Id == checking).Balance);
        Assert.Null(data.Connections.Single().Problem);

        // And the same again changes nothing.
        await sync.CheckNowAsync();
        Assert.Equal(6, (await spending.LoadAsync()).Bank.Count);
        await spending.UndoAsync(sorted);
        Assert.Null((await BankAsync("n1")).TransactionId);
    }

    [Fact]
    public async Task Until_someone_matches_the_accounts_a_new_connection_brings_in_nothing_and_says_so()
    {
        await ConnectAsync(Sent("1", "2026-12-20", -20, "SHOP"));
        bank.Accounts.RemoveAll(a => a.Id == "C");
        bank.Sends("C2", 900, Sent("n1", "2026-12-20", -20, "SHOP"));
        await sync.CheckNowAsync();
        var data = await spending.LoadAsync();
        Assert.Equal("1", data.Bank.Single().ExternalId);
        Assert.Contains("Checking", data.Connections.Single().Problem);
    }

    [Fact]
    public async Task An_account_the_bank_still_sends_cannot_be_replaced()
    {
        await ConnectAsync();
        bank.Sends("C2", 900);
        await sync.CheckNowAsync();
        await using var db = CreateDbContext();
        var other = (await db.BankAccounts.SingleAsync(a => a.ExternalId == "C2")).Id;
        await Assert.ThrowsAsync<SetupProblem>(() => sync.ChooseAsync(other, AccountUse.Budgeted, checking));
    }


    // Suggestions

    private sealed class FakeAi : ILabeler
    {
        public Dictionary<string, LabelAnswer?> Knows { get; } = [];
        public List<LabelQuestion> Asked { get; } = [];
        public bool IsAway { get; set; }
        public bool IsOn => true;
        public Task PrepareAsync(Action<string> progress, CancellationToken stop) => IsAway ? throw new LabelerProblem("Away.") : Task.CompletedTask;

        public Task<LabelAnswer?> AskAsync(LabelQuestion question, IReadOnlyList<string> categories, CancellationToken stop)
        {
            Assert.DoesNotContain("Pay", categories);
            Asked.Add(question);
            return Task.FromResult(Knows.GetValueOrDefault(question.Name ?? ""));
        }

        public RuleAnswer? Rule { get; set; }
        public RuleQuestion? AskedForRule { get; private set; }

        public Task<RuleAnswer?> AskForRuleAsync(RuleQuestion question, CancellationToken stop)
        {
            AskedForRule = question;
            return Task.FromResult(Rule);
        }
    }

    private readonly FakeAi ai = new();

    private Labeling Labeling() => new(this, ai, new(NullLogger<BudgetChanges>.Instance), NullLogger<Labeling>.Instance);

    private async Task<Suggestion> SuggestedAsync(string id)
    {
        var data = await spending.LoadAsync();
        return new Suggester(data).For(data.Bank.Single(b => b.ExternalId == id));
    }

    [Fact]
    public async Task The_AI_is_asked_once_for_each_thing_no_rule_sorts()
    {
        await ConnectAsync(Sent("1", "2026-12-20", -20, "CORNER MARKET 1", "Corner Market"), Sent("2", "2026-12-21", -30, "CORNER MARKET 2", "Corner Market"),
            Sent("3", "2026-12-22", -9, "ODD KIOSK 7", "Odd Kiosk"), Sent("4", "2026-12-23", 900, "ACME PAYROLL", "Acme"), Sent("5", "2026-12-23", -50, "CITY POWER", "City Power"));
        await rules.SaveAsync(null, new("Power", "CITY POWER", MoneyType.Expense, Payee: "City Power", CategoryId: utilities));
        ai.Knows["Corner Market"] = new("corner market", "Groceries", false);
        var labeling = Labeling();
        await labeling.RunAsync(default);
        await labeling.RunAsync(default);

        Assert.Equal(["Corner Market", "Odd Kiosk"], ai.Asked.Select(question => question.Name).Order());
        Assert.Equal("Seen 2 times, $20.00 to $30.00.", ai.Asked.Single(question => question.Name == "Corner Market").Seen);
        var suggestion = await SuggestedAsync("1");
        Assert.Equal((SuggestedBy.Ai, groceries, true), (suggestion.By, suggestion.Category!.Id, suggestion.IsComplete));
        Assert.False((await SuggestedAsync("3")).IsComplete);
        // It only suggests. Nothing was recorded.
        Assert.Single((await spending.LoadAsync()).Transactions);

        ai.Knows["Odd Kiosk"] = new("Odd Kiosk", "Utilities", false);
        await labeling.AskAgainAsync("ODD KIOSK");
        Assert.True(labeling.IsBusyWith("ODD KIOSK"));
        await labeling.RunAsync(default);
        Assert.True(ai.Asked[^1].Again);
        Assert.Equal(utilities, (await SuggestedAsync("3")).Category!.Id);
        Assert.Equal(0, labeling.Left);
    }

    [Fact]
    public async Task New_instructions_ask_again_and_keep_the_old_answer_until_there_is_a_better_one()
    {
        await ConnectAsync(Sent("1", "2026-12-20", -20, "CORNER MARKET 1", "Corner Market"), Sent("2", "2026-12-21", -9, "ODD KIOSK 7", "Odd Kiosk"));
        await using (var db = CreateDbContext())
        {
            db.Labels.AddRange(new Label { Text = "CORNER MARKET", Payee = "Old Name", CategoryId = utilities, IsBill = true }, new Label { Text = "ODD KIOSK", Payee = "Odd Kiosk", CategoryId = utilities });
            await db.SaveChangesAsync();
        }
        ai.Knows["Corner Market"] = new("Corner Market", "Groceries", false);
        var labeling = Labeling();
        await labeling.RunAsync(default);
        await labeling.RunAsync(default);
        Assert.Equal(2, ai.Asked.Count);
        var better = await SuggestedAsync("1");
        Assert.Equal(("Corner Market", groceries), (better.Payee, better.Category!.Id));
        // The AI had nothing useful for this one.
        Assert.Equal(utilities, (await SuggestedAsync("2")).Category!.Id);
    }

    [Fact]
    public async Task When_the_AI_is_away_everything_waits_and_nothing_is_marked_as_failed()
    {
        await ConnectAsync(Sent("1", "2026-12-20", -20, "CORNER MARKET 1", "Corner Market"));
        ai.IsAway = true;
        await Assert.ThrowsAsync<LabelerProblem>(() => Labeling().RunAsync(default));
        Assert.Empty((await spending.LoadAsync()).Labels);
        Assert.Equal((SuggestedBy.Nobody, "Corner Market"), ((await SuggestedAsync("1")).By, (await SuggestedAsync("1")).Payee));
    }

    [Fact]
    public async Task A_deleted_category_is_asked_about_again_and_a_merged_one_follows()
    {
        await ConnectAsync(Sent("1", "2026-12-20", -20, "CORNER MARKET 1", "Corner Market"));
        ai.Knows["Corner Market"] = new("Corner Market", "Groceries", false);
        var labeling = Labeling();
        await labeling.RunAsync(default);
        var food = await setup.SaveCategoryAsync(null, "Food", false);
        await setup.MergeCategoryAsync(groceries, food);
        Assert.Equal(food, (await SuggestedAsync("1")).Category!.Id);
        await setup.DeleteCategoryAsync(food);
        await labeling.RunAsync(default);
        Assert.Equal(2, ai.Asked.Count);
    }

    [Fact]
    public async Task Agreeing_with_a_suggestion_saves_it_and_its_rule_sorts_the_rest()
    {
        await ConnectAsync(Sent("1", "2026-12-20", -20, "CORNER MARKET 1", "Corner Market"), Sent("2", "2026-12-21", -30, "CORNER MARKET 2", "Corner Market"));
        var fund = await setup.SaveItemAsync(null, new("Food", ItemKind.SpendingFund, 300, On(Repeats.EveryBudget, "2026-12-18"), null, null, checking, null, groceries, null));
        await setup.SavePayeeAsync(null, "Corner Market");
        ai.Knows["Corner Market"] = new("CORNER MARKET", "Groceries", false);
        await Labeling().RunAsync(default);

        var suggestion = await SuggestedAsync("1");
        Assert.Equal(("Corner Market", fund), (suggestion.Payee, suggestion.Fund!.Id));
        var undo = await spending.SaveAsync(suggestion.For(await BankAsync("1"), asRule: true), "Robin");
        var view = await ViewAsync();
        Assert.All(view.Lines, line => Assert.Equal(LineState.Matched, line.State));
        Assert.Equal(50, view.Funds.Single().Actual);
        await spending.UndoAsync(undo);
        Assert.Empty((await spending.LoadAsync()).Rules);
    }

    [Fact]
    public async Task What_a_person_said_last_time_comes_before_what_the_AI_thinks()
    {
        await ConnectAsync(Sent("1", "2026-12-20", -20, "CORNER MARKET 1", "Corner Market"), Sent("2", "2026-12-21", -30, "CORNER MARKET 2", "Corner Market"));
        ai.Knows["Corner Market"] = new("Corner Market", "Groceries", false);
        await Labeling().RunAsync(default);
        await spending.SaveAsync(new(null, (await BankAsync("1")).Id, MoneyType.Expense, D("2026-12-20"), null, checking, null, "The Corner", utilities), "Robin");
        var suggestion = await SuggestedAsync("2");
        Assert.Equal((SuggestedBy.LastTime, "The Corner", utilities), (suggestion.By, suggestion.Payee, suggestion.Category!.Id));
    }

    [Fact]
    public async Task A_likely_bill_is_suggested_with_a_rule_and_never_linked_by_itself()
    {
        await ConnectAsync(Sent("1", "2026-12-23", -142, "CITY POWER WEB 88", "City Power"), Sent("2", "2026-12-23", -139, "CORNER MARKET", "Corner Market"));
        var power = await BillAsync("Power", 140, "2026-12-22");
        ai.Knows["City Power"] = new("City Power", "Utilities", true);
        ai.Knows["Corner Market"] = new("Corner Market", "Groceries", false);
        await Labeling().RunAsync(default);
        await sync.CheckNowAsync();
        Assert.Null((await BankAsync("1")).TransactionId);
        Assert.Null((await SuggestedAsync("2")).Due);

        var suggestion = await SuggestedAsync("1");
        Assert.Equal((power, D("2026-12-22")), (suggestion.Due!.Item.Id, suggestion.Due.Scheduled));
        await spending.SaveAsync(suggestion.For(await BankAsync("1"), asRule: true), "Robin");
        var data = await spending.LoadAsync();
        Assert.Equal((power, power), (data.Transactions.Single().RecurringItemId!.Value, data.Rules.Single().RecurringItemId!.Value));
    }

    // Setup guide

    private WizardStore Wizard() => new(this, new(NullLogger<BudgetChanges>.Instance));

    private async Task<Findings> FoundAsync()
    {
        var data = await spending.LoadAsync();
        return new Findings(data, data.Accounts.Single(a => a.Id == checking));
    }

    private static BankFeedTransaction[] Every(string id, decimal amount, string text, params string[] days) =>
        [.. days.Select((day, i) => Sent($"{id}{i}", day, amount, text, text))];

    private Task ConnectWithHistoryAsync() => ConnectAsync([
        .. Every("pay", 2000, "ACME PAYROLL", "2026-11-06", "2026-11-20", "2026-12-04", "2026-12-18"),
        .. Every("pow", -140, "CITY POWER", "2026-10-22", "2026-11-22", "2026-12-22"),
        .. Every("net", -60, "FAST FIBER", "2026-10-20", "2026-11-20", "2026-12-20"),
        Sent("m1", "2026-11-03", -50, "CORNER MARKET", "Corner Market"), Sent("m2", "2026-11-09", -70, "CORNER MARKET", "Corner Market"), Sent("m3", "2026-12-20", -60, "CORNER MARKET", "Corner Market")]);

    [Fact]
    public async Task The_guide_sorts_the_history_into_income_bills_and_everyday()
    {
        await ConnectWithHistoryAsync();
        var found = await FoundAsync();
        Assert.Equal(["ACME PAYROLL"], found.Income.Select(f => f.Pattern.Text));
        Assert.Equal(["CITY POWER", "FAST FIBER"], found.Recurring.Select(f => f.Pattern.Text));
        Assert.Equal(["CORNER MARKET"], found.Everyday.Select(f => f.Pattern.Text));
        // The history covers the 64 days from October 20 to December 22.
        Assert.Equal(180m / 64 * 14, found.PerBudget(180, BudgetLength.TwoWeeks), 2);

        await Wizard().AnswerAsync([found.Recurring.Single(f => f.Pattern.Text == "FAST FIBER").Key], PatternKind.NotRecurring);
        Assert.Equal(["CORNER MARKET", "FAST FIBER"], (await FoundAsync()).Everyday.Select(f => f.Pattern.Text).Order());
        // And the other way, for something that comes too seldom for the history to show it.
        await Wizard().AnswerAsync([found.Everyday.Single().Key], PatternKind.Recurring);
        Assert.Equal(["CITY POWER", "CORNER MARKET"], (await FoundAsync()).Recurring.Select(f => f.Pattern.Text).Order());
    }

    [Fact]
    public async Task What_someone_opened_in_the_guide_stays_open_when_the_page_loads_again()
    {
        await ConnectWithHistoryAsync();
        var had = Draft.Keep([], (await FoundAsync()).Income, finding => new Draft(finding));
        had.Single().IsOpen = true;
        for (var i = 0; i < 2; i++)
        {
            await sync.CheckNowAsync();
            had = Draft.Keep(had, (await FoundAsync()).Income, finding => new Draft(finding));
            Assert.True(had.Single().IsOpen);
        }
    }

    [Fact]
    public async Task The_guide_names_a_payee_when_the_bank_gives_none()
    {
        static BankFeedTransaction[] Nameless(string id, decimal amount, string text, params string[] days) => [.. days.Select((day, i) => Sent($"{id}{i}", day, amount, text))];
        await ConnectAsync([.. Nameless("pay", 2000, "Electronic Deposit BANK OF / THE HILL 4100000000 VE - PAYROLL", "2026-11-06", "2026-11-20", "2026-12-04", "2026-12-18"),
            .. Nameless("pow", -140, "CITY POWER", "2026-10-22", "2026-11-22", "2026-12-22")]);
        var found = await FoundAsync();
        Assert.Equal("Bank of the Hill", new Draft(found.Income.Single()).Payee);
        Assert.Equal("City Power", new Draft(found.Recurring.Single()).Payee);
    }

    [Fact]
    public async Task Money_that_may_be_their_own_is_never_checked_as_income()
    {
        await ConnectAsync([.. new[] { "2026-11-06", "2026-11-20", "2026-12-04", "2026-12-18" }.Select((day, i) => Sent($"{i}", day, 200, "Internet Transfer From : XXXX1234")),
            .. new[] { "2026-11-07", "2026-12-09" }.Select((day, i) => Sent($"cover{i}", day, 40, "Uncollected Protection Deposit")), .. new[] { "2026-11-08", "2026-12-01" }.Select((day, i) => Sent($"note{i}", day, 60, "Deposit Boat")), Sent("odd", "2026-12-20", 5, "ELECTRONIC DEPOSIT GREENLEAF 8812")]);
        var found = await FoundAsync();
        // A transfer from a numbered account is surely theirs. The words alone can't tell for the others.
        Assert.Equal([("DEPOSIT BOAT", null), ("UNCOLLECTED PROTECTION DEPOSIT", null)], found.Income.Concat(found.MoreIncome).Select(one => (one.Pattern.Text, one.Suggestion.Category)).Order());
    }

    [Fact]
    public async Task Review_names_a_payee_when_the_bank_gives_none()
    {
        await ConnectAsync(Sent("once", "2026-12-20", 45, "ELECTRONIC DEPOSIT GREENLEAF 8812"), Sent("bought", "2026-12-21", -12, "CORNER MARKET 0412"),
            Sent("moved", "2026-12-22", -80, "WITHDRAWAL TRANSFER"));
        Assert.Equal("Greenleaf", (await SuggestedAsync("once")).Payee);
        Assert.Equal("Corner Market", (await SuggestedAsync("bought")).Payee);
        Assert.Null((await SuggestedAsync("moved")).Payee);
        await using var db = CreateDbContext();
        Assert.All(await db.BankTransactions.ToListAsync(), one => Assert.Null(one.Payee));
    }

    [Fact]
    public async Task The_guide_uses_what_was_added_by_hand_and_changes_none_of_it()
    {
        await ConnectWithHistoryAsync();
        var power = await BillAsync("Power", 150, "2026-12-22");
        var mine = await rules.SaveAsync(null, new("Mine", "FAST FIBER", MoneyType.Expense, Payee: "Fiber", CategoryId: utilities));
        var found = await FoundAsync();
        // The one with a rule isn't asked about, and the other is recognized.
        var finding = found.Recurring.Single();
        Assert.Equal(power, finding.Existing!.Id);

        await Wizard().AcceptAsync([new Draft(finding).Agree(D("2026-12-18"))]);
        var data = await spending.LoadAsync();
        Assert.Equal(150, data.Items.Single().TermsOn(D("2026-12-28")).Amount);
        Assert.Equal([mine], data.Rules.Where(rule => rule.Name == "Mine").Select(rule => rule.Id));
        // This budget's payment is matched. The ones from before it stay history.
        Assert.Equal([D("2026-12-20"), D("2026-12-22")], data.Transactions.Select(t => t.Date).Order());
        Assert.Empty((await FoundAsync()).Recurring);
    }

    [Fact]
    public async Task Accepting_a_new_bill_starts_it_with_the_first_budget_and_can_be_undone()
    {
        await ConnectWithHistoryAsync();
        var draft = new Draft((await FoundAsync()).Recurring.Single(f => f.Pattern.Text == "CITY POWER")) { Name = "Power", Payee = "City Power", CategoryId = utilities };
        var undo = await Wizard().AcceptAsync([draft.Agree(D("2026-12-18"))]);
        var view = await ViewAsync();
        var line = view.Lines.Single(l => l.Name == "Power");
        Assert.Equal((LineState.Matched, D("2026-12-22")), (line.State, line.Transaction!.Scheduled));
        Assert.Contains("already have Power", (await Assert.ThrowsAsync<SetupProblem>(() => Wizard().AcceptAsync([draft.Agree(D("2026-12-18"))]))).Message);
        await spending.UndoAsync(undo);
        var data = await spending.LoadAsync();
        Assert.Equal((0, 0, 0), (data.Items.Count, data.Rules.Count, data.Transactions.Count));
    }

    [Fact]
    public async Task Everyday_rules_count_toward_a_fund_added_with_them_and_exact_amounts_go_first()
    {
        await ConnectWithHistoryAsync();
        var fund = new NewFund(checking, [groceries], "Groceries", 200, D("2026-12-18"));
        await Wizard().AcceptAsync([new(new("Corner Market", "CORNER MARKET", MoneyType.Expense, Payee: "Corner Market", CategoryId: groceries), Fund: fund)], [fund]);
        Assert.Equal((60m, 140m), (await ViewAsync()).Funds.Select(line => (line.Actual!.Value, line.Remaining)).Single());

        await Wizard().AcceptAsync([new(new("Exactly 50", "CORNER MARKET", MoneyType.Expense, 45, 55, "Corner Market", utilities))]);
        Assert.Equal(["Exactly 50", "Corner Market"], (await spending.LoadAsync()).Rules.Select(rule => rule.Name));
    }

    private static async Task<FundBoard> BoardAsync(Func<Task<SpendingData>> load, Func<Task<Findings>> find, List<Draft> drafts, FundBoard? had = null)
    {
        var (data, found, board) = (await load(), await find(), had ?? new FundBoard());
        board.Refresh(drafts, [.. data.Items.Where(item => item.Kind == ItemKind.SpendingFund)], data.Categories,
            (_, total) => found.PerBudget(total, BudgetLength.TwoWeeks), found.SortedInto);
        return board;
    }

    [Fact]
    public async Task Funds_are_made_of_places_which_can_move_and_be_put_together()
    {
        await ConnectAsync(
            [.. Every("a", -40, "FRESH FOODS", "2026-12-01", "2026-12-09", "2026-12-20").Select((one, i) => one with { Amount = -40 - i }),
            .. Every("b", -30, "CORNER MARKET", "2026-12-02", "2026-12-07", "2026-12-21").Select((one, i) => one with { Amount = -30 - i }),
            .. Every("w", -90, "WALMART", "2026-12-03", "2026-12-11", "2026-12-22").Select((one, i) => one with { Amount = -90 - i }), Sent("p", "2026-12-04", -15, "PAPER SHOP")]);
        var found = await FoundAsync();
        Draft Of(string text, int? category) => new(found.Everyday.Single(f => f.Pattern.Text == text)) { Payee = text, CategoryId = category };
        List<Draft> drafts = [Of("FRESH FOODS", groceries), Of("CORNER MARKET", utilities), Of("WALMART", groceries), Of("PAPER SHOP", null)];
        var board = await BoardAsync(spending.LoadAsync, FoundAsync, drafts);

        // One for each category with enough bought. A store that sells everything is never tied to one without a person.
        Assert.Equal(["FRESH FOODS", "CORNER MARKET"], board.Kept.SelectMany(fund => fund.Places).Select(place => place.Name));
        Assert.Equal(["WALMART", "PAPER SHOP"], board.Asked.Select(place => place.Name));

        var (food, other) = (board.Funds.Find(fund => fund.Categories[0] == groceries)!, board.Funds.Find(fund => fund.Categories[0] == utilities)!);
        (food.Name, food.Amount, food.IsTouched, food.IsAmountSet) = ("Food", 200, true, true);
        var both = food.Amount + other.Amount;
        board.Combine(other, food);
        Assert.Equal([groceries, utilities], food.Categories);
        Assert.Equal(both, food.Amount);
        board.Move(board.Asked.First(), food);
        board.Move(board.Places.Single(place => place.Name == "FRESH FOODS"), null);
        board = await BoardAsync(spending.LoadAsync, FoundAsync, drafts, board);
        Assert.Equal(["CORNER MARKET", "WALMART"], board.Kept.Single().Places.Select(place => place.Name).Order());

        var funds = board.NewFunds(_ => D("2026-12-18"));
        await Wizard().AcceptAsync(board.Sorted(), funds, board.ToAsk());
        var data = await spending.LoadAsync();
        var saved = data.Items.Single();
        Assert.True(saved.Covers(groceries) && saved.Covers(utilities));
        // Each keeps its own category, because the fund covers both.
        Assert.Equal([("CORNER MARKET", utilities), ("WALMART", groceries)], data.Rules.OrderBy(rule => rule.Name).Select(rule => (rule.Name, rule.CategoryId!.Value)));
        Assert.All(data.Rules, rule => Assert.Equal(saved.Id, rule.SpendingFundId));

        // Coming back later finds it as it was left, and doesn't suggest again what someone took out.
        found = await FoundAsync();
        board = await BoardAsync(spending.LoadAsync, FoundAsync, [Of("FRESH FOODS", groceries), Of("PAPER SHOP", null)]);
        Assert.Equal(saved.Id, board.Kept.Single().Item!.Id);
        Assert.Empty(board.Kept.Single().Places);
        Assert.Equal(["FRESH FOODS", "PAPER SHOP"], board.Asked.Select(place => place.Name));
    }

    [Fact]
    public async Task A_new_fund_stays_with_its_amount_when_its_last_place_is_taken_out()
    {
        await ConnectAsync([.. Every("a", -40, "GAS STOP", "2026-12-01", "2026-12-09", "2026-12-20").Select((one, i) => one with { Amount = -40 - i })]);
        List<Draft> drafts = [new((await FoundAsync()).Everyday.Single()) { CategoryId = utilities }];
        var board = await BoardAsync(spending.LoadAsync, FoundAsync, drafts);
        var fund = board.Kept.Single();
        var amount = fund.Amount;
        board.Move(fund.Places.Single(), null);
        board = await BoardAsync(spending.LoadAsync, FoundAsync, drafts, board);
        Assert.Same(fund, board.Kept.Single());
        Assert.Equal((0, amount), (fund.Places.Count, fund.Amount));
        await Wizard().AcceptAsync(board.Sorted(), board.NewFunds(_ => D("2026-12-18")), board.ToAsk());
        Assert.Equal(amount, (await ViewAsync()).Funds.Single().Planned);
    }

    [Fact]
    public async Task Funds_and_places_stay_where_they_are_while_someone_changes_them()
    {
        var dining = await setup.SaveCategoryAsync(null, "Dining", false);
        await ConnectAsync(
            [.. Every("a", -60, "FRESH FOODS", "2026-12-01", "2026-12-09", "2026-12-20").Select((one, i) => one with { Amount = -60 - i }),
            .. Every("b", -30, "GAS STOP", "2026-12-02", "2026-12-07", "2026-12-21").Select((one, i) => one with { Amount = -30 - i }), Sent("t", "2026-12-05", -100, "FISH TANKS"),
            .. Every("c", -40, "CITY SHOP", "2026-12-03", "2026-12-08", "2026-12-22").Select((one, i) => one with { Amount = -40 - i })]);
        var found = await FoundAsync();
        Draft Of(string text, int category) => new(found.Everyday.Single(f => f.Pattern.Text == text)) { Payee = text, CategoryId = category };
        List<Draft> drafts = [Of("FRESH FOODS", groceries), Of("GAS STOP", utilities), Of("FISH TANKS", utilities), Of("CITY SHOP", dining)];
        var board = await BoardAsync(spending.LoadAsync, FoundAsync, drafts);
        var before = board.Funds.ToList();
        Assert.Equal([utilities, groceries, dining], before.Select(fund => fund.Categories[0]));

        // Without the fish tanks it's the smallest of the three.
        board.Move(board.Places.Single(place => place.Name == "FISH TANKS"), null);
        board = await BoardAsync(spending.LoadAsync, FoundAsync, drafts, board);
        Assert.Equal(before, board.Funds);
        Assert.True(before[0].Average < before[2].Average);

        board.Make(board.Asked.Single());
        board = await BoardAsync(spending.LoadAsync, FoundAsync, drafts, board);
        Assert.Equal(before, board.Funds.SkipLast(1));
    }

    [Fact]
    public async Task A_place_moved_into_a_saved_fund_stays_there_when_the_page_loads_again()
    {
        await ConnectAsync(Sent("a", "2026-12-20", -40, "CORNER MARKET"));
        await setup.SaveItemAsync(null, new("Food", ItemKind.SpendingFund, 200, On(Repeats.EveryBudget, "2026-12-18"), null, null, checking, null, groceries, null));
        List<Draft> drafts = [new((await FoundAsync()).Everyday.Single()) { CategoryId = utilities }];
        var board = await BoardAsync(spending.LoadAsync, FoundAsync, drafts);
        board.Move(board.Places.Single(), board.Funds.Single(fund => fund.Item is not null));
        board = await BoardAsync(spending.LoadAsync, FoundAsync, drafts, board);
        Assert.Equal("Food", board.Places.Single().Fund?.Name);
    }

    [Fact]
    public async Task Transfers_to_one_account_are_one_thing_whatever_they_were_called()
    {
        bank.Sends("S", 500, Sent("4", "2026-11-03", 100, "Deposit House fund"), Sent("5", "2026-11-19", 130, "Deposit Car and roof"), Sent("6", "2026-12-20", 90, "Deposit House fund"));
        await ConnectAsync(Sent("1", "2026-11-03", -100, "Withdrawal House fund"), Sent("2", "2026-11-19", -130, "Withdrawal Car and roof"), Sent("3", "2026-12-20", -90, "Withdrawal House fund"));
        var one = (await FoundAsync()).Everyday.Single();
        Assert.Equal((3, savings), (one.Pattern.Seen.Count, one.Suggestion.Other!.Id));

        // Each way the bank writes it gets a rule, so both are recognized from now on.
        await Wizard().AnswerAsync([one.Key], PatternKind.Recurring);
        var draft = new Draft((await FoundAsync()).Recurring.Single());
        Assert.Equal(Repeats.EveryBudget, draft.Repeats);
        await Wizard().AcceptAsync([draft.Agree(D("2026-12-18"))]);
        var data = await spending.LoadAsync();
        Assert.Equal(["WITHDRAWAL CAR AND ROOF", "WITHDRAWAL HOUSE FUND"], data.Rules.Select(rule => rule.Contains).Order());
        Assert.Equal((ItemKind.Transfer, checking, savings), (data.Items.Single().Kind, data.Items.Single().FromAccountId!.Value, data.Items.Single().ToAccountId!.Value));
        Assert.Equal(2, data.Transactions.Single(t => t.Amount == 90).BankTransactions.Count);
        Assert.Empty((await FoundAsync()).Everyday);
    }

    [Fact]
    public async Task A_bill_can_be_planned_on_another_account_than_it_was_paid_from()
    {
        bank.Sends("S", 500, Sent("s1", "2026-12-23", -45, "FAST FIBER", "FAST FIBER"));
        await ConnectWithHistoryAsync();
        await setup.SetBudgetDatesAsync([(savings, D("2026-12-18"), BudgetLength.TwoWeeks)]);
        var draft = new Draft((await FoundAsync()).Recurring.Single(f => f.Pattern.Text == "CITY POWER")) { Name = "Power", CategoryId = utilities, AccountId = savings };
        await Wizard().AcceptAsync([draft.Agree(D("2026-12-18"))]);

        // It isn't found again where it used to be paid, and that payment waits for a person.
        Assert.DoesNotContain((await FoundAsync()).Recurring, f => f.Pattern.Text == "CITY POWER");
        var data = await spending.LoadAsync();
        Assert.Equal(savings, data.Items.Single().FromAccountId);
        Assert.Empty(data.Transactions);
        var suggestion = await SuggestedAsync("pow2");
        Assert.True(suggestion.IsElsewhere);
        Assert.Contains("planned to pay from Savings", suggestion.Reason);
        // Nothing says that something else is that bill.
        Assert.Null((await SuggestedAsync("s1")).Due);

        await spending.SaveAsync(suggestion.For(await BankAsync("pow2"), asRule: false), "Robin");
        data = await spending.LoadAsync();
        Assert.Equal((checking, data.Items.Single().Id), (data.Transactions.Single().FromAccountId!.Value, data.Transactions.Single().RecurringItemId!.Value));
        Assert.Equal((140m, 0m), data.Book.On(savings, D("2026-12-22"))!.Lines.Select(line => (line.Actual!.Value, line.Remaining)).Single());
        Assert.Equal("Planned from Savings", (await ViewAsync()).Lines.Single(line => line.Transaction is not null).Detail);

        // Once the rule is gone, it can be found again.
        await rules.DeleteAsync(data.Rules.Single().Id);
        Assert.Contains((await FoundAsync()).Recurring, f => f.Pattern.Text == "CITY POWER");
    }

    [Fact]
    public async Task A_bill_planned_on_another_account_is_matched_when_that_account_pays_it()
    {
        await ConnectWithHistoryAsync();
        await setup.SetBudgetDatesAsync([(savings, D("2026-12-18"), BudgetLength.TwoWeeks)]);
        var draft = new Draft((await FoundAsync()).Recurring.Single(f => f.Pattern.Text == "FAST FIBER")) { Name = "Fiber", CategoryId = utilities, AccountId = savings };
        await Wizard().AcceptAsync([draft.Agree(D("2026-12-18"))]);
        bank.Sends("S", 500, Sent("s1", "2026-12-21", -61, "FAST FIBER", "FAST FIBER"));
        await sync.CheckNowAsync();
        var data = await spending.LoadAsync();
        Assert.Equal((savings, 61m, data.Items.Single().Id), (data.Transactions.Single().FromAccountId!.Value, data.Transactions.Single().Amount, data.Transactions.Single().RecurringItemId!.Value));
    }

    [Fact]
    public void A_fund_for_the_same_category_says_what_is_planned_already()
    {
        var totals = PerMonth.ByCategory([(1, PerMonth.Of(10, Repeats.Monthly, BudgetLength.TwoWeeks)), (1, PerMonth.Of(120, Repeats.Yearly, BudgetLength.TwoWeeks)), (2, PerMonth.Of(12, Repeats.EveryBudget, BudgetLength.TwoWeeks))]);
        Assert.Equal([(2, 1, 26m), (1, 2, 20m)], totals.Select(one => (one.CategoryId, one.Count, one.Amount)));
        Assert.StartsWith("2 recurring expenses are in this category too, about $20.00 a month.", PerMonth.Warning(totals, [1]));
        Assert.Null(PerMonth.Warning(totals, [3]));
    }

    [Fact]
    public async Task An_account_added_at_the_bank_later_shows_up_and_brings_its_history_once_it_is_used()
    {
        await ConnectAsync();
        bank.Sends("NEW", -300, Sent("n1", "2026-11-02", -25, "CORNER MARKET", "Corner Market"));
        await sync.CheckNowAsync();
        var data = await spending.LoadAsync();
        Assert.Equal((3, 0), (data.Accounts.Count + 1, data.Bank.Count));
        await sync.ChooseAsync(await SeenAsync("NEW"), AccountUse.Budgeted);
        await sync.CheckNowAsync();
        data = await spending.LoadAsync();
        Assert.Equal((3, -25m), (data.Accounts.Count, data.Bank.Single().Amount));
    }

    [Fact]
    public async Task A_cards_payoff_shows_what_the_bank_sent_and_its_payments_are_seen_as_transfers()
    {
        bank.Sends("CARD", -400, Sent("c1", "2026-10-09", 150, "MOBILE PAYMENT - THANK YOU", "Payment"), Sent("c2", "2026-10-21", 300, "MOBILE PAYMENT - THANK YOU", "Payment"),
            Sent("c3", "2026-11-28", 51, "MOBILE PAYMENT - THANK YOU", "Payment"), Sent("c4", "2026-11-20", -90, "CORNER MARKET", "Corner Market"), Sent("c5", "2026-11-23", 20, "CORNER MARKET", "Corner Market"));
        await ConnectAsync(Sent("1", "2026-10-13", -150, "CARD EPAYMENT"), Sent("2", "2026-10-22", -300, "CARD EPAYMENT"), Sent("3", "2026-11-30", -51, "CARD EPAYMENT"));
        await sync.CheckNowAsync();
        await sync.ChooseAsync(await SeenAsync("CARD"), AccountUse.Payoff);
        await sync.CheckNowAsync();
        var data = await spending.LoadAsync();
        var card = data.Accounts.Single(a => a.Use == AccountUse.Payoff);
        Assert.Equal([(11, 70m, 51m), (10, 0m, 450m)], new DebtActivity(data, card, D("2026-12-28")).Months.Select(month => (month.First.Month, month.WentOn, month.Paid)));
        // The first payment took four days to reach the card.
        var payments = Patterns.Find(data).Single(pattern => pattern.Account.Id == checking);
        Assert.Equal((3, card.Id), (payments.Seen.Count, payments.Other!.Id));
    }

    [Fact]
    public async Task A_card_kept_by_hand_counts_a_purchase_once_and_its_payment_as_a_transfer()
    {
        await ConnectAsync(Sent("p", "2026-12-23", -100, "CARD PAYMENT"));
        var card = await setup.SaveAccountAsync(null, new("Card", AccountType.CreditCard, AccountUse.Budgeted, -200, D("2026-12-18"), null, D("2026-12-18"), BudgetLength.TwoWeeks));
        await rules.SaveAsync(null, new("Card payment", "CARD PAYMENT", MoneyType.Transfer, OtherAccountId: card));
        await spending.SaveAsync(new(null, null, MoneyType.Expense, D("2026-12-22"), 30, card, null, "Market", groceries), "Robin");
        var data = await spending.LoadAsync();
        AccountView On(int id) => AccountView.On(data, data.Accounts.Single(a => a.Id == id), D("2026-12-28"), D("2026-12-28"))!;
        Assert.Equal((0m, 30m), (On(checking).Spent, On(card).Spent));
        Assert.Equal((100m, "Payment to Card"), (On(checking).DebtPayments, On(checking).Lines.Single(line => line.Effect == -100).Name));
        Assert.Equal(-130, data.BalanceNow(data.Accounts.Single(a => a.Id == card), D("2026-12-28")));
    }

    [Fact]
    public async Task What_is_left_of_a_service_that_takes_several_payments_is_not_a_bill()
    {
        await ConnectAsync([.. Every("a", -4.35m, "CARD SERVICE", "2026-10-02", "2026-11-04", "2026-12-02"), .. Every("b", -29.42m, "CARD SERVICE", "2026-10-13", "2026-11-12", "2026-12-11"), Sent("c", "2026-12-02", -43.59m, "CARD SERVICE")]);
        var found = await FoundAsync();
        Assert.Equal([4.35m, 29.42m], found.Recurring.Select(one => one.Pattern.Usual).Order());
        Assert.Equal(43.59m, found.Everyday.Single().Pattern.Usual);
    }

    [Fact]
    public async Task Merging_categories_keeps_a_fund_from_covering_one_twice()
    {
        await ConnectAsync();
        var third = await setup.SaveCategoryAsync(null, "Household", isIncome: false);
        var one = await setup.SaveItemAsync(null, new("One", ItemKind.SpendingFund, 100, On(Repeats.EveryBudget, "2026-12-18"), null, null, checking, null, groceries, null, [utilities, third]));
        var two = await setup.SaveItemAsync(null, new("Two", ItemKind.SpendingFund, 100, On(Repeats.EveryBudget, "2026-12-18"), null, null, checking, null, utilities, null, [third]));
        Assert.Contains(third, await setup.UsedCategoriesAsync());
        await Assert.ThrowsAsync<SetupProblem>(() => setup.DeleteCategoryAsync(third));

        await setup.MergeCategoryAsync(third, utilities);
        var items = (await setup.ItemsAsync()).ToDictionary(item => item.Id);
        Assert.Equal([utilities], items[one].MoreCategories.Select(more => more.CategoryId));
        Assert.Equal((utilities, 0), (items[two].CategoryId, items[two].MoreCategories.Count));
    }

    [Fact]
    public async Task Budget_dates_never_change_a_fund_by_themselves()
    {
        groceries = await setup.SaveCategoryAsync(null, "Groceries", false);
        utilities = await setup.SaveCategoryAsync(null, "Utilities", false);
        var account = await setup.SaveAccountAsync(null, new("Bills", AccountType.Checking, AccountUse.Budgeted, 100, D("2026-12-28"), null, null, default, HasDatesLater: true));
        var food = await setup.SaveItemAsync(null, new("Food", ItemKind.SpendingFund, 200, On(Repeats.EveryBudget, "2026-09-28"), null, null, account, null, groceries, null));
        await setup.SaveItemAsync(null, new("Rent", ItemKind.Bill, 900, On(Repeats.Monthly, "2026-10-01"), null, null, account, null, utilities, null));

        await setup.SetBudgetDatesAsync([(account, D("2026-12-18"), BudgetLength.OneMonth)]);
        async Task<AccountView> SeeAsync()
        {
            var data = await spending.LoadAsync();
            // Rent from before the first budget is history, not something that is still open.
            Assert.Equal([D("2027-01-01")], data.Open(data.Items.Single(item => item.Name == "Rent"), D("2026-12-20"), 31).Select(due => due.Date));
            return AccountView.On(data, data.Accounts.Single(a => a.Id == account), D("2026-12-28"), D("2026-12-28"))!;
        }
        Assert.Equal(200, (await SeeAsync()).Funds.Single().Planned);
        await setup.SetBudgetDatesAsync([(account, D("2026-12-18"), BudgetLength.OneMonth)], new Dictionary<int, decimal> { [food] = 430 });
        Assert.Equal(430, (await SeeAsync()).Funds.Single().Planned);
    }

    [Fact]
    public async Task Budget_dates_are_suggested_from_the_paycheck_in_the_history_before_anyone_saved_it()
    {
        await ConnectAsync([.. Every("p", 2000, "PAYROLL", "2026-11-20", "2026-12-04", "2026-12-18"), .. Every("s", 90, "ODD JOBS", "2026-10-05", "2026-11-05", "2026-12-05")]);
        var today = D("2026-12-28");
        var found = Paycheck.Of(await spending.LoadAsync(), [await FoundAsync()], today)!;
        Assert.Equal(("PAYROLL", false, BudgetLength.TwoWeeks), (found.Name, found.IsSaved, found.Length));
        Assert.Equal([D("2026-12-04"), D("2026-12-18"), D("2027-01-01")], found.Schedule.Between(D("2026-12-01"), D("2027-01-05")));

        // One added by hand wins, and the one before its first date is the last paycheck.
        await setup.SaveItemAsync(null, new("Pay", ItemKind.Income, 2000, On(Repeats.Monthly, "2027-01-10"), null, null, null, checking, pay, null));
        var saved = Paycheck.Of(await spending.LoadAsync(), [await FoundAsync()], today)!;
        Assert.Equal(("Pay", true, BudgetLength.OneMonth), (saved.Name, saved.IsSaved, saved.Length));
        Assert.Equal(D("2026-12-10"), saved.Schedule.Between(D("2026-11-28"), today).Last());
    }

    [Fact]
    public async Task Income_without_a_schedule_is_sorted_but_never_expected()
    {
        var paycheck = await setup.SaveCategoryAsync(null, "Side work", isIncome: true);
        await ConnectAsync(Sent("1", "2026-11-02", 80, "ODD JOBS"), Sent("2", "2026-12-20", 140, "ODD JOBS"));
        var draft = new Draft((await FoundAsync()).MoreIncome.Single()) { Name = "Odd jobs", CategoryId = paycheck };
        await Wizard().AcceptAsync([draft.Agree(D("2026-09-28"))]);
        var view = await ViewAsync();
        Assert.Equal((0m, 140m), (view.PlannedIncome, view.Income));
        Assert.Equal((LineState.Matched, "Side work"), view.Lines.Select(line => (line.State, line.Category)).Single());
        await Assert.ThrowsAsync<SetupProblem>(() => setup.SaveItemAsync(null, new("Rent", ItemKind.Bill, 900, On(Repeats.NoSchedule, "2026-10-01"), null, null, checking, null, utilities, null)));
    }

    // Rules

    [Fact]
    public async Task The_first_rule_that_fits_wins_and_one_that_is_off_is_skipped()
    {
        await ConnectAsync(Sent("1", "2026-12-20", -20, "CORNER   Market 0412 CITY"), Sent("2", "2026-12-21", -400, "CORNER MARKET 0412"));
        var large = await rules.SaveAsync(null, Shop() with { Name = "Large", SmallestAmount = 300, CategoryId = utilities });
        await rules.SaveAsync(null, Shop());
        Assert.Equal(["Market", "Large"], [(await BankAsync("1")).Rule!.Name, (await BankAsync("2")).Rule!.Name]);

        await rules.TurnAsync(large, off: true);
        bank.Sends("C", 1000, Sent("3", "2026-12-22", -500, "CORNER MARKET 0412"));
        await sync.CheckNowAsync();
        Assert.Equal("Market", (await BankAsync("3")).Rule!.Name);
        // Turning it off doesn't take back what it did.
        Assert.Equal("Large", (await BankAsync("2")).Rule!.Name);
    }

    [Fact]
    public async Task Changing_a_rule_sorts_again_what_it_sorted_but_not_what_a_person_changed()
    {
        await ConnectAsync(Sent("1", "2026-12-20", -20, "CORNER MARKET 1"), Sent("2", "2026-12-21", -30, "CORNER MARKET 2"));
        var rule = await rules.SaveAsync(null, Shop());
        var edited = (await BankAsync("1")).Transaction!;
        await spending.SaveAsync(new(edited.Id, null, MoneyType.Expense, edited.Date, edited.Amount, checking, null, "Corner Market", groceries, Notes: "For the party"), "Robin");

        await rules.SaveAsync(rule, Shop() with { CategoryId = utilities });
        Assert.Equal((groceries, "For the party"), ((await BankAsync("1")).Transaction!.Lines.Single().CategoryId, (await BankAsync("1")).Transaction!.Notes));
        Assert.Equal(utilities, (await BankAsync("2")).Transaction!.Lines.Single().CategoryId);
    }

    [Fact]
    public async Task Each_check_keeps_the_balance_of_the_day()
    {
        await ConnectAsync(Sent("a", "2026-12-20", -10, "SHOP"));
        await sync.CheckNowAsync();
        await using var db = CreateDbContext();
        var now = await db.Accounts.SingleAsync(a => a.Id == checking);
        var kept = await db.Balances.SingleAsync(known => known.AccountId == checking && known.Date == now.BalanceDate);
        Assert.Equal(now.Balance, kept.Balance);
    }

    [Fact]
    public async Task A_rule_for_a_bill_links_to_what_was_recorded_and_the_banks_amount_wins()
    {
        await ConnectAsync();
        var power = await BillAsync("Power", 140, "2026-12-22");
        await spending.SaveAsync(new(null, null, MoneyType.Expense, D("2026-12-21"), 140, checking, null, "City Power", utilities, ItemId: power, Scheduled: D("2026-12-22"), Notes: "Confirmation 88213"), "Robin");
        Assert.Equal((LineState.Recorded, 860m), ((await ViewAsync()).Lines.Single().State, (await ViewAsync()).Budget.ExpectedLeft));

        await rules.SaveAsync(null, new("Power", "CITY POWER", MoneyType.Expense, RecurringItemId: power));
        bank.Sends("C", 858, Sent("1", "2026-12-23", -142, "CITY POWER WEB PMT"));
        await sync.CheckNowAsync();

        var view = await ViewAsync();
        var line = view.Lines.Single();
        Assert.Equal((LineState.Matched, -142m, "Confirmation 88213"), (line.State, line.Effect, line.Note));
        Assert.Equal((140m, 142m), (line.Transaction!.RecordedAmount, line.Transaction.Lines.Single().Amount));
        Assert.Equal(858, view.Budget.ExpectedLeft);
    }

    [Fact]
    public async Task A_rule_for_a_bill_records_it_when_nobody_did_and_never_twice()
    {
        await ConnectAsync(Sent("1", "2026-12-23", -142, "CITY POWER"), Sent("2", "2026-12-24", -142, "CITY POWER"));
        var power = await BillAsync("Power", 140, "2026-12-22");
        await rules.SaveAsync(null, new("Power", "CITY POWER", MoneyType.Expense, RecurringItemId: power));
        var view = await ViewAsync();
        Assert.Equal([LineState.Matched, LineState.NeedsReview], view.Lines.Select(line => line.State));
        Assert.Equal(D("2026-12-22"), view.Lines[0].Transaction!.Scheduled);
    }

    [Fact]
    public async Task Nothing_links_by_itself_when_no_rule_fits()
    {
        await ConnectAsync(Sent("1", "2026-12-22", -140, "CITY POWER"));
        var power = await BillAsync("Power", 140, "2026-12-22");
        await spending.SaveAsync(new(null, null, MoneyType.Expense, D("2026-12-22"), 140, checking, null, "City Power", utilities, ItemId: power, Scheduled: D("2026-12-22")), "Robin");
        var view = await ViewAsync();
        Assert.Equal([LineState.NeedsReview, LineState.Recorded], view.Lines.Select(line => line.State).Order());

        // It's only offered. A person says it's the same one.
        var data = await spending.LoadAsync();
        var offered = data.LooksLike(data.Bank.Single())!;
        var undo = await spending.LinkAsync(data.Bank.Single().Id, offered.Id);
        Assert.Equal(LineState.Matched, (await ViewAsync()).Lines.Single().State);
        await spending.UndoAsync(undo);
        Assert.Equal(2, (await ViewAsync()).Lines.Count);
    }

    [Fact]
    public async Task A_transfer_is_one_transaction_with_a_side_from_each_bank_account()
    {
        bank.Sends("S", 580, Sent("s1", "2026-12-22", 80, "DEPOSIT"));
        await ConnectAsync(Sent("c1", "2026-12-21", -80, "XFER TO SAVINGS"));
        await rules.SaveAsync(null, new("Savings", "XFER TO SAVINGS", MoneyType.Transfer, OtherAccountId: savings));
        var transfer = (await spending.LoadAsync()).Transactions.Single();
        Assert.Equal((checking, savings, 2, (int?)null), (transfer.FromAccountId!.Value, transfer.ToAccountId!.Value, transfer.BankTransactions.Count, transfer.PayeeId));
    }

    [Fact]
    public async Task Saying_one_side_is_a_transfer_matches_the_other_side_too()
    {
        bank.Sends("S", 500, Sent("s1", "2026-12-21", 80, "DEPOSIT FROM CHECKING"));
        await ConnectAsync(Sent("1", "2026-12-20", -80, "XFER TO SAVINGS"));
        var first = (await spending.LoadAsync()).Bank.Single(b => b.ExternalId == "1");
        var undo = await spending.SaveAsync(new(null, first.Id, MoneyType.Transfer, first.Date, null, checking, savings), "Robin");
        Assert.Equal(2, (await spending.LoadAsync()).Transactions.Single().BankTransactions.Count);
        await spending.UndoAsync(undo);
        var after = await spending.LoadAsync();
        Assert.Empty(after.Transactions);
        Assert.All(after.Bank, b => Assert.Null(b.TransactionId));
    }

    [Fact]
    public async Task A_rule_can_count_a_transfer_toward_a_fund()
    {
        await ConnectAsync(Sent("c1", "2026-12-21", -80, "XFER TO SAVINGS"));
        var allowance = await setup.SaveItemAsync(null, new("Allowance", ItemKind.SpendingFund, 100, On(Repeats.EveryBudget, "2026-12-18"), null, null, checking, null, groceries, null));
        await rules.SaveAsync(null, new("Allowance", "XFER TO SAVINGS", MoneyType.Transfer, OtherAccountId: savings, SpendingFundId: allowance));
        var view = await ViewAsync();
        Assert.Equal((80m, 20m), view.Funds.Select(line => (line.Actual!.Value, line.Remaining)).Single());
        // The bank already took the 80, so only the 20 that is left still comes off.
        Assert.Equal(980, view.Budget.ExpectedLeft);
    }

    [Fact]
    public async Task Rules_leave_a_match_alone_once_someone_undid_it()
    {
        await ConnectAsync(Sent("1", "2026-12-20", -20, "CORNER MARKET 1"));
        await rules.SaveAsync(null, Shop());
        await spending.UnlinkAsync((await BankAsync("1")).TransactionId!.Value);
        await sync.CheckNowAsync();
        Assert.Equal(LineState.NeedsReview, (await ViewAsync()).Lines.Single().State);
        Assert.Empty((await spending.LoadAsync()).Transactions);
    }

    [Fact]
    public async Task History_from_before_the_first_budget_is_shown_in_a_preview_but_never_needs_review()
    {
        await ConnectAsync(Sent("old", "2026-11-20", -20, "CORNER MARKET 1"), Sent("1", "2026-12-20", -20, "CORNER MARKET 1"));
        var preview = await rules.PreviewAsync(Shop());
        Assert.Equal((1, 1), (preview.Waiting.Count, preview.Sorted.Count));
        await rules.SaveAsync(null, Shop());
        Assert.Null((await BankAsync("old")).TransactionId);
        var data = await spending.LoadAsync();
        Assert.Equal(0, data.ToReview(data.Accounts.Single(a => a.Id == checking)));
    }

    // Recording and reviewing

    [Fact]
    public async Task Saving_a_review_as_a_rule_sorts_the_others_too_and_can_be_undone()
    {
        await ConnectAsync(Sent("1", "2026-12-20", -20, "CORNER MARKET 1"), Sent("2", "2026-12-21", -30, "CORNER MARKET 2"));
        var undo = await spending.SaveAsync(new(null, (await BankAsync("1")).Id, MoneyType.Expense, D("2026-12-20"), null, checking, null, "Corner Market", groceries, Rule: Shop()), "Robin");
        Assert.All((await ViewAsync()).Lines, line => Assert.Equal((LineState.Matched, "Corner Market"), (line.State, line.Name)));
        Assert.Equal(["Market", "Market"], (await spending.LoadAsync()).Bank.Select(b => b.Rule!.Name));

        await spending.UndoAsync(undo);
        var data = await spending.LoadAsync();
        Assert.Equal((0, 0, 0, 2), (data.Rules.Count, data.Transactions.Count, data.Payees.Count, data.Bank.Count(b => b.TransactionId is null)));
    }

    [Fact]
    public async Task Undo_refuses_when_someone_changed_the_same_thing_since()
    {
        await ConnectAsync();
        TransactionForm form = new(null, null, MoneyType.Expense, D("2026-12-20"), 20, checking, null, "Market", groceries);
        await spending.SaveAsync(form, "Robin");
        var id = (await spending.LoadAsync()).Transactions.Single().Id;
        var undo = await spending.SaveAsync(form with { Id = id, Notes = "One" }, "Robin");
        await spending.SaveAsync(form with { Id = id, Notes = "Two" }, "Alex");
        await Assert.ThrowsAsync<SetupProblem>(() => spending.UndoAsync(undo));
        Assert.Equal("Two", (await spending.LoadAsync()).Transactions.Single().Notes);
    }

    [Fact]
    public async Task Deleting_can_be_undone_with_its_lines_and_its_link()
    {
        await ConnectAsync(Sent("1", "2026-12-20", -20, "CORNER MARKET 1"));
        await rules.SaveAsync(null, Shop());
        var undo = await spending.DeleteAsync((await BankAsync("1")).TransactionId!.Value);
        Assert.Null((await BankAsync("1")).TransactionId);
        await spending.UndoAsync(undo);
        var back = await BankAsync("1");
        Assert.Equal((groceries, "Market"), (back.Transaction!.Lines.Single().CategoryId, back.Rule!.Name));
    }

    [Fact]
    public async Task Something_the_bank_never_sends_needs_review_after_ten_days()
    {
        await ConnectAsync();
        time.Now = new(2026, 12, 18, 18, 0, 0, TimeSpan.Zero);
        await spending.SaveAsync(new(null, null, MoneyType.Expense, D("2026-12-18"), 20, checking, null, "Market", groceries), "Robin");
        await spending.SaveAsync(new(null, null, MoneyType.Expense, D("2026-12-19"), 5, checking, null, "Cafe", groceries), "Robin");
        var view = await ViewAsync();
        Assert.Equal([LineState.NeedsReview, LineState.Recorded], view.Lines.Select(line => line.State));
        Assert.Equal(975, view.Budget.ExpectedLeft);

        // Paid in cash after all, so it never comes out of the account.
        await spending.KeepWithoutBankAsync(view.Lines[0].Transaction!.Id);
        view = await ViewAsync();
        Assert.Equal((LineState.Recorded, 995m), (view.Lines[0].State, view.Budget.ExpectedLeft));
    }

    [Fact]
    public async Task A_split_shares_the_tax_by_price_to_the_exact_cent()
    {
        await ConnectAsync();
        TransactionForm form = new(null, null, MoneyType.Expense, D("2026-12-20"), 31, checking, null, "Market",
            Lines: [new("Milk", 10, true, groceries, null), new("Soap", 10, true, utilities, null), new("Bread", 10, false, groceries, null)], Tax: 1.01m);
        await Assert.ThrowsAsync<SetupProblem>(() => spending.SaveAsync(form, "Robin"));
        await spending.SaveAsync(form with { Amount = 31.01m }, "Robin");
        Assert.Equal([10.51m, 10.50m, 10m], (await spending.LoadAsync()).Transactions.Single().Lines.Select(line => line.Amount));
    }

    [Fact]
    public async Task A_new_price_changes_the_budget_from_that_time_on()
    {
        await ConnectAsync();
        var power = await BillAsync("Power", 140, "2026-11-22");
        // A different price was already planned for later. The newest one replaces it.
        await spending.PlanAsync(power, D("2027-01-22"), 145, D("2027-01-22"), null, fromNowOn: true);
        TransactionForm form = new(null, null, MoneyType.Expense, D("2026-12-22"), 150, checking, null, null, utilities, ItemId: power, Scheduled: D("2026-12-22"));
        await spending.SaveAsync(form, "Robin");
        Assert.Equal((140m, 145m), await Planned());

        await spending.SaveAsync(form with { Id = (await spending.LoadAsync()).Transactions.Single().Id, NewAmount = 150 }, "Robin");
        Assert.Equal((150m, 150m), await Planned());
        Assert.Equal(140, (await spending.LoadAsync()).Items.Single(item => item.Id == power).TermsOn(D("2026-11-22")).Amount);

        async Task<(decimal, decimal)> Planned() => ((await ViewAsync()).Budget.Lines.Single().Planned, (await ViewAsync("2027-01-20")).Budget.Lines.Single().Planned);
    }

    [Fact]
    public async Task A_service_takes_charges_in_order_and_tells_its_extras_by_price()
    {
        time.Now = new(2027, 5, 20, 18, 0, 0, TimeSpan.Zero);
        await ConnectAsync(Sent("1", "2027-02-20", -60, "FAIRWAY LAWNS"), Sent("2", "2027-04-02", -62, "FAIRWAY LAWNS"),
            Sent("3", "2027-05-13", -60, "FAIRWAY LAWNS"), Sent("4", "2027-05-13", -118, "FAIRWAY LAWNS"), Sent("5", "2027-05-18", -118, "FAIRWAY LAWNS"));
        Schedule plan = new() { Repeats = Repeats.Service, First = D("2027-01-01"), Visits = 8, FromMonth = 2, ToMonth = 11 };
        var lawn = await setup.SaveItemAsync(null, new("Lawn", ItemKind.Bill, 60, plan, null, null, checking, null, utilities, null,
            Extras: [new(null, "Grub control", 5, 118), new(null, "Aeration", 8, 118), new(null, "Potash", 10, 57)]));
        await rules.SaveAsync(null, new("Lawn", "fairway lawns", MoneyType.Expense, CategoryId: utilities, RecurringItemId: lawn));

        var data = await spending.LoadAsync();
        var item = data.Items.Single();
        string VisitOf(string id) => Occurrences.At(item, null, data.Bank.Single(b => b.ExternalId == id).Transaction!.Scheduled!.Value)!.Visit!;
        Assert.Equal(["Visit 1 of 8", "Visit 2 of 8", "Visit 3 of 8", "Grub control", "Aeration"], new[] { "1", "2", "3", "4", "5" }.Select(VisitOf));
        // The plan is in the budget each one was paid in.
        var view = AccountView.On(data, data.Accounts.Single(a => a.Id == checking), D("2027-05-13"), D("2027-05-20"))!;
        Assert.Equal((296m, 296m), (view.PlannedSpending, view.Spent));
        var next = data.NextDue(item, D("2027-05-20"))!.Value;
        Assert.InRange(next, D("2027-06-10"), D("2027-07-01"));

        // Skipping one leaves the estimates to move, and a new price for an extra is only its own.
        var visit = Occurrences.Of(item, null, next, next).Single();
        await spending.PlanAsync(lawn, visit.Scheduled, 0, item.DaySet(visit.Scheduled), null);
        var potash = Occurrences.Of(item, null, D("2027-10-01"), D("2027-10-31")).Single(one => one.Visit == "Potash");
        await spending.PlanAsync(lawn, potash.Scheduled, 65, item.DaySet(potash.Scheduled), null, fromNowOn: true);
        item = (await spending.LoadAsync()).Items.Single();
        Assert.Equal((0m, null), item.Changes.Select(change => (change.Amount, change.Date)).Single());
        Assert.Equal((60m, 65m), (item.LatestTerms.Amount, item.Extras.Single(extra => extra.Name == "Potash").Amount));

        // Extras can be changed and removed later.
        await setup.SaveItemAsync(lawn, new("Lawn", ItemKind.Bill, 60, plan, item.LatestTerms.From, null, checking, null, utilities, null,
            Extras: [new(item.Extras.Single(extra => extra.Name == "Potash").Id, "Potash", 9, 70)]));
        Assert.Equal([("Potash", 9, 70m)], (await spending.LoadAsync()).Items.Single().Extras.Select(extra => (extra.Name, extra.Month, extra.Amount)));
        await Assert.ThrowsAsync<SetupProblem>(() => setup.SaveItemAsync(lawn, new("Lawn", ItemKind.Bill, 60, plan with { Visits = 0 }, null, null, checking, null, utilities, null)));
        await Assert.ThrowsAsync<SetupProblem>(() => setup.SaveItemAsync(lawn, new("Lawn", ItemKind.Bill, 60, plan, null, null, checking, null, utilities, null, Extras: [new(null, "Snow", 12, 50)])));

        var other = await setup.SaveItemAsync(null, new("Pool", ItemKind.Bill, 60, plan, null, null, checking, null, utilities, null, Extras: [new(null, "Opening", 4, 200)]));
        await setup.DeleteItemAsync(other);
        Assert.Equal(["Lawn"], (await spending.LoadAsync()).Items.Select(one => one.Name));
    }

    /// <summary>A paycheck due on January 1, the first day of the next budget, with a rule that finds it.</summary>
    private async Task<int> PaycheckAsync(bool? countsWhenDue = null)
    {
        var paycheck = await setup.SaveItemAsync(null, new("Paycheck", ItemKind.Income, 2000, On(Repeats.EveryTwoWeeks, "2027-01-01"), null, null, null, checking, pay, null, CountsWhenDue: countsWhenDue));
        await rules.SaveAsync(null, new("Paycheck", "acme payroll", MoneyType.Income, CategoryId: pay, RecurringItemId: paycheck));
        return paycheck;
    }

    [Fact]
    public async Task A_paycheck_that_comes_early_can_count_in_the_budget_it_was_due_in()
    {
        await ConnectAsync(Sent("1", "2026-12-28", 2000, "ACME PAYROLL"));
        await PaycheckAsync();
        var (now, next) = (await ViewAsync(), await ViewAsync("2027-01-05"));
        Assert.Equal((2000m, 0m, 1, 1), (now.Income, next.Income, now.Early.Count, next.Early.Count));
        var (income, _, dueIn) = now.Early.Single();

        var undo = await spending.CountInAsync(income.Id, dueIn.Start, always: true);
        (now, next) = (await ViewAsync(), await ViewAsync("2027-01-05"));
        Assert.Equal((0m, 2000m, 0, 0), (now.Income, next.Income, now.Early.Count, next.Early.Count));
        // The bank still has it, so the balance doesn't move.
        Assert.Equal((1000m, -1000m, 1000m), (now.BalanceNow, now.Budget.ExpectedLeft, next.Budget.ExpectedLeft));
        Assert.Equal((D("2026-12-28"), D("2027-01-01")), (now.CountedElsewhere.Single().Line.Date, next.Lines.Single(line => line.Effect is not null).Date));
        Assert.True((await spending.LoadAsync()).Items.Single().CountsWhenDue);

        await spending.UndoAsync(undo);
        now = await ViewAsync();
        Assert.Equal((2000m, 1), (now.Income, now.Early.Count));
        await spending.CountInAsync(income.Id, income.Date);
        now = await ViewAsync();
        Assert.Equal((2000m, 0, 0), (now.Income, now.Early.Count, now.CountedElsewhere.Count));
    }

    [Fact]
    public async Task Income_can_always_count_when_it_was_due_unless_someone_says_otherwise()
    {
        await ConnectAsync(Sent("1", "2026-12-28", 2000, "ACME PAYROLL"));
        var paycheck = await PaycheckAsync(countsWhenDue: true);
        var (now, next) = (await ViewAsync(), await ViewAsync("2027-01-05"));
        Assert.Equal((0m, 2000m, 0), (now.Income, next.Income, now.Early.Count));

        var one = next.Lines.Single(line => line.Effect is not null).Transaction!;
        TransactionForm form = new(one.Id, null, MoneyType.Income, one.Date, null, null, checking, CategoryId: pay, ItemId: paycheck, Scheduled: one.Scheduled);
        await spending.SaveAsync(form, "sam");
        Assert.Equal(0, (await ViewAsync()).Income);
        await spending.SaveAsync(form with { CountsOn = one.Date }, "sam");
        Assert.Equal(2000, (await ViewAsync()).Income);
    }

    [Fact]
    public async Task Something_can_count_in_the_budget_before_the_one_it_was_paid_in()
    {
        await ConnectAsync();
        await spending.SaveAsync(new(null, null, MoneyType.Expense, D("2027-01-02"), 40, checking, null, "Market", groceries, CountsOn: D("2026-12-31")), "sam");
        var (now, next) = (await ViewAsync(), await ViewAsync("2027-01-05"));
        Assert.Equal((40m, 0m, D("2026-12-31")), (now.Expenses, next.Expenses, now.Lines.Single().Date));
        Assert.Equal((960m, 960m), (now.Budget.ExpectedLeft, next.Budget.StartingBalance));
    }

    [Fact]
    public async Task One_time_a_bill_is_due_can_be_changed_or_skipped()
    {
        await ConnectAsync();
        var power = await BillAsync("Power", 140, "2026-12-30");
        await spending.PlanAsync(power, D("2026-12-30"), 99, D("2026-12-31"), "They owe us a credit");
        var line = (await ViewAsync()).Lines.Single();
        Assert.Equal((99m, D("2026-12-31"), "They owe us a credit"), (line.Line!.Planned, line.Date, line.Note));
        Assert.Equal(140, (await ViewAsync("2027-01-30")).Budget.Lines.Single().Planned);

        await spending.PlanAsync(power, D("2026-12-30"), 0, D("2026-12-30"), null);
        Assert.Equal((0, 1000m), ((await ViewAsync()).Lines.Count, (await ViewAsync()).Budget.ExpectedLeft));
    }

    [Fact]
    public async Task A_fund_can_change_for_one_budget_or_from_now_on()
    {
        await ConnectAsync();
        var food = await setup.SaveItemAsync(null, new("Food", ItemKind.SpendingFund, 100, On(Repeats.Weekly, "2026-12-18"), null, null, checking, null, groceries, null));
        var period = (await ViewAsync()).Period;
        await spending.SetFundAsync(food, period, 250.01m, fromNowOn: false);
        Assert.Equal([250.01m, 200m], [(await ViewAsync()).Funds.Single().Planned, (await ViewAsync("2027-01-05")).Funds.Single().Planned]);
        await spending.SetFundAsync(food, period, 300, fromNowOn: true);
        Assert.Equal([300m, 300m], [(await ViewAsync()).Funds.Single().Planned, (await ViewAsync("2027-01-05")).Funds.Single().Planned]);
    }

    [Fact]
    public async Task A_fund_added_partway_through_a_budget_can_change_from_now_on()
    {
        await ConnectAsync();
        var food = await setup.SaveItemAsync(null, new("Food", ItemKind.SpendingFund, 100, On(Repeats.EveryBudget, "2026-12-28"), null, null, checking, null, groceries, null));
        await spending.SetFundAsync(food, (await ViewAsync()).Period, 300, fromNowOn: true);
        Assert.Equal([300m, 300m], [(await ViewAsync()).Funds.Single().Planned, (await ViewAsync("2027-01-05")).Funds.Single().Planned]);
    }

    [Fact]
    public async Task The_last_day_always_ends_with_what_should_be_left()
    {
        await ConnectAsync(Sent("1", "2026-12-20", -20, "SHOP"), Sent("2", "2026-12-18", 500, "PAYROLL"));
        await BillAsync("Power", 140, "2026-12-20");
        await BillAsync("Water", 60, "2026-12-30");
        var view = await ViewAsync();
        Assert.Equal(520, view.Budget.StartingBalance);
        Assert.Equal([1020m, 1000m, 1000m, 860m, 800m], new[] { "2026-12-18", "2026-12-20", "2026-12-28", "2026-12-29", "2026-12-31" }.Select(day => view.BalanceAfter(D(day))));
        Assert.Equal(800, view.Budget.ExpectedLeft);
    }

    [Fact]
    public async Task A_bill_left_over_from_the_last_budget_is_still_expected()
    {
        await ConnectAsync();
        await BillAsync("Power", 140, "2026-12-30");
        time.Now = new(2027, 1, 2, 18, 0, 0, TimeSpan.Zero);
        bank.Accounts.Clear();
        bank.Accounts.Add(new("C", "Bank C", 1000, []));
        await sync.CheckNowAsync();
        var data = await spending.LoadAsync();
        var view = AccountView.On(data, data.Accounts.Single(a => a.Id == checking), D("2027-01-02"), D("2027-01-02"))!;
        Assert.Equal((1000m, 860m, "Power"), (view.Budget.StartingBalance, view.Budget.ExpectedLeft, view.Budget.Late.Single().Item.Name));
        Assert.Equal((LineState.ToRecord, D("2027-01-02")), view.Lines.Select(line => (line.State, line.Date)).Single());

        var last = AccountView.On(data, view.Account, D("2026-12-28"), D("2027-01-02"))!;
        Assert.Equal((true, 1000m), (last.Budget.IsOver, last.Budget.ExpectedLeft));
    }

    [Fact]
    public async Task Money_that_comes_in_can_be_set_aside_for_an_expense_category()
    {
        await ConnectAsync(Sent("1", "2026-12-20", 300, "TRANSFER FROM COUSIN"), Sent("2", "2026-12-21", 80, "TRANSFER FROM COUSIN"));
        var family = await setup.SaveCategoryAsync(null, "Family", isIncome: true);
        var first = await BankAsync("1");
        TransactionForm Form(MoneyType type, int? category, int? toward, RuleForm? rule = null) => new(null, first.Id, type, first.Date, null,
            null, checking, "Cousin", category, TowardId: toward, Rule: rule);

        // Each kind of money keeps to its own categories, and a refund isn't income to set aside.
        await Assert.ThrowsAsync<SetupProblem>(() => spending.SaveAsync(Form(MoneyType.Income, family, family), "Robin"));
        await Assert.ThrowsAsync<SetupProblem>(() => spending.SaveAsync(Form(MoneyType.Income, groceries, utilities), "Robin"));
        await Assert.ThrowsAsync<SetupProblem>(() => spending.SaveAsync(Form(MoneyType.Income, null, utilities), "Robin"));
        await Assert.ThrowsAsync<SetupProblem>(() => spending.SaveAsync(new(null, null, MoneyType.Expense, D("2026-12-20"), 5, checking, null, "Shop", family), "Robin"));
        await Assert.ThrowsAsync<SetupProblem>(() => setup.SaveItemAsync(null, new("Fund", ItemKind.SpendingFund, 5, On(Repeats.EveryBudget, "2026-12-18"), null, null, checking, null, family, null)));

        // A rule sets the next one aside too.
        await spending.SaveAsync(Form(MoneyType.Income, family, utilities, new(null, "FROM COUSIN", MoneyType.Income, Payee: "Cousin", CategoryId: family, TowardCategoryId: utilities)), "Robin");
        var view = await ViewAsync();
        Assert.Equal((380m, 380m), (view.SetAside, view.Budget.SetAside.Single().Remaining));

        // The category can be merged, and not deleted while it's used for this.
        await Assert.ThrowsAsync<SetupProblem>(() => setup.DeleteCategoryAsync(utilities));
        var power = await setup.SaveCategoryAsync(null, "Power", isIncome: false);
        await setup.MergeCategoryAsync(utilities, power);
        Assert.Equal("Power", (await ViewAsync()).Budget.SetAside.Single().Category.Name);
    }

    [Fact]
    public async Task A_transfer_can_be_set_aside_for_an_expense_category()
    {
        await ConnectAsync();
        var undo = await spending.SaveAsync(new(null, null, MoneyType.Transfer, D("2026-12-20"), 140, savings, checking, TowardId: utilities), "Robin");
        Assert.Equal(140, (await ViewAsync()).Budget.SetAside.Single().Added);
        await spending.UndoAsync(undo);
        Assert.Empty((await ViewAsync()).Budget.SetAside);
    }

    private async Task<int> YearlyAsync(string name, decimal amount, string due) => await setup.SaveItemAsync(null,
        new(name, ItemKind.Bill, amount, On(Repeats.Yearly, due), null, null, checking, null, utilities, null));

    [Fact]
    public async Task A_rule_for_a_recurring_item_gets_amounts_when_the_bank_writes_the_same_for_other_payments()
    {
        await ConnectAsync(Sent("yearly", "2026-12-22", -40, "ELECTRONIC WITHDRAWAL PAYSERVICE / 261221ABCD1N - PURCHASE", "PayService"), Sent("other", "2026-12-26", -10, "ELECTRONIC WITHDRAWAL PAYSERVICE / INSTANT TRANSFER - PURCHASE", "PayService Instant Transfer"),
            Sent("power", "2026-12-21", -90, "CITY POWER"));
        var games = await YearlyAsync("Games", 40, "2026-12-20");
        await BillAsync("Power", 90, "2026-12-21");

        var suggestion = await SuggestedAsync("yearly");
        Assert.Equal((games, "PAYSERVICE", 30m, 50m, 5), (suggestion.Due!.Item.Id, suggestion.Rule.Contains, suggestion.Rule.SmallestAmount!.Value, suggestion.Rule.LargestAmount!.Value, suggestion.Rule.DaysFromDue!.Value));
        Assert.Equal("Same amount, and 2 days after it was due on Dec 20.", suggestion.WhyDue);
        // Nothing else has this text, so it can cost anything.
        Assert.Equal((null, null), ((await SuggestedAsync("power")).Rule.SmallestAmount, (await SuggestedAsync("power")).Rule.LargestAmount));

        await spending.SaveAsync(suggestion.For(await BankAsync("yearly"), asRule: true), "Robin");
        Assert.Equal(games, (await BankAsync("yearly")).Transaction?.RecurringItemId ?? (await spending.LoadAsync()).Transactions.Single().RecurringItemId);
        Assert.Null((await BankAsync("other")).TransactionId);
        var data = await spending.LoadAsync();
        Assert.DoesNotContain(data.Rules, rule => Matcher.Fits(rule, data.Bank.Single(b => b.ExternalId == "other")));
    }

    [Fact]
    public async Task A_recurring_item_is_still_suggested_when_its_price_is_more_than_its_rule_allows()
    {
        await ConnectAsync(Sent("new", "2026-12-22", -50, "ELECTRONIC WITHDRAWAL PAYSERVICE / 261221ABCD1N - PURCHASE", "PayService"), Sent("late", "2026-12-28", -48, "ELECTRONIC WITHDRAWAL PAYSERVICE / INSTANT TRANSFER - PURCHASE", "PayService Instant Transfer"));
        var games = await YearlyAsync("Games", 40, "2026-12-20");
        Assert.Null((await SuggestedAsync("new")).Due);

        await rules.SaveAsync(null, new("Games", "payservice", MoneyType.Expense, 36, 44, RecurringItemId: games));
        Assert.Null((await BankAsync("new")).TransactionId);
        var suggestion = await SuggestedAsync("new");
        Assert.Equal(games, suggestion.Due?.Item.Id);
        Assert.StartsWith("It's $50.00, and you budgeted $40.00.", suggestion.WhyDue);
        // More than a week from the day it's due, the text alone says too little.
        Assert.Null((await SuggestedAsync("late")).Due);
        // Another one is close in price, and the date tells them apart.
        Assert.Equal((37m, 63m, 5), (suggestion.Rule.SmallestAmount!.Value, suggestion.Rule.LargestAmount!.Value, suggestion.Rule.DaysFromDue!.Value));
    }

    [Fact]
    public async Task A_rule_can_look_for_the_date_something_is_due()
    {
        const string text = "ELECTRONIC WITHDRAWAL PAYSERVICE / INSTANT TRANSFER - PURCHASE";
        await ConnectAsync(Sent("before", "2026-11-20", -40, text), Sent("near", "2026-12-24", -40, text), Sent("far", "2026-12-27", -40, text));
        var games = await YearlyAsync("Games", 40, "2026-12-20");
        RuleForm form = new("Games", "payservice", MoneyType.Expense, 30, 50, RecurringItemId: games, DaysFromDue: 5);

        var preview = await rules.PreviewAsync(form);
        Assert.Equal(("near", "", "far, before"), (Ids(preview.Waiting), Ids(preview.Sorted), Ids(preview.Left)));
        await Assert.ThrowsAsync<SetupProblem>(() => rules.SaveAsync(null, form with { DaysFromDue = 40 }));
        await rules.SaveAsync(null, form);
        Assert.Equal(games, (await spending.LoadAsync()).Bank.Single(b => b.ExternalId == "near").Transaction?.RecurringItemId);
        Assert.Null((await BankAsync("far")).TransactionId);

        // One moved to another day is looked for there too, and without anything recurring there is no due date.
        var item = (await spending.LoadAsync()).Items.Single(i => i.Id == games);
        Assert.False(Matcher.IsInTime(item, 5, D("2027-01-02")));
        item.ChangeFor(D("2026-12-20")).Date = D("2027-01-01");
        Assert.True(Matcher.IsInTime(item, 5, D("2027-01-02")));
        await rules.SaveAsync(null, new("Other", "elsewhere", MoneyType.Expense, CategoryId: utilities, DaysFromDue: 5));
        Assert.Null((await spending.LoadAsync()).Rules.Single(rule => rule.Name == "Other").DaysFromDue);

        static string Ids(IEnumerable<BankTransaction> bank) => string.Join(", ", bank.Select(b => b.ExternalId));
    }

    [Fact]
    public async Task A_rule_can_look_for_a_day_of_the_year_without_anything_recurring()
    {
        const string text = "ELECTRONIC WITHDRAWAL PAYSERVICE / INSTANT TRANSFER - PURCHASE";
        await ConnectAsync(Sent("before", "2026-11-20", -40, text), Sent("near", "2026-12-24", -40, text), Sent("far", "2026-12-28", -40, text));
        RuleForm form = new("Games", "payservice", MoneyType.Expense, Payee: "Games", CategoryId: utilities, DaysFromDue: 5, Around: D("2000-12-22"));

        var preview = await rules.PreviewAsync(form);
        Assert.Equal(("near", 2), (preview.Waiting.Single().ExternalId, preview.Left.Count));
        var id = await rules.SaveAsync(null, form);
        Assert.NotNull((await BankAsync("near")).TransactionId);
        Assert.Null((await BankAsync("far")).TransactionId);
        Assert.Null((await BankAsync("before")).TransactionId);

        // More than two weeks either way is more than the form offers.
        await Assert.ThrowsAsync<SetupProblem>(() => rules.SaveAsync(id, form with { DaysFromDue = 15 }));

        // Once it's a bill, the bill has the date.
        await rules.SaveAsync(id, form with { RecurringItemId = await YearlyAsync("Games", 40, "2026-12-22") });
        Assert.Null((await spending.LoadAsync()).Rules.Single().Around);
    }

    [Theory]
    [InlineData("2000-12-22", "2027-12-20", 2)]
    [InlineData("2000-12-30", "2027-01-02", 3)]
    [InlineData("2000-01-02", "2026-12-30", 3)]
    [InlineData("2000-02-29", "2027-02-28", 0)]
    [InlineData("2000-02-29", "2028-02-29", 0)]
    public void A_day_of_the_year_comes_around_every_year(string around, string day, int expected) => Assert.Equal(expected, Matcher.DaysFromYearly(D(around), D(day)));

    [Fact]
    public async Task The_ai_picks_a_bill_and_words_and_nothing_it_makes_up_is_used()
    {
        await ConnectAsync(Sent("yearly", "2026-12-22", -40, "ELECTRONIC WITHDRAWAL PAYSERVICE / 261221ABCD1N - PURCHASE"));
        await YearlyAsync("Games", 40, "2026-12-20");
        await BillAsync("Rent", 900, "2026-12-21");
        var data = await spending.LoadAsync();
        var bank = data.Bank.Single();
        List<Occurrence> due = [.. data.Items.SelectMany(item => data.Open(item, bank.Date, 35)).OrderBy(one => one.Item.Name)];

        async Task<(string?, string)> Ask(int? bill, string words)
        {
            ai.Rule = new(bill, words);
            var (found, text) = await Labeling().SuggestRuleAsync(bank, due, default);
            return (found?.Item.Name, text);
        }
        Assert.Equal(("Games", "PAYSERVICE"), await Ask(0, "PayService"));
        Assert.Equal("Games, $40.00, due Dec 20", ai.AskedForRule!.Bills[0]);
        // A bill for far more, words the bank didn't write, and an order number that is different every time.
        Assert.Equal((null, "PAYSERVICE"), await Ask(1, "Game Company"));
        Assert.Equal((null, "PAYSERVICE"), await Ask(null, "PAYSERVICE / 261221ABCD1N"));
        ai.Rule = null;
        Assert.Equal((null, "PAYSERVICE"), await Labeling().SuggestRuleAsync(bank, due, default));
    }
}
