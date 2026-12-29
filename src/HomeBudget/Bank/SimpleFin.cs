using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HomeBudget.Budgeting;

namespace HomeBudget.Bank;

/// <summary>
/// SimpleFIN (https://www.simplefin.org/protocol.html). The access address holds a user name and password, so
/// it never goes into a message or a log.
/// </summary>
public sealed class SimpleFin : IBankConnector, IDisposable
{
    private readonly HttpClient http;
    private readonly HomeClock clock;

    public SimpleFin(HomeClock clock) : this(clock, new SocketsHttpHandler { AllowAutoRedirect = false }) { }

    public SimpleFin(HomeClock clock, HttpMessageHandler handler)
    {
        this.clock = clock;
        http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(2), MaxResponseContentBufferSize = 50_000_000 };
        // Their firewall refuses the names some libraries send by default.
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("simplefin-client", "1.0"));
    }

    public int DaysPerRequest => 45;
    public int DaysOfHistory => 90;

    public void Dispose() => http.Dispose();

    public async Task<string> ConnectAsync(string pasted, CancellationToken stop = default)
    {
        pasted = string.Concat(pasted.Where(letter => !char.IsWhiteSpace(letter)));
        Uri claim;
        try
        {
            claim = Checked(Encoding.UTF8.GetString(Convert.FromBase64String(pasted)));
        }
        catch (FormatException)
        {
            throw new BankProblem("That isn't a setup token. Copy the whole token from SimpleFIN and paste it again.");
        }

        // From here on the token may be used up, whatever the answer says.
        const string retry = "Try the same token again in a few minutes. If it's refused, create a new one on SimpleFIN.";
        var (status, body) = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, claim), $"SimpleFIN couldn't be reached. {retry}", stop);
        if (status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone)
            throw new BankProblem("SimpleFIN refused this setup token. Each one works only once, so create a new one there and paste that.");
        if (status != HttpStatusCode.OK) throw new BankProblem($"SimpleFIN had a problem (error {(int)status}). {retry}");
        return AccessAddress(body.Trim()).OriginalString;
    }

    public async Task<BankFeed> ReadAsync(string secret, DateOnly start, DateOnly end, CancellationToken stop = default)
    {
        var access = AccessAddress(secret);
        var login = access.UserInfo.Split(':', 2).Select(Uri.UnescapeDataString);
        var address = new UriBuilder(access)
        {
            UserName = "", Password = "", Path = access.AbsolutePath.TrimEnd('/') + "/accounts",
            Query = $"version=2&pending=1&start-date={Seconds(start)}&end-date={Seconds(end)}",
        }.Uri;

        var (status, body) = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, address)
        {
            Headers = { Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Join(':', login)))) },
        }, "SimpleFIN couldn't be reached. The next check will try again.", stop);
        if (status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            throw new BankProblem("SimpleFIN doesn't accept our connection any more. Connect again with a new setup token.");
        if (status == HttpStatusCode.PaymentRequired) throw new BankProblem("SimpleFIN says its subscription needs to be renewed.");
        if (status != HttpStatusCode.OK) throw new BankProblem($"SimpleFIN had a problem (error {(int)status}). The next check will try again.");

        try
        {
            using var json = JsonDocument.Parse(body);
            return Read(json.RootElement);
        }
        catch (Exception problem) when (problem is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        {
            // The parser's own message can quote what the bank sent.
            throw new BankProblem("SimpleFIN sent something this app couldn't read.");
        }
    }

    private BankFeed Read(JsonElement feed) => new(
        [.. feed.GetProperty("accounts").EnumerateArray().Select(account => new BankFeedAccount(
            account.GetProperty("id").GetString()!,
            Text(account, "name", 200) ?? "Account",
            Money(account.GetProperty("balance")),
            Day(Number(account, "balance-date") ?? 0),
            [.. (account.TryGetProperty("transactions", out var transactions) ? transactions.EnumerateArray() : default)
                .Select(ReadTransaction)]))],
        [.. new[] { "errlist", "errors" }
            .Where(name => feed.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array)
            .SelectMany(name => feed.GetProperty(name).EnumerateArray())
            .Select(error => error.ValueKind == JsonValueKind.String ? error.GetString() : Text(error, "msg", 200) ?? Text(error, "message", 200))
            .OfType<string>().Select(text => text.Length > 200 ? text[..200] : text).Distinct()],
        [.. (feed.TryGetProperty("connections", out var connections) && connections.ValueKind == JsonValueKind.Array ? connections.EnumerateArray() : default)
            .Select(connection => Text(connection, "org_name", 100) ?? Text(connection, "name", 100)).OfType<string>().Distinct()]);

    private BankFeedTransaction ReadTransaction(JsonElement transaction)
    {
        // Zero, or nothing, until the bank finishes it.
        var posted = Number(transaction, "posted") is > 0 and var at ? at : (long?)null;
        var made = Number(transaction, "transacted_at") is > 0 and var then ? then : (long?)null;
        var isPending = posted is null || (transaction.TryGetProperty("pending", out var pending) && pending.ValueKind == JsonValueKind.True);
        return new BankFeedTransaction(
            transaction.GetProperty("id").GetString()!,
            posted is null && made is null ? clock.Today : Day((posted ?? made)!.Value),
            Money(transaction.GetProperty("amount")),
            Text(transaction, "description", 500, keepGaps: true) ?? Text(transaction, "payee", 200) ?? "No description",
            Text(transaction, "payee", 200),
            isPending);
    }

    /// <param name="keepGaps">Banks line up the parts of a description with spaces, which shows where a name ends.</param>
    private static string? Text(JsonElement from, string name, int most, bool keepGaps = false)
    {
        if (!from.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = keepGaps
            ? string.Concat(value.GetString()!.Select(letter => char.IsWhiteSpace(letter) || char.IsControl(letter) ? ' ' : letter)).Trim()
            : string.Join(' ', value.GetString()!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length == 0 ? null : text.Length > most ? text[..most] : text;
    }

    private static long? Number(JsonElement from, string name) =>
        from.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : null;

    private static decimal Money(JsonElement value) => value.ValueKind == JsonValueKind.Number
        ? value.GetDecimal()
        : decimal.Parse(value.GetString()!, NumberStyles.Number, CultureInfo.InvariantCulture);

    private DateOnly Day(long seconds) => DateOnly.FromDateTime(clock.AtHome(DateTimeOffset.FromUnixTimeSeconds(seconds)).DateTime);

    private static long Seconds(DateOnly day) => new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds();

    private async Task<(HttpStatusCode, string)> SendAsync(Func<HttpRequestMessage> make, string unreachable, CancellationToken stop)
    {
        try
        {
            using var request = make();
            using var response = await http.SendAsync(request, stop);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(stop));
        }
        catch (Exception problem) when (problem is HttpRequestException or TaskCanceledException && !stop.IsCancellationRequested)
        {
            throw new BankProblem(unreachable);
        }
    }

    private static Uri AccessAddress(string address)
    {
        var access = Checked(address);
        return access.UserInfo.Contains(':') ? access
            : throw new BankProblem("SimpleFIN's answer had no login in it. Create a new setup token and try again.");
    }

    /// <summary>The bank's data only ever goes to and from SimpleFIN itself.</summary>
    private static Uri Checked(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            && (uri.Host == "simplefin.org" || uri.Host.EndsWith(".simplefin.org", StringComparison.Ordinal))
                ? uri
                : throw new BankProblem("That doesn't point to SimpleFIN. Copy the setup token from SimpleFIN and paste it again.");
}
