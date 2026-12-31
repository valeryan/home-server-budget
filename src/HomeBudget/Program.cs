using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using HomeBudget.Backups;
using HomeBudget.Bank;
using HomeBudget.Budgeting;
using HomeBudget.Cli;
using HomeBudget.Components;
using HomeBudget.Connections;
using HomeBudget.Data;
using HomeBudget.Receipts;
using HomeBudget.Rules;
using HomeBudget.Setup;
using HomeBudget.Spending;
using HomeBudget.Suggestions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture =
    CultureInfo.GetCultureInfo("en-US");

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.Configure<CircuitOptions>(config.GetSection("Circuit"));

builder.Services.AddDbContextFactory<BudgetDb>(options => options.UseSqlite(config.GetConnectionString("Budget")));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<HomeClock>();
builder.Services.AddSingleton<SetupStore>();
builder.Services.AddSingleton<BudgetChanges>();
builder.Services.AddSingleton<SpendingStore>();
builder.Services.AddSingleton<RuleStore>();
builder.Services.AddSingleton<BankSync>();
builder.Services.AddSingleton<Plaid>(_ => new());
builder.Services.AddSingleton<PlaidVault>();
builder.Services.AddSingleton<PlaidBanks>();
builder.Services.AddSingleton<StartOver>();
builder.Services.AddHostedService<PlaidPickUp>();
builder.Services.AddHostedService<ScheduledBankSync>();
builder.Services.AddSingleton<WizardStore>();
builder.Services.AddSingleton<Ollama>();
builder.Services.AddSingleton<ILabeler>(services => services.GetRequiredService<Ollama>());
builder.Services.AddSingleton<IReceiptReader>(services => services.GetRequiredService<Ollama>());
builder.Services.AddSingleton<Labeling>();
builder.Services.AddHostedService(services => services.GetRequiredService<Labeling>());
builder.Services.AddSingleton<ReceiptStore>();
builder.Services.AddSingleton<Reading>();
builder.Services.AddHostedService(services => services.GetRequiredService<Reading>());
builder.Services.AddSingleton<Logins>();
builder.Services.AddSingleton<Secrets>();
builder.Services.AddSingleton<IPostman, SmtpPostman>();
builder.Services.AddSingleton<Mail>();
builder.Services.AddSingleton<Invites>();
builder.Services.AddSingleton<Recovery>();
builder.Services.AddSingleton<Drive>();
builder.Services.AddSingleton<Pictures>();
builder.Services.AddSingleton<BackupStore>();
builder.Services.AddSingleton<Backup>();
builder.Services.AddHostedService<NightlyBackup>();

// These keys sign the login cookie and encrypt saved connections. Kept next to the database so logins survive a new container.
var keyPath = Directory.CreateDirectory(config.GetRequiredSection("DataProtection:KeyPath").Value!);
builder.Services.AddDataProtection().SetApplicationName("HomeBudget").PersistKeysToFileSystem(keyPath);

builder.Services.AddScoped<ChosenBudget>();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<AuthenticationStateProvider, LoginRevalidation>();
// How soon a changed password signs out everyone still using the old one.
builder.Services.Configure<SecurityStampValidatorOptions>(options => 
    options.ValidationInterval = config.GetValue("Login:RecheckEvery", TimeSpan.FromMinutes(5)));
builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme).AddGoogleSignIn().AddIdentityCookies();
builder.Services.AddIdentityCore<IdentityUser>()
    .AddEntityFrameworkStores<BudgetDb>()
    .AddSignInManager()
    .AddDefaultTokenProviders()
    .AddTokenProvider<ResetCodes>(ResetCodes.Name);
builder.Services.Configure<IdentityOptions>(config.GetSection("Identity"));
builder.Services.Configure<IdentityOptions>(options => options.Tokens.PasswordResetTokenProvider = ResetCodes.Name);
builder.Services.ConfigureExternalCookie(options => options.ExpireTimeSpan = GoogleSignIn.TimeToFinish);
builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/login";
    options.ExpireTimeSpan = TimeSpan.FromDays(config.GetValue("Login:StaySignedInDays", 30));
    options.SlidingExpiration = true;
});

// Everything needs a login unless it says otherwise.
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

// Lockout stops guessing at one name. This stops one address from trying many names.
string[] beforeLogin = ["/login", "/invite", "/forgot-password", "/reset-password"];
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (rejected, stop) =>
        await rejected.HttpContext.Response.WriteAsync("Too many tries. Wait 15 minutes, then go back and log in.", stop);
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        HttpMethods.IsPost(context.Request.Method) && beforeLogin.Any(page => context.Request.Path.StartsWithSegments(page))
            ? RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new()
            {
                PermitLimit = config.GetValue("Login:TriesPerAddress", 20),
                Window = config.GetValue("Login:TriesWindow", TimeSpan.FromMinutes(15)),
            })
            : RateLimitPartition.GetNoLimiter("not a login"));
});

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    foreach (var network in config.GetSection("Proxy:TrustedNetworks").Get<string[]>() ?? [])
        options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
});

var app = builder.Build();

// Before the database is opened, because this puts another one in its place.
if (args is [RestoreCommand.Name, .. var restore])
    return await RestoreCommand.RunAsync(app.Configuration, restore);

await using (var scope = app.Services.CreateAsyncScope())
{
    var database = scope.ServiceProvider.GetRequiredService<BudgetDb>().Database;
    var file = Path.GetFullPath(new SqliteConnectionStringBuilder(database.GetConnectionString()).DataSource);
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    // An update that changes the database starts with a copy of how it was.
    if (File.Exists(file) && (await database.GetPendingMigrationsAsync()).Any())
        await app.Services.GetRequiredService<BackupStore>().RunAsync();
    await database.MigrateAsync();
}

if (args is [CreateUserCommand.Name, .. var rest])
    return await CreateUserCommand.RunAsync(app.Services, rest);
if (args is [TakeBanksCommand.Name, .. var other])
    return await TakeBanksCommand.RunAsync(app.Services, other);

app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment()) app.UseExceptionHandler("/error", createScopeForErrors: true);

app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets().AllowAnonymous();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.MapPost("/logout", async (SignInManager<IdentityUser> signIn) =>
{
    await signIn.SignOutAsync();
    return Results.LocalRedirect("/login");
});

app.MapGet("/profile/email/confirm", async (string? user, string? email, string? code, ClaimsPrincipal who, UserManager<IdentityUser> users, SignInManager<IdentityUser> signIn) =>
{
    // Takes a login, so someone who got the link by mistake can't confirm that the address is right.
    if (await users.GetUserAsync(who) is not { } me || !await Recovery.ConfirmAsync(users, me, user, email, code)) return Results.LocalRedirect("/profile?saved=unconfirmed");
    await signIn.RefreshSignInAsync(me);
    return Results.LocalRedirect("/profile?saved=confirmed");
});
app.MapGoogle();
app.MapReceipts();
app.MapPlaid();

app.Run();
return 0;
