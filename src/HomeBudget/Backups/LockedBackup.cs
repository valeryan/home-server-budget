using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using HomeBudget.Setup;

namespace HomeBudget.Backups;

/// <summary>
/// A backup that can leave the server: the database, the kept bank connections and the keys that open both, in one encrypted
/// file. That file and the recovery key are all it takes to restore everything on another machine.
/// </summary>
/// <remarks>
/// The file is "HBB1", 16 random bytes, 12 for the nonce, 16 for the tag, then a zip encrypted with AES-256-GCM. The
/// key for each file comes from the recovery key and those random bytes, through HKDF with SHA-256.
/// </remarks>
public static class LockedBackup
{
    public const string Extension = ".hbb";
    private const string Database = "budget.db", Keys = "keys/", Banks = "banks/";
    private const int SaltAt = 4, NonceAt = 20, TagAt = 32, BodyAt = 48;

    /// <summary>No I, L, O or U, so it can be read out or typed without mix-ups.</summary>
    private const string Letters = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private static readonly byte[] Kind = "HBB1"u8.ToArray();

    /// <summary>160 random bits, in groups that are easy to follow.</summary>
    public static string NewKey() => string.Join('-', RandomNumberGenerator.GetString(Letters, 32).Chunk(4).Select(four => new string(four)));

    /// <summary>The key without the dashes, spaces or small letters someone may have typed. Null if it isn't one.</summary>
    public static string? Clean(string? typed)
    {
        var key = new string([.. (typed ?? "").ToUpperInvariant().Where(letter => letter != '-' && !char.IsWhiteSpace(letter))
            .Select(letter => letter switch { 'O' => '0', 'I' or 'L' => '1', _ => letter })]);
        return key.Length == 32 && key.All(Letters.Contains) ? key : null;
    }

    public static byte[] Make(string databaseFile, string keyFolder, string key, IEnumerable<string> bankFiles)
    {
        using var zipped = new MemoryStream();
        using (var zip = new ZipArchive(zipped, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntryFromFile(databaseFile, Database);
            foreach (var file in Directory.GetFiles(keyFolder, "*.xml")) zip.CreateEntryFromFile(file, Keys + Path.GetFileName(file));
            foreach (var file in bankFiles) zip.CreateEntryFromFile(file, Banks + Path.GetFileName(file));
        }

        var plain = zipped.ToArray();
        var locked = new byte[BodyAt + plain.Length];
        Kind.CopyTo(locked, 0);
        RandomNumberGenerator.Fill(locked.AsSpan(SaltAt, TagAt - SaltAt));
        using var aes = new AesGcm(FileKey(key, locked), 16);
        aes.Encrypt(locked.AsSpan(NonceAt, 12), plain, locked.AsSpan(BodyAt), locked.AsSpan(TagAt, 16), Kind);
        CryptographicOperations.ZeroMemory(plain);
        return locked;
    }

    /// <summary>Unlocks a backup into an empty folder, and makes sure the database in it can be read.</summary>
    public static async Task<(string Database, string[] Keys, string[] Banks)> OpenAsync(byte[] locked, string key, string folder)
    {
        if (locked.Length <= BodyAt || !locked.AsSpan(0, Kind.Length).SequenceEqual(Kind)) throw new SetupProblem("That file isn't a backup from this app.");
        var clean = Clean(key) ?? throw new SetupProblem("That isn't a whole recovery key. It has 8 groups of 4 letters and numbers.");
        var plain = new byte[locked.Length - BodyAt];
        try
        {
            using var aes = new AesGcm(FileKey(clean, locked), 16);
            aes.Decrypt(locked.AsSpan(NonceAt, 12), locked.AsSpan(BodyAt), locked.AsSpan(TagAt, 16), plain, Kind);
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new SetupProblem("That key doesn't open this backup. Either the backup was made with another key, or the file is damaged.");
        }

        var database = Path.Combine(folder, Database);
        string[] keys, banks;
        using (var zip = new ZipArchive(new MemoryStream(plain)))
        {
            zip.GetEntry(Database)!.ExtractToFile(database);
            (keys, banks) = (Extract(zip, Keys), Extract(zip, Banks));
        }
        if (!await BackupStore.IsWholeAsync(database)) throw new SetupProblem("The backup opened, but the database in it is damaged. Try an older one.");
        return (database, keys, banks);

        string[] Extract(ZipArchive zip, string kind) => [.. zip.Entries.Where(entry => entry.FullName.StartsWith(kind, StringComparison.Ordinal)).Select(entry =>
        {
            var file = Path.Combine(folder, entry.Name);
            entry.ExtractToFile(file);
            return file;
        })];
    }

    private static byte[] FileKey(string key, byte[] locked) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.ASCII.GetBytes(Clean(key)!), 32, locked[SaltAt..NonceAt], "HomeBudget backup"u8.ToArray());
}
