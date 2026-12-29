using System.Security.Claims;
using HomeBudget.Data;
using HomeBudget.Setup;
using Microsoft.AspNetCore.Mvc;

namespace HomeBudget.Receipts;

/// <summary>
/// Photos come and go as ordinary requests. The camera app can cut off a page's live connection on a phone, and a photo
/// must not get lost with it.
/// </summary>
public static class ReceiptEndpoints
{
    public static void MapReceipts(this WebApplication app)
    {
        app.MapPost("/receipts", async (IFormFile photo, [FromForm] int? bank, [FromForm] int? transaction, [FromForm] bool read, ClaimsPrincipal who, ReceiptStore receipts) =>
        {
            if (photo.Length > ReceiptPhoto.Biggest) return Results.BadRequest();
            using var content = new MemoryStream();
            await photo.CopyToAsync(content);
            try
            {
                return Results.Text($"{await receipts.AddAsync(content.ToArray(), who.Identity?.Name, bank, transaction, read)}");
            }
            catch (SetupProblem)
            {
                return Results.BadRequest();
            }
        });
        app.MapGet("/receipts/{id:int}/photo", async (int id, HttpContext http, ReceiptStore receipts) =>
        {
            if (await receipts.PhotoAsync(id) is not { } photo) return Results.NotFound();
            // A browser that kept it would still show it after someone logs out or removes it.
            http.Response.Headers.CacheControl = "private, no-store";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Bytes(photo, "image/jpeg");
        });
    }
}
