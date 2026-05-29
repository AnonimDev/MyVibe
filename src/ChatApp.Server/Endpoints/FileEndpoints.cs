using ChatApp.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace ChatApp.Server.Endpoints;

public static class FileEndpoints
{
    private static string UploadsDir => Path.Combine(AppContext.BaseDirectory, "uploads");

    public static void MapFileEndpoints(this WebApplication app)
    {
        Directory.CreateDirectory(UploadsDir);

        // Upload file (max 100MB)
        app.MapPost("/api/files/upload", async (HttpContext ctx, AppDbContext db) =>
        {
            var username = ctx.User?.Identity?.Name;
            if (username == null) return Results.Unauthorized();

            if (!ctx.Request.HasFormContentType) return Results.BadRequest("Expected multipart form");
            var form = await ctx.Request.ReadFormAsync();
            var file = form.Files.FirstOrDefault();
            if (file == null || file.Length == 0) return Results.BadRequest("No file");
            if (file.Length > 100 * 1024 * 1024) return Results.BadRequest("File too large (max 100MB)");

            var ext = Path.GetExtension(file.FileName);
            var fileId = Guid.NewGuid().ToString("N");
            var fileName = fileId + ext;
            var filePath = Path.Combine(UploadsDir, fileName);

            await using var stream = File.Create(filePath);
            await file.CopyToAsync(stream);

            return Results.Ok(new
            {
                fileId,
                fileName = file.FileName,
                size = file.Length,
                contentType = file.ContentType,
                url = $"/api/files/{fileName}"
            });
        }).RequireAuthorization()
          .DisableAntiforgery();

        // Download/serve file
        app.MapGet("/api/files/{fileName}", (string fileName) =>
        {
            var filePath = Path.Combine(UploadsDir, fileName);
            if (!File.Exists(filePath)) return Results.NotFound();

            var contentType = GetContentType(fileName);
            return Results.File(filePath, contentType, enableRangeProcessing: true);
        });
    }

    private static string GetContentType(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".mp4" => "video/mp4",
            ".webm" => "video/webm",
            ".mov" => "video/quicktime",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".pdf" => "application/pdf",
            _ => "application/octet-stream"
        };
    }
}
