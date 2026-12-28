using System.Globalization;
using HomeBudget.Budgeting;
using HomeBudget.Cli;
using HomeBudget.Components;
using HomeBudget.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture =
    CultureInfo.GetCultureInfo("en-US");

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.Configure<CircuitOptions>(config.GetSection("Circuit"));

builder.Services.AddDbContextFactory<BudgetDb>(options => options.UseSqlite(config.GetConnectionString("Budget")));
builder.Services.AddSingleton<BudgetStore>();

// These keys sign the login cookie. Kept next to the database so logins survive a new container.
var keyPath = Directory.CreateDirectory(config.GetRequiredSection("DataProtection:KeyPath").Value!);
builder.Services.AddDataProtection().SetApplicationName("HomeBudget").PersistKeysToFileSystem(keyPath);

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();
builder.Services.AddIdentityCore<IdentityUser>()
    .AddEntityFrameworkStores<BudgetDb>()
    .AddSignInManager()
    .AddDefaultTokenProviders();
builder.Services.Configure<IdentityOptions>(config.GetSection("Identity"));
builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/login";
    options.ExpireTimeSpan = TimeSpan.FromDays(config.GetValue("Login:StaySignedInDays", 30));
    options.SlidingExpiration = true;
});

// Everything needs a login unless it says otherwise.
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    foreach (var network in config.GetSection("Proxy:TrustedNetworks").Get<string[]>() ?? [])
        options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
});

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<BudgetDb>();
    var database = db.Database;
    if (new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(database.GetConnectionString()).DataSource is { } file &&
        Path.GetDirectoryName(Path.GetFullPath(file)) is { } folder)
        Directory.CreateDirectory(folder);
    await database.MigrateAsync();
    if (!await db.Budgets.AnyAsync()) await DemoData.SeedAsync(db);
}

if (args is [CreateUserCommand.Name, .. var rest])
    return await CreateUserCommand.RunAsync(app.Services, rest);

app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment()) app.UseExceptionHandler("/error", createScopeForErrors: true);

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

app.Run();
return 0;
