using System.Net;
using System.Text;
using HomeBudget.Bank;
using HomeBudget.Budgeting;
using HomeBudget.Rules;
using Microsoft.Extensions.Configuration;
using static HomeBudget.Tests.Make;

namespace HomeBudget.Tests;

public class SimpleFinTests
{
    private const string Access = "https://user:p%40ss@beta-bridge.simplefin.org/simplefin";

    private sealed class Answers(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            Asked.Add(request);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private static SimpleFin With(Answers answers) => new(new HomeClock(TimeProvider.System, new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["TimeZone"] = "America/Chicago" }).Build()), answers);

    private static string Token(string address) => Convert.ToBase64String(Encoding.UTF8.GetBytes(address));

    [Fact]
    public async Task Reads_accounts_posted_and_pending_transactions_and_warnings()
    {
        var answers = new Answers(HttpStatusCode.OK, """
            {"errlist":[{"code":"act.failed","msg":"Sign in to the bank again."}],"connections":[],"accounts":[{"id":"A1","name":"Checking","balance":"1234.50",
             "balance-date":1798459200,"transactions":[
              {"id":"T1","posted":1798459200,"transacted_at":1798459200,"amount":"-12.34","description":"POINT OF  SALE  SHOP 12","payee":"Shop","memo":"x"},
              {"id":"T2","posted":0,"transacted_at":1798459200,"amount":"5.00","description":"HOLD","payee":"","pending":true}]},
             {"id":"A2","name":"Loan","balance":"-900.00","balance-date":1798459200}]}
            """);
        var feed = await With(answers).ReadAsync(Access, D("2026-12-01"), D("2026-12-29"));

        Assert.Equal([("A1", 1234.50m, D("2026-12-28")), ("A2", -900m, D("2026-12-28"))], feed.Accounts.Select(a => (a.Id, a.Balance, a.BalanceDate)));
        Assert.Equal([new("T1", D("2026-12-28"), -12.34m, "POINT OF  SALE  SHOP 12", "Shop", false), new("T2", D("2026-12-28"), 5, "HOLD", null, true)], feed.Accounts[0].Transactions);
        Assert.Equal(["Sign in to the bank again."], feed.Problems);

        var asked = answers.Asked.Single();
        Assert.Equal("https://beta-bridge.simplefin.org/simplefin/accounts?version=2&pending=1&start-date=1796083200&end-date=1798502400", asked.RequestUri!.ToString());
        Assert.Equal("user:p@ss", Encoding.UTF8.GetString(Convert.FromBase64String(asked.Headers.Authorization!.Parameter!)));
    }

    [Theory]
    [InlineData("https://user:pass@example.com/simplefin")]
    [InlineData("https://user:pass@notsimplefin.org/simplefin")]
    [InlineData("http://user:pass@bridge.simplefin.org/simplefin")]
    public async Task Never_talks_to_anything_but_SimpleFIN(string address)
    {
        var answers = new Answers(HttpStatusCode.OK, address);
        var bank = With(answers);
        await Assert.ThrowsAsync<BankProblem>(() => bank.ConnectAsync(address));
        await Assert.ThrowsAsync<BankProblem>(() => bank.ConnectAsync(Token(address)));
        await Assert.ThrowsAsync<BankProblem>(() => bank.ReadAsync(address, D("2026-12-01"), D("2026-12-02")));
        Assert.Empty(answers.Asked);
        // Nor does it accept such an address as the answer to a good token.
        await Assert.ThrowsAsync<BankProblem>(() => bank.ConnectAsync(Token("https://bridge.simplefin.org/claim/1")));
    }

    [Fact]
    public async Task A_token_is_traded_for_the_way_in()
    {
        Assert.Equal(Access, await With(new(HttpStatusCode.OK, Access + "\n")).ConnectAsync($" {Token("https://bridge.simplefin.org/claim/1")}\n"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "create a new one")]
    [InlineData(HttpStatusCode.BadGateway, "Try the same token again")]
    public async Task A_token_that_did_not_work_says_what_to_do_next(HttpStatusCode status, string next)
    {
        var token = Token("https://bridge.simplefin.org/claim/1");
        var problem = await Assert.ThrowsAsync<BankProblem>(() => With(new(status, "private words")).ConnectAsync(token));
        Assert.Contains(next, problem.Message);
        Assert.DoesNotContain("private words", problem.ToString());
        Assert.DoesNotContain(token, problem.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "")]
    [InlineData(HttpStatusCode.PaymentRequired, "")]
    [InlineData(HttpStatusCode.Redirect, "")]
    [InlineData(HttpStatusCode.InternalServerError, "private words")]
    [InlineData(HttpStatusCode.OK, "<html>private words</html>")]
    [InlineData(HttpStatusCode.OK, "{\"accounts\":[{\"id\":\"private words\",\"balance\":\"abc\"}]}")]
    public async Task A_problem_never_repeats_what_was_sent_or_the_way_in(HttpStatusCode status, string body)
    {
        var problem = await Assert.ThrowsAsync<BankProblem>(() => With(new(status, body)).ReadAsync(Access, D("2026-12-01"), D("2026-12-02")));
        Assert.DoesNotContain("private words", problem.ToString());
        Assert.DoesNotContain("p%40ss", problem.ToString());
        Assert.DoesNotContain("p@ss", problem.ToString());
    }

    [Theory]
    [InlineData("Point Of Sale Withdrawal CORNER MARKET 0412 12 MAIN ST", "Corner Market", "CORNER MARKET")]
    [InlineData("GREENLEAF SVCS 8812", "Greenleaf Services", "GREENLEAF SVCS")]
    [InlineData("ACH 1234 CITY WATER 99", null, "CITY WATER")]
    [InlineData("7-11 22", null, "7-11 22")]
    public void A_rule_starts_from_the_part_that_stays_the_same(string description, string? payee, string expected) =>
        Assert.Equal(expected, RuleText.Suggest(description, payee));

    [Theory]
    [InlineData("Electronic Deposit KEEPERS OF / THE L 4100000000 VE - PAYROLL", "Keepers of the")]
    [InlineData("ELECTRONIC DEPOSIT ACME", "Acme")]
    [InlineData("Point Of Sale Withdrawal CORNER MARKET 0412 12 MAIN ST", "Corner Market")]
    [InlineData("VITAMIN C 0412 MAIN ST", "Vitamin C")]
    [InlineData("Withdrawal Transfer To XXXX1234", null)]
    [InlineData("TRANSFER FROM COUSIN", null)]
    [InlineData("Withdrawal Boat", null)]
    [InlineData("Deposit", null)]
    [InlineData("CHECK 1234", null)]
    [InlineData("Principal Payment", null)]
    [InlineData("INTEREST CHARGE ON PURCHASES", null)]
    [InlineData("Interest Charge On Promotional Balances", null)]
    [InlineData("International Fee CORNER MARKET", null)]
    [InlineData("Title &amp;amp; Ucc Fee", null)]
    [InlineData("New Loan Disbursement", null)]
    [InlineData("Descriptive Deposit Remote Deposit Ref 12", null)]
    [InlineData("Principal Disbursement House", null)]
    [InlineData("Uncollected Protection Deposit", null)]
    [InlineData("ACME POWER XXXXXXXXXXXX1515 PURCHASE", "Acme Power")]
    [InlineData("PAYMENT TO XXXXXXXXXXXX1515", null)]
    [InlineData("Late Fee", null)]
    [InlineData("Overdraft Protection Deposit", null)]
    [InlineData("Regular Payment House 1", null)]
    [InlineData("ATM Withdrawal SOME CREDIT UNION 12 MAIN ST", null)]
    [InlineData("Internet Transfer From : XXXX1234", null)]
    [InlineData("Card Hold CORNER MARKET 0412 12 MAIN ST", "Corner Market")]
    public void The_banks_words_name_who_it_was_when_they_can(string description, string? expected) =>
        Assert.Equal(expected, RuleText.NameIn(description));

    [Theory]
    [InlineData(1.00, new[] { 1.0, 1, 1 }, new[] { 0.34, 0.33, 0.33 })]
    [InlineData(0.01, new[] { 5.0, 10 }, new[] { 0, 0.01 })]
    [InlineData(10, new[] { 0.0, 0 }, new[] { 10.0, 0 })]
    public void Sharing_always_adds_up(double total, double[] weights, double[] expected) =>
        Assert.Equal(expected.Select(part => (decimal)part), Cents.Share((decimal)total, [.. weights.Select(weight => (decimal)weight)]));
}
