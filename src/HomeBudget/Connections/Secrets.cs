using System.Security.Cryptography;
using HomeBudget.Setup;
using Microsoft.AspNetCore.DataProtection;

namespace HomeBudget.Connections;

/// <summary>Encrypts what other services let us in with, before it goes in the database.</summary>
public class Secrets(IDataProtectionProvider protection)
{
    private readonly IDataProtector protector = protection.CreateProtector("Connections");

    public string Protect(string secret) => protector.Protect(secret);

    /// <param name="what">Starts the sentence that says it can't be opened, such as "The email password".</param>
    public string Open(string kept, string what)
    {
        try
        {
            return protector.Unprotect(kept);
        }
        catch (CryptographicException)
        {
            // Happens when only the database was put on another server, without the key next to it.
            throw new SetupProblem($"{what} can't be opened any more. Set it up again under Setup, Connections.");
        }
    }
}
