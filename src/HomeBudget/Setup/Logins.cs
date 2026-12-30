using HomeBudget.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Setup;

/// <summary>A login, and the ways into it.</summary>
/// <param name="CanReset">Whether a link to reset the password can be sent, because they confirmed their email address.</param>
public record Login(string Name, bool HasPassword, bool HasGoogle, bool CanReset = false);

/// <summary>Adds logins and sets passwords, for both the command line and the setup page.</summary>
public class Logins(IServiceScopeFactory scopes)
{
    public async Task<List<Login>> AllAsync()
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BudgetDb>();
        return await db.Users.OrderBy(user => user.UserName)
            .Select(user => new Login(user.UserName!, user.PasswordHash != null, db.UserLogins.Any(way => way.UserId == user.Id), user.EmailConfirmed)).ToListAsync();
    }

    public async Task<bool> ExistsAsync(string name)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await Users(scope).FindByNameAsync(name) is not null;
    }

    public async Task AddAsync(string name, string password)
    {
        await using var scope = scopes.CreateAsyncScope();
        name = name.Trim();
        if (name == "") throw new SetupProblem("Enter a name.");
        await AddAsync(Users(scope), name, password, null);
    }

    /// <summary>With a password, a Google account, or both.</summary>
    internal static async Task AddAsync(UserManager<IdentityUser> users, string name, string? password, UserLoginInfo? google, string? email = null)
    {
        var user = new IdentityUser(name) { Email = email };
        Check(password is null && google is not null ? await users.CreateAsync(user) : await users.CreateAsync(user, password ?? ""));
        if (google is not null) Check(await users.AddLoginAsync(user, google));
    }

    /// <summary>Also signs that person out everywhere, and lets them back in if wrong passwords had locked them out.</summary>
    public async Task SetPasswordAsync(string name, string password)
    {
        await using var scope = scopes.CreateAsyncScope();
        var users = Users(scope);
        var user = await users.FindByNameAsync(name) ?? throw new SetupProblem($"There is no login called {name}.");
        Check(await users.ResetPasswordAsync(user, await users.GeneratePasswordResetTokenAsync(user), password));
        Check(await users.SetLockoutEndDateAsync(user, null));
    }

    private static UserManager<IdentityUser> Users(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();

    private static void Check(IdentityResult result)
    {
        if (!result.Succeeded) throw new SetupProblem(string.Join(" ", result.Errors.Select(error => error.Description)));
    }
}
