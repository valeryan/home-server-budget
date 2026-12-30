using System.Net.Sockets;
using HomeBudget.Data;
using HomeBudget.Setup;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace HomeBudget.Connections;

/// <summary>Where a message goes out from.</summary>
public record Mailbox(string Host, int Port, string Address, string Password);

/// <summary>Hands one message to a mail server. Tests use their own.</summary>
public interface IPostman
{
    Task SendAsync(Mailbox from, string to, string subject, string body, CancellationToken stop = default);
}

/// <summary>Any mail server that takes a name and password over an encrypted connection.</summary>
public class SmtpPostman : IPostman
{
    public async Task SendAsync(Mailbox from, string to, string subject, string body, CancellationToken stop = default)
    {
        using var message = new MimeMessage { Subject = subject, Body = new TextPart("plain") { Text = body } };
        message.From.Add(new MailboxAddress("Home budget", from.Address));
        message.To.Add(MailboxAddress.Parse(to));
        using var server = new SmtpClient { Timeout = 20_000 };
        // The password is never sent over a connection that isn't encrypted.
        await server.ConnectAsync(from.Host, from.Port, from.Port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, stop);
        try
        {
            await server.AuthenticateAsync(from.Address, from.Password, stop);
        }
        catch (ProtocolException problem)
        {
            // Gmail hangs up after a wrong password instead of saying no.
            throw new AuthenticationException("The server hung up while logging in.", problem);
        }
        await server.SendAsync(message, stop);
        await server.DisconnectAsync(true, stop);
    }
}

/// <summary>Sends email, once someone has set up a mailbox that works.</summary>
public class Mail(IDbContextFactory<BudgetDb> databases, Secrets secrets, IPostman postman, ILogger<Mail> log)
{
    private const string TestSubject = "Home budget can send email";
    private const string TestBody = "This is a test. Email works, so the budget app can send invites and links to reset a password now.";

    public async Task<EmailConnection?> FindAsync()
    {
        await using var db = await databases.CreateDbContextAsync();
        return await db.EmailConnections.AsNoTracking().SingleOrDefaultAsync();
    }

    /// <summary>Sends a test from a mailbox to itself, and saves it only if that worked.</summary>
    public async Task ConnectAsync(string host, int port, string address, string password)
    {
        (host, address, password) = (host.Trim(), address.Trim(), password.Trim());
        if (host == "") throw new SetupProblem("Enter the mail server.");
        if (port is < 1 or > 65535) throw new SetupProblem("Enter the port, usually 587.");
        Check(address);
        // Google shows app passwords in groups of four, and the spaces aren't part of them.
        if (host.EndsWith("gmail.com", StringComparison.OrdinalIgnoreCase)) password = string.Concat(password.Where(letter => !char.IsWhiteSpace(letter)));
        if (password == "") throw new SetupProblem("Enter the password.");

        await SendAsync(new(host, port, address, password), address, TestSubject, TestBody);
        await using var db = await databases.CreateDbContextAsync();
        var kept = await db.EmailConnections.SingleOrDefaultAsync()
            ?? db.EmailConnections.Add(new EmailConnection { Host = "", Address = "", ProtectedPassword = "" }).Entity;
        (kept.Host, kept.Port, kept.Address, kept.ProtectedPassword, kept.Problem) = (host, port, address, secrets.Protect(password), null);
        await db.SaveChangesAsync();
    }

    public async Task DisconnectAsync()
    {
        await using var db = await databases.CreateDbContextAsync();
        await db.EmailConnections.ExecuteDeleteAsync();
    }

    public async Task SendTestAsync() =>
        await SendAsync((await FindAsync())?.Address ?? throw new SetupProblem("Email isn't set up yet."), TestSubject, TestBody);

    public async Task SendAsync(string to, string subject, string body)
    {
        to = Check(to);
        await using var db = await databases.CreateDbContextAsync();
        var kept = await db.EmailConnections.SingleOrDefaultAsync() ?? throw new SetupProblem("Email isn't set up yet.");
        try
        {
            await SendAsync(new(kept.Host, kept.Port, kept.Address, secrets.Open(kept.ProtectedPassword, "The email password")), to, subject, body);
            kept.Problem = null;
        }
        catch (SetupProblem problem)
        {
            kept.Problem = problem.Message;
            throw;
        }
        finally
        {
            await db.SaveChangesAsync();
        }
    }

    public const int LongestAddress = 200;

    /// <summary>The address without spaces around it, if it can be one.</summary>
    public static string Check(string? address)
    {
        address = address?.Trim() ?? "";
        if (!MailboxAddress.TryParse(address, out var found) || found.Address != address || !address.Contains('@') || address.Length > LongestAddress)
            throw new SetupProblem("Enter an email address, such as name@example.com.");
        return address;
    }

    private async Task SendAsync(Mailbox from, string to, string subject, string body)
    {
        try
        {
            await postman.SendAsync(from, to, subject, body);
        }
        catch (AuthenticationException)
        {
            throw new SetupProblem(from.Host.EndsWith("gmail.com", StringComparison.OrdinalIgnoreCase)
                ? "Google refused that address and password. It has to be an app password made on that same Google account, not the one you log in with."
                : "The mail server refused that address and password.");
        }
        catch (SmtpCommandException problem) when (problem.ErrorCode == SmtpErrorCode.RecipientNotAccepted)
        {
            throw new SetupProblem($"The mail server says it can't deliver to {to}.");
        }
        catch (Exception problem) when (problem is SocketException or IOException or TimeoutException or OperationCanceledException
            or SslHandshakeException or ProtocolException or CommandException or NotSupportedException or ServiceNotConnectedException or ServiceNotAuthenticatedException)
        {
            log.LogWarning(problem, "An email didn't go out");
            throw new SetupProblem("The mail server didn't take the message. Check the server and port, then try again.");
        }
    }
}
