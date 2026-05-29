using System.Security.Cryptography;

namespace ChatApp.Server.Endpoints;

public static class UpdateEndpoints
{
    public static void MapUpdateEndpoints(this WebApplication app)
    {
        var updatesDir = Path.Combine(AppContext.BaseDirectory, "updates");

        app.MapGet("/api/update/check", () =>
        {
            var versionFile = Path.Combine(updatesDir, "version.txt");
            if (!File.Exists(versionFile))
                return Results.NotFound();

            var hash = File.ReadAllText(versionFile).Trim();
            return Results.Ok(new { hash });
        });

        app.MapGet("/api/update/download", () =>
        {
            var zipFile = Path.Combine(updatesDir, "app.zip");
            if (!File.Exists(zipFile))
                return Results.NotFound();

            return Results.File(zipFile, "application/zip", "app.zip");
        });
    }
}
