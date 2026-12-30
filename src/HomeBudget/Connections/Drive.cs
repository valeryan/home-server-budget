using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using HomeBudget.Backups;
using HomeBudget.Bank;
using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Setup;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Connections;

/// <summary>
/// Sends encrypted backups to a folder in Google Drive. Google only lets the app see files it made itself, and each
/// one is read back and opened before it counts.
/// </summary>
public sealed class Drive(
    IDbContextFactory<BudgetDb> databases, GoogleClients clients, Secrets secrets, IConfiguration config, HomeClock clock,
    ILogger<Drive> log, HttpMessageHandler? handler = null) : IDisposable
{
    private const string Files = "https://www.googleapis.com/drive/v3/files";
    private const string Folder = "Home budget backups";

    private readonly HttpClient http = new(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(5) };
    private readonly int keep = config.GetValue("Backup:Keep", 30);
    private readonly string keyFolder = config.GetRequiredSection("DataProtection:KeyPath").Value!;
    private readonly string home = Path.GetDirectoryName(Path.GetFullPath(new SqliteConnectionStringBuilder(config.GetConnectionString("Budget")).DataSource))!;
    private readonly SemaphoreSlim oneAtATime = new(1);

    public void Dispose() => http.Dispose();

    public async Task<(DriveConnection? Connection, DateTimeOffset? KeyMadeAt)> FindAsync()
    {
        await using var db = await databases.CreateDbContextAsync();
        return (await db.DriveConnections.AsNoTracking().SingleOrDefaultAsync(), (await db.RecoveryKeys.AsNoTracking().SingleOrDefaultAsync())?.MadeAt);
    }

    /// <summary>Keeps the right to add backups to someone's Drive, after making sure it works.</summary>
    public async Task ConnectAsync(string refreshToken, string? email)
    {
        await oneAtATime.WaitAsync();
        try
        {
            await using var db = await databases.CreateDbContextAsync();
            var kept = await db.DriveConnections.SingleOrDefaultAsync() ?? db.DriveConnections.Add(new DriveConnection { ProtectedToken = "" }).Entity;
            // Another account can't see the folder the last one made.
            if (kept.Email != email) kept.FolderId = null;
            (kept.ProtectedToken, kept.Email, kept.Problem) = (secrets.Protect(refreshToken), email, null);
            await FolderAsync(kept, await AccessAsync(refreshToken));
            await db.SaveChangesAsync();
        }
        finally
        {
            oneAtATime.Release();
        }
    }

    /// <summary>Stops sending backups. The ones already there stay.</summary>
    public async Task DisconnectAsync()
    {
        await oneAtATime.WaitAsync();
        try
        {
            await using var db = await databases.CreateDbContextAsync();
            await db.DriveConnections.ExecuteDeleteAsync();
        }
        finally
        {
            oneAtATime.Release();
        }
    }

    /// <summary>Uses a recovery key from now on. Backups that are already there still need the key they were made with.</summary>
    public async Task UseKeyAsync(string key, string typedBack)
    {
        if (LockedBackup.Clean(typedBack) != LockedBackup.Clean(key)) throw new SetupProblem("That isn't the same key. Copy it again from where you saved it.");
        await using var db = await databases.CreateDbContextAsync();
        var kept = await db.RecoveryKeys.SingleOrDefaultAsync() ?? db.RecoveryKeys.Add(new RecoveryKey { ProtectedKey = "" }).Entity;
        (kept.ProtectedKey, kept.MadeAt) = (secrets.Protect(LockedBackup.Clean(key)!), clock.Now);
        await db.SaveChangesAsync();
    }

    /// <summary>Encrypts a backup, sends it, reads it back and opens it. Does nothing until Drive and a key are set up.</summary>
    public async Task SendAsync(string databaseFile)
    {
        await oneAtATime.WaitAsync();
        try
        {
            await using var db = await databases.CreateDbContextAsync();
            if (await db.DriveConnections.SingleOrDefaultAsync() is not { } kept || await db.RecoveryKeys.SingleOrDefaultAsync() is not { } saved) return;
            try
            {
                var key = secrets.Open(saved.ProtectedKey, "The recovery key");
                var access = await AccessAsync(secrets.Open(kept.ProtectedToken, "The Google Drive connection"));
                await FolderAsync(kept, access);
                var locked = LockedBackup.Make(databaseFile, keyFolder, key, PlaidVault.FilesIn(home));
                var id = await UploadAsync(access, kept.FolderId!, Path.GetFileNameWithoutExtension(databaseFile) + LockedBackup.Extension, locked);
                try
                {
                    await CheckAsync(access, id, key);
                }
                catch
                {
                    // Left there, it would look like the newest good one and push an older one out.
                    await RemoveAsync(access, id);
                    throw;
                }
                (kept.LastBackup, kept.Problem) = (clock.Now, null);
                await db.SaveChangesAsync();
                await RemoveOldAsync(access, kept.FolderId!);
                log.LogInformation("Sent a backup to Google Drive and opened it again");
            }
            catch (Exception problem) when (problem is SetupProblem or IOException or UnauthorizedAccessException or InvalidDataException or SqliteException)
            {
                kept.Problem = problem is SetupProblem ? problem.Message : $"The copy to Google Drive didn't work: {problem.Message}";
                await db.SaveChangesAsync();
                throw problem as SetupProblem ?? new SetupProblem(kept.Problem);
            }
        }
        finally
        {
            oneAtATime.Release();
        }
    }

    /// <summary>The same steps a real restore takes, in a folder that's thrown away.</summary>
    private async Task CheckAsync(string access, string id, string key)
    {
        using var answer = await AskAsync(access, HttpMethod.Get, $"{Files}/{id}?alt=media");
        var folder = Directory.CreateTempSubdirectory("home-budget-check-");
        try
        {
            await LockedBackup.OpenAsync(await answer.Content.ReadAsByteArrayAsync(), key, folder.FullName);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>Deletes a file if it can. The backup's own result matters more than a file left behind.</summary>
    private async Task RemoveAsync(string access, string id)
    {
        try
        {
            (await AskAsync(access, HttpMethod.Delete, $"{Files}/{id}", mayBeMissing: true)).Dispose();
        }
        catch (SetupProblem problem)
        {
            log.LogWarning("A file in Google Drive couldn't be deleted: {Problem}", problem.Message);
        }
    }

    /// <summary>Makes the folder the first time, and again if someone deleted it.</summary>
    private async Task FolderAsync(DriveConnection kept, string access)
    {
        if (kept.FolderId is not null)
        {
            using var there = await AskAsync(access, HttpMethod.Get, $"{Files}/{kept.FolderId}?fields=trashed", mayBeMissing: true);
            if (there.IsSuccessStatusCode && !Field(await ReadAsync(there), "trashed").GetBoolean()) return;
        }
        using var made = await AskAsync(access, HttpMethod.Post, $"{Files}?fields=id", JsonContent.Create(new { name = Folder, mimeType = "application/vnd.google-apps.folder" }));
        kept.FolderId = Text(await ReadAsync(made), "id");
    }

    private async Task<string> UploadAsync(string access, string folder, string name, byte[] content)
    {
        using var start = await AskAsync(access, HttpMethod.Post, "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&fields=id",
            JsonContent.Create(new { name, parents = new[] { folder } }));
        if (start.Headers.Location is not { Scheme: "https" } to || !to.Host.EndsWith(".googleapis.com", StringComparison.Ordinal)) throw Unexpected();
        using var done = await AskAsync(access, HttpMethod.Put, to.AbsoluteUri, new ByteArrayContent(content));
        return Text(await ReadAsync(done), "id");
    }

    private async Task RemoveOldAsync(string access, string folder)
    {
        var those = Uri.EscapeDataString($"'{folder}' in parents and trashed = false");
        try
        {
            using var answer = await AskAsync(access, HttpMethod.Get, $"{Files}?q={those}&orderBy=createdTime desc&pageSize=200&fields=files(id,name)");
            var old = Field(await ReadAsync(answer), "files").EnumerateArray()
                .Where(file => Text(file, "name").EndsWith(LockedBackup.Extension, StringComparison.Ordinal)).Skip(keep);
            foreach (var file in old) await RemoveAsync(access, Text(file, "id"));
        }
        catch (SetupProblem problem)
        {
            // The new backup is already there and checked. The next one tries this again.
            log.LogWarning("Old backups in Google Drive couldn't be deleted: {Problem}", problem.Message);
        }
    }

    /// <summary>Trades the lasting token for one that works for an hour.</summary>
    private async Task<string> AccessAsync(string refreshToken)
    {
        var (id, secret) = clients.Open() ?? throw new SetupProblem("Google isn't set up any more. Set it up again under Setup, Connections.");
        using var answer = await SendAsync(new HttpRequestMessage(HttpMethod.Post, "https://oauth2.googleapis.com/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = id, ["client_secret"] = secret, ["refresh_token"] = refreshToken, ["grant_type"] = "refresh_token",
            }),
        });
        if (answer.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
        {
            var why = await answer.Content.ReadAsStringAsync();
            throw new SetupProblem(why.Contains("invalid_grant", StringComparison.Ordinal) || why.Contains("unauthorized_client", StringComparison.Ordinal)
                ? "Google ended the connection to Google Drive. Connect it again."
                : "Google refused the client ID and secret. Check them under Google.");
        }
        if (!answer.IsSuccessStatusCode) throw Unexpected(answer.StatusCode);
        return Text(await ReadAsync(answer), "access_token");
    }

    private async Task<HttpResponseMessage> AskAsync(string access, HttpMethod method, string address, HttpContent? content = null, bool mayBeMissing = false)
    {
        var request = new HttpRequestMessage(method, address) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        var answer = await SendAsync(request);
        if (answer.IsSuccessStatusCode || (mayBeMissing && answer.StatusCode == HttpStatusCode.NotFound)) return answer;
        using (answer)
        {
            var why = await answer.Content.ReadAsStringAsync();
            log.LogWarning("Google Drive answered {Status} to {Method}", (int)answer.StatusCode, method);
            throw why.Contains("storageQuotaExceeded", StringComparison.Ordinal) ? new SetupProblem("That Google Drive is full. Make some room, then back up again.")
                : why.Contains("accessNotConfigured", StringComparison.Ordinal) || why.Contains("SERVICE_DISABLED", StringComparison.Ordinal)
                    ? new SetupProblem("The Google Drive API isn't turned on for your Google project yet. Turn it on, wait a few minutes, then try again.")
                : answer.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized
                    ? new SetupProblem("Google didn't allow the app to use Drive. Connect it again, and tick the box for Google Drive when Google asks.")
                : Unexpected(answer.StatusCode);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
    {
        using (request)
        {
            try
            {
                return await http.SendAsync(request);
            }
            catch (Exception problem) when (problem is HttpRequestException or TaskCanceledException)
            {
                log.LogWarning("Google Drive couldn't be reached: {Problem}", problem.Message);
                throw new SetupProblem("Google Drive couldn't be reached. Try again in a few minutes.");
            }
        }
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage answer)
    {
        try
        {
            return JsonDocument.Parse(await answer.Content.ReadAsByteArrayAsync()).RootElement;
        }
        catch (JsonException)
        {
            throw Unexpected();
        }
    }

    private static JsonElement Field(JsonElement answer, string name) =>
        answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty(name, out var field) ? field : throw Unexpected();

    private static string Text(JsonElement answer, string name) =>
        Field(answer, name) is { ValueKind: JsonValueKind.String } text ? text.GetString()! : throw Unexpected();

    private static SetupProblem Unexpected(HttpStatusCode? status = null) =>
        new($"Google Drive had a problem{(status is null ? "" : $" (error {(int)status})")}. Try again later.");
}
