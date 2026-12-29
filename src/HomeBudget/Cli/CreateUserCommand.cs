using System.Text;
using HomeBudget.Setup;

namespace HomeBudget.Cli;

/// <summary>
/// Adds a login, and the only way to add the first one: <c>dotnet HomeBudget.dll create-user NAME</c>.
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

        var logins = services.GetRequiredService<Logins>();
        var password = ReadPassword("Password: ");
        // Typed blind, so a slip would only show up as a login that doesn't work.
        if (!Console.IsInputRedirected && ReadPassword("Password again: ") != password)
        {
            Console.Error.WriteLine("Those passwords don't match, so nothing was changed. Run it again.");
            return 1;
        }

        try
        {
            var exists = await logins.ExistsAsync(userName);
            if (exists) await logins.SetPasswordAsync(userName, password);
            else await logins.AddAsync(userName, password);
            Console.WriteLine(exists ? $"Set a new password for {userName}." : $"Created {userName}.");
            return 0;
        }
        catch (SetupProblem problem)
        {
            Console.Error.WriteLine(problem.Message);
            return 1;
        }
    }

    internal static string ReadPassword(string prompt)
    {
        if (Console.IsInputRedirected) return Console.ReadLine() ?? "";

        Console.Write(prompt);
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
