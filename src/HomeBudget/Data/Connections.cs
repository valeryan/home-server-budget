using System.ComponentModel.DataAnnotations;

namespace HomeBudget.Data;

/// <summary>The mailbox the app sends from. There is at most one, and it's only saved once a message got through.</summary>
public class EmailConnection
{
    public int Id { get; set; }

    [MaxLength(200)]
    public required string Host { get; set; }
    public int Port { get; set; }

    /// <summary>What it logs in with, which is also the address messages come from.</summary>
    [MaxLength(200)]
    public required string Address { get; set; }

    [MaxLength(2000)]
    public required string ProtectedPassword { get; set; }

    /// <summary>Why the last message didn't go out.</summary>
    [MaxLength(500)]
    public string? Problem { get; set; }
}

/// <summary>
/// What Google knows this app by. Signing in and backups to Google Drive both use it. There is at most one in use, and
/// one more that hasn't been tried yet.
/// </summary>
public class GoogleClient
{
    public int Id { get; set; }

    [MaxLength(300)]
    public required string ClientId { get; set; }

    [MaxLength(2000)]
    public required string ProtectedSecret { get; set; }

    /// <summary>When someone first got through with it. It isn't used for anything else before that.</summary>
    public DateTimeOffset? WorkedAt { get; set; }
}

/// <summary>The Google Drive that encrypted backups go to. There is at most one.</summary>
public class DriveConnection
{
    public int Id { get; set; }

    [MaxLength(300)]
    public string? Email { get; set; }

    [MaxLength(4000)]
    public required string ProtectedToken { get; set; }

    [MaxLength(200)]
    public string? FolderId { get; set; }

    /// <summary>The last time a backup was sent there, read back and opened.</summary>
    public DateTimeOffset? LastBackup { get; set; }

    [MaxLength(500)]
    public string? Problem { get; set; }
}

/// <summary>
/// Locks backups before they leave the server. A person keeps the same key in a password manager, because this copy
/// is lost along with the server. There is at most one.
/// </summary>
public class RecoveryKey
{
    public int Id { get; set; }

    [MaxLength(2000)]
    public required string ProtectedKey { get; set; }
    public DateTimeOffset MadeAt { get; set; }
}

/// <summary>Lets one new person make their own login. It's deleted once it's used.</summary>
public class Invite
{
    public int Id { get; set; }

    /// <summary>The link itself isn't kept, so nobody can find it here.</summary>
    [MaxLength(64)]
    public required string TokenHash { get; set; }

    [MaxLength(200)]
    public string? Email { get; set; }

    [MaxLength(256)]
    public required string InvitedBy { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>Someone's picture from Google. It's copied here, so no page has to ask Google for it.</summary>
public class ProfilePicture
{
    [Key, MaxLength(450)]
    public required string UserId { get; set; }

    [MaxLength(Biggest)]
    public required byte[] Content { get; set; }

    [MaxLength(20)]
    public required string Type { get; set; }
    public DateTimeOffset SavedAt { get; set; }

    public const int Biggest = 300_000;
}
