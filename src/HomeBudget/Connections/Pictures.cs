using HomeBudget.Budgeting;
using HomeBudget.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Connections;

/// <summary>Keeps a copy of the picture from someone's Google account, which Google sends along when they log in with it.</summary>
public sealed class Pictures(IDbContextFactory<BudgetDb> databases, HomeClock clock, ILogger<Pictures> log, HttpMessageHandler? handler = null) : IDisposable
{
    private static readonly string[] Types = ["image/jpeg", "image/png", "image/webp"];

    private readonly HttpClient http = new(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = ProfilePicture.Biggest,
    };

    public void Dispose() => http.Dispose();

    /// <summary>Copies the picture. Logging in works the same without one, so a problem is only noted.</summary>
    public async Task KeepAsync(string userId, ExternalLoginInfo from)
    {
        if (!Uri.TryCreate(from.Principal.FindFirst(GoogleSignIn.PictureClaim)?.Value, UriKind.Absolute, out var address)
            || address.Scheme != "https" || !address.Host.EndsWith(".googleusercontent.com", StringComparison.Ordinal)) return;
        try
        {
            using var answer = await http.GetAsync(address);
            if (!answer.IsSuccessStatusCode || answer.Content.Headers.ContentType?.MediaType is not { } type || !Types.Contains(type)) return;
            var content = await answer.Content.ReadAsByteArrayAsync();

            await using var db = await databases.CreateDbContextAsync();
            var kept = await db.ProfilePictures.FindAsync(userId)
                ?? db.ProfilePictures.Add(new ProfilePicture { UserId = userId, Content = [], Type = "" }).Entity;
            (kept.Content, kept.Type, kept.SavedAt) = (content, type, clock.Now);
            await db.SaveChangesAsync();
        }
        catch (Exception problem) when (problem is HttpRequestException or TaskCanceledException or DbUpdateException)
        {
            log.LogWarning("The picture from Google couldn't be copied: {Problem}", problem.Message);
        }
    }

    public async Task<ProfilePicture?> FindAsync(string userId)
    {
        await using var db = await databases.CreateDbContextAsync();
        return await db.ProfilePictures.AsNoTracking().SingleOrDefaultAsync(picture => picture.UserId == userId);
    }

    /// <summary>Changes with the picture, so a browser knows when to get the new one. Null if there isn't one.</summary>
    public async Task<long?> VersionAsync(string userId)
    {
        await using var db = await databases.CreateDbContextAsync();
        var saved = await db.ProfilePictures.Where(picture => picture.UserId == userId).Select(picture => (DateTimeOffset?)picture.SavedAt).SingleOrDefaultAsync();
        return saved?.ToUnixTimeMilliseconds();
    }

    public async Task RemoveAsync(string userId)
    {
        await using var db = await databases.CreateDbContextAsync();
        await db.ProfilePictures.Where(picture => picture.UserId == userId).ExecuteDeleteAsync();
    }
}
