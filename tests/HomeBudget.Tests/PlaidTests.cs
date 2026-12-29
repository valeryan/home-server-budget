using System.Net;
using System.Text.Json.Nodes;
using HomeBudget.Bank;
using HomeBudget.Budgeting;
using HomeBudget.Backups;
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
    private readonly IDataProtectionProvider protection = new EphemeralDataProtectionProvider();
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
            .AddSingleton(new Plaid(fake)).AddSingleton<PlaidVault>().AddSingleton<Secrets>().AddSingleton<BackupStore>().AddSingleton<IBankConnector, SimpleFin>()
            .AddSingleton<BankSync>().AddSingleton<PlaidBanks>().AddSingleton<SetupStore>().AddSingleton<SpendingStore>().BuildServiceProvider();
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
}
