using ChatApp.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace ChatApp.Server.Endpoints;

public static class ProfileEndpoints
{
    public static void MapProfileEndpoints(this WebApplication app)
    {
        // Get own profile
        app.MapGet("/api/profile", async (HttpContext ctx, AppDbContext db) =>
        {
            var username = ctx.User?.Identity?.Name;
            var user = await db.Users.FirstOrDefaultAsync(u => u.Username == username);
            if (user == null) return Results.Unauthorized();

            return Results.Ok(new
            {
                user.Id, user.Username, user.DisplayName, user.AvatarUrl,
                user.AboutMe, user.Status, user.CustomStatus, user.ProfileColor, user.CreatedAt
            });
        }).RequireAuthorization();

        // Get another user's profile
        app.MapGet("/api/profile/{username}", async (string username, AppDbContext db) =>
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Username == username);
            if (user == null) return Results.NotFound();

            return Results.Ok(new
            {
                user.Id, user.Username, user.DisplayName, user.AvatarUrl,
                user.AboutMe, user.Status, user.CustomStatus, user.ProfileColor, user.CreatedAt
            });
        }).RequireAuthorization();

        // Update profile
        app.MapPut("/api/profile", async (HttpContext ctx, AppDbContext db, UpdateProfileRequest req) =>
        {
            var username = ctx.User?.Identity?.Name;
            var user = await db.Users.FirstOrDefaultAsync(u => u.Username == username);
            if (user == null) return Results.Unauthorized();

            if (req.DisplayName != null) user.DisplayName = req.DisplayName;
            if (req.AboutMe != null) user.AboutMe = req.AboutMe;
            if (req.CustomStatus != null) user.CustomStatus = req.CustomStatus;
            if (req.ProfileColor != null) user.ProfileColor = req.ProfileColor;
            if (req.Status != null) user.Status = req.Status;

            await db.SaveChangesAsync();
            return Results.Ok();
        }).RequireAuthorization();

        // Upload avatar (base64)
        app.MapPost("/api/profile/avatar", async (HttpContext ctx, AppDbContext db, AvatarRequest req) =>
        {
            var username = ctx.User?.Identity?.Name;
            var user = await db.Users.FirstOrDefaultAsync(u => u.Username == username);
            if (user == null) return Results.Unauthorized();

            // Store as data URI
            user.AvatarUrl = req.DataUri;
            await db.SaveChangesAsync();
            return Results.Ok();
        }).RequireAuthorization();
    }
}

public record UpdateProfileRequest(string? DisplayName, string? AboutMe, string? CustomStatus, string? ProfileColor, string? Status);
public record AvatarRequest(string DataUri);
