using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeBudget.Budgeting;
using HomeBudget.Receipts;

namespace HomeBudget.Suggestions;

/// <summary>
/// Asks a model that runs next to the app, so nothing from the bank and no receipt leaves the server. The instructions and examples
/// come first and never change, because the model only has to read them once.
/// </summary>
public class Ollama(IConfiguration config, HttpMessageHandler? handler = null) : ILabeler, IReceiptReader
{
    /// <summary>What the suggested categories cover. One the household added goes by its name alone.</summary>
    private static readonly Dictionary<string, string> Covers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Groceries"] = "supermarkets, warehouse clubs",
        ["Dining"] = "restaurants, fast food, coffee, delivery",
        ["Household"] = "general stores, online shopping, supplies, home goods",
        ["Home and Yard"] = "hardware and home improvement stores, repairs, lawn care, pest control",
        ["Housing"] = "house payment, rent, HOA dues, property tax",
        ["Utilities"] = "power, water, gas, trash, internet, phone",
        ["Fuel"] = "gas stations",
        ["Car"] = "repairs, parts, washes, registration, parking, rides",
        ["Subscriptions"] = "streaming, music, apps, memberships",
        ["Entertainment"] = "movies, games, events, hobbies",
        ["Allowance"] = "personal spending money",
        ["Pets"] = "food, vet, supplies",
        ["Health"] = "doctors, dentists, pharmacies, gym",
        ["Personal Care"] = "haircuts, beauty, clothes",
        ["Kids and School"] = "childcare, tuition, school lunches",
        ["Insurance"] = "car, home, life",
        ["Giving"] = "church, donations, gifts",
        ["Debt Payments"] = "loans, credit cards, payment plans",
        ["Fees and Interest"] = "bank fees, interest",
        ["Other"] = "nothing else fits",
    };

    private const string Shop = "Point Of Sale Withdrawal ", Pull = "Electronic Withdrawal ", Card = " Card #3310";

    private static readonly (string Text, string Seen, LabelAnswer Answer)[] Examples =
    [
        ($"{Shop}STARBUCKS / #1182 MAPLETON USUS{Card}", "Seen 7 times, $4.10 to $11.85.", new("Starbucks", "Dining", false)),
        ($"{Shop}SQ *RED BARN BAKERY / MAPLETON USUS{Card}", "Seen once.", new("Red Barn Bakery", "Dining", false)),
        ($"{Pull}NFLX DIGITAL / 866-5797172 NTFLX CAUS", "Seen 3 times, about a month apart, always about the same amount.", new("Netflix", "Subscriptions", true)),
        ($"{Shop}MARSHALLS / #0733 MAPLETON USUS{Card}", "Seen 2 times, $31.40 to $46.10.", new("Marshalls", "Personal Care", false)),
        ($"{Pull}GEICO / *AUTO PREM 7710023", "Seen 3 times, about a month apart, always about the same amount.", new("GEICO", "Insurance", true)),
        ($"{Pull}DUKE ENRGY / WEB PAY 0091", "Seen 3 times, about a month apart, $118.20 to $140.33.", new("Duke Energy", "Utilities", true)),
        ($"{Shop}BP / 8812 MAPLETON USUS{Card}", "Seen 4 times, $22.00 to $40.00.", new("BP", "Fuel", false)),
        ($"{Shop}ACE HDWE / 2201 MAPLETON USUS{Card}", "Seen once.", new("Ace Hardware", "Home and Yard", false)),
        ($"{Pull}ROCKET MTG / LOAN PMT 99213", "Seen 3 times, about a month apart, always about the same amount.", new("Rocket Mortgage", "Housing", true)),
        ($"{Shop}WALGREENS / #5521 MAPLETON USUS{Card}", "Seen 2 times, $9.12 to $18.75.", new("Walgreens", "Health", false)),
        ($"{Pull}DISCOVER / E-PAYMENT 7742", "Seen 3 times, about a month apart, $150.00 to $200.00.", new("Discover", "Debt Payments", true)),
        // The company sends bills too, but one payment to it is no schedule.
        ($"{Pull}ROCKET MTG / ESCROW 99213", "Seen once.", new("Rocket Mortgage", "Housing", false)),
        ($"{Pull}FAITH CHAPEL / GIVING 5512", "Seen 9 times, always about the same amount.", new("Faith Chapel", "Giving", true)),
        ($"{Shop}XQ TRADING / 0091 MAPLETON USUS{Card}", "Seen once.", new("XQ Trading", "Other", false)),
    ];

    private readonly HttpClient http = new(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly string? address = config["Ai:Address"]?.TrimEnd('/');
    private readonly string model = config["Ai:Model"] ?? "gemma4:e4b";

    public bool IsOn => !string.IsNullOrWhiteSpace(address);

    public async Task PrepareAsync(Action<string> progress, CancellationToken stop)
    {
        using var has = await SendAsync("show", new JsonObject { ["model"] = model }, TimeSpan.FromMinutes(1), stop);
        if (has.IsSuccessStatusCode) return;
        if (has.StatusCode != HttpStatusCode.NotFound) throw Trouble(has.StatusCode);

        progress("Downloading the AI. It's several gigabytes, so this can take a while.");
        try
        {
            using var pull = await SendAsync("pull", new JsonObject { ["model"] = model }, TimeSpan.FromHours(6), stop);
            if (!pull.IsSuccessStatusCode) throw Trouble(pull.StatusCode);
            using var lines = new StreamReader(await pull.Content.ReadAsStreamAsync(stop));
            while (await lines.ReadLineAsync(stop) is { } line)
            {
                var step = JsonNode.Parse(line);
                if (step?["error"] is not null) throw new LabelerProblem("The AI couldn't be downloaded.");
                if ((long?)step?["total"] is > 100_000_000 and var total && (long?)step["completed"] is { } done)
                    progress($"Downloading the AI, {done * 100 / total}% done.");
            }
        }
        catch (Exception problem) when (problem is IOException or HttpRequestException or JsonException)
        {
            throw new LabelerProblem("The AI couldn't be downloaded.");
        }
    }

    public async Task<LabelAnswer?> AskAsync(LabelQuestion question, IReadOnlyList<string> categories, CancellationToken stop)
    {
        var names = new JsonArray([.. categories.Select(name => JsonValue.Create(name))]);
        return await ChatAsync(new JsonObject
        {
            ["payee"] = new JsonObject { ["type"] = "string", ["maxLength"] = 40 },
            ["category"] = new JsonObject { ["enum"] = names },
            ["kind"] = new JsonObject { ["enum"] = new JsonArray("bill", "everyday") },
        }, Messages(question, categories), question.Again ? 0.8 : 0, said =>
        {
            var payee = string.Join(' ', ((string?)said?["payee"] ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            var category = (string?)said?["category"];
            if (payee.Length is 0 or > 100 || !payee.Any(char.IsLetterOrDigit) || category is null || !categories.Contains(category)) return null;
            return new LabelAnswer(payee, category, (string?)said?["kind"] == "bill");
        }, stop);
    }

    public Task<RuleAnswer?> AskForRuleAsync(RuleQuestion question, CancellationToken stop)
    {
        const string none = "None of these";
        // Numbered, because two bills can have one name.
        var bills = question.Bills.Select((bill, i) => $"{i + 1}. {bill}").ToList();
        var numbers = new JsonArray([.. bills.Select((_, i) => JsonValue.Create($"{i + 1}")), JsonValue.Create(none)]);
        var messages = new JsonArray(Say("system", """
            You match one bank payment to the bill it paid, for a household budget. Reply with JSON only.
            bill: the number of the one bill from the list that this payment most likely is, or "None of these". Compare the name, the amount and the date. The bank can have it a few days after it was due. A payment service such as PayPal, Venmo or Apple doesn't say which company was paid, so go by the amount and the date there. If the text names another company, or the amount is far off, it's "None of these".
            words: the part of the bank's text that will be the same next time, which is the name of the company or service. Copy it exactly. Leave out the bank's own wording such as "Electronic Withdrawal", and order numbers, dates, store numbers, cities and card numbers.
            """));
        Example($"{Pull}PAYPAL / 260914QX71 - PURCHASE", 24.99m, new(2026, 9, 14), ["Cloud backup, $24.99, due Sep 12", "Water, $61.00, due Sep 15"], "1", "PAYPAL");
        Example($"{Pull}DUKE ENRGY / WEB PAY 0091", 131.08m, new(2026, 5, 6), ["Rent, $1,200.00, due May 1", "Power, $125.00, due May 5"], "2", "DUKE ENRGY");
        Example($"{Shop}STARBUCKS / #1182 MAPLETON USUS{Card}", 6.35m, new(2026, 5, 6), ["Netflix, $17.99, due May 7", "Power, $125.00, due May 5"], none, "STARBUCKS");
        messages.Add(Say("user", Ask(question.Text, question.Amount, question.Date, bills)));

        return ChatAsync(new JsonObject
        {
            ["bill"] = new JsonObject { ["enum"] = numbers },
            ["words"] = new JsonObject { ["type"] = "string", ["maxLength"] = 60 },
        }, messages, 0, said => said?["bill"] is { } bill && said["words"] is { } words
            ? new RuleAnswer(int.TryParse((string?)bill, out var number) && number >= 1 && number <= bills.Count ? number - 1 : null, ((string?)words ?? "").Trim()) : null, stop);

        void Example(string text, decimal amount, DateOnly date, string[] due, string bill, string words)
        {
            messages.Add(Say("user", Ask(text, amount, date, due.Select((one, i) => $"{i + 1}. {one}"))));
            messages.Add(Say("assistant", new JsonObject { ["bill"] = bill, ["words"] = words }.ToJsonString()));
        }

        static string Ask(string text, decimal amount, DateOnly date, IEnumerable<string> due) =>
            $"Bank text: {text}\nAmount: {Show.Money(amount)}\nDate: {Show.Day(date)}\nBills:\n{string.Join('\n', due)}";
    }

    public Task<ReadReceipt?> ReadAsync(byte[] photo, bool again, CancellationToken stop)
    {
        var ask = Say("user", """
            Read this store receipt. Reply with JSON only.
            readable: false when the picture doesn't show a receipt, or its prices can't be made out. Then leave the rest empty and never make anything up. Otherwise true.
            store: the store's name. date: when it was bought, as YYYY-MM-DD.
            items: every item bought, in order from top to bottom, one entry for each printed price. Never skip or merge lines, even when two are the same. name: exactly as printed, without the long product number. mark: the single letter printed right after the product number, such as F, H or N, or "" if there isn't one. price: the number at the right end of the line, below zero for a discount or coupon. code: the single letter printed after the price, or "". Something sold by weight takes two lines, and the price is on the second; that is one item, and its mark is on the first line.
            subtotal, total: as printed. taxes: one for each printed tax line, with its rate in percent and its amount.
            """);
        ask["images"] = new JsonArray(Convert.ToBase64String(photo));
        return ChatAsync(new JsonObject
        {
            ["readable"] = new JsonObject { ["type"] = "boolean" },
            ["store"] = Text(100),
            ["date"] = Text(10),
            ["items"] = Many(new JsonObject { ["name"] = Text(100), ["mark"] = Text(3), ["price"] = Number(), ["code"] = Text(3) }, 200),
            ["subtotal"] = Number(),
            ["taxes"] = Many(new JsonObject { ["rate"] = Number(), ["amount"] = Number() }, 6),
            ["total"] = Number(),
        }, new JsonArray(ask), again ? 0.4 : 0, said => said is null ? null : !(bool)said["readable"]! ? ReadReceipt.Nothing : new ReadReceipt(
            Line(said["store"]), DateOnly.TryParseExact((string?)said["date"], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null,
            [.. said["items"]!.AsArray().Select(item => new ReadItem(Line(item!["name"]) ?? "Item", Money(item["price"]), Line(item["mark"]) ?? "", Line(item["code"]) ?? ""))],
            Money(said["subtotal"]) is > 0 and var subtotal ? subtotal : null,
            [.. said["taxes"]!.AsArray().Select(tax => new PrintedTax(decimal.Round((decimal)tax!["rate"]!, 3), Money(tax["amount"])))],
            Money(said["total"]) is > 0 and var total ? total : null), stop, ForReceipts);

        static string? Line(JsonNode? said) => string.Join(' ', ((string?)said ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) is { Length: > 0 } text ? text[..Math.Min(text.Length, 100)] : null;
        static decimal Money(JsonNode? said) => decimal.Round((decimal)said!, 2) is var money && Math.Abs(money) < 1_000_000 ? money : throw new FormatException();
    }

    public async Task<IReadOnlyList<string?>> SortAsync(string? store, IReadOnlyList<(string Name, decimal Price)> items, IReadOnlyList<string> categories, CancellationToken stop)
    {
        List<string?> sorted = [];
        foreach (var part in items.Chunk(40))
        {
            var lines = part.Select((item, i) => $"{i + 1}. {item.Name}, {Show.Money(item.Price)}");
            var answers = await ChatAsync(new JsonObject
            {
                ["items"] = Many(new JsonObject
                {
                    ["line"] = new JsonObject { ["type"] = "integer" }, ["means"] = Text(60),
                    ["category"] = new JsonObject { ["enum"] = new JsonArray([.. categories.Select(name => JsonValue.Create(name))]) },
                }, part.Length, part.Length),
            }, new JsonArray(Say("user", $"""
                These are lines from a receipt{(store is null ? "" : $" from {store}")}, with the store's own short names. Say what each one most likely is in a few plain words (means), then pick the one best category for a household budget. Reply with JSON only, one entry for each line, in order.
                Categories:
                {string.Join('\n', categories.Select(Explain))}
                Food and drinks from a store are groceries.

                Lines:
                {string.Join('\n', lines)}
                """)), 0, said => said?["items"]?.AsArray().Select(item => (Line: (int)item!["line"]!, Category: (string?)item["category"])).ToList(), stop, ForReceipts) ?? [];
            sorted.AddRange(part.Select((_, i) => answers.Find(answer => answer.Line == i + 1).Category is { } name && categories.Contains(name) ? name : null));
        }
        return sorted;
    }

    private static readonly (string Paid, string Store, string Name, string Answer)[] Stores =
    [
        ($"{Pull}PAYPAL / 260914QX71 - PURCHASE", "Old Navy", "", "unclear"),
        ($"{Shop}WALGREENS / #5521 MAPLETON USUS{Card}", "Rite Aid", "Walgreens", "different"),
        ($"{Shop}MCDONALDS F1182 / MAPLETON USUS{Card}", "McDonald's", "McDonald's", "same"),
        ($"{Shop}KLM HOLDINGS LLC / MAPLETON USUS{Card}", "Sunny Side Cafe", "KLM Holdings", "unclear"),
        ($"{Shop}COSTCO WHSE #0733 / MAPLETON USUS{Card}", "Target", "Costco", "different"),
        ($"{Shop}SQ *RIVER ST BOOK / MAPLETON USUS{Card}", "River Street Books", "River Street Books", "same"),
        ("HAPPY NAILS 22", "Kroger", "Happy Nails", "different"),
        ("Check 2207", "Goodwill", "", "unclear"),
    ];

    public async Task<bool?> IsSameStoreAsync(string store, string paid, CancellationToken stop)
    {
        var messages = new JsonArray(Say("system", """
            Someone added a store receipt to a bank transaction. Say whether both are from the same business. Reply with JSON only.
            paid: the business that the bank's text names, written the everyday way. Go only by the bank's text here, not by the receipt. Banks shorten names and add store numbers, cities and prefixes such as "SQ *" or "TST*". Write "" if it names none, such as a check, or only a payment service such as PayPal or Venmo.
            answer: "same" when the two names are one business, also when one is a short form of the other. "different" when the bank's text names a store, restaurant or service that clearly isn't the one on the receipt, even when you know neither. "unclear" for anything else, such as a payment service, a check, or the name of a company that could own the store.
            """));
        foreach (var (text, from, name, answer) in Stores)
        {
            messages.Add(Say("user", Ask(text, from)));
            messages.Add(Say("assistant", new JsonObject { ["paid"] = name, ["answer"] = answer }.ToJsonString()));
        }
        messages.Add(Say("user", Ask(paid, store)));
        // Naming the business first keeps it from going by the receipt alone.
        return await ChatAsync(new JsonObject { ["paid"] = Text(60), ["answer"] = new JsonObject { ["enum"] = new JsonArray("same", "different", "unclear") } },
            messages, 0, said => (string?)said?["answer"], stop) switch { "same" => true, "different" => false, _ => null };

        static string Ask(string text, string from) => $"Bank's text: {text}\nReceipt from: {from}";
    }

    private static JsonObject Text(int longest) => new() { ["type"] = "string", ["maxLength"] = longest };
    private static JsonObject Number() => new() { ["type"] = "number" };
    private static JsonObject Many(JsonObject shape, int most, int least = 0) => new() { ["type"] = "array", ["minItems"] = least, ["maxItems"] = most, ["items"] = Shape(shape) };

    private static JsonObject Shape(JsonObject parts) => new()
    {
        ["type"] = "object",
        ["required"] = new JsonArray([.. parts.Select(part => JsonValue.Create(part.Key))]),
        ["properties"] = parts,
        ["additionalProperties"] = false,
    };

    private static string Explain(string category) => Covers.TryGetValue(category, out var covers) ? $"- {category}: {covers}" : $"- {category}";

    /// <summary>How long an answer can get, how much it has to hold in mind, and how long to wait for it.</summary>
    private record Size(int Answer, int? Mind, TimeSpan Patience);

    private static readonly Size ForNames = new(120, null, TimeSpan.FromMinutes(2)), ForReceipts = new(6000, 16384, TimeSpan.FromMinutes(6));

    /// <summary>Asks for an answer of a certain shape. Null when it isn't one.</summary>
    private async Task<T?> ChatAsync<T>(JsonObject shape, JsonArray messages, double temperature, Func<JsonNode?, T?> read, CancellationToken stop, Size? size = null) where T : class
    {
        size ??= ForNames;
        var body = new JsonObject
        {
            ["model"] = model,
            ["stream"] = false,
            // The model reasons for half a minute first unless it's told not to, and gets no more right.
            ["think"] = false,
            ["format"] = Shape(shape),
            ["options"] = new JsonObject { ["temperature"] = temperature, ["num_predict"] = size.Answer },
            ["messages"] = messages,
        };
        if (size.Mind is { } mind) body["options"]!["num_ctx"] = mind;
        using var answer = await SendAsync("chat", body, size.Patience, stop);
        if (!answer.IsSuccessStatusCode) throw Trouble(answer.StatusCode);
        try
        {
            return read(JsonNode.Parse((string?)JsonNode.Parse(await answer.Content.ReadAsStringAsync(stop))?["message"]?["content"] ?? ""));
        }
        catch (Exception problem) when (problem is JsonException or InvalidOperationException or FormatException or NullReferenceException or OverflowException)
        {
            return null;
        }
    }

    private static JsonArray Messages(LabelQuestion question, IReadOnlyList<string> categories)
    {
        var system = $"""
            You label bank transactions for a household budget. Reply with JSON only.
            payee: the short everyday name of the merchant or company, the way a person would write it (for example "STARBUCKS #1182" is "Starbucks", "SQ *RED BARN BAKERY" is "Red Barn Bakery", "NFLX DIGITAL" is "Netflix"). Drop bank wording, store numbers, reference numbers, cities, states and phone numbers. Undo abbreviations when you recognise the company.
            category: the one best category from the list:
            {string.Join('\n', categories.Select(Explain))}
            kind: "bill" when it is a payment that comes on a schedule (utilities, loans, insurance, subscriptions, dues, tuition), "everyday" when it is ordinary spending such as shopping, food or fuel, or when it was seen only once and the text doesn't say that it repeats.
            """;
        var messages = new JsonArray(Say("system", system));
        foreach (var (text, seen, answer) in Examples.Where(example => categories.Contains(example.Answer.Category)))
        {
            messages.Add(Say("user", Ask(text, seen, answer.Payee)));
            messages.Add(Say("assistant", new JsonObject { ["payee"] = answer.Payee, ["category"] = answer.Category, ["kind"] = answer.IsBill ? "bill" : "everyday" }.ToJsonString()));
        }
        messages.Add(Say("user", Ask(question.Text, question.Seen, question.Name)));
        return messages;
    }

    private static string Ask(string text, string seen, string? name) => $"{text}\n{seen}{(name is null ? "" : $"\nPossible name: {name}")}";

    private static JsonObject Say(string role, string content) => new() { ["role"] = role, ["content"] = content };

    private async Task<HttpResponseMessage> SendAsync(string what, JsonObject body, TimeSpan patience, CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(patience);
        try
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"{address}/api/{what}") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            // A download is read as it arrives. Everything else comes back in one piece.
            return await http.SendAsync(request, what == "pull" ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, limit.Token);
        }
        catch (Exception problem) when (problem is HttpRequestException || problem is OperationCanceledException && !stop.IsCancellationRequested)
        {
            throw new LabelerProblem("The AI isn't answering.");
        }
    }

    private static LabelerProblem Trouble(HttpStatusCode status) => new($"The AI had a problem (error {(int)status}).");
}
