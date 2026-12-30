using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using HomeBudget.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomeBudget.Tests;

/// <summary>
/// What someone without a login can get out of the running app, which has to be nothing. A new page or endpoint
/// is covered as soon as it exists, because these go through every route the app has.
/// </summary>
public sealed class OutsiderTests : IDisposable
{
    /// <summary>In the name of everything saved below, so any leak shows up as this word.</summary>
    private const string Secret = "Zanzibar";
    private const string Password = "correct horse battery";

    private readonly string folder = Directory.CreateTempSubdirectory("home-budget-web-").FullName;
    private readonly WebApplicationFactory<Program> app;
    private readonly HttpClient outsider;

    public OutsiderTests()
    {
        app = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .UseEnvironment("Production")
            .UseSetting("ConnectionStrings:Budget", $"Data Source={Path.Combine(folder, "budget.db")};Pooling=False")
            .UseSetting("DataProtection:KeyPath", Path.Combine(folder, "keys"))
            .UseSetting("Backup:Folder", Path.Combine(folder, "backups")));
        outsider = NewVisitor();

        using var scope = app.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        Assert.True(users.CreateAsync(new IdentityUser(Secret), Password).GetAwaiter().GetResult().Succeeded);
        using var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<BudgetDb>>().CreateDbContext();
        db.Accounts.Add(new Account { Name = $"{Secret} checking", Balance = 4321.09m, BalanceDate = new DateOnly(2026, 12, 28) });
        db.Payees.Add(new Payee { Name = $"{Secret} payee" });
        db.Categories.Add(new Category { Name = $"{Secret} category" });
        db.Receipts.Add(new Receipt { Store = Secret, Photo = new() { Content = [0xFF, 0xD8, 0xFF, .. System.Text.Encoding.ASCII.GetBytes(Secret)] } });
        db.SaveChanges();
    }

    public void Dispose()
    {
        app.Dispose();
        Directory.Delete(folder, recursive: true);
    }

    private HttpClient NewVisitor() => app.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new("https://localhost") });

    private IEnumerable<RouteEndpoint> Routes =>
        app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();

    private static string Address(RouteEndpoint route) =>
        "/" + Regex.Replace(route.RoutePattern.RawText!.TrimStart('/'), @"\{[^}]*\}", "1");

    /// <summary>Styles, scripts, icons, and fonts with their licenses.</summary>
    private static bool IsLook(string address) => Regex.IsMatch(address, @"(\.(css|js|svg|woff2)|^/fonts/[^/]*OFL[^/]*\.txt)(\.(gz|br))?$");

    private static async Task<HttpResponseMessage> LogInAsync(HttpClient visitor, string name, string password)
    {
        var form = await visitor.GetStringAsync("/login");
        var token = Regex.Match(form, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        return await visitor.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "login", ["__RequestVerificationToken"] = token, ["Form.Name"] = name, ["Form.Password"] = password,
        }));
    }

    [Fact]
    public void Only_the_login_password_reset_invite_privacy_and_error_pages_and_the_look_of_the_app_are_open()
    {
        var open = Routes.Where(route => route.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            .Select(route => "/" + route.RoutePattern.RawText!.TrimStart('/')).Distinct()
            .Where(route => !IsLook(route));
        Assert.Equal(["/error", "/forgot-password", "/invite/{Token}", "/invite/{token}/google", "/invite/{token}/google/done", "/login", "/login/google", "/login/google/done", "/privacy", "/reset-password", "/terms"],
            open.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Every_route_sends_an_outsider_to_the_login_page_or_shows_nothing()
    {
        var tried = 0;
        foreach (var address in Routes.Select(Address).Distinct())
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete })
        {
            var response = await outsider.SendAsync(new HttpRequestMessage(method, address));
            var body = await response.Content.ReadAsStringAsync();
            Assert.False(body.Contains(Secret) || body.Contains("4321"), $"{method} {address} gives data away");
            if (address is "/login" or "/forgot-password" or "/error" or "/privacy" or "/terms" || IsLook(address)) continue;
            Assert.False(response.IsSuccessStatusCode, $"{method} {address} answered {response.StatusCode}");
            tried++;
        }
        Assert.True(tried > 40, $"Only {tried} requests were made, so routes are missing from this test");
    }

    [Theory]
    [InlineData("/budget.db")]
    [InlineData("/data/budget.db")]
    [InlineData("/backups")]
    [InlineData("/keys")]
    [InlineData("/appsettings.json")]
    [InlineData("/appsettings.Development.json")]
    [InlineData("/.env")]
    [InlineData("/..%2fappsettings.json")]
    [InlineData("/api/accounts")]
    [InlineData("/api/setup")]
    [InlineData("/register")]
    [InlineData("/Account/Register")]
    [InlineData("/setup/users")]
    [InlineData("/setup/connections")]
    [InlineData("/setup/drive/connected")]
    [InlineData("/setup/google/added")]
    [InlineData("/signin-google")]
    [InlineData("/signin-google-drive")]
    [InlineData("/signin-google?code=made-up&state=made-up")]
    [InlineData("/invite/made-up")]
    [InlineData("/reset-password?user=made-up&code=made-up")]
    [InlineData("/invite/made-up/google/done")]
    [InlineData("/swagger")]
    [InlineData("/nothing-here")]
    public async Task Guessed_addresses_give_nothing(string address)
    {
        var response = await outsider.GetAsync(address);
        Assert.True(response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.NotFound or HttpStatusCode.Gone, $"{address} answered {response.StatusCode}");
        if (response.StatusCode == HttpStatusCode.Redirect)
            Assert.StartsWith(address.StartsWith("/invite") ? "/invite/made-up?google=failed" : "/login", new Uri(new("https://localhost"), response.Headers.Location!).PathAndQuery);
        Assert.DoesNotContain(Secret, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_login_page_says_what_the_app_is_and_links_to_its_privacy_page()
    {
        var login = await outsider.GetStringAsync("/login");
        Assert.Contains("one household", login);
        foreach (var page in new[] { "privacy", "terms" })
        {
            Assert.Contains($"href=\"{page}\"", login);
            Assert.Contains("Home Budget is a private app", await outsider.GetStringAsync($"/{page}"));
        }
    }

    [Theory]
    [InlineData("/_blazor/negotiate?negotiateVersion=1")]
    [InlineData("/_blazor?id=anything")]
    [InlineData("/_blazor/disconnect")]
    public async Task The_live_connection_needs_a_login(string address)
    {
        foreach (var response in new[] { await outsider.PostAsync(address, JsonContent.Create(new { })), await outsider.GetAsync(address) })
            Assert.True(response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Unauthorized, $"It answered {response.StatusCode}");
    }

    [Fact]
    public async Task With_no_logins_yet_there_is_still_no_way_to_make_one()
    {
        using (var scope = app.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
            await users.DeleteAsync((await users.FindByNameAsync(Secret))!);
        }
        await Every_route_sends_an_outsider_to_the_login_page_or_shows_nothing();
        Assert.DoesNotContain("create", await outsider.GetStringAsync("/login"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_right_password_works_and_five_wrong_ones_lock_the_name()
    {
        var member = NewVisitor();
        Assert.Equal(HttpStatusCode.Redirect, (await LogInAsync(member, Secret, Password)).StatusCode);
        Assert.Contains($"{Secret} checking", await member.GetStringAsync("/setup/accounts"));

        for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.OK, (await LogInAsync(outsider, Secret, "wrong password")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LogInAsync(outsider, Secret, Password)).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await outsider.GetAsync("/setup/accounts")).StatusCode);
    }

    [Fact]
    public async Task A_receipt_can_be_added_from_the_page_and_nowhere_else()
    {
        var member = NewVisitor();
        await LogInAsync(member, Secret, Password);
        Assert.Contains(Secret, await member.GetStringAsync("/receipts/1/photo"));
        var token = Regex.Match(await member.GetStringAsync("/profile"), "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;

        async Task<HttpResponseMessage> SendAsync(string? proof, byte first) => await member.PostAsync("/receipts", new MultipartFormDataContent
        {
            { new StringContent(proof ?? ""), "__RequestVerificationToken" }, { new StringContent("false"), "read" }, { new ByteArrayContent([first, 0xD8, 0xFF, 7]), "photo", "receipt.jpg" },
        });
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(null, 0xFF)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(token, 0x3C)).StatusCode);
        Assert.Equal("2", await (await SendAsync(token, 0xFF)).Content.ReadAsStringAsync());
        Assert.Equal([0xFF, 0xD8, 0xFF, 7], await member.GetByteArrayAsync("/receipts/2/photo"));
    }

    [Fact]
    public async Task One_address_cannot_keep_trying_different_names()
    {
        for (var i = 0; i < 20; i++) Assert.Equal(HttpStatusCode.OK, (await LogInAsync(outsider, $"Name{i}", "wrong password")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await LogInAsync(outsider, "Another", "wrong password")).StatusCode);
    }
}
