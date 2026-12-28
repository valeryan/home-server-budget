using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Setup;

/// <summary>Adds logins and sets passwords, for both the command line and the setup page.</summary>
public class Logins(IServiceScopeFactory scopes)
{
    public async Task<List<string>> NamesAsync()
    {
        await using var scope = scopes.CreateAsyncScope();
        return await Users(scope).Users.Select(user => user.UserName!).OrderBy(name => name).ToListAsync();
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
        Check(await Users(scope).CreateAsync(new IdentityUser(name), password));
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
