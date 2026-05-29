using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace ChatApp.Server.Services;

public class UserService
{
    private readonly ConcurrentDictionary<string, string> _users = new();

    public bool Register(string username, string password)
    {
        var key = username.ToLowerInvariant();
        return _users.TryAdd(key, HashPassword(password));
    }

    public bool Validate(string username, string password)
    {
        var key = username.ToLowerInvariant();
        return _users.TryGetValue(key, out var hash) && hash == HashPassword(password);
    }

    private static string HashPassword(string password)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        return Convert.ToBase64String(bytes);
    }
}
