using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeBudget.Data;

namespace HomeBudget.Bank;

/// <summary>What Plaid knows this app by. Together with an access token it can read a bank.</summary>
/// <param name="IsPractice">Plaid's sandbox, which only has made-up banks. Its secret is another one.</param>
public record PlaidKeys(string ClientId, string Secret, bool IsPractice = false);

/// <param name="LastDigits">Two to four characters. Two accounts can have the same.</param>
/// <param name="Balance">Money owed is negative. Null if the bank didn't say.</param>
public record PlaidAccount(string Id, string Name, string? LastDigits, string Type, string? Subtype, decimal? Balance)
{
    /// <summary>What happens in one of these has to be asked for in another way.</summary>
    public bool IsInvestment => Type is "investment" or "brokerage";

    public AccountType Kind => (Type, Subtype) switch
    {
        (_, "hsa") => AccountType.HealthSavings,
        ("credit", _) => AccountType.CreditCard,
        ("loan", "home equity" or "line of credit" or "commercial line of credit" or "overdraft") => AccountType.LineOfCredit,
        ("loan", _) => AccountType.Loan,
        ("investment" or "brokerage", { } plan) when Retirement.Any(word => plan.Contains(word, StringComparison.OrdinalIgnoreCase)) => AccountType.Retirement,
        ("investment" or "brokerage", _) => AccountType.Investment,
        (_, "savings" or "cd" or "money market") => AccountType.Savings,
        _ => AccountType.Checking,
    };

    private static readonly string[] Retirement = ["401", "403", "457", "ira", "roth", "retirement", "pension", "keogh", "sarsep", "thrift savings", "profit sharing"];
}

public record PlaidTransaction(string AccountId, BankFeedTransaction Transaction);

/// <summary>What changed since a cursor. Without one it's everything.</summary>
/// <param name="IsComplete">False while Plaid is still collecting the first history from the bank.</param>
public record PlaidUpdate(IReadOnlyList<PlaidTransaction> Sent, IReadOnlyList<string> Removed, string Cursor, bool IsComplete);

/// <param name="Error">Plaid's code for what is wrong with the connection. Null if it works.</param>
/// <param name="LastUpdate">When Plaid last got through to the bank.</param>
/// <param name="Ends">When the bank stops letting Plaid in, unless someone signs in again.</param>
public record PlaidItem(string? Error, DateTimeOffset? LastUpdate, DateTimeOffset? Ends);

/// <summary>A bank someone signed in to. The public token is traded for the lasting one, within 30 minutes.</summary>
public record PlaidLinked(string PublicToken, string? Bank);

/// <param name="ItemId">Plaid's own name for the connection. It stays the same, and says nothing about the bank.</param>
public record PlaidAccess(string Token, string ItemId);

/// <param name="IsFinished">Whether someone got to the end on Plaid's page.</param>
/// <param name="IsLeft">Whether someone left it before that. They can still go back to it.</param>
/// <param name="Problem">Why it didn't work, if Plaid said.</param>
public record PlaidSession(IReadOnlyList<PlaidLinked> Linked, bool IsFinished, bool IsLeft, string? Problem);

/// <summary>Plaid understood the question and refused it, so asking the same again won't help.</summary>
public class PlaidRefusal(string code) : BankProblem(Plaid.Explain(code))
{
    public string Code { get; } = code;

    public bool NeedsSignIn => Plaid.NeedsSignIn(Code);
}

/// <summary>
/// Plaid (https://plaid.com/docs/api). People sign in to their bank on Plaid's own page, and this app gets an access
/// token for it. Neither that nor the keys, the page's address or Plaid's own words ever go into a message or a log.
/// </summary>
public sealed class Plaid : IDisposable
{
    /// <summary>The most Plaid has. It can't be raised later without connecting the bank again, and a trial only has 10 connections.</summary>
    private const int DaysOfHistory = 730;

    private static readonly Uri Real = new("https://production.plaid.com"), Practice = new("https://sandbox.plaid.com");

    private readonly HttpClient http;

    public Plaid() : this(new SocketsHttpHandler { AllowAutoRedirect = false }) { }

    public Plaid(HttpMessageHandler handler) =>
        http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3), MaxResponseContentBufferSize = 50_000_000 };

    public void Dispose() => http.Dispose();

    /// <summary>Asks something small that costs nothing, to find out if the keys work.</summary>
    public Task CheckAsync(PlaidKeys keys, CancellationToken stop = default) =>
        AskAsync(keys, "/institutions/search", new JsonObject { ["query"] = "bank", ["products"] = null, ["country_codes"] = new JsonArray("US") }, _ => true, stop);

    /// <summary>Makes a page on Plaid's site where someone can sign in to a bank. It works for 30 minutes.</summary>
    /// <param name="investments">Plaid only lists banks that can do what is asked for, and a 401k has no ordinary transactions.</param>
    public Task<(string LinkToken, string Page)> StartAsync(PlaidKeys keys, bool investments, CancellationToken stop = default)
    {
        var ask = NewPage();
        ask["products"] = new JsonArray(investments ? "investments" : "transactions");
        // One connection is enough for a bank that has both.
        ask["additional_consented_products"] = new JsonArray(investments ? "transactions" : "investments");
        if (!investments) ask["transactions"] = new JsonObject { ["days_requested"] = DaysOfHistory };
        return PageAsync(keys, ask, stop);
    }

    /// <summary>Makes a page to sign in again or share more accounts. It keeps the connection, so it doesn't use up another.</summary>
    public Task<(string LinkToken, string Page)> RepairAsync(PlaidKeys keys, string accessToken, CancellationToken stop = default)
    {
        var ask = NewPage();
        ask["access_token"] = accessToken;
        ask["update"] = new JsonObject { ["account_selection_enabled"] = true };
        return PageAsync(keys, ask, stop);
    }

    private static JsonObject NewPage() => new()
    {
        ["client_name"] = "Home Budget", ["language"] = "en", ["country_codes"] = new JsonArray("US"),
        ["user"] = new JsonObject { ["client_user_id"] = "household" }, ["hosted_link"] = new JsonObject(),
    };

    private Task<(string, string)> PageAsync(PlaidKeys keys, JsonObject ask, CancellationToken stop) =>
        AskAsync(keys, "/link/token/create", ask, answer => (answer.GetProperty("link_token").GetString()!, PageOf(answer)), stop);

    /// <summary>What came of that page so far. Plaid remembers it for six hours.</summary>
    public Task<PlaidSession> SeeAsync(PlaidKeys keys, string linkToken, CancellationToken stop = default) =>
        AskAsync(keys, "/link/token/get", new JsonObject { ["link_token"] = linkToken }, answer =>
        {
            var sessions = List(answer, "link_sessions").ToList();
            var over = sessions.Where(session => Text(session, "finished_at") is not null).ToList();
            var exits = sessions.Select(session => Part(session, "exit") ?? Part(session, "on_exit")).OfType<JsonElement>().ToList();
            return new PlaidSession([.. sessions.SelectMany(LinkedIn).DistinctBy(one => one.PublicToken)],
                over.Exists(session => Part(session, "exit") is null && Part(session, "on_exit") is null),
                sessions.Count > 0 && over.Count == sessions.Count,
                exits.Select(exit => Part(exit, "error")).OfType<JsonElement>().Select(error => Explain(Text(error, "error_code") ?? "no code")).LastOrDefault());
        }, stop);

    /// <summary>Trades what the sign-in gave for the access token, which works until someone disconnects.</summary>
    public Task<PlaidAccess> ExchangeAsync(PlaidKeys keys, string publicToken, CancellationToken stop = default) =>
        AskAsync(keys, "/item/public_token/exchange", new JsonObject { ["public_token"] = publicToken }, 
            answer => new PlaidAccess(answer.GetProperty("access_token").GetString()!, answer.GetProperty("item_id").GetString()!), stop);

    /// <summary>How the connection is doing.</summary>
    public Task<PlaidItem> ItemAsync(PlaidKeys keys, string accessToken, CancellationToken stop = default) =>
        AskAsync(keys, "/item/get", new JsonObject { ["access_token"] = accessToken }, answer =>
        {
            var item = answer.GetProperty("item");
            var updates = Part(answer, "status") is { } status
                ? new[] { "transactions", "investments" }.Select(name => Part(status, name) is { } part ? Time(part, "last_successful_update") : null) : [];
            return new PlaidItem(Part(item, "error") is { } error ? Text(error, "error_code") : null, updates.Max(), Time(item, "consent_expiration_time"));
        }, stop);

    /// <summary>Tells Plaid and the bank to end it for good. A trial doesn't give the connection back.</summary>
    public Task RemoveAsync(PlaidKeys keys, string accessToken, CancellationToken stop = default) =>
        AskAsync(keys, "/item/remove", new JsonObject { ["access_token"] = accessToken }, _ => true, stop);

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
                // The days only count if this is the first time transactions are asked for here.
                ["options"] = new JsonObject { ["include_original_description"] = true, ["days_requested"] = DaysOfHistory },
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
    public async Task<IReadOnlyList<PlaidTransaction>> ReadInvestmentsAsync(PlaidKeys keys, string accessToken, DateOnly start, DateOnly end, CancellationToken stop = default)
    {
        var (sent, read) = (new List<PlaidTransaction>(), 0);
        for (var total = 1; read < total;)
        {
            var ask = new JsonObject
            {
                ["access_token"] = accessToken, ["start_date"] = Day(start), ["end_date"] = Day(end),
                ["options"] = new JsonObject { ["count"] = 500, ["offset"] = read },
            };
            var (page, all) = await AskAsync(keys, "/investments/transactions/get", ask, answer =>
                (List(answer, "investment_transactions").Select(ReadInvestment).ToList(), answer.GetProperty("total_investment_transactions").GetInt32()), stop);
            if (page.Count == 0) break;
            // Without an amount there's nothing to add up yet. It comes again with the next check.
            sent.AddRange(page.OfType<PlaidTransaction>());
            (read, total) = (read + page.Count, all);
        }
        return sent;
    }

    private static PlaidAccount ReadAccount(JsonElement account)
    {
        var type = Text(account, "type") ?? "other";
        var balance = Part(account, "balances") is { } balances ? Number(balances, "current")
            // What is available on a card or a loan is what can still be borrowed.
            ?? (type is "loan" or "credit" ? null : Number(balances, "available")) : null;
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
        Text(transaction, "merchant_name", 200) ?? OtherSide(transaction), transaction.GetProperty("pending").GetBoolean()));

    /// <summary>Who else Plaid sees in it, because a deposit often has no merchant. A payment app or a bank only passes money on, so it comes last.</summary>
    private static string? OtherSide(JsonElement transaction) => List(transaction, "counterparties")
        .Where(one => one.ValueKind == JsonValueKind.Object).OrderBy(one => Text(one, "type") is not ("income_source" or "merchant"))
        .Select(one => Text(one, "name", 200)).OfType<string>().FirstOrDefault();

    /// <summary>Null if the bank didn't say how much.</summary>
    private static PlaidTransaction? ReadInvestment(JsonElement transaction) => Number(transaction, "amount") is not { } amount ? null : new(
        transaction.GetProperty("account_id").GetString()!, new(
        transaction.GetProperty("investment_transaction_id").GetString()!, Day(transaction), -amount, Text(transaction, "name", 500) ?? "No description",
        // The words decide what moved in an investment account, and a fund's name alone doesn't say.
        (Text(transaction, "subtype") ?? Text(transaction, "type")) switch { "buy" => "bought", "sell" => "sold", var kind => kind }, false));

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
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(keys.IsPractice ? Practice : Real, path)) { Content = JsonContent.Create(ask) };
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
                ? new BankProblem("Plaid had a problem. Try again in a few minutes.") : new PlaidRefusal(code);
        }
        catch (Exception problem) when (problem is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        {
            // The parser's own message can quote what the bank sent.
            throw new BankProblem(isFine ? "Plaid sent something this app couldn't read." : "Plaid had a problem. Try again in a few minutes.");
        }
    }

    /// <summary>In our own words, because Plaid's can quote what was sent.</summary>
    public static string Explain(string code) => code switch
    {
        "INVALID_API_KEYS" => "Plaid doesn't accept these keys. Copy the client ID and the secret again.",
        "INVALID_ACCESS_TOKEN" or "ITEM_NOT_FOUND" => $"Plaid doesn't know this connection any more. It was ended there, or it belongs to other keys. ({code})",
        "INVALID_PUBLIC_TOKEN" => "The sign-in worked, but the app couldn't pick it up within 30 minutes, and Plaid doesn't keep it longer. This bank has to be added again.",
        "PRODUCT_NOT_READY" => "Plaid is still collecting this from the bank.",
        "INSTITUTION_DOWN" or "INSTITUTION_NOT_RESPONDING" or "INSTITUTION_NOT_AVAILABLE" => $"The bank isn't answering Plaid right now. The next check will try again. ({code})",
        "PRODUCTS_NOT_SUPPORTED" => $"The bank doesn't share this through Plaid. ({code})",
        "NO_ACCOUNTS" => "Plaid found no account there that it can use for this. For a 401k, an HSA or other investments, use the button for investments.",
        "UNAUTHORIZED_INSTITUTION" or "INSTITUTION_REGISTRATION_REQUIRED" => $"This bank wants the app registered first. Look under OAuth institutions in Plaid's dashboard. ({code})",
        "INVALID_LINK_CUSTOMIZATION" => "Plaid wants a use case first. Choose one under Data Transparency in Plaid's dashboard, and press Publish.",
        _ when NeedsSignIn(code) => "The bank wants someone to sign in again.",
        _ => $"Plaid refused that. ({(code.All(letter => char.IsAsciiLetterOrDigit(letter) || letter is '_' or ' ') ? code : "no code")})",
    };

    public static bool NeedsSignIn(string code) => code is "ITEM_LOGIN_REQUIRED" or "INVALID_CREDENTIALS" or "INVALID_MFA" or "INSUFFICIENT_CREDENTIALS"
        or "INVALID_UPDATED_USERNAME" or "USER_SETUP_REQUIRED" or "ITEM_LOCKED" or "ACCESS_NOT_GRANTED" or "PASSWORD_RESET_REQUIRED";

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

    private static DateTimeOffset? Time(JsonElement from, string name) =>
        DateTimeOffset.TryParse(Text(from, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    private static DateOnly Day(JsonElement from) => DateOnly.ParseExact(from.GetProperty("date").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
