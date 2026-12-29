using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomeBudget.Bank;

/// <summary>What Plaid knows this app by. Together with an access token it can read a bank.</summary>
public record PlaidKeys(string ClientId, string Secret);

/// <summary>Plaid keeps these apart: a bank's transactions don't include what happens in a 401k, and the other way around.</summary>
public enum PlaidKind { Bank, Investments }

/// <param name="Type">Such as "depository" or "loan".</param>
/// <param name="Subtype">Such as "checking", "home equity" or "401k".</param>
/// <param name="LastDigits">Two to four characters. Two accounts can have the same.</param>
/// <param name="Balance">Money owed is negative. Null if the bank didn't say.</param>
public record PlaidAccount(string Id, string Name, string? LastDigits, string Type, string? Subtype, decimal? Balance);

public record PlaidTransaction(string AccountId, BankFeedTransaction Transaction);

/// <summary>Something that happened in an investment account.</summary>
/// <param name="Amount">Plaid's own sign: above zero when cash was spent, also when a contribution bought a fund right away. Null if the bank didn't say.</param>
/// <param name="Kind">What Plaid says it was, such as "contribution".</param>
public record PlaidInvestment(string AccountId, string Id, DateOnly Date, decimal? Amount, string Name, string Kind);

/// <summary>A bank Plaid knows.</summary>
/// <param name="Products">What Plaid can read there, such as "transactions".</param>
/// <param name="CanConnect">False if Plaid only still reads it for people who connected it before.</param>
public record PlaidBank(string Name, IReadOnlyList<string> Products, bool CanConnect);

/// <summary>What changed since a cursor. Without one it's everything.</summary>
/// <param name="IsComplete">False while Plaid is still collecting the first history from the bank.</param>
public record PlaidUpdate(IReadOnlyList<PlaidTransaction> Sent, IReadOnlyList<string> Removed, string Cursor, bool IsComplete);

/// <summary>A bank someone signed in to. The public token is traded for the lasting one, within 30 minutes.</summary>
public record PlaidLinked(string PublicToken, string? Institution);

/// <param name="ItemId">Plaid's own name for the connection. It stays the same, and says nothing about the bank.</param>
public record PlaidAccess(string Token, string ItemId);

/// <param name="IsOver">Whether someone is done on Plaid's page, even if they left without connecting anything.</param>
public record PlaidSignIn(IReadOnlyList<PlaidLinked> Linked, bool IsOver, string? Problem);

/// <summary>Plaid understood the question and refused it, so asking the same again won't help.</summary>
public class PlaidRefusal(string code, string message) : BankProblem(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Plaid (https://plaid.com/docs/api). People sign in to their bank on Plaid's own page, and this app gets an access
/// token for it. Neither that nor the keys ever go into a message or a log.
/// </summary>
public sealed class Plaid : IDisposable
{
    /// <summary>The most Plaid has. It can't be raised later without connecting the bank again, and a trial only has 10 connections.</summary>
    private const int DaysOfHistory = 730;

    private readonly HttpClient http;

    public Plaid(IConfiguration config) : this(config, new SocketsHttpHandler { AllowAutoRedirect = false }) { }

    public Plaid(IConfiguration config, HttpMessageHandler handler)
    {
        var address = new Uri(config.GetValue("Plaid:Address", "https://production.plaid.com")!);
        if (address.Scheme != Uri.UriSchemeHttps || !address.Host.EndsWith(".plaid.com", StringComparison.Ordinal))
            throw new InvalidOperationException("Plaid:Address has to be one of Plaid's own, such as https://production.plaid.com.");
        http = new HttpClient(handler) { BaseAddress = address, Timeout = TimeSpan.FromMinutes(3), MaxResponseContentBufferSize = 50_000_000 };
        IsTest = address.Host.StartsWith("sandbox.", StringComparison.Ordinal);
    }

    /// <summary>Whether this is Plaid's sandbox, which only has made-up banks.</summary>
    public bool IsTest { get; }

    public void Dispose() => http.Dispose();

    /// <summary>Banks with a name like this one. Asking doesn't use up a connection.</summary>
    public Task<IReadOnlyList<PlaidBank>> FindAsync(PlaidKeys keys, string name, CancellationToken stop = default) =>
        AskAsync(keys, "/institutions/search", new JsonObject { ["query"] = name, ["products"] = null, ["country_codes"] = new JsonArray("US") },
            answer => (IReadOnlyList<PlaidBank>)[.. List(answer, "institutions").Select(bank => new PlaidBank(Text(bank, "name", 100) ?? "No name",
                [.. List(bank, "products").Select(product => product.GetString()).OfType<string>()], Text(bank, "connection_availability") != "NOT_SUPPORTED"))], stop);

    /// <summary>Makes a page on Plaid's site where someone can sign in to a bank. It works for 30 minutes.</summary>
    public async Task<(string LinkToken, string Page)> StartAsync(PlaidKeys keys, PlaidKind kind, CancellationToken stop = default)
    {
        var ask = new JsonObject
        {
            ["client_name"] = "Home Budget", ["language"] = "en", ["country_codes"] = new JsonArray("US"),
            ["user"] = new JsonObject { ["client_user_id"] = "household" },
            ["hosted_link"] = new JsonObject(),
            ["products"] = new JsonArray(kind == PlaidKind.Bank ? "transactions" : "investments"),
        };
        if (kind == PlaidKind.Bank) ask["transactions"] = new JsonObject { ["days_requested"] = DaysOfHistory };
        return await AskAsync(keys, "/link/token/create", ask, answer => (answer.GetProperty("link_token").GetString()!, PageOf(answer)), stop);
    }

    /// <summary>What came of that page so far. Plaid remembers it for six hours.</summary>
    public Task<PlaidSignIn> SeeAsync(PlaidKeys keys, string linkToken, CancellationToken stop = default) =>
        AskAsync(keys, "/link/token/get", new JsonObject { ["link_token"] = linkToken }, answer =>
        {
            var sessions = List(answer, "link_sessions").ToList();
            var linked = sessions.SelectMany(LinkedIn).DistinctBy(one => one.PublicToken).ToList();
            var problem = sessions.Select(session => Part(session, "exit") is { } exit ? Part(exit, "error") : null)
                .OfType<JsonElement>().Select(Explain).LastOrDefault();
            return new PlaidSignIn(linked, linked.Count > 0 || sessions.Count > 0 && sessions.All(session => Text(session, "finished_at") is not null), problem);
        }, stop);

    /// <summary>Trades what the sign-in gave for the access token, which works until someone disconnects.</summary>
    public Task<PlaidAccess> ExchangeAsync(PlaidKeys keys, string publicToken, CancellationToken stop = default) =>
        AskAsync(keys, "/item/public_token/exchange", new JsonObject { ["public_token"] = publicToken }, 
            answer => new PlaidAccess(answer.GetProperty("access_token").GetString()!, answer.GetProperty("item_id").GetString()!), stop);

    /// <summary>Every account someone shared, also the ones without transactions.</summary>
    public Task<IReadOnlyList<PlaidAccount>> AccountsAsync(PlaidKeys keys, string accessToken, CancellationToken stop = default) =>
        AskAsync(keys, "/accounts/get", new JsonObject { ["access_token"] = accessToken },
            answer => (IReadOnlyList<PlaidAccount>)[.. List(answer, "accounts").Select(ReadAccount)], stop);

    /// <summary>What changed since a cursor, all of it.</summary>
    public async Task<PlaidUpdate> ReadAsync(PlaidKeys keys, string accessToken, string? cursor, CancellationToken stop = default)
    {
        for (var tries = 1; ; tries++)
        {
            try
            {
                return await ReadPagesAsync(keys, accessToken, cursor, stop);
            }
            // The pages have to be read again from the first one, or something would be missed.
            catch (PlaidRefusal problem) when (problem.Code == "TRANSACTIONS_SYNC_MUTATION_DURING_PAGINATION" && tries < 3) { }
        }
    }

    private async Task<PlaidUpdate> ReadPagesAsync(PlaidKeys keys, string accessToken, string? cursor, CancellationToken stop)
    {
        var (sent, removed, isComplete) = (new Dictionary<string, PlaidTransaction>(), new List<string>(), false);
        for (var isMore = true; isMore;)
        {
            var ask = new JsonObject
            {
                ["access_token"] = accessToken, ["count"] = 500,
                ["options"] = new JsonObject { ["include_original_description"] = true },
            };
            if (!string.IsNullOrEmpty(cursor)) ask["cursor"] = cursor;
            (cursor, isMore) = await AskAsync(keys, "/transactions/sync", ask, answer =>
            {
                foreach (var one in List(answer, "added").Concat(List(answer, "modified")).Select(ReadTransaction)) sent[one.Transaction.Id] = one;
                foreach (var id in List(answer, "removed").Select(gone => gone.GetProperty("transaction_id").GetString()!))
                {
                    sent.Remove(id);
                    removed.Add(id);
                }
                isComplete = Text(answer, "transactions_update_status") == "HISTORICAL_UPDATE_COMPLETE";
                return (answer.GetProperty("next_cursor").GetString()!, answer.GetProperty("has_more").GetBoolean());
            }, stop);
        }
        return new([.. sent.Values], removed, cursor ?? "", isComplete);
    }

    /// <summary>What happened in investment accounts, from start through end. Plaid goes back two years, but can start with only the last month.</summary>
    public async Task<IReadOnlyList<PlaidInvestment>> ReadInvestmentsAsync(PlaidKeys keys, string accessToken, DateOnly start, DateOnly end, CancellationToken stop = default)
    {
        var sent = new List<PlaidInvestment>();
        for (var total = 1; sent.Count < total;)
        {
            var ask = new JsonObject
            {
                ["access_token"] = accessToken, ["start_date"] = Day(start), ["end_date"] = Day(end),
                ["options"] = new JsonObject { ["count"] = 500, ["offset"] = sent.Count },
            };
            var (page, all) = await AskAsync(keys, "/investments/transactions/get", ask, answer =>
                (List(answer, "investment_transactions").Select(ReadInvestment).ToList(), answer.GetProperty("total_investment_transactions").GetInt32()), stop);
            if (page.Count == 0) break;
            sent.AddRange(page);
            total = all;
        }
        return sent;
    }

    private static PlaidAccount ReadAccount(JsonElement account)
    {
        var type = Text(account, "type") ?? "other";
        var balance = Part(account, "balances") is { } balances ? Number(balances, "current") : null;
        return new(account.GetProperty("account_id").GetString()!, Text(account, "name", 200) ?? "Account", Text(account, "mask", 10), type, Text(account, "subtype"),
            // Plaid counts what is owed as positive.
            type is "loan" or "credit" ? -balance : balance);
    }

    private static PlaidTransaction ReadTransaction(JsonElement transaction) => new(transaction.GetProperty("account_id").GetString()!, new(
        transaction.GetProperty("transaction_id").GetString()!, Day(transaction),
        // Plaid counts money going out as positive.
        -transaction.GetProperty("amount").GetDecimal(),
        // The bank's own wording is what rules look for. Plaid's name is already tidied.
        Text(transaction, "original_description", 500) ?? Text(transaction, "name", 500) ?? "No description",
        Text(transaction, "merchant_name", 200), transaction.GetProperty("pending").GetBoolean()));

    private static PlaidInvestment ReadInvestment(JsonElement transaction) => new(transaction.GetProperty("account_id").GetString()!,
        transaction.GetProperty("investment_transaction_id").GetString()!, Day(transaction), Number(transaction, "amount"),
        Text(transaction, "name", 500) ?? "No description", Text(transaction, "subtype") ?? Text(transaction, "type") ?? "unknown");

    private static IEnumerable<PlaidLinked> LinkedIn(JsonElement session)
    {
        static PlaidLinked Read(JsonElement from, JsonElement? about) =>
            new(from.GetProperty("public_token").GetString()!, about is { } found && Part(found, "institution") is { } bank ? Text(bank, "name", 100) : null);

        var added = Part(session, "results") is { } results ? List(results, "item_add_results").Select(one => Read(one, one)).ToList() : [];
        // Some older Plaid teams still get the answer in this older place.
        return added.Count == 0 && Part(session, "on_success") is { } success ? [Read(success, Part(success, "metadata"))] : added;
    }

    private static string PageOf(JsonElement answer) =>
        Uri.TryCreate(Text(answer, "hosted_link_url"), UriKind.Absolute, out var page) && page.Scheme == Uri.UriSchemeHttps
            && page.Host.EndsWith(".plaid.com", StringComparison.Ordinal)
                ? page.AbsoluteUri : throw new BankProblem("Plaid didn't send a page to sign in on.");

    private async Task<T> AskAsync<T>(PlaidKeys keys, string path, JsonObject ask, Func<JsonElement, T> read, CancellationToken stop)
    {
        string body;
        bool isFine;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(ask) };
            request.Headers.Add("PLAID-CLIENT-ID", keys.ClientId);
            request.Headers.Add("PLAID-SECRET", keys.Secret);
            using var response = await http.SendAsync(request, stop);
            (body, isFine) = (await response.Content.ReadAsStringAsync(stop), response.IsSuccessStatusCode);
        }
        catch (Exception problem) when (problem is HttpRequestException or TaskCanceledException && !stop.IsCancellationRequested)
        {
            throw new BankProblem("Plaid couldn't be reached. Try again in a few minutes.");
        }

        try
        {
            using var json = JsonDocument.Parse(body);
            if (isFine) return read(json.RootElement);
            var code = Text(json.RootElement, "error_code");
            throw code is null or "INTERNAL_SERVER_ERROR" or "PLANNED_MAINTENANCE" || Text(json.RootElement, "error_type") == "RATE_LIMIT_EXCEEDED"
                ? new BankProblem("Plaid had a problem. Try again in a few minutes.") : new PlaidRefusal(code, Explain(json.RootElement));
        }
        catch (Exception problem) when (problem is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        {
            // The parser's own message can quote what the bank sent.
            throw new BankProblem(isFine ? "Plaid sent something this app couldn't read." : "Plaid had a problem. Try again in a few minutes.");
        }
    }

    private static string Explain(JsonElement error) => Text(error, "error_code") switch
    {
        "INVALID_API_KEYS" => "Plaid doesn't accept these keys. Copy the client ID and the Production secret again.",
        "ITEM_LOGIN_REQUIRED" => "The bank wants someone to sign in again.",
        "INVALID_PUBLIC_TOKEN" => "Plaid no longer hands over this connection, because it only does that for 30 minutes after the sign-in. It has to be connected again.",
        "PRODUCT_NOT_READY" => "Plaid is still collecting this from the bank. Try again in a few minutes.",
        var code => $"Plaid said: {Text(error, "display_message", 300) ?? Text(error, "error_message", 300) ?? "something went wrong"} ({code ?? "no code"})",
    };

    private static IEnumerable<JsonElement> List(JsonElement from, string name) =>
        from.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];

    private static JsonElement? Part(JsonElement from, string name) =>
        from.TryGetProperty(name, out var part) && part.ValueKind == JsonValueKind.Object ? part : null;

    private static decimal? Number(JsonElement from, string name) =>
        from.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDecimal() : null;

    private static string? Text(JsonElement from, string name, int most = 200)
    {
        if (!from.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        // Wide gaps are kept, because they show where a name ends.
        var text = string.Concat(value.GetString()!.Select(letter => char.IsWhiteSpace(letter) || char.IsControl(letter) ? ' ' : letter)).Trim();
        return text.Length == 0 ? null : text.Length > most ? text[..most] : text;
    }

    private static DateOnly Day(JsonElement from) => DateOnly.ParseExact(from.GetProperty("date").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
