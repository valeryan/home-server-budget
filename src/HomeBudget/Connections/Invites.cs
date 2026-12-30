using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Setup;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Connections;

/// <summary>Links that let someone new make their own login. Each works once, for a week.</summary>
public class Invites(IDbContextFactory<BudgetDb> databases, IServiceScopeFactory scopes, Mail mail, HomeClock clock)
{
    private const int Days = 7;
    private const string NotValid = "This invite was already used, or it's too old. Ask for a new one.";

    /// <summary>Makes an invite and returns the secret part of its link, which can't be looked up again.</summary>
    public async Task<string> MakeAsync(string invitedBy, string? email = null)
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        await using var db = await databases.CreateDbContextAsync();
        db.Invites.Add(new Invite { TokenHash = Hash(token), InvitedBy = invitedBy, Email = email, ExpiresAt = clock.Now.AddDays(Days) });
        await db.SaveChangesAsync();
        return token;
    }

    public Task SendAsync(string to, string invitedBy, string link) => mail.SendAsync(to, $"{invitedBy} invited you to the home budget", $"""
        {invitedBy} invited you to the home budget.

        Open this link to create your account:
        {link}

        It works once, until {clock.Now.AddDays(Days):MMMM d}. If you weren't expecting this, you can ignore it.
        """);

    public async Task<List<Invite>> OpenAsync()
    {
        await using var db = await databases.CreateDbContextAsync();
        var all = await db.Invites.ToListAsync();
        // An old one may hold someone's email address, and there's no reason to keep that.
        db.Invites.RemoveRange(all.Where(invite => !IsGood(invite)));
        await db.SaveChangesAsync();
        return [.. all.Where(IsGood).OrderBy(invite => invite.ExpiresAt)];
    }

    public async Task CancelAsync(int id)
    {
        await using var db = await databases.CreateDbContextAsync();
        await db.Invites.Where(invite => invite.Id == id).ExecuteDeleteAsync();
    }

    public async Task<Invite?> FindAsync(string token)
    {
        await using var db = await databases.CreateDbContextAsync();
        var hash = Hash(token);
        return await db.Invites.AsNoTracking().SingleOrDefaultAsync(invite => invite.TokenHash == hash) is { } found && IsGood(found) ? found : null;
    }

    /// <summary>Uses up an invite and makes the login. If the login can't be made, the invite still works.</summary>
    public async Task AcceptAsync(string token, string name, string? password, UserLoginInfo? google = null, string? email = null)
    {
        name = name.Trim();
        if (name == "") throw new SetupProblem("Enter a name.");
        if (await FindAsync(token) is not { } invite) throw new SetupProblem(NotValid);

        await using var scope = scopes.CreateAsyncScope();
        // The same connection the login is saved on, so both happen or neither does.
        var db = scope.ServiceProvider.GetRequiredService<BudgetDb>();
        await using var all = await db.Database.BeginTransactionAsync();
        if (await db.Invites.Where(one => one.Id == invite.Id).ExecuteDeleteAsync() == 0) throw new SetupProblem(NotValid);
        await Logins.AddAsync(scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>(), name, password, google, email);
        await db.Invites.Where(one => one.Email != null && one.Email == invite.Email).ExecuteDeleteAsync();
        await all.CommitAsync();
    }

    private bool IsGood(Invite invite) => invite.ExpiresAt > clock.Now;

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
