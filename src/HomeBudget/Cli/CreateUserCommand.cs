using System.Text;
using Microsoft.AspNetCore.Identity;

namespace HomeBudget.Cli;

/// <summary>
/// The only way to add a login: <c>dotnet HomeBudget.dll create-user NAME</c>.
/// Running it for an existing user sets a new password.
/// </summary>
public static class CreateUserCommand
{
    public const string Name = "create-user";

    public static async Task<int> RunAsync(IServiceProvider services, string[] args)
    {
        if (args is not [var userName])
        {
            Console.Error.WriteLine($"Usage: {Name} NAME");
            return 1;
        }

        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var password = ReadPassword();

        var user = await users.FindByNameAsync(userName);
        var created = user is null;
        IdentityResult result;
        if (user is null)
        {
            result = await users.CreateAsync(new IdentityUser(userName), password);
        }
        else
        {
            var token = await users.GeneratePasswordResetTokenAsync(user);
            result = await users.ResetPasswordAsync(user, token, password);
        }

        if (!result.Succeeded)
        {
            foreach (var error in result.Errors) Console.Error.WriteLine(error.Description);
            return 1;
        }

        Console.WriteLine(created ? $"Created {userName}." : $"Set a new password for {userName}.");
        return 0;
    }

    private static string ReadPassword()
    {
        if (Console.IsInputRedirected) return Console.ReadLine() ?? "";

        Console.Write("Password: ");
        var password = new StringBuilder();
        while (Console.ReadKey(intercept: true) is { Key: not ConsoleKey.Enter } key)
        {
            if (key.Key == ConsoleKey.Backspace)
            {
                if (password.Length > 0) password.Length--;
            }
            else if (!char.IsControl(key.KeyChar))
            {
                password.Append(key.KeyChar);
            }
        }

        Console.WriteLine();
        return password.ToString();
    }
}
