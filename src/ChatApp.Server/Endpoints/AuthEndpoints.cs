using System.Security.Cryptography;
using System.Text;
using ChatApp.Server.Data;
using ChatApp.Server.Data.Models;
using ChatApp.Server.Services;
using ChatApp.Shared.Models;
using Microsoft.EntityFrameworkCore;

namespace ChatApp.Server.Endpoints;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this WebApplication app)
    {
        app.MapPost("/api/register", async (RegisterRequest req, AppDbContext db, TokenService tokens) =>
        {
            if (string.IsNullOrWhiteSpace(req.Username) || req.Username.Length < 3)
                return Results.Ok(new AuthResponse { Success = false, Error = "Имя пользователя минимум 3 символа" });

            if (string.IsNullOrWhiteSpace(req.Password) || req.Password.Length < 4)
                return Results.Ok(new AuthResponse { Success = false, Error = "Пароль минимум 4 символа" });

            var key = req.Username.ToLowerInvariant();
            if (await db.Users.AnyAsync(u => u.Username == key))
                return Results.Ok(new AuthResponse { Success = false, Error = "Имя пользователя уже занято" });

            var user = new AppUser
            {
                Username = key,
                PasswordHash = HashPassword(req.Password)
            };
            db.Users.Add(user);
            await db.SaveChangesAsync();

            var token = tokens.GenerateToken(key);
            return Results.Ok(new AuthResponse { Success = true, Token = token, Username = key });
        });

        app.MapPost("/api/login", async (LoginRequest req, AppDbContext db, TokenService tokens) =>
        {
            var key = req.Username.ToLowerInvariant();
            var user = await db.Users.FirstOrDefaultAsync(u => u.Username == key);

            if (user == null || user.PasswordHash != HashPassword(req.Password))
                return Results.Ok(new AuthResponse { Success = false, Error = "Неверное имя пользователя или пароль" });

            var token = tokens.GenerateToken(key);
            return Results.Ok(new AuthResponse { Success = true, Token = token, Username = key });
        });
    }

    private static string HashPassword(string password)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        return Convert.ToBase64String(bytes);
    }
}
