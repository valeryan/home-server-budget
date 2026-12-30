using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Text;
using HomeBudget.Data;
using HomeBudget.Setup;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HomeBudget.Connections;

/// <summary>
/// The email address on a login, and the links sent to it. A link to reset a password only goes to an address its
/// owner has confirmed, because whoever opens that link gets in, and an address is easy to mistype.
/// </summary>
public class Recovery(IServiceScopeFactory scopes, Mail mail, TimeProvider time, ILogger<Recovery> log)
{
    private const string Us = "HomeBudget", Site = "Site", New = "NewEmail";
    private static readonly TimeSpan BetweenLinks = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, DateTimeOffset> lastSent = new();
    private readonly Lock counting = new();

    /// <summary>
    /// Puts another address on a login. One that was confirmed stays in use until the new one is too, so a typo can't
    /// take away the only way back in.
    /// </summary>
    /// <param name="site">This app's address, as the person sees it.</param>
    public static async Task ChangeAsync(UserManager<IdentityUser> users, IdentityUser user, string? email, string site)
    {
        email = Mail.Check(email);
        var isSame = string.Equals(user.Email, email, StringComparison.OrdinalIgnoreCase);
        if (user.EmailConfirmed && !isSame) await users.SetAuthenticationTokenAsync(user, Us, New, email);
        else await users.RemoveAuthenticationTokenAsync(user, Us, New);
        if (!user.EmailConfirmed && !isSame)
        {
            var result = await users.SetEmailAsync(user, email);
            if (!result.Succeeded) throw new SetupProblem(string.Join(" ", result.Errors.Select(error => error.Description)));
        }
        await RememberSiteAsync(users, user, site);
    }

    /// <summary>The address on a login that its owner still has to confirm, if there is one.</summary>
    public static async Task<string?> UnconfirmedAsync(UserManager<IdentityUser> users, IdentityUser user) =>
        user.EmailConfirmed ? await users.GetAuthenticationTokenAsync(user, Us, New) : user.Email;

    /// <summary>What someone opening a link to confirm an address ends up with. Only their own link counts.</summary>
    public static async Task<bool> ConfirmAsync(UserManager<IdentityUser> users, IdentityUser user, string? userId, string? email, string? code)
    {
        if (user.Id != userId || email is null) return false;
        // Already done, by pressing the link twice.
        if (user.EmailConfirmed && string.Equals(user.Email, email, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.Equals(await UnconfirmedAsync(users, user), email, StringComparison.OrdinalIgnoreCase)) return false;
        if (!user.EmailConfirmed) return (await users.ConfirmEmailAsync(user, Unpack(code))).Succeeded;
        // This also ends links that went to the old address.
        if (!(await users.ChangeEmailAsync(user, email, Unpack(code))).Succeeded) return false;
        await users.RemoveAuthenticationTokenAsync(user, Us, New);
        return true;
    }

    /// <summary>
    /// What to tell someone who couldn't reset their password now: the address to confirm, or an empty one if there is
    /// none. Null if they're fine, or while the app can't send email anyway.
    /// </summary>
    public async Task<string?> MissingAsync(string? name)
    {
        if (name is null || await mail.FindAsync() is null) return null;
        await using var scope = scopes.CreateAsyncScope();
        var user = await scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>().FindByNameAsync(name);
        return user is null or { EmailConfirmed: true } ? null : user.Email ?? "";
    }

    /// <summary>
    /// Links in an email start with the address kept here. The one in a request to reset a password can't be trusted,
    /// because a stranger can send that request and make up the address.
    /// </summary>
    public static Task RememberSiteAsync(UserManager<IdentityUser> users, IdentityUser user, string site) =>
        users.SetAuthenticationTokenAsync(user, Us, Site, site.TrimEnd('/'));

    /// <summary>Takes the address from Google if the login has none. Google already checked that it's theirs.</summary>
    public static async Task TakeFromGoogleAsync(UserManager<IdentityUser> users, IdentityUser user, ExternalLoginInfo google, string site)
    {
        if (google.CheckedEmail() is not { Length: <= Mail.LongestAddress } email || user.EmailConfirmed) return;
        if (user.Email is not null && !string.Equals(user.Email, email, StringComparison.OrdinalIgnoreCase)) return;
        (user.Email, user.EmailConfirmed) = (email, true);
        if ((await users.UpdateAsync(user)).Succeeded) await RememberSiteAsync(users, user, site);
    }

    /// <summary>Asks someone to confirm that the address on their login is theirs.</summary>
    public async Task SendConfirmationAsync(string userId)
    {
        await using var scope = scopes.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        if (await users.FindByIdAsync(userId) is not { } user || await UnconfirmedAsync(users, user) is not { } email) return;
        if (await users.GetAuthenticationTokenAsync(user, Us, Site) is not { } site) return;
        var code = Pack(user.EmailConfirmed ? await users.GenerateChangeEmailTokenAsync(user, email) : await users.GenerateEmailConfirmationTokenAsync(user));
        await mail.SendAsync(email, "Confirm your email for the home budget", $"""
            Open this link to confirm that this is your email address:
            {site}/profile/email/confirm?user={Uri.EscapeDataString(user.Id)}&email={Uri.EscapeDataString(email)}&code={code}

            You may have to log in first, as {user.UserName}. The link works for a day.
            After that, you can use this address to reset your password if you forget it.

            If you don't know what this is about, you can ignore it.
            """);
    }

    /// <summary>The same, without making anyone wait for the mail server. If it fails, their Profile page has a button to try again.</summary>
    public void StartConfirmation(string userId) => InBackground(() => SendConfirmationAsync(userId));

    /// <summary>Asks everyone who saved an address before the app could send email.</summary>
    public void StartWaiting() => InBackground(async () =>
    {
        await using var scope = scopes.CreateAsyncScope();
        // Those with nothing to confirm are skipped.
        foreach (var id in await scope.ServiceProvider.GetRequiredService<BudgetDb>().Users.Select(user => user.Id).ToListAsync())
            await TryAsync(() => SendConfirmationAsync(id));
    });

    /// <summary>
    /// Sends a link to set a new password, if this is someone's username or confirmed address. Never says whether it
    /// was, and answers right away either way, so nobody can use it to find out who has a login.
    /// </summary>
    public void StartReset(string nameOrEmail) => InBackground(async () =>
    {
        await using var scope = scopes.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var (name, email) = (users.NormalizeName(nameOrEmail.Trim()), users.NormalizeEmail(nameOrEmail.Trim()));
        // A household may share one address, so there can be a link for each of them.
        foreach (var user in await users.Users.Where(user => user.EmailConfirmed && (user.NormalizedUserName == name || user.NormalizedEmail == email)).ToListAsync())
        {
            if (await users.GetAuthenticationTokenAsync(user, Us, Site) is not { } site || !MaySend(user.Id)) continue;
            var code = Pack(await users.GeneratePasswordResetTokenAsync(user));
            await TryAsync(() => mail.SendAsync(user.Email!, "Reset your home budget password", $"""
                Someone asked to reset the password for {user.UserName} in the home budget.

                Open this link to set a new one:
                {site}/reset-password?user={Uri.EscapeDataString(user.Id)}&code={code}

                It works once, for an hour. If this wasn't you, you can ignore it. Your password stays the same.
                """), () => lastSent.TryRemove(user.Id, out _));
        }
    });

    /// <summary>Keeps a stranger from filling someone's mailbox.</summary>
    private bool MaySend(string userId)
    {
        var now = time.GetUtcNow();
        lock (counting)
        {
            if (lastSent.TryGetValue(userId, out var last) && now - last < BetweenLinks) return false;
            lastSent[userId] = now;
            return true;
        }
    }

    private void InBackground(Func<Task> send) => _ = Task.Run(() => TryAsync(send));

    private async Task TryAsync(Func<Task> send, Action? ifNot = null)
    {
        try
        {
            await send();
        }
        catch (Exception problem)
        {
            // The email card under Connections shows it too, if it was the mail server.
            log.LogWarning(problem, "A link didn't go out");
            ifNot?.Invoke();
        }
    }

    private static string Pack(string code) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(code));

    /// <summary>The code in a link, or something that never fits if the link is damaged.</summary>
    public static string Unpack(string? code) => Base64Url.IsValid(code) ? Encoding.UTF8.GetString(Base64Url.DecodeFromChars(code)) : "";
}

/// <summary>Links to reset a password run out sooner than the others.</summary>
public class ResetCodes(IDataProtectionProvider keys, IOptions<ResetCodes.Limits> limits, ILogger<DataProtectorTokenProvider<IdentityUser>> log)
    : DataProtectorTokenProvider<IdentityUser>(keys, limits, log)
{
    public new const string Name = "ResetCodes";

    public class Limits : DataProtectionTokenProviderOptions
    {
        public Limits() => (Name, TokenLifespan) = (ResetCodes.Name, TimeSpan.FromHours(1));
    }
}
