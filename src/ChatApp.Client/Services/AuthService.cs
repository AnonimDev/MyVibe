using System.Net.Http.Json;
using ChatApp.Shared.Models;

namespace ChatApp.Client.Services;

public class AuthService
{
    private HttpClient _http;
    private string _baseUrl = "http://93.95.97.162:5000";

    public string? Token { get; private set; }
    public string? Username { get; private set; }
    public string BaseUrl => _baseUrl;
    public bool IsAuthenticated => !string.IsNullOrEmpty(Token);

    public AuthService()
    {
        _http = new HttpClient { BaseAddress = new Uri(_baseUrl) };
    }

    public void SetServer(string host)
    {
        if (host.Contains("://"))
            _baseUrl = host.TrimEnd('/');
        else if (IsLocalAddress(host))
            _baseUrl = $"http://{host}:5000";
        else
            _baseUrl = $"https://{host}";

        _http = new HttpClient { BaseAddress = new Uri(_baseUrl) };
    }

    private static bool IsLocalAddress(string host)
    {
        var h = host.Split(':')[0];
        return h == "localhost" || h.StartsWith("192.168.") || h.StartsWith("10.")
            || h.StartsWith("172.") || h == "127.0.0.1";
    }

    public async Task<AuthResponse> LoginAsync(string username, string password)
    {
        var response = await _http.PostAsJsonAsync("/api/login", new LoginRequest
        {
            Username = username,
            Password = password
        });
        var result = await response.Content.ReadFromJsonAsync<AuthResponse>()
                     ?? new AuthResponse { Success = false, Error = "Нет ответа от сервера" };
        if (result.Success)
        {
            Token = result.Token;
            Username = result.Username;
        }
        return result;
    }

    public async Task<AuthResponse> RegisterAsync(string username, string password)
    {
        var response = await _http.PostAsJsonAsync("/api/register", new RegisterRequest
        {
            Username = username,
            Password = password
        });
        var result = await response.Content.ReadFromJsonAsync<AuthResponse>()
                     ?? new AuthResponse { Success = false, Error = "Нет ответа от сервера" };
        if (result.Success)
        {
            Token = result.Token;
            Username = result.Username;
        }
        return result;
    }
}
