using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeBudget.Suggestions;
using Microsoft.Extensions.Configuration;

namespace HomeBudget.Tests;

/// <summary>Talking to the AI. What it says back is up to each test.</summary>
public class AiTests
{
    private sealed class Answers(Func<string, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        public List<(string Path, JsonNode Body)> Asked { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            Asked.Add((request.RequestUri!.AbsolutePath, JsonNode.Parse(await request.Content!.ReadAsStringAsync(stop))!));
            var (status, body) = answer(request.RequestUri.AbsolutePath);
            return new(status) { Content = new StringContent(body) };
        }
    }

    private static Ollama With(Answers answers, string? address = "http://ai:11434") => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Ai:Address"] = address, ["Ai:Model"] = "small" }).Build(), answers);

    private static Answers Says(string content) => new(_ => (HttpStatusCode.OK, JsonSerializer.Serialize(new { message = new { content } })));

    private static readonly LabelQuestion Question = new("CORNER MARKET 0412", "Seen once.", "Corner Market", false);
    private static readonly string[] Categories = ["Dining", "Groceries", "Boat"];

    [Fact]
    public async Task Asks_with_the_instructions_first_and_only_the_households_categories()
    {
        var answers = Says("""{"payee":" Corner  Market ","category":"Groceries","kind":"everyday"}""");
        Assert.Equal(new LabelAnswer("Corner Market", "Groceries", false), await With(answers).AskAsync(Question, Categories, default));

        var body = answers.Asked.Single().Body;
        Assert.False((bool)body["think"]!);
        Assert.Equal(Categories, body["format"]!["properties"]!["category"]!["enum"]!.AsArray().Select(name => (string)name!));
        var messages = body["messages"]!.AsArray();
        Assert.Contains("- Boat\n", (string)messages[0]!["content"]!);
        // Two of the examples are for dining. The others are for categories this household doesn't have.
        Assert.Equal(1 + 2 * 2 + 1, messages.Count);
        Assert.Equal("CORNER MARKET 0412\nSeen once.\nPossible name: Corner Market", (string)messages[^1]!["content"]!);
    }

    [Theory]
    [InlineData("""{"bill":"2","words":" CORNER "}""", 1, "CORNER")]
    [InlineData("""{"bill":"None of these","words":"CORNER"}""", null, "CORNER")]
    [InlineData("""{"bill":"9","words":"CORNER"}""", null, "CORNER")]
    [InlineData("""{"bill":"1"}""", null, null)]
    [InlineData("not json", null, null)]
    public async Task Picks_a_bill_by_its_number(string said, int? bill, string? words)
    {
        var answers = Says(said);
        var answer = await With(answers).AskForRuleAsync(new("CORNER 0412", 12.5m, new(2026, 12, 20), ["Rent, $900.00, due Dec 21", "Rent, $12.50, due Dec 19"]), default);
        Assert.Equal(words is null ? null : new RuleAnswer(bill, words), answer);
        var body = answers.Asked.Single().Body;
        Assert.Equal(["1", "2", "None of these"], body["format"]!["properties"]!["bill"]!["enum"]!.AsArray().Select(one => (string)one!));
        Assert.Equal("Bank text: CORNER 0412\nAmount: $12.50\nDate: Dec 20\nBills:\n1. Rent, $900.00, due Dec 21\n2. Rent, $12.50, due Dec 19", ((string)body["messages"]!.AsArray()[^1]!["content"]!).Replace('¤', '$'));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("""{"payee":"","category":"Groceries","kind":"bill"}""")]
    [InlineData("""{"payee":"Shop","category":"Yachts","kind":"bill"}""")]
    [InlineData("""{"payee":{"a":1},"category":"Groceries"}""")]
    public async Task An_answer_that_makes_no_sense_is_no_answer(string content) =>
        Assert.Null(await With(Says(content)).AskAsync(Question, Categories, default));

    [Fact]
    public async Task Downloads_the_model_once_and_says_how_far_along_it_is()
    {
        var told = new List<string>();
        var missing = new Answers(path => path == "/api/show" ? (HttpStatusCode.NotFound, "") : (HttpStatusCode.OK, "{\"status\":\"x\",\"total\":200000000,\"completed\":50000000}\n{\"status\":\"success\"}\n"));
        await With(missing).PrepareAsync(told.Add, default);
        Assert.Contains("25%", told[^1]);

        var there = new Answers(_ => (HttpStatusCode.OK, "{}"));
        await With(there).PrepareAsync(told.Add, default);
        Assert.Equal("/api/show", there.Asked.Single().Path);
    }

    [Fact]
    public async Task Trouble_can_be_told_from_a_bad_answer()
    {
        await Assert.ThrowsAsync<LabelerProblem>(() => With(new(_ => (HttpStatusCode.InternalServerError, "private words"))).AskAsync(Question, Categories, default));
        await Assert.ThrowsAsync<LabelerProblem>(() => With(new(_ => throw new HttpRequestException("no"))).PrepareAsync(_ => { }, default));
        await Assert.ThrowsAsync<LabelerProblem>(() => With(new(path => path == "/api/show" ? (HttpStatusCode.NotFound, "") : (HttpStatusCode.OK, "{\"error\":\"no space\"}\n"))).PrepareAsync(_ => { }, default));
        Assert.False(With(Says(""), address: "").IsOn);
    }
}
