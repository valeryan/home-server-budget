using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Setup;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HomeBudget.Connections;

/// <summary>Keeps what Google knows this app by.</summary>
public class GoogleClients(IDbContextFactory<BudgetDb> databases, Secrets secrets, HomeClock clock, IServiceProvider services)
{
    /// <summary>The client in use, and a new one that nobody has got through with yet.</summary>
    public async Task<(GoogleClient? InUse, GoogleClient? Untried)> FindAsync()
    {
        await using var db = await databases.CreateDbContextAsync();
        var all = await db.GoogleClients.AsNoTracking().ToListAsync();
        return (all.Find(client => client.WorkedAt is not null), all.Find(client => client.WorkedAt is null));
    }

    /// <summary>Whether to offer signing in with Google.</summary>
    public async Task<bool> WorksAsync() => (await FindAsync()).InUse is not null;

    /// <summary>The ID and secret, for asking Google something. Null if there aren't any.</summary>
    public (string Id, string Secret)? Open(bool untried = false)
    {
        using var db = databases.CreateDbContext();
        return db.GoogleClients.AsNoTracking().SingleOrDefault(client => client.WorkedAt == null == untried) is { } client
            ? (client.ClientId, secrets.Open(client.ProtectedSecret, "The Google client secret")) : null;
    }

    /// <summary>Keeps a new client to try. One that already works stays in use until this one does too.</summary>
    public async Task SaveAsync(string id, string secret)
    {
        (id, secret) = (id.Trim(), secret.Trim());
        if (!id.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal) || id.Length > 300)
            throw new SetupProblem("That isn't a client ID. Google's end in .apps.googleusercontent.com.");
        if (secret == "") throw new SetupProblem("Paste the client secret too.");
        await using var db = await databases.CreateDbContextAsync();
        db.GoogleClients.RemoveRange(await db.GoogleClients.Where(client => client.WorkedAt == null).ToListAsync());
        db.GoogleClients.Add(new GoogleClient { ClientId = id, ProtectedSecret = secrets.Protect(secret) });
        await db.SaveChangesAsync();
        UseNew();
    }

    /// <summary>Someone got all the way through with the new client, so it takes over from the old one.</summary>
    /// <param name="id">The one they tried, because someone may have saved another since.</param>
    public async Task UseTriedAsync(int id)
    {
        await using var db = await databases.CreateDbContextAsync();
        var all = await db.GoogleClients.ToListAsync();
        if (all.Find(client => client.Id == id && client.WorkedAt is null) is not { } tried) return;
        var old = all.Find(client => client.WorkedAt is not null);
        if (old is not null) db.GoogleClients.Remove(old);
        tried.WorkedAt = clock.Now;
        // Google ties the right to use Drive to the client that asked for it.
        if (old is not null && old.ClientId != tried.ClientId && await db.DriveConnections.SingleOrDefaultAsync() is { } drive)
            drive.Problem = "Google sign-in uses another client now. Connect Google Drive again, so backups can go on.";
        await db.SaveChangesAsync();
        UseNew();
    }

    /// <summary>Gives up on the new client. The one in use isn't touched.</summary>
    public async Task ForgetUntriedAsync()
    {
        await using var db = await databases.CreateDbContextAsync();
        await db.GoogleClients.Where(client => client.WorkedAt == null).ExecuteDeleteAsync();
        UseNew();
    }

    public async Task RemoveAsync()
    {
        await using var db = await databases.CreateDbContextAsync();
        if (await db.DriveConnections.AnyAsync()) throw new SetupProblem("Backups to Google Drive use this too. Disconnect Google Drive first.");
        if (await db.Users.Where(user => user.PasswordHash == null).Select(user => user.UserName).ToListAsync() is { Count: > 0 } stuck)
            throw new SetupProblem($"{string.Join(" and ", stuck)} can only log in with Google. Set a password under Users first.");
        await db.GoogleClients.ExecuteDeleteAsync();
        UseNew();
    }

    /// <summary>The sign-in code reads its options once and keeps them.</summary>
    private void UseNew()
    {
        var options = services.GetRequiredService<IOptionsMonitorCache<GoogleOptions>>();
        options.TryRemove(GoogleSignIn.Scheme);
        options.TryRemove(GoogleSignIn.TryScheme);
        options.TryRemove(GoogleSignIn.DriveScheme);
    }
}

/// <summary>Fills in the ID and secret from the database, because they're entered while the app runs.</summary>
public class GoogleOptionsFromSetup(GoogleClients clients, ILogger<GoogleOptionsFromSetup> log) : IConfigureNamedOptions<GoogleOptions>
{
    public void Configure(GoogleOptions options) { }

    public void Configure(string? name, GoogleOptions options)
    {
        // Never sent anywhere. The options just can't be empty, even while Google isn't set up.
        (options.ClientId, options.ClientSecret) = ("none", "none");
        try
        {
            if (clients.Open(untried: name == GoogleSignIn.TryScheme) is { } client) (options.ClientId, options.ClientSecret) = client;
        }
        catch (SetupProblem problem)
        {
            log.LogWarning("Google can't be used: {Problem}", problem.Message);
        }
    }
}

/// <summary>Google sends people back to one address, so this only takes the ones who were sent off by the same scheme.</summary>
public class GoogleHandlerForOwn(IOptionsMonitor<GoogleOptions> options, ILoggerFactory logs, UrlEncoder encoder) : GoogleHandler(options, logs, encoder)
{
    public override async Task<bool> ShouldHandleRequestAsync() =>
        await base.ShouldHandleRequestAsync() && Options.StateDataFormat.Unprotect(Request.Query["state"]) is not null;
}

/// <summary>
/// Signing in with Google, for logins that already added a Google account or for someone with an invite. A Google
/// account that nobody added gets nothing.
/// </summary>
public static class GoogleSignIn
{
    public const string Scheme = "Google", TryScheme = "GoogleTry", DriveScheme = "GoogleDrive", PictureClaim = "picture", IsCheckedClaim = "email_verified";

    /// <summary>How long someone with an invite has to pick a username and password after Google let them through.</summary>
    public static readonly TimeSpan TimeToFinish = TimeSpan.FromMinutes(30);

    /// <summary>Where Google sends people back to. Both have to be on the client's list at Google, exactly.</summary>
    public const string Callback = "/signin-google", DriveCallback = "/signin-google-drive";

    private const string OnFailure = "failed", Tried = "tried", ForInvite = "invite";

    public static AuthenticationBuilder AddGoogleSignIn(this AuthenticationBuilder builder)
    {
        builder.Services.AddSingleton<GoogleClients>();
        builder.Services.AddSingleton<IConfigureOptions<GoogleOptions>, GoogleOptionsFromSetup>();
        return builder
            // First, because the other one takes everybody who comes back to that address.
            .AddOAuth<GoogleOptions, GoogleHandlerForOwn>(TryScheme, SignInWith)
            .AddGoogle(Scheme, SignInWith)
            .AddGoogle(DriveScheme, options =>
            {
                (options.SignInScheme, options.CallbackPath) = (IdentityConstants.ExternalScheme, DriveCallback);
                // Only files this app made itself. It can't see anything else in the Drive.
                options.Scope.Add("https://www.googleapis.com/auth/drive.file");
                // Backups run at night with nobody there. Google only allows that if it asks again each time.
                options.AccessType = "offline";
                options.AdditionalAuthorizationParameters["prompt"] = "consent";
                options.SaveTokens = true;
                GoBackOnFailure(options);
            });
    }

    private static void SignInWith(GoogleOptions options)
    {
        (options.SignInScheme, options.CallbackPath) = (IdentityConstants.ExternalScheme, Callback);
        options.ClaimActions.MapJsonKey(PictureClaim, "picture");
        options.ClaimActions.MapJsonKey(IsCheckedClaim, "email_verified");
        GoBackOnFailure(options);
    }

    private static void GoBackOnFailure(GoogleOptions options)
    {
        options.Events.OnRemoteFailure = context =>
        {
            context.HttpContext.RequestServices.GetRequiredService<ILogger<GoogleClients>>().LogWarning("Google didn't let someone through: {Problem}", context.Failure?.Message);
            context.Response.Redirect(context.Properties?.Items.TryGetValue(OnFailure, out var to) == true ? to! : "/login?google=failed");
            context.HandleResponse();
            return Task.CompletedTask;
        };
    }

    public static void MapGoogle(this IEndpointRouteBuilder app)
    {
        app.MapPost("/login/google", async ([FromForm] string? returnUrl, GoogleClients clients, SignInManager<IdentityUser> signIn) =>
            await clients.WorksAsync() ? Ask(signIn, $"/login/google/done?returnUrl={Uri.EscapeDataString(LocalAddress.Or(returnUrl, "/"))}", "/login?google=failed") : Results.LocalRedirect("/login"))
            .AllowAnonymous();
        app.MapGet("/login/google/done", async (string? returnUrl, HttpContext http, SignInManager<IdentityUser> signIn, UserManager<IdentityUser> users, Pictures pictures) =>
        {
            var info = await signIn.GetExternalLoginInfoAsync();
            var result = info is null ? null : await signIn.ExternalLoginSignInAsync(info.LoginProvider, info.ProviderKey, isPersistent: true, bypassTwoFactor: true);
            await http.SignOutAsync(IdentityConstants.ExternalScheme);
            if (result?.Succeeded == true)
            {
                var user = (await users.FindByLoginAsync(info!.LoginProvider, info.ProviderKey))!;
                await Recovery.TakeFromGoogleAsync(users, user, info, http.Site());
                await pictures.KeepAsync(user.Id, info);
            }
            return Results.LocalRedirect(result is null ? "/login?google=failed" : result.Succeeded ? LocalAddress.Or(returnUrl, "/")
                : result.IsLockedOut ? "/login?google=locked" : "/login?google=unknown");
        }).AllowAnonymous();

        app.MapPost("/invite/{token}/google", async (string token, GoogleClients clients, SignInManager<IdentityUser> signIn) =>
            !await clients.WorksAsync() ? Results.LocalRedirect($"/invite/{Uri.EscapeDataString(token)}")
                : Ask(signIn, $"/invite/{Uri.EscapeDataString(token)}/google/done", $"/invite/{Uri.EscapeDataString(token)}?google=failed", (ForInvite, token)))
            .AllowAnonymous().NeedsFormToken();
        app.MapGet("/invite/{token}/google/done", async (string token, HttpContext http, SignInManager<IdentityUser> signIn, UserManager<IdentityUser> users) =>
        {
            var page = $"/invite/{Uri.EscapeDataString(token)}";
            var info = await signIn.FromInviteAsync(token);
            // Nothing is made yet. The page asks for a username and password first, and until then a cookie remembers who Google let through.
            if (info is not null && await users.FindByLoginAsync(info.LoginProvider, info.ProviderKey) is null) return Results.LocalRedirect($"{page}?with=google");
            await http.SignOutAsync(IdentityConstants.ExternalScheme);
            return Results.LocalRedirect($"{page}?google={(info is null ? "failed" : "taken")}");
        }).AllowAnonymous();

        // From here on it takes a login, like everything else.
        app.MapPost("/setup/google/add", async ([FromForm] string? back, ClaimsPrincipal who, GoogleClients clients, SignInManager<IdentityUser> signIn, UserManager<IdentityUser> users) =>
        {
            var page = back == "profile" ? "profile" : "setup/connections";
            var (inUse, untried) = await clients.FindAsync();
            // Only from the page where it was saved. Everyone else goes on with the one that works.
            if (back == "profile") untried = null;
            return (inUse ?? untried) is null ? Results.LocalRedirect("/setup/connections")
                : Ask(signIn, $"/setup/google/added?back={back}", $"/{page}?google=failed",
                    untried is null ? default : (Tried, untried.Id.ToString(CultureInfo.InvariantCulture)), users.GetUserId(who), untried is null ? Scheme : TryScheme);
        });
        app.MapGet("/setup/google/added", async (string? back, HttpContext http, GoogleClients clients, SignInManager<IdentityUser> signIn, UserManager<IdentityUser> users, Pictures pictures) =>
        {
            var page = $"/{(back == "profile" ? "profile" : "setup/connections")}?google=";
            var user = await users.GetUserAsync(http.User);
            var info = user is null ? null : await signIn.GetExternalLoginInfoAsync(user.Id);
            await http.SignOutAsync(IdentityConstants.ExternalScheme);
            if (info is null) return Results.LocalRedirect($"{page}failed");
            if (info.AuthenticationProperties!.Items.TryGetValue(Tried, out var tried)) await clients.UseTriedAsync(int.Parse(tried!, CultureInfo.InvariantCulture));
            if (await users.FindByLoginAsync(info.LoginProvider, info.ProviderKey) is { } owner)
                return Results.LocalRedirect(page + (owner.Id == user!.Id ? "added" : "taken"));
            // One each, so a new one takes the place of the old.
            foreach (var old in await users.GetLoginsAsync(user!)) await users.RemoveLoginAsync(user!, old.LoginProvider, old.ProviderKey);
            if (!(await users.AddLoginAsync(user!, info)).Succeeded) return Results.LocalRedirect($"{page}failed");
            await Recovery.TakeFromGoogleAsync(users, user!, info, http.Site());
            await pictures.KeepAsync(user!.Id, info);
            await signIn.RefreshSignInAsync(user);
            return Results.LocalRedirect($"{page}added");
        });
        app.MapPost("/setup/google/remove", async (ClaimsPrincipal who, SignInManager<IdentityUser> signIn, UserManager<IdentityUser> users, Pictures pictures) =>
        {
            var user = (await users.GetUserAsync(who))!;
            if (!await users.HasPasswordAsync(user)) return Results.LocalRedirect("/profile?google=password");
            foreach (var old in await users.GetLoginsAsync(user)) await users.RemoveLoginAsync(user, old.LoginProvider, old.ProviderKey);
            await pictures.RemoveAsync(user.Id);
            await signIn.RefreshSignInAsync(user);
            return Results.LocalRedirect("/profile?google=removed");
        }).NeedsFormToken();
        // Only ever your own.
        app.MapGet("/profile/picture", async (HttpContext http, UserManager<IdentityUser> users, Pictures pictures) =>
        {
            if (await pictures.FindAsync(users.GetUserId(http.User)!) is not { } picture) return Results.NotFound();
            http.Response.Headers.CacheControl = "private, max-age=604800";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Bytes(picture.Content, picture.Type);
        });

        app.MapPost("/setup/drive/connect", async (GoogleClients clients) =>
        {
            if (!await clients.WorksAsync()) return Results.LocalRedirect("/setup/connections");
            var ask = new AuthenticationProperties { RedirectUri = "/setup/drive/connected" };
            ask.Items[OnFailure] = "/setup/connections?drive=failed";
            return Results.Challenge(ask, [DriveScheme]);
        }).NeedsFormToken();
        app.MapGet("/setup/drive/connected", async (HttpContext http, Drive drive) =>
        {
            var answer = await http.AuthenticateAsync(IdentityConstants.ExternalScheme);
            await http.SignOutAsync(IdentityConstants.ExternalScheme);
            if (answer.Properties?.GetTokenValue("refresh_token") is not { } token) return Results.LocalRedirect("/setup/connections?drive=failed");
            try
            {
                await drive.ConnectAsync(token, answer.Principal?.FindFirstValue(ClaimTypes.Email));
            }
            catch (SetupProblem)
            {
                return Results.LocalRedirect("/setup/connections?drive=refused");
            }
            return Results.LocalRedirect("/setup/connections?drive=connected");
        });
    }

    /// <summary>The address on the Google account, if Google knows it's theirs.</summary>
    public static string? CheckedEmail(this ExternalLoginInfo google) =>
        string.Equals(google.Principal.FindFirstValue(IsCheckedClaim), "true", StringComparison.OrdinalIgnoreCase) ? google.Principal.FindFirstValue(ClaimTypes.Email) : null;

    /// <summary>This app's address, as the person sees it.</summary>
    private static string Site(this HttpContext http) => $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}";

    /// <summary>Who Google let through for this invite. Null if nobody, if it was for something else, or if it's too long ago.</summary>
    public static async Task<ExternalLoginInfo?> FromInviteAsync(this SignInManager<IdentityUser> signIn, string token) =>
        await signIn.GetExternalLoginInfoAsync() is { } info && info.AuthenticationProperties?.Items.TryGetValue(ForInvite, out var kept) == true && kept == token ? info : null;

    /// <summary>The token is only checked on its own for endpoints that read a form, and these don't.</summary>
    private static void NeedsFormToken(this RouteHandlerBuilder endpoint) => endpoint.AddEndpointFilter(async (context, next) =>
        await context.HttpContext.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(context.HttpContext) ? await next(context) : Results.BadRequest());

    private static IResult Ask(SignInManager<IdentityUser> signIn, string then, string ifNot, (string Name, string? Value) keep = default, string? forUser = null, string with = Scheme)
    {
        var ask = signIn.ConfigureExternalAuthenticationProperties(Scheme, then, forUser);
        ask.Items[OnFailure] = ifNot;
        if (keep.Name is not null) ask.Items[keep.Name] = keep.Value;
        // Otherwise Google may use the only account it knows in this browser, with no way to pick another.
        if (keep.Name == ForInvite) ask.SetParameter(GoogleChallengeProperties.PromptParameterKey, "select_account");
        return Results.Challenge(ask, [with]);
    }
}

/// <summary>Only ever go to a page in this app.</summary>
public static class LocalAddress
{
    public static string Or(string? address, string otherwise) =>
        address is ['/', ..] and not ['/', '/' or '\\', ..] && !address.Any(char.IsControl) ? address : otherwise;
}
