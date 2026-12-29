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

    private FakePlaid Connects() => fake.Says("/link/token/create", Started).Says("/link/token/get", NotDone).Says("/link/token/get", Done)
        .Says("/item/public_token/exchange", """{"access_token":"access-1"}""").Says("/accounts/get", Accounts);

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
        static string One(string id, string subtype) => $$"""{"investment_transaction_id":"{{id}}","account_id":"A","date":"2026-12-18","amount":-100,"name":null,"type":"cash","subtype":{{subtype}}}""";
        fake.Says("/investments/transactions/get", $$"""{"investment_transactions":[{{One("1", "\"contribution\"")}}],"total_investment_transactions":2}""")
            .Says("/investments/transactions/get", $$"""{"investment_transactions":[{{One("2", "null")}}],"total_investment_transactions":2}""");
        var sent = await Plaid.ReadInvestmentsAsync(Keys, "access-1", D("2025-01-01"), D("2026-12-28"));
        Assert.Equal([("1", 100m, "contribution"), ("2", 100m, "cash")], sent.Select(one => (one.Transaction.Id, one.Transaction.Amount, one.Kind!)));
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
        Assert.Equal((Keys, null), (tryout.Keys, tryout.LinkToken));
        Assert.Equal(new("access-1", "Test Credit Union", PlaidKind.Bank), Assert.Single(tryout.Banks));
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
        Kept.Save(new(new("old", "old"), [new("access-1", "Test Credit Union", PlaidKind.Bank)]));
        Assert.Equal(0, await RunAsync("keys"));
        Assert.Equal(Keys, Kept.Read()!.Keys);
        Assert.Single(Kept.Read()!.Banks);
    }

    [Fact]
    public async Task A_sign_in_finished_after_it_stopped_waiting_is_picked_up()
    {
        Kept.Save(new(Keys, [], "link-1"));
        fake.Says("/link/token/get", Done).Says("/item/public_token/exchange", """{"access_token":"access-1"}""")
            .Says("/accounts/get", Accounts).Says("/transactions/sync", Page("", "c1"));
        Assert.Equal(0, await RunAsync("check"));
        Assert.Equal("access-1", Assert.Single(Kept.Read()!.Banks).AccessToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_page_someone_left_or_that_is_gone_does_not_get_in_the_way_of_a_new_one(bool isGone)
    {
        Kept.Save(new(Keys, [], "link-0"));
        if (isGone) fake.Refuses("/link/token/get", "INVALID_LINK_TOKEN", "INVALID_INPUT");
        else fake.Says("/link/token/get", """{"link_sessions":[{"finished_at":"2026-12-28T10:00:00Z","exit":{"error":null}}]}""");
        Connects().Says("/transactions/sync", Page("", "c1"));
        Assert.Equal(0, await RunAsync("bank"));
        Assert.Single(Kept.Read()!.Banks);
    }

    [Fact]
    public async Task A_short_outage_while_waiting_does_not_lose_the_connection()
    {
        fake.Says("/link/token/create", Started).Says("/link/token/get", "<html>", HttpStatusCode.BadGateway).Refuses("/link/token/get", "RATE_LIMIT", "RATE_LIMIT_EXCEEDED")
            .Says("/link/token/get", Done).Says("/item/public_token/exchange", """{"access_token":"access-1"}""").Says("/accounts/get", Accounts).Says("/transactions/sync", Page("", "c1"));
        Assert.Equal(0, await RunAsync("bank"));
        Assert.Single(Kept.Read()!.Banks);
    }

    // Comparing

    private static BankTransaction Had(int id, string date, decimal amount, string wording, BankAccount? account = null) =>
        new() { Id = id, ExternalId = $"S{id}", Date = D(date), Amount = amount, Description = wording, BankAccount = account!, BankAccountId = account?.Id ?? 0 };

    private static BankFeedTransaction New(string id, string date, decimal amount, string wording, bool pending = false) => new(id, D(date), amount, wording, null, pending);

    [Fact]
    public void Histories_pair_by_amount_and_day_and_look_alikes_stay_apart()
    {
        var pairs = HistoryMatch.Pair(
            [Had(1, "2026-12-20", -20, "MARKET"), Had(2, "2026-12-20", -20, "MARKET"), Had(3, "2026-12-10", -5, "KIOSK"), Had(4, "2026-12-01", -7, "FAR"), Had(5, "2026-12-05", 9, "IN")],
            [New("a", "2026-12-21", -20, "Market"), New("b", "2026-12-20", -20, "other words"), New("c", "2026-12-22", -20, "MARKET"),
             New("d", "2026-12-13", -5, "Kiosk"), New("e", "2026-12-05", -7, "FAR"), New("f", "2026-12-05", -9, "IN"), New("g", "2026-12-05", 9, "IN", pending: true)]);
        // The one on the same day goes first, a third look-alike is left over, and money in is never money out.
        Assert.Equal([("S1", "b"), ("S2", "a"), ("S3", "d")], pairs.Select(pair => (pair.Had.ExternalId, pair.Sent.Id)).Order());
    }

    [Fact]
    public void The_comparison_counts_what_is_in_both_and_which_rules_still_fit_without_naming_anyone()
    {
        var bank = new BankAccount { Id = 7, ExternalId = "S", Name = "Everyday (XXXX1234)", Balance = 100, AccountId = Checking };
        var ours = Account(Checking, 100, "2026-12-28");
        (ours.BankAccount, bank.Account) = (bank, ours);
        var data = new SpendingData
        {
            Accounts = [ours],
            Bank = [Had(1, "2026-12-10", -20, "POS MARKET", bank), Had(2, "2026-12-12", -5, "POS KIOSK", bank), Had(3, "2026-12-14", -6, "ONLY OURS", bank)],
            Rules = [new() { Name = "Market", Contains = "MARKET" }, new() { Name = "Kiosk", Contains = "POS KIOSK" }, new() { Name = "Unused", Contains = "NOTHING" }],
        };
        var lines = TryPlaidCommand.Describe(new("A", "Everyday", "1234", "depository", "checking", 100),
            [new("A", New("a", "2026-12-10", -20, "POS MARKET")), new("A", New("b", "2026-12-13", -5, "Kiosk")), new("A", New("c", "2026-12-14", -99, "NEW")), new("A", New("d", "2026-01-02", -1, "OLD"))], data).ToList();
        Assert.Equal([
            "Everyday ending in 1234 (depository, checking)",
            "  4 transactions back to Jan 2, 2026.",
            "  Looks like Account 1 in the app. Same balance.",
            "  From Dec 10 to Dec 14, 2026: 2 are in both, 1 only in the app, 1 only from Plaid.",
            "  1 of those have the same day, and 1 the same wording.",
            "  1 of 2 rules used here still fit what Plaid writes.",
        ], lines);
    }
}
