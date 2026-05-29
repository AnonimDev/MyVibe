using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ChatApp.Client.Services;

public static class CredentialStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MyVibe", "credentials.dat");

    public static void Save(string server, string username, string? password)
    {
        var data = new SavedCredentials
        {
            Server = server,
            Username = username,
            EncryptedPassword = password != null ? Encrypt(password) : null
        };

        var json = JsonSerializer.Serialize(data);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, json);
    }

    public static SavedCredentials? Load()
    {
        if (!File.Exists(FilePath)) return null;

        try
        {
            var json = File.ReadAllText(FilePath);
            var data = JsonSerializer.Deserialize<SavedCredentials>(json);
            if (data?.EncryptedPassword != null)
                data.Password = Decrypt(data.EncryptedPassword);
            return data;
        }
        catch { return null; }
    }

    private static string Encrypt(string plainText)
    {
        var bytes = Encoding.UTF8.GetBytes(plainText);
        var encrypted = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(encrypted);
    }

    private static string Decrypt(string encrypted)
    {
        var bytes = Convert.FromBase64String(encrypted);
        var decrypted = ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(decrypted);
    }
}

public class SavedCredentials
{
    public string? Server { get; set; }
    public string? Username { get; set; }
    public string? EncryptedPassword { get; set; }
    public string? Password { get; set; }
}
