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
        public bool IsRevoked { get; set; }
        public bool Damages { get; set; }
        public bool HidesFolder { get; set; }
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
                return Json(new { access_token = "short", refresh_token = "lasting", token_type = "Bearer", expires_in = 3600 });
            }
            if (path.Contains("userinfo")) return Json(new { sub = Person, id = Person, name = "Alex", email = "alex@example.com", picture = Picture });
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
    private static async Task<string> ThroughGoogleAsync(HttpClient visitor, HttpResponseMessage sent, string callback)
    {
        Assert.Equal("accounts.google.com", sent.Headers.Location!.Host);
        var asked = HttpUtility.ParseQueryString(sent.Headers.Location.Query);
        Assert.Equal($"https://localhost{callback}", asked["redirect_uri"]);
        Assert.Equal(ClientId, asked["client_id"]);
        var back = await visitor.GetAsync($"{callback}?code=given&state={Uri.EscapeDataString(asked["state"]!)}");
        return Where(await visitor.GetAsync(back.Headers.Location));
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

        Task<HttpResponseMessage> Accept(string name, string password, string again) =>
            PostAsync(alex, $"/invite/{token}", $"/invite/{token}", ("_handler", "invite"), ("Form.Name", name), ("Form.Password", password), ("Form.Again", again));
        Assert.Contains("don&#x27;t match", await (await Accept("Alex", Password, "other")).Content.ReadAsStringAsync());
        // Refused, and the invite is still good.
        Assert.Contains("at least 10", await (await Accept("Alex", "short", "short")).Content.ReadAsStringAsync());
        Assert.Contains("already taken", await (await Accept("Robin", Password, Password)).Content.ReadAsStringAsync());
        Assert.Equal("/", Where(await Accept("Alex", Password, Password)));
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

        Assert.Equal("/profile?google=removed", Where(await robin.PostAsync("/setup/google/remove", null)));
        google.Person = "google-person-1";
        var again = NewVisitor();
        Assert.Equal("/login?google=unknown", await ThroughGoogleAsync(again, await PostAsync(again, "/login", "/login/google"), GoogleSignIn.Callback));
        await RobinAsync();
        Assert.DoesNotContain(await TextInDatabaseAsync(), text => text.Contains("client secret"));
    }

    [Fact]
    public async Task An_invite_can_be_accepted_with_Google_and_one_Google_account_is_one_login()
    {
        var robin = await RobinAsync();
        await SetUpGoogleAsync(robin);
        var token = await Get<Invites>().MakeAsync("Robin");
        var alex = NewVisitor();
        Task<HttpResponseMessage> Ask(string name) => PostAsync(alex, $"/invite/{token}", $"/invite/{token}/google", ("name", name));

        Assert.Equal($"/invite/{token}?google=taken", await ThroughGoogleAsync(alex, await Ask("Alex"), GoogleSignIn.Callback));
        google.Person = "google-person-2";
        Assert.Equal($"/invite/{token}?google=name", await ThroughGoogleAsync(alex, await Ask("Robin"), GoogleSignIn.Callback));
        Assert.Equal("/", await ThroughGoogleAsync(alex, await Ask("Alex"), GoogleSignIn.Callback));
        Assert.Equal(HttpStatusCode.OK, (await alex.GetAsync("/setup/users")).StatusCode);

        // Nobody can lock themselves out.
        Assert.Equal("/profile?google=password", Where(await alex.PostAsync("/setup/google/remove", null)));
        Assert.Contains("Alex", (await Assert.ThrowsAsync<SetupProblem>(Get<GoogleClients>().RemoveAsync)).Message);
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
        Assert.Contains("Get my Google picture", await robin.GetStringAsync("/profile"));
        Assert.Equal("/profile?google=added",
            await ThroughGoogleAsync(robin, await PostAsync(robin, "/profile", "/setup/google/add", ("back", "profile")), GoogleSignIn.Callback));
        var picture = await robin.GetAsync("/profile/picture");
        Assert.Equal("image/png", picture.Content.Headers.ContentType!.MediaType);
        Assert.Equal([1, 2, 3], await picture.Content.ReadAsByteArrayAsync());
        Assert.Contains("profile/picture?v=", await robin.GetStringAsync("/profile"));

        await Get<Logins>().AddAsync("Alex", Password);
        var alex = NewVisitor();
        await LogInAsync(alex, "Alex", Password);
        Assert.Equal(HttpStatusCode.NotFound, (await alex.GetAsync("/profile/picture")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await NewVisitor().GetAsync("/profile/picture")).StatusCode);

        await robin.PostAsync("/setup/google/remove", null);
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
        var sent = await robin.PostAsync("/setup/drive/connect", null);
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
    public async Task One_file_and_the_key_bring_everything_back_on_another_server()
    {
        await Get<Mail>().ConnectAsync("smtp.example.com", 587, "robin@example.com", "the mail password");
        var key = await SetUpDriveAsync();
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

        async Task<int> Restore(string typed)
        {
            var before = Console.In;
            Console.SetIn(new StringReader(typed));
            try
            {
                return await RestoreCommand.RunAsync(config, [file]);
            }
            finally
            {
                Console.SetIn(before);
            }
        }
        if (!Console.IsInputRedirected) return; // The command would wait for a person to type.
        Assert.Equal(1, await Restore(LockedBackup.NewKey()));
        Assert.Equal("something else", await File.ReadAllTextAsync(Path.Combine(server, "budget.db")));
        Assert.Equal(0, await Restore(key));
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
