using System.Net;
using System.Text.Json.Nodes;
using HomeBudget.Bank;
using HomeBudget.Budgeting;
using HomeBudget.Cli;
using HomeBudget.Data;
using HomeBudget.Spending;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static HomeBudget.Tests.Make;

namespace HomeBudget.Tests;

public sealed class PlaidTests : IDisposable, IDbContextFactory<BudgetDb>
{
    private static readonly PlaidKeys Keys = new("the client", "the secret");

    /// <summary>Plaid, answering each address with what the test lined up. The last answer stays.</summary>
    private sealed class FakePlaid : HttpMessageHandler
    {
        private readonly Dictionary<string, Queue<(HttpStatusCode, string)>> answers = [];
        public List<(string Path, JsonNode Body, string? Client, string? Secret)> Asked { get; } = [];

        public FakePlaid Says(string path, string body, HttpStatusCode status = HttpStatusCode.OK)
        {
            if (!answers.TryGetValue(path, out var line)) answers[path] = line = new();
            line.Enqueue((status, body));
            return this;
        }

        public FakePlaid Refuses(string path, string code, string type = "INVALID_REQUEST") =>
            Says(path, $$"""{"error_type":"{{type}}","error_code":"{{code}}","error_message":"no good","display_message":null}""", HttpStatusCode.BadRequest);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            var path = request.RequestUri!.AbsolutePath;
            Asked.Add((path, JsonNode.Parse(await request.Content!.ReadAsStringAsync(stop))!,
                request.Headers.GetValues("PLAID-CLIENT-ID").Single(), request.Headers.GetValues("PLAID-SECRET").Single()));
            var (status, body) = answers[path].Count > 1 ? answers[path].Dequeue() : answers[path].Peek();
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }

    private readonly string folder = Directory.CreateTempSubdirectory("home-budget-").FullName;
    private readonly FakePlaid fake = new();
    private readonly IConfiguration config;
    private readonly ServiceProvider services;
    private readonly List<string> prompts = [];

    public PlaidTests()
    {
        config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TimeZone"] = "America/Chicago", ["ConnectionStrings:Budget"] = $"Data Source={Path.Combine(folder, "budget.db")};Pooling=False",
        }).Build();
        services = new ServiceCollection().AddSingleton(config).AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
            .AddSingleton(TimeProvider.System).AddSingleton<HomeClock>().AddSingleton<IDbContextFactory<BudgetDb>>(this)
            .AddSingleton(new Plaid(config, fake)).AddSingleton<PlaidTryoutFile>().BuildServiceProvider();
        using var db = CreateDbContext();
        db.Database.Migrate();
    }

    public BudgetDb CreateDbContext() => new(new DbContextOptionsBuilder<BudgetDb>().UseSqlite(config.GetConnectionString("Budget")).Options);

    public void Dispose()
    {
        services.Dispose();
        Directory.Delete(folder, recursive: true);
    }

    private Plaid Plaid => services.GetRequiredService<Plaid>();
    private PlaidTryoutFile Kept => services.GetRequiredService<PlaidTryoutFile>();

    private Task<int> RunAsync(params string[] args) => TryPlaidCommand.RunAsync(services, args, prompt =>
    {
        prompts.Add(prompt);
        return prompt.StartsWith("Client", StringComparison.Ordinal) ? $" {Keys.ClientId}\n" : Keys.Secret;
    }, TimeSpan.Zero);

    private static string Sent(string id, string date, string amount, string wording, bool pending = false) =>
        $$"""{"transaction_id":"{{id}}","account_id":"A","date":"{{date}}","amount":{{amount}},"name":"Tidy","original_description":"{{wording}}","merchant_name":"Shop","pending":{{(pending ? "true" : "false")}}}""";

    private static string Page(string added, string cursor, bool more = false, string modified = "", string removed = "", string status = "HISTORICAL_UPDATE_COMPLETE") =>
        $$"""{"added":[{{added}}],"modified":[{{modified}}],"removed":[{{removed}}],"next_cursor":"{{cursor}}","has_more":{{(more ? "true" : "false")}},"transactions_update_status":"{{status}}"}""";

    private const string Started = """{"link_token":"link-1","hosted_link_url":"https://secure.plaid.com/hl/1"}""";
    private const string NotDone = """{"link_token":"link-1","link_sessions":[{"link_session_id":"s","finished_at":null}]}""";
    private const string Done = """{"link_sessions":[{"finished_at":"2026-12-28T10:00:00Z","results":{"item_add_results":[{"public_token":"public-1","institution":{"name":"Test Credit Union"}}]}}]}""";
    private const string Accounts = """{"accounts":[{"account_id":"A","name":"Everyday","mask":"1234","type":"depository","subtype":"checking","balances":{"current":100.5}}]}""";

    private const string Access = """{"access_token":"access-1","item_id":"item-1"}""";
    private const string Left = """{"link_sessions":[{"finished_at":"2026-12-28T10:00:00Z","exit":{"error":null}}]}""";

    private static OpenSignIn Open(string linkToken, PlaidKind kind = PlaidKind.Bank, int hoursAgo = 0) => new(linkToken, kind, DateTimeOffset.UtcNow.AddHours(-hoursAgo));

    private FakePlaid Connects() => fake.Says("/link/token/create", Started).Says("/link/token/get", NotDone).Says("/link/token/get", Done)
        .Says("/item/public_token/exchange", Access).Says("/accounts/get", Accounts);

    [Fact]
    public async Task Money_out_and_money_owed_are_negative_and_the_banks_own_wording_is_kept()
    {
        fake.Says("/transactions/sync", Page(Sent("T1", "2026-12-20", "12.34", "POS  SHOP 12") + "," + Sent("T2", "2026-12-21", "-50", "PAY", pending: true), "c1"))
            .Says("/accounts/get", """
                {"accounts":[{"account_id":"A","name":"Checking","mask":"1234","type":"depository","subtype":"checking","balances":{"current":100.5}},
                 {"account_id":"B","name":"HELOC","mask":null,"type":"loan","subtype":"home equity","balances":{"current":900}},
                 {"account_id":"C","name":"Car","type":"loan","subtype":"auto","balances":{"current":null}}]}
                """);
        var update = await Plaid.ReadAsync(Keys, "access-1", null);
        Assert.Equal([new("T1", D("2026-12-20"), -12.34m, "POS  SHOP 12", "Shop", false), new("T2", D("2026-12-21"), 50, "PAY", "Shop", true)], update.Sent.Select(one => one.Transaction));
        Assert.True(update.IsComplete);
        Assert.Equal([new("A", "Checking", "1234", "depository", "checking", 100.5m), new("B", "HELOC", null, "loan", "home equity", -900), new("C", "Car", null, "loan", "auto", null)],
            await Plaid.AccountsAsync(Keys, "access-1"));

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
    public async Task Investments_are_read_to_the_last_one_with_what_plaid_calls_them()
    {
        static string One(string id, string subtype, string amount) => $$"""{"investment_transaction_id":"{{id}}","account_id":"A","date":"2026-12-18","amount":{{amount}},"name":null,"type":"cash","subtype":{{subtype}}}""";
        fake.Says("/investments/transactions/get", $$"""{"investment_transactions":[{{One("1", "\"contribution\"", "-100")}}],"total_investment_transactions":2}""")
            .Says("/investments/transactions/get", $$"""{"investment_transactions":[{{One("2", "null", "null")}}],"total_investment_transactions":2}""");
        var sent = await Plaid.ReadInvestmentsAsync(Keys, "access-1", D("2025-01-01"), D("2026-12-28"));
        Assert.Equal([("1", -100m, "contribution"), ("2", null, "cash")], sent.Select(one => (one.Id, one.Amount, one.Kind)));
        Assert.Equal([0, 1], fake.Asked.Select(one => (int)one.Body["options"]!["offset"]!));
    }

    [Theory]
    [InlineData("http://production.plaid.com")]
    [InlineData("https://plaid.com.example.com")]
    [InlineData("https://notplaid.com")]
    public void Keys_only_ever_go_to_plaid(string address) => Assert.Throws<InvalidOperationException>(() =>
        new Plaid(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Plaid:Address"] = address }).Build(), fake));

    [Fact]
    public async Task A_page_to_sign_in_on_that_is_not_plaids_is_refused()
    {
        fake.Says("/link/token/create", """{"link_token":"link-1","hosted_link_url":"https://example.com/hl/1"}""");
        await Assert.ThrowsAsync<BankProblem>(() => Plaid.StartAsync(Keys, PlaidKind.Bank));
    }

    [Fact]
    public async Task Connecting_asks_for_two_years_and_keeps_the_way_in_encrypted()
    {
        Connects().Says("/transactions/sync", Page("", "", status: "NOT_READY")).Says("/transactions/sync", Page(Sent("T1", "2026-12-20", "1", "ONE"), "c1"));
        Assert.Equal(0, await RunAsync("bank"));

        var tryout = Kept.Read()!;
        Assert.Equal(Keys, tryout.Keys);
        Assert.Empty(tryout.SignIns);
        Assert.Equal(new("access-1", "item-1", "Test Credit Union", PlaidKind.Bank), Assert.Single(tryout.Banks));
        var create = fake.Asked[0].Body;
        Assert.Equal(730, (int)create["transactions"]!["days_requested"]!);
        Assert.Equal("transactions", (string?)Assert.Single(create["products"]!.AsArray()));
        var file = Path.Combine(folder, "plaid-tryout.key");
        Assert.DoesNotContain("access-1", await File.ReadAllTextAsync(file));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));

        // Reading again needs neither the keys nor another connection.
        prompts.Clear();
        Assert.Equal(0, await RunAsync("check"));
        Assert.Empty(prompts);
        Assert.Single(fake.Asked, one => one.Path == "/link/token/create");
    }

    [Fact]
    public async Task Keys_that_do_not_work_are_not_kept()
    {
        fake.Refuses("/link/token/create", "INVALID_API_KEYS", "INVALID_INPUT");
        Assert.Equal(1, await RunAsync("bank"));
        Assert.Null(Kept.Read());
    }

    [Fact]
    public async Task Changing_the_keys_keeps_what_is_connected()
    {
        Kept.Save(new(new("old", "old"), [new("access-1", "item-1", "Test Credit Union", PlaidKind.Bank)], []));
        Assert.Equal(0, await RunAsync("keys"));
        Assert.Equal(Keys, Kept.Read()!.Keys);
        Assert.Single(Kept.Read()!.Banks);
    }

    [Fact]
    public async Task A_sign_in_finished_after_it_stopped_waiting_is_picked_up()
    {
        Kept.Save(new(Keys, [], [Open("link-1")]));
        fake.Says("/link/token/get", Done).Says("/item/public_token/exchange", Access)
            .Says("/accounts/get", Accounts).Says("/transactions/sync", Page("", "c1"));
        Assert.Equal(0, await RunAsync("check"));
        Assert.Equal("access-1", Assert.Single(Kept.Read()!.Banks).AccessToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_page_someone_left_or_that_is_gone_does_not_get_in_the_way_of_a_new_one(bool isGone)
    {
        Kept.Save(new(Keys, [], [Open("link-0")]));
        if (isGone) fake.Refuses("/link/token/get", "INVALID_LINK_TOKEN", "INVALID_INPUT");
        else fake.Says("/link/token/get", Left);
        Connects().Says("/transactions/sync", Page("", "c1"));
        Assert.Equal(0, await RunAsync("bank"));
        Assert.Single(Kept.Read()!.Banks);
    }

    [Fact]
    public async Task A_short_outage_while_waiting_does_not_lose_the_connection()
    {
        fake.Says("/link/token/create", Started).Says("/link/token/get", "<html>", HttpStatusCode.BadGateway).Refuses("/link/token/get", "RATE_LIMIT", "RATE_LIMIT_EXCEEDED")
            .Says("/link/token/get", Done).Says("/item/public_token/exchange", Access).Says("/accounts/get", Accounts).Says("/transactions/sync", Page("", "c1"));
        Assert.Equal(0, await RunAsync("bank"));
        Assert.Single(Kept.Read()!.Banks);
    }

    [Fact]
    public async Task A_sign_in_is_only_forgotten_when_plaid_says_the_page_is_gone()
    {
        Kept.Save(new(Keys, [], [Open("link-1")]));
        fake.Refuses("/link/token/get", "INVALID_API_KEYS", "INVALID_INPUT").Says("/link/token/get", Done).Says("/item/public_token/exchange", Access)
            .Says("/accounts/get", Accounts).Says("/transactions/sync", Page("", "c1"));
        Assert.Equal(1, await RunAsync("check"));
        Assert.Single(Kept.Read()!.SignIns);
        Assert.Equal(0, await RunAsync("check"));
        Assert.Empty(Kept.Read()!.SignIns);
        Assert.Single(Kept.Read()!.Banks);
    }

    [Fact]
    public async Task Finishing_on_an_earlier_page_counts_and_makes_no_new_page()
    {
        Kept.Save(new(Keys, [], [Open("link-0"), Open("link-1", PlaidKind.Investments)]));
        fake.Says("/link/token/get", NotDone).Says("/link/token/get", Done).Says("/item/public_token/exchange", Access)
            .Says("/accounts/get", Accounts).Says("/investments/transactions/get", """{"investment_transactions":[],"total_investment_transactions":0}""");
        Assert.Equal(0, await RunAsync("bank"));
        Assert.DoesNotContain(fake.Asked, one => one.Path == "/link/token/create");
        Assert.Equal(PlaidKind.Investments, Assert.Single(Kept.Read()!.Banks).Kind);
        Assert.Equal("link-0", Assert.Single(Kept.Read()!.SignIns).LinkToken);
    }

    [Fact]
    public async Task A_page_someone_left_is_checked_again_until_plaid_forgets_it()
    {
        fake.Says("/link/token/create", Started).Says("/link/token/get", Left);
        Assert.Equal(1, await RunAsync("bank"));
        Assert.Single(Kept.Read()!.SignIns);
        Kept.Save(new(Keys, [], [Open("link-1", hoursAgo: 8)]));
        Assert.Equal(1, await RunAsync("check"));
        Assert.Empty(Kept.Read()!.SignIns);
    }

    [Fact]
    public async Task The_same_connection_is_never_kept_twice()
    {
        Kept.Save(new(Keys, [new("access-0", "item-1", "Test Credit Union", PlaidKind.Bank)], [Open("link-1")]));
        fake.Says("/link/token/get", Done).Says("/item/public_token/exchange", Access).Says("/accounts/get", Accounts).Says("/transactions/sync", Page("", "c1"));
        Assert.Equal(0, await RunAsync("check"));
        Assert.Equal("access-1", Assert.Single(Kept.Read()!.Banks).AccessToken);
    }

    [Fact]
    public async Task Only_one_can_run_at_a_time()
    {
        using (Kept.Lock()) Assert.Equal(1, await RunAsync("keys"));
        Assert.Null(Kept.Read());
        Assert.Equal(0, await RunAsync("keys"));
    }

    [Fact]
    public async Task Finding_a_bank_keeps_the_keys_and_connects_nothing()
    {
        fake.Says("/institutions/search", """{"institutions":[{"name":"Test Credit Union","products":["auth","transactions"],"connection_availability":"SUPPORTED"}]}""");
        Assert.Equal(0, await RunAsync("find", "Test", "Credit"));
        Assert.Equal("Test Credit", (string?)Assert.Single(fake.Asked).Body["query"]);
        Assert.Equal(Keys, Kept.Read()!.Keys);
        Assert.Empty(Kept.Read()!.Banks);
    }

    [Fact]
    public async Task Investment_history_that_is_still_loading_is_waited_for()
    {
        Kept.Save(new(Keys, [new("access-1", "item-1", "Funds", PlaidKind.Investments)], []));
        static string Moves(string date) => $$"""{"investment_transactions":[{"investment_transaction_id":"1","account_id":"A","date":"{{date}}","amount":-1,"subtype":"contribution"}],"total_investment_transactions":1}""";
        fake.Refuses("/investments/transactions/get", "PRODUCT_NOT_READY", "ITEM_ERROR").Says("/investments/transactions/get", Moves($"{DateTime.UtcNow.AddDays(-3):yyyy-MM-dd}"))
            .Says("/investments/transactions/get", Moves($"{DateTime.UtcNow.AddDays(-300):yyyy-MM-dd}")).Says("/accounts/get", Accounts);
        Assert.Equal(0, await RunAsync("check"));
        Assert.Equal(3, fake.Asked.Count(one => one.Path == "/investments/transactions/get"));
    }

    [Fact]
    public void What_can_be_shared_has_no_names_numbers_or_amounts()
    {
        var account = new PlaidAccount("A", "PAT DOE 401K ...1234", "1234", "investment", "401k", 5000);
        Assert.Equal([
            "401k (investment): has a balance",
            "  4 transactions from Jan 2, 2026 to Dec 18, 2026.",
            "  contribution: 1 above zero, 1 below, 0 zero, 1 without an amount",
            "  fee: 0 above zero, 0 below, 1 zero, 0 without an amount",
        ], TryPlaidCommand.Describe(account, [], [
            new("A", "1", D("2026-12-18"), 100, "PAT", "contribution"), new("A", "2", D("2026-01-02"), -100, "PAT", "contribution"),
            new("A", "3", D("2026-06-02"), null, "PAT", "contribution"), new("A", "4", D("2026-06-03"), 0, "PAT", "fee")]));
        Assert.Equal(["auto (loan): no balance", "  No transactions."], TryPlaidCommand.Describe(new("B", "Car", null, "loan", "auto", null), [], []));
        Assert.Equal(["checking (depository): has a balance", "  2 transactions from Dec 1, 2026 to Dec 2, 2026, 1 of them pending."],
            TryPlaidCommand.Describe(new("C", "Everyday", "1234", "depository", "checking", 1), [new("1", D("2026-12-01"), -1, "SHOP", null, false), new("2", D("2026-12-02"), -1, "SHOP", null, true)], []));
    }
}
