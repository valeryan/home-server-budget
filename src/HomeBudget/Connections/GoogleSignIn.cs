using System.Security.Claims;
using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Setup;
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
    public async Task<GoogleClient?> FindAsync()
    {
        await using var db = await databases.CreateDbContextAsync();
        return await db.GoogleClients.AsNoTracking().SingleOrDefaultAsync();
    }

    /// <summary>Whether to offer signing in with Google.</summary>
    public async Task<bool> WorksAsync() => await FindAsync() is { WorkedAt: not null };

    /// <summary>The ID and secret, for asking Google something. Null if there aren't any.</summary>
    public (string Id, string Secret)? Open()
    {
        using var db = databases.CreateDbContext();
        return db.GoogleClients.AsNoTracking().SingleOrDefault() is { } client ? (client.ClientId, secrets.Open(client.ProtectedSecret, "The Google client secret")) : null;
    }

    public async Task SaveAsync(string id, string secret)
    {
        (id, secret) = (id.Trim(), secret.Trim());
        if (!id.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal) || id.Length > 300)
            throw new SetupProblem("That isn't a client ID. Google's end in .apps.googleusercontent.com.");
        if (secret == "") throw new SetupProblem("Paste the client secret too.");
        await using var db = await databases.CreateDbContextAsync();
        var kept = await db.GoogleClients.SingleOrDefaultAsync()
            ?? db.GoogleClients.Add(new GoogleClient { ClientId = "", ProtectedSecret = "" }).Entity;
        (kept.ClientId, kept.ProtectedSecret, kept.WorkedAt) = (id, secrets.Protect(secret), null);
        await db.SaveChangesAsync();
        UseNew();
    }

    /// <summary>Someone got all the way through, so everyone can be offered it.</summary>
    public async Task ItWorkedAsync()
    {
        await using var db = await databases.CreateDbContextAsync();
        await db.GoogleClients.Where(client => client.WorkedAt == null).ExecuteUpdateAsync(set => set.SetProperty(client => client.WorkedAt, clock.Now));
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
            if (clients.Open() is { } client) (options.ClientId, options.ClientSecret) = client;
        }
        catch (SetupProblem problem)
        {
            log.LogWarning("Google can't be used: {Problem}", problem.Message);
        }
    }
}

/// <summary>
/// Signing in with Google, for logins that already added a Google account or for someone with an invite. A Google
/// account that nobody added gets nothing.
/// </summary>
public static class GoogleSignIn
{
    public const string Scheme = "Google", DriveScheme = "GoogleDrive", PictureClaim = "picture";

    /// <summary>Where Google sends people back to. Both have to be on the client's list at Google, exactly.</summary>
    public const string Callback = "/signin-google", DriveCallback = "/signin-google-drive";

    private const string OnFailure = "failed";

    public static AuthenticationBuilder AddGoogleSignIn(this AuthenticationBuilder builder)
    {
        builder.Services.AddSingleton<GoogleClients>();
        builder.Services.AddSingleton<IConfigureOptions<GoogleOptions>, GoogleOptionsFromSetup>();
        return builder
            .AddGoogle(Scheme, options =>
            {
                (options.SignInScheme, options.CallbackPath) = (IdentityConstants.ExternalScheme, Callback);
                options.ClaimActions.MapJsonKey(PictureClaim, "picture");
                GoBackOnFailure(options);
            })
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
            if (result?.Succeeded == true) await pictures.KeepAsync((await users.FindByLoginAsync(info!.LoginProvider, info.ProviderKey))!.Id, info);
            return Results.LocalRedirect(result is null ? "/login?google=failed" : result.Succeeded ? LocalAddress.Or(returnUrl, "/") : "/login?google=unknown");
        }).AllowAnonymous();

        app.MapPost("/invite/{token}/google", async (string token, [FromForm] string? name, GoogleClients clients, SignInManager<IdentityUser> signIn) =>
            !await clients.WorksAsync() ? Results.LocalRedirect($"/invite/{Uri.EscapeDataString(token)}")
                : Ask(signIn, $"/invite/{Uri.EscapeDataString(token)}/google/done", $"/invite/{Uri.EscapeDataString(token)}?google=failed", ("name", name)))
            .AllowAnonymous();
        app.MapGet("/invite/{token}/google/done", async (string token, HttpContext http, Invites invites, SignInManager<IdentityUser> signIn, UserManager<IdentityUser> users, Pictures pictures) =>
        {
            var info = await signIn.GetExternalLoginInfoAsync();
            await http.SignOutAsync(IdentityConstants.ExternalScheme);
            var back = $"/invite/{Uri.EscapeDataString(token)}?google=";
            if (info is null) return Results.LocalRedirect($"{back}failed");
            if (await users.FindByLoginAsync(info.LoginProvider, info.ProviderKey) is not null) return Results.LocalRedirect($"{back}taken");
            try
            {
                await invites.AcceptAsync(token, info.AuthenticationProperties!.Items.TryGetValue("name", out var name) ? name ?? "" : "", null, info);
            }
            catch (SetupProblem)
            {
                return Results.LocalRedirect($"{back}name");
            }
            await signIn.ExternalLoginSignInAsync(info.LoginProvider, info.ProviderKey, isPersistent: true, bypassTwoFactor: true);
            await pictures.KeepAsync((await users.FindByLoginAsync(info.LoginProvider, info.ProviderKey))!.Id, info);
            return Results.LocalRedirect("/");
        }).AllowAnonymous();

        // From here on it takes a login, like everything else.
        app.MapPost("/setup/google/add", async ([FromForm] string? back, ClaimsPrincipal who, GoogleClients clients, SignInManager<IdentityUser> signIn, UserManager<IdentityUser> users) =>
        {
            var page = back == "profile" ? "profile" : "setup/connections";
            return await clients.FindAsync() is null ? Results.LocalRedirect("/setup/connections")
                : Ask(signIn, $"/setup/google/added?back={back}", $"/{page}?google=failed", forUser: users.GetUserId(who));
        });
        app.MapGet("/setup/google/added", async (string? back, HttpContext http, GoogleClients clients, SignInManager<IdentityUser> signIn, UserManager<IdentityUser> users, Pictures pictures) =>
        {
            var page = $"/{(back == "profile" ? "profile" : "setup/connections")}?google=";
            var user = await users.GetUserAsync(http.User);
            var info = user is null ? null : await signIn.GetExternalLoginInfoAsync(user.Id);
            await http.SignOutAsync(IdentityConstants.ExternalScheme);
            if (info is null) return Results.LocalRedirect($"{page}failed");
            await clients.ItWorkedAsync();
            if (await users.FindByLoginAsync(info.LoginProvider, info.ProviderKey) is { } owner)
            {
                if (owner.Id == user!.Id) await pictures.KeepAsync(user.Id, info);
                return Results.LocalRedirect(page + (owner.Id == user.Id ? "added" : "taken"));
            }
            // One each, so a new one takes the place of the old.
            foreach (var old in await users.GetLoginsAsync(user!)) await users.RemoveLoginAsync(user!, old.LoginProvider, old.ProviderKey);
            if (!(await users.AddLoginAsync(user!, info)).Succeeded) return Results.LocalRedirect($"{page}failed");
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
        });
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
            if (await clients.FindAsync() is null) return Results.LocalRedirect("/setup/connections");
            var ask = new AuthenticationProperties { RedirectUri = "/setup/drive/connected" };
            ask.Items[OnFailure] = "/setup/connections?drive=failed";
            return Results.Challenge(ask, [DriveScheme]);
        });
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

    private static IResult Ask(SignInManager<IdentityUser> signIn, string then, string ifNot, (string Name, string? Value) keep = default, string? forUser = null)
    {
        var ask = signIn.ConfigureExternalAuthenticationProperties(Scheme, then, forUser);
        ask.Items[OnFailure] = ifNot;
        if (keep.Name is not null) ask.Items[keep.Name] = keep.Value;
        return Results.Challenge(ask, [Scheme]);
    }
}

/// <summary>Only ever go to a page in this app.</summary>
public static class LocalAddress
{
    public static string Or(string? address, string otherwise) =>
        address is ['/', ..] and not ['/', '/' or '\\', ..] && !address.Any(char.IsControl) ? address : otherwise;
}
