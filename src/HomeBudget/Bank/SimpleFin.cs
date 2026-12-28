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
        // An access address from an earlier setup also works, because its token can't be used again.
        if (pasted.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return AccessAddress(pasted).OriginalString;

        Uri claim;
        try
        {
            claim = Checked(Encoding.UTF8.GetString(Convert.FromBase64String(pasted)));
        }
        catch (FormatException)
        {
            throw new BankProblem("That isn't a setup token. Copy the whole token from SimpleFIN and paste it again.");
        }

        var (status, body) = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, claim), stop);
        if (status == HttpStatusCode.Forbidden)
            throw new BankProblem("SimpleFIN says this token was already used. Create a new one there and paste it here.");
        if (status != HttpStatusCode.OK) throw new BankProblem($"SimpleFIN didn't accept the token (error {(int)status}). Try again later.");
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
        }, stop);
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
            .OfType<string>().Select(text => text.Length > 200 ? text[..200] : text).Distinct()]);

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
            Text(transaction, "description", 500) ?? Text(transaction, "payee", 200) ?? "No description",
            Text(transaction, "payee", 200),
            isPending);
    }

    private static string? Text(JsonElement from, string name, int most)
    {
        if (!from.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = string.Join(' ', value.GetString()!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length == 0 ? null : text.Length > most ? text[..most] : text;
    }

    private static long? Number(JsonElement from, string name) =>
        from.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : null;

    private static decimal Money(JsonElement value) => value.ValueKind == JsonValueKind.Number
        ? value.GetDecimal()
        : decimal.Parse(value.GetString()!, NumberStyles.Number, CultureInfo.InvariantCulture);

    private DateOnly Day(long seconds) => DateOnly.FromDateTime(clock.AtHome(DateTimeOffset.FromUnixTimeSeconds(seconds)).DateTime);

    private static long Seconds(DateOnly day) => new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds();

    private async Task<(HttpStatusCode, string)> SendAsync(Func<HttpRequestMessage> make, CancellationToken stop)
    {
        try
        {
            using var request = make();
            using var response = await http.SendAsync(request, stop);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(stop));
        }
        catch (Exception problem) when (problem is HttpRequestException or TaskCanceledException && !stop.IsCancellationRequested)
        {
            throw new BankProblem("SimpleFIN couldn't be reached. The next check will try again.");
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
