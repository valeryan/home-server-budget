using System.Net;
using System.Text.Json.Nodes;
using HomeBudget.Bank;
using HomeBudget.Budgeting;
using HomeBudget.Backups;
using HomeBudget.Cli;
using HomeBudget.Connections;
using HomeBudget.Data;
using HomeBudget.Spending;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using HomeBudget.Setup;
using static HomeBudget.Tests.Make;

namespace HomeBudget.Tests;

public sealed class PlaidTests : IDisposable, IDbContextFactory<BudgetDb>
{
    private static readonly PlaidKeys Keys = new("the client", "the secret");

    /// <summary>Plaid, answering each address with what the test lined up. The last answer stays.</summary>
    private sealed class FakePlaid : HttpMessageHandler
    {
        private readonly Dictionary<string, Queue<(HttpStatusCode, string)>> answers = [];
        public HashSet<string> Hosts { get; } = [];
        public List<(string Path, JsonNode Body, string? Client, string? Secret)> Asked { get; } = [];

        public FakePlaid Says(string path, string body, HttpStatusCode status = HttpStatusCode.OK)
        {
            if (!answers.TryGetValue(path, out var line)) answers[path] = line = new();
            line.Enqueue((status, body));
            return this;
        }

        public FakePlaid Forgets(params string[] paths)
        {
            foreach (var path in paths) answers.Remove(path);
            return this;
        }

        /// <summary>Stops the app at a bad moment.</summary>
        public Action<string>? Before { get; set; }

        public FakePlaid Refuses(string path, string code, string type = "INVALID_REQUEST") =>
            Says(path, $$"""{"error_type":"{{type}}","error_code":"{{code}}","error_message":"no good","display_message":null}""", HttpStatusCode.BadRequest);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            var path = request.RequestUri!.AbsolutePath;
            Before?.Invoke(path);
            Hosts.Add(request.RequestUri.Host);
            Asked.Add((path, JsonNode.Parse(await request.Content!.ReadAsStringAsync(stop))!,
                request.Headers.GetValues("PLAID-CLIENT-ID").Single(), request.Headers.GetValues("PLAID-SECRET").Single()));
            var (status, body) = answers[path].Count > 1 ? answers[path].Dequeue() : answers[path].Peek();
            // Plaid has done it by now, whether or not anyone still waits for the answer.
            stop.ThrowIfCancellationRequested();
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 28, 18, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly string folder = Directory.CreateTempSubdirectory("home-budget-").FullName;
    private readonly FakePlaid fake = new();
    private readonly Clock time = new();
    private readonly IConfiguration config;
    private IDataProtectionProvider protection = new EphemeralDataProtectionProvider();
    private ServiceProvider services = null!;
    private string file = "budget.db";

    public PlaidTests()
    {
        config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TimeZone"] = "America/Chicago", ["ConnectionStrings:Budget"] = $"Data Source={Path.Combine(folder, "budget.db")};Pooling=False", ["Backup:Folder"] = Path.Combine(folder, "backups"),
        }).Build();
        Restart();
    }

    /// <summary>Everything the app only had in memory is gone.</summary>
    private void Restart()
    {
        services?.Dispose();
        services = new ServiceCollection().AddLogging().AddSingleton(config).AddSingleton(protection)
            .AddSingleton<TimeProvider>(time).AddSingleton<HomeClock>().AddSingleton<BudgetChanges>().AddSingleton<IDbContextFactory<BudgetDb>>(new Databases(this))
            .AddSingleton(new Plaid(fake)).AddSingleton<PlaidVault>().AddSingleton<Secrets>().AddSingleton<BackupStore>()
            .AddSingleton<BankSync>().AddSingleton<StartOver>().AddSingleton<PlaidBanks>().AddSingleton<SetupStore>().AddSingleton<SpendingStore>().BuildServiceProvider();
        using var db = CreateDbContext();
        db.Database.Migrate();
    }

    /// <summary>So the services don't dispose the test.</summary>
    private sealed class Databases(PlaidTests test) : IDbContextFactory<BudgetDb>
    {
        public BudgetDb CreateDbContext() => test.CreateDbContext();
    }

    public BudgetDb CreateDbContext() => new(new DbContextOptionsBuilder<BudgetDb>().UseSqlite($"Data Source={Path.Combine(folder, file)};Pooling=False").Options);

    public void Dispose()
    {
        services.Dispose();
        Directory.Delete(folder, recursive: true);
    }

    private T Get<T>() where T : notnull => services.GetRequiredService<T>();
    private Plaid Plaid => Get<Plaid>();
    private PlaidBanks Banks => Get<PlaidBanks>();
    private BankSync Sync => Get<BankSync>();

    private static string Sent(string id, string date, string amount, string wording, bool pending = false, string account = "A") =>
        $$"""{"transaction_id":"{{id}}","account_id":"{{account}}","date":"{{date}}","amount":{{amount}},"name":"Tidy","original_description":"{{wording}}","merchant_name":"Shop","pending":{{(pending ? "true" : "false")}}}""";

    private static string Page(string added, string cursor, bool more = false, string modified = "", string removed = "", string status = "HISTORICAL_UPDATE_COMPLETE") =>
        $$"""{"added":[{{added}}],"modified":[{{modified}}],"removed":[{{removed}}],"next_cursor":"{{cursor}}","has_more":{{(more ? "true" : "false")}},"transactions_update_status":"{{status}}"}""";

    private const string Started = """{"link_token":"link-1","hosted_link_url":"https://secure.plaid.com/hl/1"}""";
    private const string NotDone = """{"link_token":"link-1","link_sessions":[{"link_session_id":"s","finished_at":null}]}""";
    private const string Left = """{"link_sessions":[{"finished_at":"2026-12-28T10:00:00Z","exit":{"error":null}}]}""";
    private const string Finished = """{"link_sessions":[{"finished_at":"2026-12-28T10:00:00Z"}]}""";
    private const string Accounts = """{"accounts":[{"account_id":"A","name":"Everyday","mask":"1234","type":"depository","subtype":"checking","balances":{"current":100.5}}]}""";
    private const string Fine = """{"item":{"item_id":"item-1","error":null,"consent_expiration_time":null},"status":{"transactions":{"last_successful_update":"2026-12-28T12:00:00Z"}}}""";

    private static string Done(string number = "1") =>
        """{"link_sessions":[{"finished_at":"2026-12-28T10:00:00Z","results":{"item_add_results":[{"public_token":"public-1","institution":{"name":"Test Credit Union"}}]}}]}""".Replace("public-1", $"public-{number}");
    private static string Access(string number = "1") => $$"""{"access_token":"access-{{number}}","item_id":"item-{{number}}"}""";

    private async Task KeysAsync(bool practice = false)
    {
        fake.Says("/institutions/search", """{"institutions":[]}""");
        await Banks.SaveKeysAsync($" {Keys.ClientId}\n", Keys.Secret, practice);
    }

    /// <summary>A bank with one account, which is used for checking, and its first history.</summary>
    private async Task AddAsync(string accounts = Accounts, string history = "", string status = "HISTORICAL_UPDATE_COMPLETE", bool practice = false)
    {
        await KeysAsync(practice);
        fake.Says("/link/token/create", Started).Says("/link/token/get", Done()).Says("/item/public_token/exchange", Access()).Says("/item/get", Fine).Says("/accounts/get", accounts);
        Assert.Equal("https://secure.plaid.com/hl/1", await Banks.StartAsync(false, null));
        await Banks.PickUpAsync();
        fake.Says("/transactions/sync", Page(history, "c1", status: status));
        await using var db = CreateDbContext();
        await Sync.ChooseAsync((await db.BankAccounts.FirstAsync(a => a.ExternalId == "A")).Id, AccountUse.Budgeted);
        await Sync.CheckNowAsync();
    }

    private Task<SpendingData> LoadAsync() => Get<SpendingStore>().LoadAsync();

    // The service

    [Fact]
    public async Task Money_out_and_money_owed_are_negative_and_the_banks_own_wording_is_kept()
    {
        fake.Says("/transactions/sync", Page(Sent("T1", "2026-12-20", "12.34", "POS  SHOP 12") + "," + Sent("T2", "2026-12-21", "-50", "PAY", pending: true), "c1"))
            .Says("/accounts/get", """
                {"accounts":[{"account_id":"A","name":"Checking","mask":"1234","type":"depository","subtype":"checking","balances":{"current":100.5}},
                 {"account_id":"B","name":"HELOC","mask":null,"type":"loan","subtype":"home equity","balances":{"current":900}},
                 {"account_id":"C","name":"Car","type":"loan","subtype":"auto","balances":{"current":null,"available":5}},
                 {"account_id":"D","name":"Plan","type":"investment","subtype":"401k","balances":{"current":null,"available":70}}]}
                """);
        var update = await Plaid.ReadAsync(Keys, "access-1", null);
        Assert.Equal([new("T1", D("2026-12-20"), -12.34m, "POS  SHOP 12", "Shop", false), new("T2", D("2026-12-21"), 50, "PAY", "Shop", true)], update.Sent.Select(one => one.Transaction));
        var accounts = await Plaid.AccountsAsync(Keys, "access-1");
        Assert.Equal([100.5m, -900, null, 70], accounts.Select(account => account.Balance));
        Assert.Equal([AccountType.Checking, AccountType.LineOfCredit, AccountType.Loan, AccountType.Retirement], accounts.Select(account => account.Kind));

        var (_, body, client, secret) = fake.Asked[0];
        Assert.True((bool)body["options"]!["include_original_description"]!);
        Assert.Null(body["cursor"]);
        Assert.Equal(("the client", "the secret"), (client, secret));
    }

    [Fact]
    public async Task Every_page_is_read_and_a_change_in_between_starts_over_from_the_first()
    {
        fake.Says("/transactions/sync", Page(Sent("T1", "2026-12-20", "1", "ONE") + "," + Sent("gone", "2026-12-20", "9", "HOLD"), "c2", more: true))
            .Refuses("/transactions/sync", "TRANSACTIONS_SYNC_MUTATION_DURING_PAGINATION")
            .Says("/transactions/sync", Page(Sent("T1", "2026-12-20", "1", "ONE") + "," + Sent("gone", "2026-12-20", "9", "HOLD"), "c2", more: true))
            .Says("/transactions/sync", Page("", "c3", modified: Sent("T1", "2026-12-20", "2", "ONE"), removed: """{"transaction_id":"gone"}"""));
        var update = await Plaid.ReadAsync(Keys, "access-1", "c1");
        Assert.Equal(-2, Assert.Single(update.Sent).Transaction.Amount);
        Assert.Equal(["gone"], update.Removed);
        Assert.Equal("c3", update.Cursor);
        Assert.Equal(["c1", "c2", "c1", "c2"], fake.Asked.Select(one => (string?)one.Body["cursor"]));
    }

    [Fact]
    public async Task Investments_are_read_to_the_last_one_and_one_without_an_amount_is_left_for_later()
    {
        static string One(string id, string kind, string amount) => $$"""{"investment_transaction_id":"{{id}}","account_id":"A","date":"2026-12-18","amount":{{amount}},"name":null,"type":"cash","subtype":{{kind}}}""";
        fake.Says("/investments/transactions/get", $$"""{"investment_transactions":[{{One("1", "\"contribution\"", "-100")}},{{One("2", "\"contribution\"", "null")}}],"total_investment_transactions":3}""")
            .Says("/investments/transactions/get", $$"""{"investment_transactions":[{{One("3", "\"buy\"", "100")}}],"total_investment_transactions":3}""");
        var sent = await Plaid.ReadInvestmentsAsync(Keys, "access-1", D("2025-01-01"), D("2026-12-28"));
        Assert.Equal([("1", 100m, "contribution"), ("3", -100m, "bought")], sent.Select(one => (one.Transaction.Id, one.Transaction.Amount, one.Transaction.Payee!)));
        Assert.Equal([0, 2], fake.Asked.Select(one => (int)one.Body["options"]!["offset"]!));
    }

    [Fact]
    public async Task A_page_to_sign_in_on_that_is_not_plaids_is_refused()
    {
        fake.Says("/link/token/create", """{"link_token":"link-1","hosted_link_url":"https://example.com/hl/1"}""");
        await Assert.ThrowsAsync<BankProblem>(() => Plaid.StartAsync(Keys, false));
    }

    [Fact]
    public async Task Plaids_own_words_are_never_shown()
    {
        fake.Refuses("/item/get", "SOMETHING_NEW");
        Assert.Equal("Plaid refused that. (SOMETHING_NEW)", (await Assert.ThrowsAsync<PlaidRefusal>(() => Plaid.ItemAsync(Keys, "access-1"))).Message);
    }

    // The keys

    [Fact]
    public async Task Keys_are_only_kept_when_plaid_accepts_them_and_never_in_plain_sight()
    {
        fake.Refuses("/institutions/search", "INVALID_API_KEYS", "INVALID_INPUT");
        Assert.Contains("doesn't accept", (await Assert.ThrowsAsync<SetupProblem>(() => Banks.SaveKeysAsync("the client", "wrong", false))).Message);
        Assert.Null((await Banks.FindAsync()).Client);
        await Assert.ThrowsAsync<SetupProblem>(() => Banks.SaveKeysAsync("the client", " ", false));

        fake.Forgets("/institutions/search");
        await KeysAsync();
        Assert.Equal("the client", (await Banks.FindAsync()).Client!.ClientId);
        Assert.DoesNotContain("the secret", (await Banks.FindAsync()).Client!.ProtectedSecret);
        Assert.Equal(["production.plaid.com"], fake.Hosts);
    }

    [Fact]
    public async Task Keys_of_another_plaid_account_do_not_replace_the_ones_that_open_the_banks()
    {
        await AddAsync();
        fake.Refuses("/item/get", "INVALID_ACCESS_TOKEN", "INVALID_INPUT");
        fake.Forgets("/item/get").Refuses("/item/get", "INVALID_ACCESS_TOKEN", "INVALID_INPUT");
        await Assert.ThrowsAsync<SetupProblem>(() => Banks.SaveKeysAsync("another", "another", false));
        Assert.Equal("the client", (await Banks.FindAsync()).Client!.ClientId);
    }

    // Adding a bank

    [Fact]
    public async Task A_finished_sign_in_adds_the_bank_and_brings_in_its_accounts()
    {
        await KeysAsync();
        fake.Says("/link/token/create", Started).Says("/link/token/get", NotDone).Says("/link/token/get", Done()).Says("/item/public_token/exchange", Access())
            .Says("/item/get", Fine).Says("/accounts/get", Accounts);
        await Banks.StartAsync(false, null);
        var create = fake.Asked[^1].Body;
        Assert.Equal((730, "transactions", "investments"), ((int)create["transactions"]!["days_requested"]!, (string?)create["products"]![0], (string?)create["additional_consented_products"]![0]));
        await Banks.PickUpAsync();
        Assert.Single((await Banks.FindAsync()).Waiting);
        await Banks.PickUpAsync();

        var state = await Banks.FindAsync();
        Assert.Empty(state.Waiting);
        Assert.Equal(1, state.Used);
        await using var db = CreateDbContext();
        var connection = await db.BankConnections.Include(c => c.Accounts).SingleAsync();
        Assert.Equal(("Test Credit Union", "item-1", null), (connection.Name, connection.ItemId, connection.Problem));
        Assert.DoesNotContain("access-1", connection.ProtectedSecret);
        var account = Assert.Single(connection.Accounts);
        Assert.Equal(("Everyday", "1234", 100.5m, AccountType.Checking), (account.ShortName, account.LastDigits, account.Balance, account.LikelyType));
        var vault = Path.Combine(folder, "plaid-connections.key");
        Assert.DoesNotContain("access-1", await File.ReadAllTextAsync(vault));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(vault));
    }

    [Fact]
    public async Task A_sign_in_is_kept_whatever_plaid_says_until_seven_hours_are_over()
    {
        await KeysAsync();
        fake.Says("/link/token/create", Started).Refuses("/link/token/get", "INVALID_LINK_TOKEN", "INVALID_INPUT").Refuses("/link/token/get", "INVALID_API_KEYS", "INVALID_INPUT")
            .Says("/link/token/get", "<html>", HttpStatusCode.BadGateway).Says("/link/token/get", Left).Says("/link/token/get", NotDone);
        await Banks.StartAsync(false, null);
        for (var i = 0; i < 4; i++) await Banks.PickUpAsync();
        Assert.True(Assert.Single((await Banks.FindAsync()).Waiting).IsLeft);

        // Finished on that page after all, and only seen after a restart.
        Restart();
        fake.Forgets("/link/token/get").Says("/link/token/get", Done()).Says("/item/public_token/exchange", Access()).Says("/item/get", Fine).Says("/accounts/get", Accounts);
        await Banks.PickUpAsync();
        await using var db = CreateDbContext();
        Assert.Equal((1, 0), (await db.BankConnections.CountAsync(), await db.PlaidSignIns.CountAsync()));

        await Banks.StartAsync(false, null);
        fake.Forgets("/link/token/get").Refuses("/link/token/get", "INVALID_LINK_TOKEN", "INVALID_INPUT");
        time.Now = time.Now.AddHours(6);
        await Banks.PickUpAsync();
        Assert.Equal(1, await db.PlaidSignIns.CountAsync());
        time.Now = time.Now.AddHours(2);
        await Banks.PickUpAsync();
        Assert.Equal(0, await db.PlaidSignIns.CountAsync());
    }

    [Fact]
    public async Task One_sign_in_that_goes_wrong_does_not_hold_up_the_others()
    {
        await KeysAsync();
        fake.Says("/link/token/create", Started).Says("/link/token/get", Done("2")).Refuses("/link/token/get", "INTERNAL", "API_ERROR").Says("/link/token/get", Done())
            .Refuses("/item/public_token/exchange", "INVALID_PUBLIC_TOKEN", "INVALID_INPUT").Says("/item/public_token/exchange", Access()).Says("/item/get", Fine).Says("/accounts/get", Accounts);
        for (var i = 0; i < 3; i++)
        {
            await Banks.StartAsync(false, null);
            time.Now = time.Now.AddMinutes(1);
        }
        await Banks.PickUpAsync();
        await using var db = CreateDbContext();
        Assert.Equal("item-1", (await db.BankConnections.SingleAsync()).ItemId);
        Assert.Contains("30 minutes", Assert.Single((await Banks.FindAsync()).Waiting, signIn => signIn.Problem is not null).Problem);
        Assert.Equal(2, await db.PlaidSignIns.CountAsync());
    }

    [Fact]
    public async Task A_connection_is_not_lost_when_the_database_cannot_be_saved()
    {
        await KeysAsync();
        fake.Says("/link/token/create", Started).Says("/link/token/get", Done()).Says("/item/public_token/exchange", Access()).Refuses("/item/public_token/exchange", "INVALID_PUBLIC_TOKEN", "INVALID_INPUT")
            .Says("/item/get", Fine).Says("/accounts/get", Accounts);
        await Banks.StartAsync(false, null);
        await using var db = CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER full BEFORE INSERT ON BankConnections BEGIN SELECT RAISE(ABORT, 'full'); END");
        await Banks.PickUpAsync();
        Assert.Equal(0, await db.BankConnections.CountAsync());
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER full");
        await Banks.PickUpAsync();
        Assert.Equal((1, 0), (await db.BankConnections.CountAsync(), await db.PlaidSignIns.CountAsync()));
    }

    [Fact]
    public async Task Nothing_is_traded_with_plaid_when_it_could_not_be_saved()
    {
        await KeysAsync();
        fake.Says("/link/token/create", Started).Says("/link/token/get", Done()).Says("/item/public_token/exchange", Access()).Says("/item/get", Fine).Says("/accounts/get", Accounts);
        await Banks.StartAsync(false, null);
        var blocked = Directory.CreateDirectory(Path.Combine(folder, "plaid-connections.key.new"));
        await Banks.PickUpAsync();
        Assert.DoesNotContain(fake.Asked, one => one.Path == "/item/public_token/exchange");
        blocked.Delete();
        await Banks.PickUpAsync();
        Assert.Equal(1, (await Banks.FindAsync()).Used);
    }

    [Fact]
    public async Task Signing_in_again_keeps_the_connection_and_checks_it()
    {
        await AddAsync();
        fake.Forgets("/item/get").Says("/item/get", """{"item":{"item_id":"item-1","error":{"error_code":"ITEM_LOGIN_REQUIRED"}}}""").Says("/item/get", Fine);
        await Assert.ThrowsAsync<SetupProblem>(Sync.CheckNowAsync);
        var connection = Assert.Single((await LoadAsync()).Connections);
        Assert.Equal((true, "The bank wants someone to sign in again."), (connection.NeedsSignIn, connection.Problem));

        await Banks.StartAsync(false, connection.Id);
        var create = fake.Asked[^1].Body;
        Assert.Equal("access-1", (string?)create["access_token"]);
        Assert.Null(create["products"]);
        fake.Forgets("/link/token/get").Says("/link/token/get", Finished);
        await Banks.PickUpAsync();
        connection = Assert.Single((await LoadAsync()).Connections);
        Assert.Equal((false, null), (connection.NeedsSignIn, connection.Problem));
        Assert.Single(fake.Asked, one => one.Path == "/item/public_token/exchange");
        Assert.Equal(1, (await Banks.FindAsync()).Used);
    }

    // Bringing it in

    [Fact]
    public async Task The_first_check_brings_in_a_year_and_later_ones_only_what_changed()
    {
        await AddAsync(history: string.Join(',', Sent("old", "2025-06-01", "1", "OLD"), Sent("T1", "2026-12-20", "20", "MARKET"), Sent("P", "2026-12-27", "7", "HOLD", pending: true)));
        var data = await LoadAsync();
        Assert.Equal(["T1", "P"], data.Bank.Select(b => b.ExternalId));
        Assert.Equal((100.5m, D("2026-12-28")), (data.Accounts.Single().Balance, data.Accounts.Single().BalanceDate));

        // The same day, amount and wording again is a second purchase. What was pending is posted under another id.
        fake.Forgets("/transactions/sync").Says("/transactions/sync", Page(Sent("T2", "2026-12-20", "20", "MARKET") + "," + Sent("T3", "2026-12-27", "7.50", "KIOSK"), "c2",
            modified: Sent("T1", "2026-12-20", "21", "MARKET"), removed: """{"transaction_id":"P"}"""));
        await Sync.CheckNowAsync();
        Assert.Equal("c1", (string?)fake.Asked[^1].Body["cursor"]);
        Assert.Equal([("T1", -21m), ("T2", -20m), ("T3", -7.5m)], (await LoadAsync()).Bank.Select(b => (b.ExternalId, b.Amount)).Order());

        // Nothing new leaves everything as it is.
        fake.Forgets("/transactions/sync").Says("/transactions/sync", Page("", "c3"));
        await Sync.CheckNowAsync();
        Assert.Equal(3, (await LoadAsync()).Bank.Count);
    }

    [Fact]
    public async Task An_account_that_is_used_later_gets_its_whole_history()
    {
        const string two = """
            {"accounts":[{"account_id":"A","name":"Everyday","type":"depository","subtype":"checking","balances":{"current":1}},
             {"account_id":"B","name":"Rainy day","type":"depository","subtype":"savings","balances":{"current":2}}]}
            """;
        var history = Sent("T1", "2026-12-20", "20", "MARKET") + "," + Sent("S1", "2026-11-02", "-5", "INTEREST", account: "B");
        await AddAsync(two, history);
        Assert.Equal(["T1"], (await LoadAsync()).Bank.Select(b => b.ExternalId));
        await using var db = CreateDbContext();
        await Sync.ChooseAsync((await db.BankAccounts.SingleAsync(a => a.ExternalId == "B")).Id, AccountUse.BalanceOnly);
        await Sync.CheckNowAsync();
        Assert.Null(fake.Asked[^1].Body["cursor"]);
        Assert.Equal(["S1", "T1"], (await LoadAsync()).Bank.Select(b => b.ExternalId));
    }

    [Fact]
    public async Task While_plaid_is_still_collecting_the_guide_waits_and_the_next_check_comes_soon()
    {
        await AddAsync(history: Sent("T1", "2026-12-20", "20", "MARKET"), status: "INITIAL_UPDATE_COMPLETE");
        var data = await LoadAsync();
        Assert.Equal((true, null, 1), (data.Connections.Single().IsCollecting, data.Accounts.Single().BankAccount!.LoadedThrough, data.Bank.Count));
        var asked = fake.Asked.Count;
        await Sync.CheckIfDueAsync(TimeSpan.FromHours(6));
        Assert.Equal(asked, fake.Asked.Count);

        time.Now = time.Now.AddMinutes(2);
        fake.Forgets("/transactions/sync").Says("/transactions/sync", Page(Sent("T0", "2026-03-20", "20", "MARKET"), "c2"));
        await Sync.CheckIfDueAsync(TimeSpan.FromHours(6));
        data = await LoadAsync();
        Assert.Equal((false, D("2026-12-28"), 2), (data.Connections.Single().IsCollecting, data.Accounts.Single().BankAccount!.LoadedThrough, data.Bank.Count));
        time.Now = time.Now.AddMinutes(2);
        asked = fake.Asked.Count;
        await Sync.CheckIfDueAsync(TimeSpan.FromHours(6));
        Assert.Equal(asked, fake.Asked.Count);
    }

    [Fact]
    public async Task A_plan_brings_in_its_moves_when_plaid_has_them()
    {
        await KeysAsync();
        fake.Says("/link/token/create", Started).Says("/link/token/get", Done()).Says("/item/public_token/exchange", Access()).Says("/item/get", Fine)
            .Says("/accounts/get", """{"accounts":[{"account_id":"A","name":"Work plan","type":"investment","subtype":"401k","balances":{"current":5000}}]}""")
            .Refuses("/investments/transactions/get", "PRODUCT_NOT_READY", "ITEM_ERROR")
            .Says("/investments/transactions/get", """{"investment_transactions":[{"investment_transaction_id":"1","account_id":"A","date":"2026-03-18","amount":100,"name":"TARGET FUND","subtype":"contribution"}],"total_investment_transactions":1}""");
        await Banks.StartAsync(true, null);
        Assert.Equal("investments", (string?)fake.Asked[^1].Body["products"]![0]);
        await Banks.PickUpAsync();
        await using var db = CreateDbContext();
        await Sync.ChooseAsync((await db.BankAccounts.SingleAsync()).Id, AccountUse.BalanceOnly);
        await Sync.CheckNowAsync();
        Assert.True((await LoadAsync()).Connections.Single().IsCollecting);
        await Sync.CheckNowAsync();
        var data = await LoadAsync();
        Assert.Equal((AccountType.Retirement, false), (data.Accounts.Single().Type, data.Connections.Single().IsCollecting));
        var move = Assert.Single(new InvestmentActivity(data, data.Accounts.Single(), D("2026-12-28")).Moves);
        Assert.Equal((InvestmentMoveKind.PutIn, 100m), (move.Kind, move.Amount));
        Assert.DoesNotContain(fake.Asked, one => one.Path == "/transactions/sync");
    }

    [Fact]
    public async Task One_bank_that_is_down_does_not_keep_the_others_from_being_checked()
    {
        await AddAsync();
        fake.Forgets("/link/token/get", "/item/public_token/exchange").Says("/link/token/get", Done("2")).Says("/item/public_token/exchange", Access("2"))
            .Forgets("/accounts/get").Says("/accounts/get", Accounts.Replace("\"A\"", "\"X\""));
        await Banks.StartAsync(false, null);
        await Banks.PickUpAsync();
        fake.Forgets("/item/get", "/accounts/get").Refuses("/item/get", "INSTITUTION_DOWN", "INSTITUTION_ERROR").Says("/item/get", Fine).Says("/accounts/get", Accounts.Replace("\"A\"", "\"X\""));
        time.Now = time.Now.AddHours(7);
        Assert.StartsWith("Test Credit Union: ", (await Assert.ThrowsAsync<SetupProblem>(Sync.CheckNowAsync)).Message);
        var both = (await LoadAsync()).Connections;
        Assert.NotNull(both[0].Problem);
        Assert.Equal((null, time.Now), (both[1].Problem, both[1].LastChecked!.Value.ToUniversalTime()));
    }

    // Leaving and starting over

    [Fact]
    public async Task Disconnecting_ends_it_at_plaid_and_another_connection_can_carry_on()
    {
        await AddAsync(history: Sent("T1", "2026-12-20", "20", "MARKET"));
        var ours = (await LoadAsync()).Accounts.Single().Id;
        fake.Says("/item/remove", "{}");
        await Banks.DisconnectAsync((await LoadAsync()).Connections.Single().Id);
        var data = await LoadAsync();
        Assert.Empty(data.Connections);
        Assert.Equal((1, true), (data.Bank.Count, data.Accounts.Single().BankAccount!.IsMissing));
        var state = await Banks.FindAsync();
        Assert.Equal((1, 0), (state.Used, state.Kept.Count));

        fake.Forgets("/link/token/get", "/item/public_token/exchange", "/accounts/get", "/transactions/sync").Says("/link/token/get", Done("2")).Says("/item/public_token/exchange", Access("2"))
            .Says("/accounts/get", Accounts.Replace("\"A\"", "\"X\"")).Says("/transactions/sync", Page(Sent("N1", "2026-12-20", "20", "MARKET", account: "X"), "n1"));
        await Banks.StartAsync(false, null);
        await Banks.PickUpAsync();
        await using var db = CreateDbContext();
        await Sync.ChooseAsync((await db.BankAccounts.SingleAsync(a => a.ExternalId == "X")).Id, AccountUse.Budgeted, ours);
        await Sync.CheckNowAsync();
        data = await LoadAsync();
        Assert.Equal((ours, "N1"), (data.Accounts.Single().Id, data.Bank.Single().ExternalId));
        Assert.Equal(2, (await Banks.FindAsync()).Used);
    }

    [Fact]
    public async Task Banks_from_before_an_empty_database_are_used_again_without_a_new_connection()
    {
        await AddAsync();
        file = "new.db";
        Restart();
        await KeysAsync();
        Assert.Equal("Test Credit Union", Assert.Single((await Banks.FindAsync()).Kept).Bank);
        await Banks.UseKeptAsync();
        var state = await Banks.FindAsync();
        Assert.Equal((1, 0), (state.Used, state.Kept.Count));
        await using var db = CreateDbContext();
        Assert.Equal("A", (await db.BankAccounts.SingleAsync()).ExternalId);
        Assert.Single(fake.Asked, one => one.Path == "/item/public_token/exchange");
    }

    [Fact]
    public async Task Practice_uses_the_sandbox_and_ending_it_leaves_only_the_logins()
    {
        await AddAsync(history: Sent("T1", "2026-12-20", "20", "MARKET"), practice: true);
        Assert.Equal(["sandbox.plaid.com"], fake.Hosts);
        Assert.Equal(0, (await Banks.FindAsync()).Used);
        await Assert.ThrowsAsync<SetupProblem>(() => Banks.SaveKeysAsync("the client", "the secret", false));
        await using (var db = CreateDbContext())
        {
            db.Users.Add(new("Pat"));
            db.EmailConnections.Add(new() { Host = "mail", Address = "a", ProtectedPassword = "b" });
            db.Categories.Add(new() { Name = "Groceries" });
            await db.SaveChangesAsync();
        }
        await Banks.EndPracticeAsync();
        await using var after = CreateDbContext();
        Assert.Equal((1, 1), (await after.Users.CountAsync(), await after.EmailConnections.CountAsync()));
        Assert.Equal((0, 0, 0, 0, 0), (await after.Accounts.CountAsync(), await after.BankTransactions.CountAsync(), await after.Categories.CountAsync(), await after.BankConnections.CountAsync(), await after.PlaidClients.CountAsync()));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(folder, "backups")));
        Assert.True((await Banks.FindAsync()).CanPractice);
    }

    [Fact]
    public async Task Practice_cannot_start_or_end_where_there_is_a_real_budget()
    {
        await AddAsync();
        await Assert.ThrowsAsync<SetupProblem>(() => Banks.SaveKeysAsync("the client", "the secret", true));
        await Assert.ThrowsAsync<SetupProblem>(Banks.EndPracticeAsync);
        Assert.Single((await LoadAsync()).Accounts);
    }

    // What the review found

    private const string CheckingAndPlan = """
        {"accounts":[{"account_id":"A","name":"Everyday","type":"depository","subtype":"checking","balances":{"current":100.5}},
         {"account_id":"H","name":"Health","type":"investment","subtype":"hsa","balances":{"current":900}}]}
        """;

    private static string Gone(string id) => $$"""{"transaction_id":"{{id}}"}""";

    private async Task UseAsync(string externalId, AccountUse use)
    {
        await using var db = CreateDbContext();
        await Sync.ChooseAsync((await db.BankAccounts.SingleAsync(a => a.ExternalId == externalId)).Id, use);
    }

    /// <summary>Records what the bank sent, the way someone would in review.</summary>
    private async Task RecordAsync(string externalId)
    {
        var bank = (await LoadAsync()).Bank.Single(b => b.ExternalId == externalId);
        await using var db = CreateDbContext();
        var category = await db.Categories.FirstOrDefaultAsync() ?? db.Categories.Add(new() { Name = "Groceries" }).Entity;
        await db.SaveChangesAsync();
        await Get<SpendingStore>().SaveAsync(new(null, bank.Id, MoneyType.Expense, bank.Date, null, bank.BankAccount.AccountId, null, "Corner Market", category.Id), "sam");
    }

    private async Task ChangeAsync(string added = "", string modified = "", string removed = "")
    {
        fake.Forgets("/transactions/sync").Says("/transactions/sync", Page(added, "c2", modified: modified, removed: removed));
        await Sync.CheckNowAsync();
    }

    private static decimal Spent(SpendingData data) => data.Book.BalanceOn(data.Accounts.Single(), D("2026-12-28"));

    [Theory]
    [InlineData("/investments/transactions/get", "T1")]
    [InlineData("/transactions/sync", "M1")]
    public async Task A_bank_that_refuses_one_kind_still_brings_in_the_other(string refused, string kept)
    {
        await AddAsync(CheckingAndPlan);
        await UseAsync("H", AccountUse.BalanceOnly);
        fake.Forgets("/transactions/sync").Says("/transactions/sync", Page(Sent("T1", "2026-12-20", "20", "MARKET"), "c1"))
            .Says("/investments/transactions/get", """{"investment_transactions":[{"investment_transaction_id":"M1","account_id":"H","date":"2026-12-18","amount":-50,"name":"X","subtype":"contribution"}],"total_investment_transactions":1}""")
            .Forgets(refused).Refuses(refused, "PRODUCTS_NOT_SUPPORTED", "ITEM_ERROR");
        await Sync.CheckNowAsync();
        var data = await LoadAsync();
        Assert.Equal([kept], data.Bank.Select(b => b.ExternalId));
        Assert.Contains("PRODUCTS_NOT_SUPPORTED", data.Connections.Single().Problem);
        // There's nothing to wait for, so the guide can go on.
        Assert.All(data.Accounts, account => Assert.NotNull(account.BankAccount!.LoadedThrough));

        // Once it works, nothing from before is missing.
        fake.Forgets("/transactions/sync", "/investments/transactions/get").Says("/transactions/sync", Page(Sent("T1", "2026-12-20", "20", "MARKET"), "c1"))
            .Says("/investments/transactions/get", """{"investment_transactions":[{"investment_transaction_id":"M1","account_id":"H","date":"2026-12-18","amount":-50,"name":"X","subtype":"contribution"}],"total_investment_transactions":1}""");
        await Sync.CheckNowAsync();
        data = await LoadAsync();
        Assert.Equal((2, null), (data.Bank.Count, data.Connections.Single().Problem));
    }

    [Fact]
    public async Task A_plan_with_only_recent_moves_does_not_hold_up_the_guide()
    {
        await AddAsync(CheckingAndPlan);
        await UseAsync("H", AccountUse.BalanceOnly);
        fake.Refuses("/investments/transactions/get", "PRODUCT_NOT_READY", "ITEM_ERROR").Says("/investments/transactions/get", """{"investment_transactions":[],"total_investment_transactions":0}""");
        for (var i = 0; i < 2; i++)
        {
            await Sync.CheckNowAsync();
            var data = await LoadAsync();
            Assert.True(data.Connections.Single().IsCollecting);
            Assert.All(data.Accounts, account => Assert.NotNull(account.BankAccount!.LoadedThrough));
        }
    }

    [Theory]
    [InlineData("2026-12-20", "20", "MARKET")]
    [InlineData("2026-12-22", "20", "CORNER MARKET 12")]
    public async Task A_new_id_for_a_recorded_one_takes_its_place(string date, string amount, string wording)
    {
        await AddAsync(history: Sent("X", "2026-12-20", "20", "MARKET"));
        await RecordAsync("X");
        var before = Spent(await LoadAsync());
        await ChangeAsync(added: Sent("Y", date, amount, wording), removed: Gone("X"));
        var data = await LoadAsync();
        var bank = Assert.Single(data.Bank);
        Assert.Equal(("Y", data.Transactions.Single().Id), (bank.ExternalId, bank.TransactionId));
        Assert.Equal(before, Spent(data));
    }

    [Fact]
    public async Task A_recorded_one_that_the_bank_took_back_waits_for_the_bank_again()
    {
        await AddAsync(history: Sent("X", "2026-12-10", "20", "MARKET"));
        await RecordAsync("X");
        await ChangeAsync(removed: Gone("X"));
        var data = await LoadAsync();
        Assert.Empty(data.Bank);
        Assert.Empty(Assert.Single(data.Transactions).BankTransactions);
        data.Accounts.Single().BudgetDates.Add(new() { Start = D("2026-12-04"), Length = BudgetLength.TwoWeeks });
        time.Now = time.Now.AddDays(1);
        Assert.False(SpendingData.IsOverdue(data.Transactions.Single(), data.Accounts.Single()));
        data.Accounts.Single().BalanceDate = D("2027-01-08");
        Assert.True(SpendingData.IsOverdue(data.Transactions.Single(), data.Accounts.Single()));
    }

    [Theory]
    [InlineData("X")]
    [InlineData("Y")]
    public async Task An_amount_the_bank_corrects_wins_and_it_stays_matched(string id)
    {
        await AddAsync(history: Sent("X", "2026-12-20", "20", "MARKET"));
        await RecordAsync("X");
        // The same one, or one that took its place. The bank's balance has it either way, so ours has to agree at every step.
        foreach (var amount in new[] { "25", "30" })
        {
            await (id == "X" ? ChangeAsync(modified: Sent("X", "2026-12-21", amount, "MARKET")) : ChangeAsync(added: Sent(id + amount, "2026-12-21", amount, "MARKET"), removed: Gone(amount == "25" ? "X" : "Y25")));
            var data = await LoadAsync();
            var (bank, recorded) = (data.Bank.Single(), data.Transactions.Single());
            Assert.Equal((-decimal.Parse(amount), recorded.Id), (bank.Amount, bank.TransactionId));
            Assert.Equal((-bank.Amount, 20m, -bank.Amount), (recorded.Amount, recorded.RecordedAmount, recorded.Lines.Single().Amount));
            Assert.Equal(100.5m, Spent(data));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Money_that_went_the_other_way_after_all_goes_back_to_review(bool isByHand)
    {
        await AddAsync(history: Sent("X", "2026-12-20", "20", "MARKET"));
        await RecordAsync("X");
        await using (var db = CreateDbContext()) await db.Transactions.ExecuteUpdateAsync(set => set.SetProperty(t => t.IsByHand, isByHand).SetProperty(t => t.Notes, "For the party"));
        await ChangeAsync(modified: Sent("X", "2026-12-20", "-20", "MARKET"));
        var data = await LoadAsync();
        Assert.Equal((20m, null, true), (data.Bank.Single().Amount, data.Bank.Single().TransactionId, data.Bank.Single().IsLeftToPeople));
        // What a person wrote is still there for them to look at.
        Assert.Equal(isByHand ? [("For the party", 1)] : [], data.Transactions.Select(t => (t.Notes, t.Lines.Count)));
    }

    [Fact]
    public async Task What_the_bank_took_back_is_never_handed_to_one_of_several_others()
    {
        await AddAsync(history: Sent("X", "2026-12-20", "20", "MARKET"));
        await RecordAsync("X");
        await ChangeAsync(added: string.Join(',', Sent("1", "2026-12-21", "20", "KIOSK"), Sent("2", "2026-12-22", "20", "CAFE"), Sent("3", "2026-12-21", "7", "MARKET"), Sent("4", "2026-12-22", "8", "MARKET")), removed: Gone("X"));
        var data = await LoadAsync();
        Assert.Equal((20m, 0), (data.Transactions.Single().Amount, data.Transactions.Single().BankTransactions.Count));
        Assert.Equal(4, data.Bank.Count);
    }

    [Fact]
    public async Task What_was_recorded_stays_while_its_account_is_not_used()
    {
        await AddAsync(history: Sent("X", "2026-12-20", "20", "MARKET"));
        await RecordAsync("X");
        await using (var db = CreateDbContext())
        {
            await db.Transactions.ExecuteUpdateAsync(set => set.SetProperty(t => t.IsByHand, false));
            await Sync.ChooseAsync((await db.BankAccounts.SingleAsync()).Id, null);
        }
        await ChangeAsync(added: Sent("Y", "2026-12-20", "20", "MARKET"), removed: Gone("X"));
        Assert.Equal("X", (await LoadAsync()).Transactions.Single().BankTransactions.Single().ExternalId);
    }

    private const string CheckingAndSavings = """
        {"accounts":[{"account_id":"A","name":"Everyday","type":"depository","subtype":"checking","balances":{"current":100.5}},
         {"account_id":"B","name":"Rainy day","type":"depository","subtype":"savings","balances":{"current":200}}]}
        """;

    [Fact]
    public async Task A_transfer_follows_corrections_on_either_side()
    {
        await AddAsync(CheckingAndSavings);
        await UseAsync("B", AccountUse.BalanceOnly);
        await ChangeAsync(added: Sent("X", "2026-12-20", "20", "TO SAVINGS") + "," + Sent("Y", "2026-12-20", "-20", "FROM CHECKING", account: "B"));
        var data = await LoadAsync();
        int Ours(string name) => data.Accounts.Single(a => a.Name == name).Id;
        await Get<SpendingStore>().SaveAsync(new(null, data.Bank.Single(b => b.ExternalId == "X").Id, MoneyType.Transfer, D("2026-12-20"), null, Ours("Everyday"), Ours("Rainy day")), "sam");
        Assert.All((await LoadAsync()).Bank, bank => Assert.NotNull(bank.TransactionId));

        foreach (var (first, second) in new[] { ("X", "Y"), ("Y", "X") })
        {
            var amount = first == "X" ? "25" : "30";
            foreach (var side in new[] { first, second })
            {
                await ChangeAsync(modified: side == "X" ? Sent("X", "2026-12-20", amount, "TO SAVINGS") : Sent("Y", "2026-12-20", "-" + amount, "FROM CHECKING", account: "B"));
                data = await LoadAsync();
                Assert.Equal(decimal.Parse(amount), data.Transactions.Single().Amount);
                Assert.All(data.Bank, bank => Assert.NotNull(bank.TransactionId));
                Assert.Equal((100.5m, 200m), (data.Book.BalanceOn(data.Accounts.Single(a => a.Name == "Everyday"), D("2026-12-28")), data.Book.BalanceOn(data.Accounts.Single(a => a.Name == "Rainy day"), D("2026-12-28"))));
            }
        }

        await ChangeAsync(modified: Sent("X", "2026-12-20", "-30", "TO SAVINGS"));
        data = await LoadAsync();
        Assert.Empty(data.Transactions.Single().BankTransactions);
        Assert.All(data.Bank, bank => Assert.Null(bank.TransactionId));
    }

    [Fact]
    public async Task What_a_rule_made_goes_when_the_bank_takes_it_back()
    {
        await AddAsync(history: Sent("X", "2026-12-20", "20", "MARKET"));
        await RecordAsync("X");
        await using (var db = CreateDbContext()) await db.Transactions.ExecuteUpdateAsync(set => set.SetProperty(t => t.IsByHand, false));
        await ChangeAsync(modified: Sent("X", "2026-12-20", "21", "MARKET"));
        Assert.Equal((21m, null), ((await LoadAsync()).Transactions.Single().Amount, (await LoadAsync()).Transactions.Single().RecordedAmount));
        await ChangeAsync(removed: Gone("X"));
        var data = await LoadAsync();
        Assert.Empty(data.Transactions);
        Assert.Empty(data.Bank);
    }

    [Fact]
    public async Task New_wording_for_a_recorded_one_is_stored_and_it_stays_matched()
    {
        await AddAsync(history: Sent("X", "2026-12-20", "20", "MARKET"));
        await RecordAsync("X");
        await ChangeAsync(modified: Sent("X", "2026-12-21", "20", "MARKET 7"));
        var bank = (await LoadAsync()).Bank.Single();
        Assert.Equal(("MARKET 7", D("2026-12-21"), true), (bank.Description, bank.Date, bank.TransactionId is not null));
    }

    [Fact]
    public async Task Reading_everything_again_also_brings_corrections_and_what_is_gone()
    {
        const string two = """
            {"accounts":[{"account_id":"A","name":"Everyday","type":"depository","subtype":"checking","balances":{"current":1}},
             {"account_id":"B","name":"Rainy day","type":"depository","subtype":"savings","balances":{"current":2}}]}
            """;
        await AddAsync(two, Sent("X", "2026-12-20", "20", "MARKET") + "," + Sent("Z", "2026-12-19", "3", "KIOSK"));
        await UseAsync("B", AccountUse.BalanceOnly);
        fake.Forgets("/transactions/sync").Says("/transactions/sync", Page("", "c2", removed: Gone("Z"))).Says("/transactions/sync", Page(Sent("X", "2026-12-20", "21", "MARKET"), "c2"));
        await Sync.CheckNowAsync();
        Assert.Equal([("X", -21m)], (await LoadAsync()).Bank.Select(b => (b.ExternalId, b.Amount)));
    }

    /// <summary>A second bank, which has its own account.</summary>
    private async Task AddSecondAsync()
    {
        fake.Forgets("/link/token/get", "/item/public_token/exchange", "/accounts/get").Says("/link/token/get", Done("2")).Says("/item/public_token/exchange", Access("2"))
            .Says("/accounts/get", Accounts.Replace("\"A\"", "\"X\""));
        await Banks.StartAsync(false, null);
        await Banks.PickUpAsync();
    }

    [Theory]
    [InlineData("ITEM_NOT_FOUND")]
    [InlineData("INVALID_ACCESS_TOKEN")]
    public async Task A_kept_bank_that_was_ended_does_not_keep_the_others_from_being_used(string code)
    {
        await AddAsync();
        await AddSecondAsync();
        file = "new.db";
        Restart();
        await KeysAsync();
        fake.Forgets("/item/get").Refuses("/item/get", code, "ITEM_ERROR").Says("/item/get", Fine);
        Assert.Contains("Test Credit Union", await Banks.UseKeptAsync());
        await using var db = CreateDbContext();
        Assert.Equal("item-2", (await db.BankConnections.SingleAsync()).ItemId);
        var state = await Banks.FindAsync();
        Assert.Equal((2, 0), (state.Used, state.Kept.Count));
    }

    [Fact]
    public async Task A_kept_bank_stays_when_the_keys_may_be_the_wrong_ones()
    {
        await AddAsync();
        file = "new.db";
        Restart();
        await KeysAsync();
        fake.Forgets("/item/get").Refuses("/item/get", "INVALID_ACCESS_TOKEN", "INVALID_INPUT");
        await Assert.ThrowsAsync<SetupProblem>(Banks.UseKeptAsync);
        Assert.Single((await Banks.FindAsync()).Kept);
    }

    [Fact]
    public async Task Losing_the_encryption_keys_leaves_a_way_out_and_getting_them_back_loses_nothing()
    {
        await AddAsync();
        var before = protection;
        protection = new EphemeralDataProtectionProvider();
        Restart();
        var state = await Banks.FindAsync();
        Assert.Equal((true, 0), (state.IsLocked, state.Used));
        await Assert.ThrowsAsync<SetupProblem>(() => Banks.DisconnectAsync(1));
        await KeysAsync();
        Assert.Contains("another encryption key", (await Assert.ThrowsAsync<SetupProblem>(() => Banks.DisconnectAsync(1))).Message);

        // Looking didn't move the file, so the right keys open it again.
        protection = before;
        Restart();
        state = await Banks.FindAsync();
        Assert.Equal((false, 1), (state.IsLocked, state.Used));

        protection = new EphemeralDataProtectionProvider();
        Restart();
        await Banks.RemoveHereAsync(1);
        Assert.Empty((await LoadAsync()).Connections);

        // Something was written with other keys since. What was put aside still counts, and still works.
        protection = before;
        Restart();
        Assert.Equal(1, (await Banks.FindAsync()).Used);
        Assert.Equal("access-1", Assert.Single(Get<PlaidVault>().Read()).Token);
    }

    [Fact]
    public async Task A_new_secret_is_accepted_when_the_first_bank_was_ended()
    {
        await AddAsync();
        await AddSecondAsync();
        fake.Forgets("/item/get").Refuses("/item/get", "ITEM_NOT_FOUND", "ITEM_ERROR").Says("/item/get", Fine);
        await Banks.SaveKeysAsync("the client", "a new secret", false);
        await Banks.SaveKeysAsync("another name for it", "a new secret", false);
        Assert.Equal("another name for it", (await Banks.FindAsync()).Client!.ClientId);
    }

    [Fact]
    public async Task A_bank_that_reached_only_the_kept_file_is_picked_up_after_a_restart()
    {
        await KeysAsync();
        fake.Says("/link/token/create", Started).Says("/link/token/get", Done()).Says("/item/public_token/exchange", Access()).Refuses("/item/public_token/exchange", "INVALID_PUBLIC_TOKEN", "INVALID_INPUT")
            .Says("/item/get", Fine).Says("/accounts/get", Accounts);
        await Banks.StartAsync(false, null);
        await using var db = CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER full BEFORE INSERT ON BankConnections BEGIN SELECT RAISE(ABORT, 'full'); END");
        await Banks.PickUpAsync();
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER full");
        Restart();
        await Banks.PickUpAsync();
        Assert.Equal("item-1", (await db.BankConnections.SingleAsync()).ItemId);
        Assert.Empty((await Banks.FindAsync()).Waiting);
    }

    [Fact]
    public async Task Another_accounts_keys_wait_until_open_sign_ins_are_done()
    {
        await KeysAsync();
        fake.Says("/link/token/create", Started).Says("/link/token/get", Done()).Says("/item/public_token/exchange", Access()).Says("/item/get", Fine).Says("/accounts/get", Accounts);
        await Banks.StartAsync(false, null);
        await Assert.ThrowsAsync<SetupProblem>(() => Banks.SaveKeysAsync("another", "another", false));
        await Assert.ThrowsAsync<SetupProblem>(() => Banks.SaveKeysAsync("the client", "the secret", true));
        // A new secret for the same account can still pick it up.
        await Banks.SaveKeysAsync("the client", "a new secret", false);
        time.Now = time.Now.AddMinutes(31);
        await Assert.ThrowsAsync<SetupProblem>(() => Banks.SaveKeysAsync("another", "another", false));
        fake.Forgets("/link/token/get").Says("/link/token/get", NotDone);
        await Banks.SaveKeysAsync("another", "another", false);
        await using var db = CreateDbContext();
        Assert.Equal(0, await db.PlaidSignIns.CountAsync());
    }

    [Fact]
    public async Task An_unexpected_error_at_one_bank_does_not_stop_the_next()
    {
        await AddAsync();
        await AddSecondAsync();
        time.Now = time.Now.AddHours(7);
        var isFirst = true;
        fake.Before = path =>
        {
            if (path != "/item/get" || !isFirst) return;
            isFirst = false;
            throw new InvalidOperationException("broken");
        };
        Assert.DoesNotContain("broken", (await Assert.ThrowsAsync<SetupProblem>(Sync.CheckNowAsync)).Message);
        var both = (await LoadAsync()).Connections;
        Assert.Contains("Something went wrong", both[0].Problem);
        Assert.Equal((null, time.Now), (both[1].Problem, both[1].LastChecked!.Value.ToUniversalTime()));
    }

    [Fact]
    public async Task Practice_is_not_offered_once_anything_was_set_up()
    {
        Assert.True((await Banks.FindAsync()).CanPractice);
        await using (var db = CreateDbContext())
        {
            db.Categories.Add(new() { Name = "Groceries" });
            await db.SaveChangesAsync();
        }
        Assert.False((await Banks.FindAsync()).CanPractice);
        fake.Says("/institutions/search", "{}");
        await Assert.ThrowsAsync<SetupProblem>(() => Banks.SaveKeysAsync("the client", "the secret", true));
    }

    [Fact]
    public async Task Without_a_merchant_the_payee_is_whoever_else_plaid_names()
    {
        static string One(string id, string parties) => Sent(id, "2026-12-18", "-50", "ELECTRONIC DEPOSIT ACME").Replace("\"merchant_name\":\"Shop\"", $"\"merchant_name\":null,\"counterparties\":{parties}");
        fake.Says("/transactions/sync", Page(string.Join(',',
            One("1", """[{"name":"Some App","type":"payment_app"},{"name":"Acme","type":"income_source"}]"""), One("2", "[]"), One("3", "null")), "c1"));
        Assert.Equal(["Acme", null, null], (await Plaid.ReadAsync(Keys, "access-1", null)).Sent.Select(one => one.Transaction.Payee));
    }

    // Keeping every connection

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_bank_added_again_can_carry_on_the_same_account(bool isRenamed)
    {
        await AddAsync(history: Sent("T1", "2026-12-20", "20", "MARKET") + "," + Sent("T2", "2026-12-21", "9", "KIOSK"));
        await RecordAsync("T1");
        var ours = (await LoadAsync()).Accounts.Single().Id;
        // The old connection stopped working and is still listed.
        fake.Forgets("/item/get").Says("/item/get", """{"item":{"error":{"error_code":"ITEM_LOGIN_REQUIRED"}}}""");
        await Assert.ThrowsAsync<SetupProblem>(Sync.CheckNowAsync);
        fake.Forgets("/item/get", "/link/token/get", "/item/public_token/exchange", "/accounts/get", "/transactions/sync").Says("/item/get", Fine).Says("/link/token/get", Done("2")).Says("/item/public_token/exchange", Access("2"))
            .Says("/accounts/get", Accounts.Replace("\"A\"", "\"X\"").Replace("Everyday", isRenamed ? "Main checking" : "Everyday"))
            .Says("/transactions/sync", Page(Sent("N1", "2026-12-21", "20", "MARKET", account: "X") + "," + Sent("N2", "2026-12-21", "9", "KIOSK", account: "X") + "," + Sent("N3", "2026-12-26", "5", "CAFE", account: "X"), "n1"));
        await Banks.StartAsync(false, null);
        await Banks.PickUpAsync();

        await using var db = CreateDbContext();
        await db.BankConnections.LoadAsync();
        var all = await db.BankAccounts.ToListAsync();
        var added = all.Single(a => a.ExternalId == "X");
        Assert.Equal(ours, added.LikelySame(all)?.AccountId);
        await Sync.ChooseAsync(added.Id, AccountUse.Budgeted, ours);
        await Sync.CheckAsync(added.ConnectionId!.Value);
        var data = await LoadAsync();
        Assert.Equal(ours, data.Accounts.Single().Id);
        Assert.Equal(["N1", "N2", "N3"], data.Bank.Select(b => b.ExternalId).Order());
        Assert.Equal(data.Transactions.Single().Id, data.Bank.Single(b => b.ExternalId == "N1").TransactionId);
    }

    [Fact]
    public void An_account_is_only_taken_for_another_when_nothing_else_fits()
    {
        static BankAccount Has(int id, string name, bool isMissing = true, AccountType type = AccountType.Checking) => new() { Id = id, ExternalId = $"{id}", Name = name, SaidType = type, AccountId = id, IsMissing = isMissing };
        var added = new BankAccount { ExternalId = "new", Name = "Main checking (1234)", SaidType = AccountType.Checking };
        Assert.Equal(1, added.LikelySame([Has(1, "Everyday (1234)"), Has(2, "Other (5678)")])?.Id);
        Assert.Null(added.LikelySame([Has(1, "Everyday (1234)"), Has(2, "Other (1234)")]));
        Assert.Null(added.LikelySame([Has(1, "Everyday (1234)", isMissing: false)]));
        Assert.Null(added.LikelySame([Has(1, "Rainy day savings (1234)", type: AccountType.Savings)]));
    }

    [Fact]
    public async Task A_bank_removed_here_without_its_key_is_offered_once_both_keys_are_there()
    {
        // Each folder has its own key, and the last one has both, as after putting the old one back beside the new one.
        IDataProtectionProvider In(string name) => DataProtectionProvider.Create(Directory.CreateDirectory(Path.Combine(folder, name)));
        protection = In("first");
        Restart();
        await AddAsync();
        protection = In("second");
        Restart();
        await KeysAsync();
        var problem = await Assert.ThrowsAsync<SetupProblem>(Sync.CheckNowAsync);
        Assert.Contains("Don't disconnect", problem.Message);
        await Banks.RemoveHereAsync(1);
        Assert.Empty((await Banks.FindAsync()).Kept);

        foreach (var from in new[] { "first", "second" })
            foreach (var key in Directory.GetFiles(Path.Combine(folder, from))) File.Copy(key, Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "both")).FullName, Path.GetFileName(key)));
        protection = In("both");
        Restart();
        var state = await Banks.FindAsync();
        Assert.Equal((1, "access-1"), (state.Used, Assert.Single(state.Kept).Token));
    }

    [Fact]
    public async Task Banks_of_two_plaid_accounts_come_back_each_with_its_own_keys()
    {
        await AddAsync();
        await AddSecondAsync();
        file = "new.db";
        Restart();
        await KeysAsync();
        fake.Forgets("/item/get").Refuses("/item/get", "INVALID_ACCESS_TOKEN", "INVALID_INPUT").Says("/item/get", Fine);
        await Banks.UseKeptAsync();
        Assert.Empty((await Banks.FindAsync()).Kept);
        await Banks.SaveKeysAsync("another client", "its secret", false);
        Assert.Equal("item-1", Assert.Single((await Banks.FindAsync()).Kept).ItemId);
    }

    [Fact]
    public async Task Other_keys_wait_for_a_sign_in_that_failed_first_and_then_worked()
    {
        await KeysAsync();
        fake.Says("/link/token/create", Started).Says("/link/token/get", """{"link_sessions":[{"finished_at":"2026-12-28T10:00:00Z","exit":{"error":{"error_code":"INSTITUTION_DOWN"}}}]}""");
        await Banks.StartAsync(false, null);
        await Banks.PickUpAsync();
        Assert.NotNull(Assert.Single((await Banks.FindAsync()).Waiting).Problem);
        time.Now = time.Now.AddMinutes(31);
        fake.Forgets("/link/token/get").Says("/link/token/get", Done());
        Assert.Contains("still being picked up", (await Assert.ThrowsAsync<SetupProblem>(() => Banks.SaveKeysAsync("another", "another", false))).Message);
    }

    [Fact]
    public async Task Stopping_the_app_while_plaid_hands_over_a_bank_does_not_lose_it()
    {
        await KeysAsync();
        fake.Says("/link/token/create", Started).Says("/link/token/get", Done()).Says("/item/public_token/exchange", Access()).Refuses("/item/public_token/exchange", "INVALID_PUBLIC_TOKEN", "INVALID_INPUT")
            .Says("/item/get", Fine).Says("/accounts/get", Accounts);
        await Banks.StartAsync(false, null);
        using var stop = new CancellationTokenSource();
        fake.Before = path =>
        {
            if (path == "/item/public_token/exchange") stop.Cancel();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Banks.PickUpAsync(stop.Token));
        Assert.Equal("access-1", Assert.Single(Get<PlaidVault>().Read()).Token);

        fake.Before = null;
        Restart();
        await Banks.PickUpAsync();
        Assert.Equal("item-1", Assert.Single((await LoadAsync()).Connections).ItemId);
    }

    // Starting over, and moving to another copy

    [Fact]
    public async Task Starting_over_erases_the_budget_and_keeps_the_app_and_the_banks()
    {
        await AddAsync(history: Sent("T1", "2026-12-20", "20", "MARKET"));
        await RecordAsync("T1");
        await using (var db = CreateDbContext())
        {
            var user = db.Users.Add(new("Pat")).Entity;
            db.UserLogins.Add(new() { LoginProvider = "Google", ProviderKey = "1", UserId = user.Id });
            db.ProfilePictures.Add(new() { UserId = user.Id, Content = [1], Type = "image/png" });
            db.EmailConnections.Add(new() { Host = "mail", Address = "a", ProtectedPassword = "b" });
            db.GoogleClients.Add(new() { ClientId = "a", ProtectedSecret = "b" });
            db.DriveConnections.Add(new() { ProtectedToken = "a" });
            db.RecoveryKeys.Add(new() { ProtectedKey = "a" });
            db.Invites.Add(new() { TokenHash = "a", InvitedBy = "Pat" });
            db.Receipts.Add(new() { BankTransactionId = (await db.BankTransactions.SingleAsync()).Id, Photo = new() { Content = [1] }, Lines = [new() { Name = "Milk", Category = await db.Categories.SingleAsync() }] });
            db.InvestmentPlans.Add(new() { AccountId = (await db.Accounts.SingleAsync()).Id, Loans = [new() { Name = "Loan" }] });
            await db.SaveChangesAsync();
        }
        Dictionary<string, long> Rows()
        {
            using var db = CreateDbContext();
#pragma warning disable EF1002 // The names come from the model.
            return db.Model.GetEntityTypes().Select(type => type.GetTableName()).OfType<string>().Distinct()
                .ToDictionary(table => table, table => db.Database.SqlQueryRaw<long>($"SELECT COUNT(*) AS Value FROM \"{table}\"").Single());
#pragma warning restore EF1002
        }
        var before = Rows();
        await Get<StartOver>().RunAsync();

        string[] stays = ["AspNetUsers", "AspNetUserLogins", "ProfilePictures", "EmailConnections", "GoogleClients", "DriveConnections", "RecoveryKeys", "Invites", "PlaidClients", "BankConnections"];
        // The bank's accounts are read again, ready to choose from.
        Assert.Equal([.. stays.Append("BankAccounts").Order()], Rows().Where(table => table.Value > 0).Select(table => table.Key).Order());
        Assert.All(stays, table => Assert.Equal(before[table], Rows()[table]));
        Assert.StartsWith("before-starting-over-", Path.GetFileName(Assert.Single(Directory.GetFiles(Path.Combine(folder, "backups")))));

        // Using it again brings the whole history in, with the connection there was.
        await UseAsync("A", AccountUse.Budgeted);
        fake.Forgets("/transactions/sync").Says("/transactions/sync", Page(Sent("T1", "2026-12-20", "20", "MARKET"), "c9"));
        await Sync.CheckNowAsync();
        Assert.Null(fake.Asked[^1].Body["cursor"]);
        Assert.Equal("T1", (await LoadAsync()).Bank.Single().ExternalId);
        Assert.Single(fake.Asked, one => one.Path == "/item/public_token/exchange");
    }

    [Fact]
    public async Task Nothing_is_erased_without_a_backup()
    {
        await AddAsync();
        await File.WriteAllTextAsync(Path.Combine(folder, "backups"), "in the way");
        Assert.Contains("Nothing was erased", (await Assert.ThrowsAsync<SetupProblem>(Get<StartOver>().RunAsync)).Message);
        Assert.Single((await LoadAsync()).Accounts);
    }

    [Fact]
    public async Task Another_copy_takes_over_the_banks_under_its_own_key()
    {
        // This copy, with its own key in its own folder.
        var other = Directory.CreateDirectory(Path.Combine(folder, "other")).FullName;
        IDataProtectionProvider KeysIn(string where) => new ServiceCollection().AddDataProtection().SetApplicationName("HomeBudget").PersistKeysToFileSystem(Directory.CreateDirectory(Path.Combine(where, "keys")))
            .Services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>();
        protection = KeysIn(folder);
        Restart();
        await AddAsync();
        await AddSecondAsync();
        foreach (var name in new[] { "budget.db", PlaidVault.FileName }) File.Move(Path.Combine(folder, name), Path.Combine(other, name));
        Directory.Move(Path.Combine(folder, "keys"), Path.Combine(other, "keys"));
        var before = Directory.GetFiles(other, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);

        protection = KeysIn(folder);
        Restart();
        Get<Secrets>().Protect("so it has a key");
        var (output, was) = (new StringWriter(), Console.Out);
        Console.SetOut(output);
        try
        {
            Assert.Equal(0, await TakeBanksCommand.RunAsync(services, [other]));
        }
        finally
        {
            Console.SetOut(was);
        }
        Assert.Contains("2 banks", output.ToString());
        Assert.DoesNotContain("access-", output.ToString());
        Assert.DoesNotContain(Keys.Secret, output.ToString());
        // Nothing in the other one changed, and its key didn't come along.
        Assert.Equal(before.Keys.Order(), Directory.GetFiles(other, "*", SearchOption.AllDirectories).Order());
        Assert.All(before, one => Assert.Equal(one.Value, File.ReadAllBytes(one.Key)));
        Assert.Single(Directory.GetFiles(Path.Combine(folder, "keys")));

        Restart();
        var state = await Banks.FindAsync();
        Assert.Equal((2, 2, Keys.ClientId), (state.Used, state.Kept.Count, state.Client!.ClientId));
        Assert.Null(await Banks.UseKeptAsync());
        Assert.Equal(2, (await LoadAsync()).Connections.Count);
        Assert.Equal(2, fake.Asked.Count(one => one.Path == "/item/public_token/exchange"));
        Assert.DoesNotContain(fake.Asked, one => one.Path == "/item/remove");

        // Again changes nothing, not even if the other one has lost a way in since.
        Get<PlaidVault>().Take([new("item-1", null, "Test Credit Union", IsEnded: true)]);
        Assert.Equal(("access-1", false), Get<PlaidVault>().Read().Where(bank => bank.ItemId == "item-1").Select(bank => (bank.Token, bank.IsEnded)).Single());

        // Another Plaid account's keys aren't replaced.
        Assert.Equal(0, await TakeBanksCommand.RunAsync(services, [other]));
        Assert.Equal(2, (await Banks.FindAsync()).Used);
        await using (var db = CreateDbContext()) await db.PlaidClients.ExecuteUpdateAsync(set => set.SetProperty(client => client.ClientId, "another"));
        Assert.Equal(1, await TakeBanksCommand.RunAsync(services, [other]));
        Assert.Equal(1, await TakeBanksCommand.RunAsync(services, [Path.Combine(folder, "nowhere")]));
    }
}
