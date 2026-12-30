using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using HomeBudget.Backups;
using HomeBudget.Cli;
using HomeBudget.Connections;
using HomeBudget.Data;
using HomeBudget.Setup;
using MailKit.Security;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomeBudget.Tests;

/// <summary>Email, invites, Google sign-in and backups to Google Drive, on the whole running app with a made-up Google.</summary>
public sealed class ConnectionTests : IDisposable
{
    private const string Password = "correct horse battery", ClientId = "123.apps.googleusercontent.com";

    private sealed class FakePostman : IPostman
    {
        public List<(string To, string Subject, string Body)> Sent { get; } = [];
        public string? Password { get; private set; }
        public bool Refuses { get; set; }

        public Task SendAsync(Mailbox from, string to, string subject, string body, CancellationToken stop = default)
        {
            Password = from.Password;
            if (Refuses) throw new AuthenticationException("no");
            Sent.Add((to, subject, body));
            return Task.CompletedTask;
        }
    }

    /// <summary>Google's sign-in and Drive, as far as the app uses them.</summary>
    private sealed class FakeGoogle : HttpMessageHandler
    {
        public string Person { get; set; } = "google-person-1";
        public string Picture { get; set; } = "https://lh3.googleusercontent.com/a/robin";
        public string Email { get; set; } = "alex@example.com";
        public bool IsEmailChecked { get; set; } = true;
        public bool IsRevoked { get; set; }
        public bool Damages { get; set; }
        public bool HidesFolder { get; set; }
        public bool RefusesToList { get; set; }
        public string? RefusedSecret { get; set; }
        /// <summary>Runs when a backup is read back.</summary>
        public Action? OnReadBack { get; set; }
        public Dictionary<string, (string Name, byte[] Content)> Files { get; } = [];
        public List<string> Order { get; } = [];
        private int next;
        private string uploading = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            var (path, host) = (request.RequestUri!.AbsolutePath, request.RequestUri.Host);
            if (path is "/token" or "/oauth2/v4/token")
            {
                var asked = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(stop));
                if (asked["grant_type"] == "refresh_token" && IsRevoked) return Json(new { error = "invalid_grant" }, HttpStatusCode.BadRequest);
                if (asked["client_secret"] == RefusedSecret) return Json(new { error = "invalid_client" }, HttpStatusCode.Unauthorized);
                return Json(new { access_token = "short", refresh_token = "lasting", token_type = "Bearer", expires_in = 3600 });
            }
            if (path.Contains("userinfo")) return Json(new { sub = Person, id = Person, name = "Alex", email = Email, email_verified = IsEmailChecked, picture = Picture });
            if (host.EndsWith("googleusercontent.com")) return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } } };

            Assert.EndsWith("googleapis.com", host);
            Assert.Equal("short", request.Headers.Authorization?.Parameter);
            if (path == "/upload/drive/v3/files" && request.Method == HttpMethod.Post)
            {
                uploading = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(stop)).RootElement.GetProperty("name").GetString()!;
                return new(HttpStatusCode.OK) { Headers = { Location = new("https://www.googleapis.com/upload/here") } };
            }
            if (path == "/upload/here")
            {
                var id = $"file{++next}";
                Files[id] = (uploading, await request.Content!.ReadAsByteArrayAsync(stop));
                Order.Insert(0, id);
                return Json(new { id });
            }
            if (path == "/drive/v3/files" && request.Method == HttpMethod.Post) return Json(new { id = $"folder{++next}" });
            if (path == "/drive/v3/files" && RefusesToList) return Json(new { error = "busy" }, HttpStatusCode.InternalServerError);
            if (path == "/drive/v3/files") return Json(new { files = Order.Select(id => new { id, name = Files[id].Name }) });
            var one = path.Split('/')[^1];
            if (request.Method == HttpMethod.Delete)
            {
                Files.Remove(one);
                Order.Remove(one);
                return new(HttpStatusCode.NoContent);
            }
            if (one.StartsWith("folder")) return Json(new { trashed = HidesFolder });
            var content = (byte[])Files[one].Content.Clone();
            OnReadBack?.Invoke();
            if (Damages) content[^1] ^= 1;
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
        }

        private static HttpResponseMessage Json(object answer, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(answer), Encoding.UTF8, "application/json") };
    }

    private readonly string folder = Directory.CreateTempSubdirectory("home-budget-connect-").FullName;
    private readonly FakePostman postman = new();
    private readonly FakeGoogle google = new();
    private readonly WebApplicationFactory<Program> app;

    public ConnectionTests()
    {
        app = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .UseEnvironment("Production")
            .UseSetting("ConnectionStrings:Budget", $"Data Source={Path.Combine(folder, "budget.db")};Pooling=False")
            .UseSetting("DataProtection:KeyPath", Path.Combine(folder, "keys"))
            .UseSetting("Backup:Folder", Path.Combine(folder, "backups"))
            .UseSetting("Backup:Keep", "3")
            .ConfigureTestServices(services => services
                .AddSingleton<IPostman>(postman)
                .AddSingleton<HttpMessageHandler>(google)
                .PostConfigureAll<GoogleOptions>(options => options.Backchannel = new HttpClient(google, disposeHandler: false))));
        Get<Logins>().AddAsync("Robin", Password).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        app.Dispose();
        Directory.Delete(folder, recursive: true);
    }

    private T Get<T>() where T : notnull => app.Services.GetRequiredService<T>();
    private HttpClient NewVisitor() => app.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new("https://localhost") });

    private static string Where(HttpResponseMessage answer) => new Uri(new("https://localhost"), answer.Headers.Location!).PathAndQuery;

    private static async Task<HttpResponseMessage> PostAsync(HttpClient visitor, string page, string to, params (string Name, string Value)[] fields)
    {
        var token = Regex.Match(await visitor.GetStringAsync(page), "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        return await visitor.PostAsync(to, new FormUrlEncodedContent(
            [new("__RequestVerificationToken", token), .. fields.Select(field => new KeyValuePair<string, string>(field.Name, field.Value))]));
    }

    private static Task<HttpResponseMessage> LogInAsync(HttpClient visitor, string name, string password) =>
        PostAsync(visitor, "/login", "/login", ("_handler", "login"), ("Form.Name", name), ("Form.Password", password));

    private async Task<HttpClient> RobinAsync()
    {
        var robin = NewVisitor();
        Assert.Equal("/", Where(await LogInAsync(robin, "Robin", Password)));
        return robin;
    }

    /// <summary>Goes along with Google, from the page that sends people there to the last page of the app's own.</summary>
    private static async Task<string> ThroughGoogleAsync(HttpClient visitor, HttpResponseMessage sent, string callback, string client = ClientId)
    {
        Assert.Equal("accounts.google.com", sent.Headers.Location!.Host);
        var asked = HttpUtility.ParseQueryString(sent.Headers.Location.Query);
        Assert.Equal($"https://localhost{callback}", asked["redirect_uri"]);
        Assert.Equal(client, asked["client_id"]);
        var back = await visitor.GetAsync($"{callback}?code=given&state={Uri.EscapeDataString(asked["state"]!)}");
        var last = await visitor.GetAsync(back.Headers.Location);
        return Where(last.Headers.Location is null ? back : last);
    }

    private async Task SetUpGoogleAsync(HttpClient robin)
    {
        await Get<GoogleClients>().SaveAsync(ClientId, "client secret");
        Assert.Equal("/setup/connections?google=added",
            await ThroughGoogleAsync(robin, await PostAsync(robin, "/setup/users", "/setup/google/add"), GoogleSignIn.Callback));
    }

    private async Task<List<string>> TextInDatabaseAsync()
    {
        await using var db = await Get<IDbContextFactory<BudgetDb>>().CreateDbContextAsync();
        return [.. (await db.EmailConnections.ToListAsync()).Select(one => one.ProtectedPassword), .. (await db.GoogleClients.ToListAsync()).Select(one => one.ProtectedSecret),
            .. (await db.DriveConnections.ToListAsync()).Select(one => one.ProtectedToken), .. (await db.RecoveryKeys.ToListAsync()).Select(one => one.ProtectedKey),
            .. (await db.Invites.ToListAsync()).Select(one => one.TokenHash)];
    }

    [Fact]
    public async Task Email_is_saved_only_when_a_test_message_gets_through()
    {
        var mail = Get<Mail>();
        postman.Refuses = true;
        var problem = await Assert.ThrowsAsync<SetupProblem>(() => mail.ConnectAsync("smtp.gmail.com", 587, "robin@example.com", "abcd efgh"));
        Assert.Contains("app password", problem.Message);
        Assert.Null(await mail.FindAsync());

        postman.Refuses = false;
        await mail.ConnectAsync("smtp.gmail.com", 587, "robin@example.com", "abcd efgh");
        Assert.Equal("abcdefgh", postman.Password);
        Assert.Equal("robin@example.com", postman.Sent.Single().To);
        Assert.DoesNotContain(await TextInDatabaseAsync(), text => text.Contains("abcdefgh"));

        postman.Refuses = true;
        await Assert.ThrowsAsync<SetupProblem>(() => mail.SendAsync("alex@example.com", "Hello", "Hello"));
        Assert.NotNull((await mail.FindAsync())!.Problem);
        await Assert.ThrowsAsync<SetupProblem>(() => mail.SendAsync("alex@example.com\r\nBcc: other@example.com", "Hello", "Hello"));
    }

    [Fact]
    public async Task An_invite_makes_one_login_and_then_stops_working()
    {
        var token = await Get<Invites>().MakeAsync("Robin");
        Assert.DoesNotContain(token, await TextInDatabaseAsync());
        var alex = NewVisitor();
        Assert.Contains("Robin invited you", await alex.GetStringAsync($"/invite/{token}"));

        Task<HttpResponseMessage> Accept(string name, string password, string? again = null) =>
            PostAsync(alex, $"/invite/{token}", $"/invite/{token}", ("_handler", "invite"), ("Form.Name", name), ("Form.Email", "alex@example.com"), ("Form.Password", password), ("Form.Again", again ?? password));
        Assert.Contains("don&#x27;t match", await (await Accept("Alex", Password, "other")).Content.ReadAsStringAsync());
        // Refused, and the invite is still good.
        Assert.Contains("at least 10", await (await Accept("Alex", "short")).Content.ReadAsStringAsync());
        Assert.Contains("already taken", await (await Accept("Robin", Password)).Content.ReadAsStringAsync());
        Assert.Equal("/", Where(await Accept("Alex", Password)));
        Assert.Equal(HttpStatusCode.OK, (await alex.GetAsync("/setup/users")).StatusCode);

        var used = await NewVisitor().GetAsync($"/invite/{token}");
        Assert.Equal(HttpStatusCode.Gone, used.StatusCode);
        Assert.Contains("already used", await used.Content.ReadAsStringAsync());
        await Assert.ThrowsAsync<SetupProblem>(() => Get<Invites>().AcceptAsync(token, "Sam", Password));
        Assert.Equal(["Alex", "Robin"], (await Get<Logins>().AllAsync()).Select(login => login.Name));
    }

    [Fact]
    public async Task An_old_or_cancelled_invite_does_nothing()
    {
        var invites = Get<Invites>();
        var (old, cancelled) = (await invites.MakeAsync("Robin"), await invites.MakeAsync("Robin"));
        await using (var db = await Get<IDbContextFactory<BudgetDb>>().CreateDbContextAsync())
        {
            var first = await db.Invites.OrderBy(invite => invite.Id).FirstAsync();
            first.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }
        await invites.CancelAsync((await invites.OpenAsync()).Single().Id);
        foreach (var token in new[] { old, cancelled }) await Assert.ThrowsAsync<SetupProblem>(() => invites.AcceptAsync(token, "Alex", Password));
        Assert.Single(await Get<Logins>().AllAsync());
    }

    [Fact]
    public async Task Google_only_lets_in_someone_who_added_it_and_passwords_keep_working()
    {
        Assert.DoesNotContain("Continue with Google", await NewVisitor().GetStringAsync("/login"));
        var robin = await RobinAsync();
        await Get<GoogleClients>().SaveAsync(ClientId, "client secret");
        // Not offered until someone has got through with it.
        Assert.DoesNotContain("Continue with Google", await NewVisitor().GetStringAsync("/login"));
        await SetUpGoogleAsync(robin);

        var later = NewVisitor();
        Assert.Contains("Continue with Google", await later.GetStringAsync("/login"));
        Assert.Equal("/forecast", await ThroughGoogleAsync(later, await PostAsync(later, "/login", "/login/google", ("returnUrl", "/forecast")), GoogleSignIn.Callback));
        Assert.Equal(HttpStatusCode.OK, (await later.GetAsync("/setup/users")).StatusCode);

        google.Person = "google-stranger";
        var stranger = NewVisitor();
        Assert.Equal("/login?google=unknown", await ThroughGoogleAsync(stranger, await PostAsync(stranger, "/login", "/login/google", ("returnUrl", "//evil.example")), GoogleSignIn.Callback));
        Assert.Equal(HttpStatusCode.Redirect, (await stranger.GetAsync("/setup/users")).StatusCode);
        Assert.Single(await Get<Logins>().AllAsync());

        Assert.Equal("/profile?google=removed", Where(await PostAsync(robin, "/profile", "/setup/google/remove")));
        google.Person = "google-person-1";
        var again = NewVisitor();
        Assert.Equal("/login?google=unknown", await ThroughGoogleAsync(again, await PostAsync(again, "/login", "/login/google"), GoogleSignIn.Callback));
        await RobinAsync();
        Assert.DoesNotContain(await TextInDatabaseAsync(), text => text.Contains("client secret"));
    }

    [Fact]
    public async Task A_new_Google_client_takes_over_only_once_it_works()
    {
        const string other = "456.apps.googleusercontent.com";
        await SetUpDriveAsync();
        var robin = await RobinAsync();
        var clients = Get<GoogleClients>();
        await clients.SaveAsync(other, "wrong secret");
        google.RefusedSecret = "wrong secret";
        Assert.Equal("/setup/connections?google=failed",
            await ThroughGoogleAsync(robin, await PostAsync(robin, "/profile", "/setup/google/add"), GoogleSignIn.Callback, other));

        // The old one goes on as if nothing happened, for logging in, the profile page and backups.
        async Task OldWorks()
        {
            var visitor = NewVisitor();
            Assert.Equal("/", await ThroughGoogleAsync(visitor, await PostAsync(visitor, "/login", "/login/google"), GoogleSignIn.Callback));
            Assert.Equal("/profile?google=added",
                await ThroughGoogleAsync(robin, await PostAsync(robin, "/profile", "/setup/google/add", ("back", "profile")), GoogleSignIn.Callback));
            await Get<Backup>().RunAsync();
            Assert.Null((await Get<Drive>().FindAsync()).Connection!.Problem);
        }
        await OldWorks();
        await clients.ForgetUntriedAsync();
        await OldWorks();

        await clients.SaveAsync(other, "right secret");
        await OldWorks();
        Assert.Equal("/setup/connections?google=added",
            await ThroughGoogleAsync(robin, await PostAsync(robin, "/profile", "/setup/google/add"), GoogleSignIn.Callback, other));
        var (inUse, untried) = await clients.FindAsync();
        Assert.Equal((other, null), (inUse!.ClientId, untried));
        Assert.Contains("Connect Google Drive again", (await Get<Drive>().FindAsync()).Connection!.Problem);
        var later = NewVisitor();
        Assert.Equal("/", await ThroughGoogleAsync(later, await PostAsync(later, "/login", "/login/google"), GoogleSignIn.Callback, other));
    }

    [Fact]
    public async Task A_locked_login_says_so_when_someone_uses_Google()
    {
        await SetUpGoogleAsync(await RobinAsync());
        for (var i = 0; i < 5; i++) await LogInAsync(NewVisitor(), "Robin", "a wrong password");
        var robin = NewVisitor();
        Assert.Equal("/login?google=locked", await ThroughGoogleAsync(robin, await PostAsync(robin, "/login", "/login/google"), GoogleSignIn.Callback));
        Assert.Contains("locked after five wrong passwords", await robin.GetStringAsync("/login?google=locked"));
    }

    [Theory]
    [InlineData("/setup/google/add")]
    [InlineData("/setup/google/remove")]
    [InlineData("/setup/drive/connect")]
    public async Task Another_site_cannot_send_the_forms(string address)
    {
        var robin = await RobinAsync();
        await SetUpGoogleAsync(robin);
        Assert.Equal(HttpStatusCode.BadRequest, (await robin.PostAsync(address, new FormUrlEncodedContent([]))).StatusCode);
        Assert.True((await Get<Logins>().AllAsync()).Single().HasGoogle);
    }

    [Fact]
    public async Task An_invite_can_be_accepted_with_Google_and_one_Google_account_is_one_login()
    {
        var robin = await RobinAsync();
        await SetUpGoogleAsync(robin);
        var token = await Get<Invites>().MakeAsync("Robin");
        var alex = NewVisitor();
        var page = $"/invite/{token}";
        Task<HttpResponseMessage> Ask() => PostAsync(alex, page, $"{page}/google");
        Task<HttpResponseMessage> Finish(HttpClient visitor, string from, string name, string password) =>
            PostAsync(visitor, from, $"{page}?with=google", ("_handler", "invite"), ("Form.Name", name), ("Form.UseGoogle", "true"), ("Form.Password", password), ("Form.Again", password));

        // Which way comes first, and neither way asks for anything yet.
        var choice = await alex.GetStringAsync(page);
        Assert.Contains("Continue with Google", choice);
        Assert.DoesNotContain("Form.Name", choice);
        Assert.Contains("Form.Name", await alex.GetStringAsync($"{page}?with=password"));

        // They pick the account, even if Google knows only one.
        Assert.Contains("prompt=select_account", (await Ask()).Headers.Location!.Query);
        Assert.Equal($"{page}?google=taken", await ThroughGoogleAsync(alex, await Ask(), GoogleSignIn.Callback));
        google.Person = "google-person-2";
        Assert.Equal($"{page}?with=google", await ThroughGoogleAsync(alex, await Ask(), GoogleSignIn.Callback));
        Assert.Equal(["Robin"], (await Get<Logins>().AllAsync()).Select(login => login.Name));
        var form = await alex.GetStringAsync($"{page}?with=google");
        Assert.Contains("value=\"Alex\"", form);
        Assert.Contains("alex@example.com", form);

        // Refused, and Google doesn't have to be asked again.
        Assert.Contains("already taken", await (await Finish(alex, $"{page}?with=google", "Robin", Password)).Content.ReadAsStringAsync());
        Assert.Contains("at least 10", await (await Finish(alex, $"{page}?with=google", "Alex", "")).Content.ReadAsStringAsync());
        Assert.Equal("/", Where(await Finish(alex, $"{page}?with=google", "Alex", Password)));
        Assert.Equal(HttpStatusCode.OK, (await alex.GetAsync("/setup/users")).StatusCode);
        Assert.Equal(new Login("Alex", true, true, CanReset: true), (await Get<Logins>().AllAsync())[0]);

        // Either way in works on its own.
        Assert.Equal("/", Where(await LogInAsync(NewVisitor(), "Alex", Password)));
        var later = NewVisitor();
        Assert.Equal("/", await ThroughGoogleAsync(later, await PostAsync(later, "/login", "/login/google"), GoogleSignIn.Callback));
    }

    [Fact]
    public async Task What_Google_said_only_counts_for_the_invite_it_was_asked_for()
    {
        await SetUpGoogleAsync(await RobinAsync());
        google.Person = "google-person-2";
        var (one, other) = ($"/invite/{await Get<Invites>().MakeAsync("Robin")}", $"/invite/{await Get<Invites>().MakeAsync("Robin")}");
        var alex = NewVisitor();
        Assert.Equal($"{one}?with=google", await ThroughGoogleAsync(alex, await PostAsync(alex, one, $"{one}/google"), GoogleSignIn.Callback));

        foreach (var visitor in new[] { alex, NewVisitor() })
        {
            Assert.Equal($"{other}?google=again", Where(await visitor.GetAsync($"{other}?with=google")));
            // The same when it ran out while someone was filling in the form.
            Assert.Equal($"{other}?google=again", Where(await PostAsync(visitor, $"{other}?with=password", $"{other}?with=google",
                ("_handler", "invite"), ("Form.Name", "Alex"), ("Form.Password", Password))));
        }
        Assert.Contains("Google has to check again", await alex.GetStringAsync($"{other}?google=again"));
        Assert.Equal(["Robin"], (await Get<Logins>().AllAsync()).Select(login => login.Name));
    }

    [Fact]
    public async Task A_login_from_before_backup_passwords_still_works_and_cannot_lock_itself_out()
    {
        await SetUpGoogleAsync(await RobinAsync());
        google.Person = "google-person-2";
        await Get<Invites>().AcceptAsync(await Get<Invites>().MakeAsync("Robin"), "Alex", null, new("Google", google.Person, "Google"));
        var alex = NewVisitor();
        Assert.Equal("/", await ThroughGoogleAsync(alex, await PostAsync(alex, "/login", "/login/google"), GoogleSignIn.Callback));

        Assert.Equal("/profile?google=password", Where(await PostAsync(alex, "/profile", "/setup/google/remove")));
        Assert.Contains("Alex", (await Assert.ThrowsAsync<SetupProblem>(Get<GoogleClients>().RemoveAsync)).Message);
    }

    private async Task<(HttpClient Alex, string Link)> AlexWithEmailAsync(string site = "https://localhost")
    {
        await Get<Mail>().ConnectAsync("smtp.example.com", 587, "robin@example.com", "secret");
        var page = $"/invite/{await Get<Invites>().MakeAsync("Robin")}";
        var alex = app.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new(site) });
        Task<HttpResponseMessage> Accept(string email) => PostAsync(alex, page, page,
            ("_handler", "invite"), ("Form.Name", "Alex"), ("Form.Email", email), ("Form.Password", Password), ("Form.Again", Password));
        Assert.Contains("Enter an email address", await (await Accept("")).Content.ReadAsStringAsync());
        Assert.Equal("/", Where(await Accept("alex@example.com")));
        return (alex, await LinkAsync("Confirm your email"));
    }

    /// <summary>Links go out in the background, so this waits for the next one.</summary>
    private async Task<string> LinkAsync(string subject)
    {
        for (var tries = 0; tries < 100; tries++, await Task.Delay(50))
        {
            var (to, _, body) = postman.Sent.ToList().Find(one => one.Subject.StartsWith(subject));
            if (body is null) continue;
            Assert.Equal("alex@example.com", to);
            postman.Sent.Clear();
            return Regex.Match(body, "https://\\S+").Value;
        }
        throw new TimeoutException($"No message called {subject}.");
    }

    private static Task<HttpResponseMessage> ForgetAsync(HttpClient visitor, string who) =>
        PostAsync(visitor, "/forgot-password", "/forgot-password", ("_handler", "forgot"), ("Form.Who", who));

    [Fact]
    public async Task A_forgotten_password_can_be_replaced_once_with_a_link_to_a_confirmed_address()
    {
        var (alex, confirm) = await AlexWithEmailAsync();
        var visitor = NewVisitor();

        // Not before it's confirmed, and only Alex can confirm it.
        Assert.Equal("/forgot-password?sent=yes", Where(await ForgetAsync(visitor, "Alex")));
        Assert.StartsWith("/login", Where(await visitor.GetAsync(confirm)));
        Assert.Equal("/profile?saved=unconfirmed", Where(await (await RobinAsync()).GetAsync(confirm)));
        Assert.Equal("/profile?saved=unconfirmed", Where(await alex.GetAsync($"{confirm[..^9]}")));
        Assert.Contains("Open the link in the email to alex@example.com", await alex.GetStringAsync("/"));
        Assert.Equal("/profile?saved=confirmed", Where(await alex.GetAsync(confirm)));
        Assert.Equal("/profile?saved=confirmed", Where(await alex.GetAsync(confirm)));
        Assert.DoesNotContain("Open the link in the email", await alex.GetStringAsync("/"));
        // Someone else whose own address is confirmed still can't be told that this one is.
        var robin = await RobinAsync();
        google.Email = "robin@example.com";
        await SetUpGoogleAsync(robin);
        Assert.Equal("/profile?saved=unconfirmed", Where(await robin.GetAsync(confirm)));
        Assert.Empty(postman.Sent);

        // The same answer whether or not there is such a login.
        Assert.Equal("/forgot-password?sent=yes", Where(await ForgetAsync(visitor, "nobody@example.com")));
        Assert.Equal("/forgot-password?sent=yes", Where(await ForgetAsync(visitor, "ALEX@example.com")));
        var link = await LinkAsync("Reset your");
        // Another one right away isn't sent.
        await ForgetAsync(visitor, "Alex");

        Task<HttpResponseMessage> Reset(string password, string again) => PostAsync(visitor, link, link, ("_handler", "reset"), ("Form.Password", password), ("Form.Again", again));
        Assert.Contains("For <b>Alex</b>", await visitor.GetStringAsync(link));
        Assert.Contains("don&#x27;t match", await (await Reset("a whole new password", "another")).Content.ReadAsStringAsync());
        Assert.Contains("at least 10", await (await Reset("short", "short")).Content.ReadAsStringAsync());
        Assert.Equal("/login?reset=done", Where(await Reset("a whole new password", "a whole new password")));

        Assert.Equal(HttpStatusCode.Gone, (await visitor.GetAsync(link)).StatusCode);
        Assert.Equal("/reset-password", Where(await PostAsync(visitor, "/login", link, ("_handler", "reset"), ("Form.Password", Password), ("Form.Again", Password))));
        Assert.Equal(HttpStatusCode.OK, (await LogInAsync(NewVisitor(), "Alex", Password)).StatusCode);
        Assert.Equal("/", Where(await LogInAsync(NewVisitor(), "Alex", "a whole new password")));
        await Task.Delay(300);
        Assert.Empty(postman.Sent);
    }

    [Fact]
    public async Task A_reset_link_never_goes_to_an_address_that_a_stranger_made_up()
    {
        var (alex, confirm) = await AlexWithEmailAsync();
        await alex.GetAsync(confirm);
        var stranger = app.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new("https://evil.example") });
        await ForgetAsync(stranger, "Alex");
        Assert.StartsWith("https://localhost/reset-password", await LinkAsync("Reset your"));
    }

    [Fact]
    public async Task A_new_address_takes_the_password_and_replaces_the_old_one_once_it_is_confirmed()
    {
        var (alex, confirm) = await AlexWithEmailAsync();
        await alex.GetAsync(confirm);
        await ForgetAsync(NewVisitor(), "Alex");
        var link = await LinkAsync("Reset your");

        Task<HttpResponseMessage> Change(string email, string password = Password) =>
            PostAsync(alex, "/profile", "/profile", ("_handler", "email"), ("EmailForm.Email", email), ("EmailForm.Password", password));
        Assert.Contains("Enter an email address", await (await Change("nonsense")).Content.ReadAsStringAsync());
        Assert.Contains("password now isn&#x27;t right", await (await Change("other@example.com", "a wrong password")).Content.ReadAsStringAsync());
        Assert.Empty(postman.Sent);
        Assert.Equal("/profile?saved=email", Where(await Change("other@example.com")));
        var sent = postman.Sent.Single();
        Assert.Equal("other@example.com", sent.To);

        // A typo in the new one changes nothing yet.
        Assert.Equal(HttpStatusCode.OK, (await NewVisitor().GetAsync(link)).StatusCode);
        Assert.Contains("to other@example.com to finish", await alex.GetStringAsync("/profile"));
        Assert.True((await Get<Logins>().AllAsync())[0].CanReset);

        Assert.Equal("/profile?saved=confirmed", Where(await alex.GetAsync(Regex.Match(sent.Body, "https://\\S+").Value)));
        Assert.Equal(HttpStatusCode.Gone, (await NewVisitor().GetAsync(link)).StatusCode);
        Assert.Contains("goes to other@example.com", await alex.GetStringAsync("/profile"));
    }

    [Fact]
    public async Task An_address_saved_before_the_app_had_email_gets_its_link_later()
    {
        var robin = await RobinAsync();
        Task<HttpResponseMessage> Save(string email) => PostAsync(robin, "/profile", "/profile", ("_handler", "email"), ("EmailForm.Email", email), ("EmailForm.Password", Password));
        Assert.Equal("/profile?saved=waiting", Where(await Save("alex@example.com")));
        Assert.Contains("alex@example.com is saved", await robin.GetStringAsync("/profile?saved=waiting"));
        await Get<Mail>().ConnectAsync("smtp.example.com", 587, "robin@example.com", "secret");
        Get<Recovery>().StartWaiting();
        Assert.Equal("/profile?saved=confirmed", Where(await robin.GetAsync(await LinkAsync("Confirm your email"))));
    }

    [Fact]
    public async Task A_link_that_did_not_go_out_can_be_asked_for_again_right_away()
    {
        var (alex, confirm) = await AlexWithEmailAsync();
        await alex.GetAsync(confirm);
        postman.Refuses = true;
        await ForgetAsync(NewVisitor(), "Alex");
        for (var tries = 0; tries < 100 && (await Get<Mail>().FindAsync())!.Problem is null; tries++) await Task.Delay(50);
        await Task.Delay(100);
        postman.Refuses = false;
        await ForgetAsync(NewVisitor(), "Alex");
        await LinkAsync("Reset your");
    }

    [Theory]
    [InlineData(true, true, "", "alex@example.com", true)]
    [InlineData(true, false, "", "alex@example.com", false)]
    [InlineData(false, true, "other@example.com", "other@example.com", false)]
    public async Task With_Google_its_address_is_offered_and_another_one_can_be_given(bool usesGoogle, bool isChecked, string typed, string kept, bool isConfirmed)
    {
        await SetUpGoogleAsync(await RobinAsync());
        (google.Person, google.IsEmailChecked) = ("google-person-2", isChecked);
        var page = $"/invite/{await Get<Invites>().MakeAsync("Robin")}";
        var alex = NewVisitor();
        await ThroughGoogleAsync(alex, await PostAsync(alex, page, $"{page}/google"), GoogleSignIn.Callback);

        Task<HttpResponseMessage> Finish(bool uses, string email) => PostAsync(alex, $"{page}?with=google", $"{page}?with=google", [("_handler", "invite"), ("Form.Name", "Alex"),
            .. uses ? [("Form.UseGoogle", "true")] : Array.Empty<(string, string)>(), ("Form.Email", email), ("Form.Password", Password), ("Form.Again", Password)]);
        Assert.Contains("Enter an email address", await (await Finish(false, "")).Content.ReadAsStringAsync());
        Assert.Equal("/", Where(await Finish(usesGoogle, typed)));

        await using var db = await Get<IDbContextFactory<BudgetDb>>().CreateDbContextAsync();
        var user = await db.Users.SingleAsync(user => user.UserName == "Alex");
        Assert.Equal((kept, isConfirmed), (user.Email, user.EmailConfirmed));
    }

    [Fact]
    public async Task A_login_without_an_address_takes_the_one_from_Google()
    {
        var robin = await RobinAsync();
        Assert.False((await Get<Logins>().AllAsync()).Single().CanReset);
        await SetUpGoogleAsync(robin);
        Assert.True((await Get<Logins>().AllAsync()).Single().CanReset);
    }

    [Fact]
    public async Task The_Google_picture_is_copied_shown_only_to_its_owner_and_deleted_with_the_account()
    {
        var robin = await RobinAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await robin.GetAsync("/profile/picture")).StatusCode);
        google.Picture = "https://elsewhere.example/robin.png";
        await SetUpGoogleAsync(robin);
        Assert.Equal(HttpStatusCode.NotFound, (await robin.GetAsync("/profile/picture")).StatusCode);

        google.Picture = "https://lh3.googleusercontent.com/a/robin";
        robin = NewVisitor();
        Assert.Equal("/", await ThroughGoogleAsync(robin, await PostAsync(robin, "/login", "/login/google"), GoogleSignIn.Callback));
        var picture = await robin.GetAsync("/profile/picture");
        Assert.Equal("image/png", picture.Content.Headers.ContentType!.MediaType);
        Assert.Equal([1, 2, 3], await picture.Content.ReadAsByteArrayAsync());
        Assert.Contains("profile/picture?v=", await robin.GetStringAsync("/profile"));

        await Get<Logins>().AddAsync("Alex", Password);
        var alex = NewVisitor();
        await LogInAsync(alex, "Alex", Password);
        Assert.Equal(HttpStatusCode.NotFound, (await alex.GetAsync("/profile/picture")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await NewVisitor().GetAsync("/profile/picture")).StatusCode);

        await PostAsync(robin, "/profile", "/setup/google/remove");
        Assert.Equal(HttpStatusCode.NotFound, (await robin.GetAsync("/profile/picture")).StatusCode);
    }

    [Fact]
    public async Task People_change_their_own_name_and_password_and_stay_logged_in()
    {
        await Get<Logins>().AddAsync("Alex", Password);
        var robin = await RobinAsync();
        Task<HttpResponseMessage> Rename(string name) => PostAsync(robin, "/profile", "/profile", ("_handler", "name"), ("NameForm.Name", name));
        Task<HttpResponseMessage> Change(string now, string to, string again) => PostAsync(robin, "/profile", "/profile",
            ("_handler", "password"), ("PasswordForm.Now", now), ("PasswordForm.New", to), ("PasswordForm.Again", again));

        Assert.Contains("already taken", await (await Rename("alex")).Content.ReadAsStringAsync());
        Assert.Equal("/profile?saved=name", Where(await Rename("Robbie")));
        Assert.Contains("Robbie", await robin.GetStringAsync("/profile"));

        const string next = "another long password";
        Assert.Contains("isn&#x27;t right", await (await Change("wrong password", next, next)).Content.ReadAsStringAsync());
        Assert.Contains("don&#x27;t match", await (await Change(Password, next, "other")).Content.ReadAsStringAsync());
        Assert.Equal("/profile?saved=password", Where(await Change(Password, next, next)));
        Assert.Equal(HttpStatusCode.OK, (await robin.GetAsync("/profile")).StatusCode);

        var later = NewVisitor();
        Assert.Equal(HttpStatusCode.OK, (await LogInAsync(later, "Robbie", Password)).StatusCode);
        Assert.Equal("/", Where(await LogInAsync(later, "Robbie", next)));
    }

    private async Task<string> SetUpDriveAsync()
    {
        var robin = await RobinAsync();
        await SetUpGoogleAsync(robin);
        var sent = await PostAsync(robin, "/profile", "/setup/drive/connect");
        var asked = HttpUtility.ParseQueryString(sent.Headers.Location!.Query);
        Assert.Contains("https://www.googleapis.com/auth/drive.file", asked["scope"]!.Split(' '));
        Assert.Equal(("offline", "consent"), (asked["access_type"], asked["prompt"]));
        Assert.Equal("/setup/connections?drive=connected", await ThroughGoogleAsync(robin, sent, GoogleSignIn.DriveCallback));

        // Nothing leaves before someone has the key.
        await Get<Backup>().RunAsync();
        Assert.Empty(google.Files);
        var key = LockedBackup.NewKey();
        await Assert.ThrowsAsync<SetupProblem>(() => Get<Drive>().UseKeyAsync(key, LockedBackup.NewKey()));
        await Get<Drive>().UseKeyAsync(key, $" {key.ToLowerInvariant().Replace("-", " ")} ");
        return key;
    }

    [Fact]
    public async Task Backups_are_encrypted_checked_and_only_the_newest_are_kept()
    {
        var key = await SetUpDriveAsync();
        for (var i = 0; i < 5; i++) await Get<Backup>().RunAsync();
        Assert.Equal(3, google.Files.Count);
        Assert.All(google.Files.Values, file =>
        {
            Assert.EndsWith(".hbb", file.Name);
            Assert.DoesNotContain("SQLite", Encoding.Latin1.GetString(file.Content));
            Assert.DoesNotContain("Robin", Encoding.Latin1.GetString(file.Content));
        });
        var (kept, _) = await Get<Drive>().FindAsync();
        Assert.Equal(("alex@example.com", null), (kept!.Email, kept.Problem));
        Assert.NotNull(kept.LastBackup);
        Assert.DoesNotContain(await TextInDatabaseAsync(), text => text.Contains("lasting") || text.Contains(LockedBackup.Clean(key)!));
        await Assert.ThrowsAsync<SetupProblem>(Get<GoogleClients>().RemoveAsync);
    }

    [Fact]
    public async Task A_backup_that_cannot_be_opened_again_does_not_count()
    {
        await SetUpDriveAsync();
        google.Damages = true;
        await Assert.ThrowsAsync<SetupProblem>(Get<Backup>().RunAsync);
        var (kept, _) = await Get<Drive>().FindAsync();
        Assert.Null(kept!.LastBackup);
        Assert.Contains("damaged", kept.Problem);
        // It would look like the newest good one.
        Assert.Empty(google.Files);

        (google.Damages, google.HidesFolder) = (false, true);
        await Get<Backup>().RunAsync();
        (var after, _) = await Get<Drive>().FindAsync();
        Assert.Null(after!.Problem);
        Assert.NotEqual(kept.FolderId, after.FolderId);

        google.IsRevoked = true;
        Assert.Contains("Connect it again", (await Assert.ThrowsAsync<SetupProblem>(Get<Backup>().RunAsync)).Message);
        Assert.NotNull(Get<BackupStore>().Latest);
    }

    [Fact]
    public async Task Any_failure_on_the_way_to_Drive_is_kept_but_not_a_failed_tidy_up()
    {
        await SetUpDriveAsync();
        google.OnReadBack = () => throw new IOException("No space left");
        Assert.Contains("No space left", (await Assert.ThrowsAsync<SetupProblem>(Get<Backup>().RunAsync)).Message);
        var (kept, _) = await Get<Drive>().FindAsync();
        Assert.Contains("No space left", kept!.Problem);
        Assert.Empty(google.Files);

        (google.OnReadBack, google.RefusesToList) = (null, true);
        await Get<Backup>().RunAsync();
        (kept, _) = await Get<Drive>().FindAsync();
        Assert.Null(kept!.Problem);
        Assert.NotNull(kept.LastBackup);
    }

    [Fact]
    public async Task One_file_and_the_key_bring_everything_back_on_another_server()
    {
        await Get<Mail>().ConnectAsync("smtp.example.com", 587, "robin@example.com", "the mail password");
        var key = await SetUpDriveAsync();
        await File.WriteAllTextAsync(Path.Combine(folder, "plaid-connections.key"), "kept banks");
        await Get<Backup>().RunAsync();

        var server = Directory.CreateDirectory(Path.Combine(folder, "another")).FullName;
        var file = Path.Combine(server, "downloaded.hbb");
        await File.WriteAllBytesAsync(file, google.Files.Values.Single().Content);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Budget"] = $"Data Source={Path.Combine(server, "budget.db")};Pooling=False",
            ["DataProtection:KeyPath"] = Path.Combine(server, "keys"), ["TimeZone"] = "America/Chicago",
        }).Build();
        // The new server already started once, so it has an empty budget and a key of its own.
        await File.WriteAllTextAsync(Path.Combine(server, "budget.db"), "something else");

        Task<int> Restore(string typed) => RestoreCommand.RunAsync(config, [file], _ => typed);
        Assert.Equal(1, await Restore(LockedBackup.NewKey()));
        Assert.Equal("something else", await File.ReadAllTextAsync(Path.Combine(server, "budget.db")));
        // A file where the keys go, so it fails after the backup opened.
        await File.WriteAllTextAsync(Path.Combine(server, "keys"), "in the way");
        Assert.Equal(1, await Restore(key));
        Assert.Equal("something else", await File.ReadAllTextAsync(Path.Combine(server, "budget.db")));
        Assert.Empty(Directory.GetDirectories(server));
        File.Delete(Path.Combine(server, "keys"));
        Assert.Equal(0, await Restore(key));
        Assert.Equal("kept banks", await File.ReadAllTextAsync(Path.Combine(server, "plaid-connections.key")));
        Assert.Single(Directory.GetDirectories(server, "before-restore-*"));
        Assert.False(Directory.Exists(Path.Combine(server, "restoring")));

        var services = new ServiceCollection();
        services.AddDataProtection().SetApplicationName("HomeBudget").PersistKeysToFileSystem(new(Path.Combine(server, "keys")));
        services.AddDbContextFactory<BudgetDb>(options => options.UseSqlite(config.GetConnectionString("Budget")));
        await using var there = services.BuildServiceProvider();
        var databases = there.GetRequiredService<IDbContextFactory<BudgetDb>>();
        // It can use what the old server had saved, without connecting anything again.
        var mail = new Mail(databases, new Secrets(there.GetRequiredService<IDataProtectionProvider>()), postman, NullLogger<Mail>.Instance);
        await mail.SendAsync("alex@example.com", "Hello", "Hello");
        Assert.Equal("the mail password", postman.Password);
        await using var db = await databases.CreateDbContextAsync();
        Assert.Equal("Robin", (await db.Users.SingleAsync()).UserName);
    }

    [Fact]
    public void Keys_can_be_typed_loosely_but_not_wrong()
    {
        var key = LockedBackup.NewKey();
        Assert.Equal(39, key.Length);
        Assert.Equal(key.Replace("-", ""), LockedBackup.Clean(key.ToLowerInvariant()));
        Assert.Equal(new string('1', 32), LockedBackup.Clean(new string('l', 32)));
        Assert.Null(LockedBackup.Clean(key[..^1]));
        Assert.Null(LockedBackup.Clean(null));
        Assert.NotEqual(key, LockedBackup.NewKey());
    }
}
