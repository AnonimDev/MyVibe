using System.Net.Http.Json;
using ChatApp.Client.Services;
using Microsoft.Maui.Storage;

namespace ChatApp.Client.Pages;

public partial class ProfilePage : ContentPage
{
    private readonly HttpClient _http;
    private string _selectedColor = "#5865F2";
    private string _selectedStatus = "online";

    public ProfilePage(HttpClient http, string username)
    {
        InitializeComponent();
        _http = http;
        AvatarLabel.Text = username.Length >= 2 ? username[..2].ToUpper() : username.ToUpper();
        LoadProfile();
    }

    private async void LoadProfile()
    {
        try
        {
            var profile = await _http.GetFromJsonAsync<ProfileVm>("/api/profile");
            if (profile == null) return;

            DisplayNameEntry.Text = profile.DisplayName ?? profile.Username;
            CustomStatusEntry.Text = profile.CustomStatus ?? "";
            AboutMeEditor.Text = profile.AboutMe ?? "";

            if (!string.IsNullOrEmpty(profile.AvatarUrl))
                ShowAvatar(profile.AvatarUrl);

            if (!string.IsNullOrEmpty(profile.ProfileColor))
            {
                _selectedColor = profile.ProfileColor;
                BannerBox.Color = Color.FromArgb(profile.ProfileColor);
            }
            if (!string.IsNullOrEmpty(profile.Status))
                _selectedStatus = profile.Status;
        }
        catch { }
    }

    private void ShowAvatar(string source)
    {
        // Avatar is stored as a data URI (base64) by the server.
        AvatarImage.Source = source.StartsWith("data:")
            ? ImageSource.FromStream(() => new MemoryStream(DecodeDataUri(source)))
            : ImageSource.FromUri(new Uri(source));
        AvatarImage.IsVisible = true;
        AvatarLabel.IsVisible = false;
    }

    private static byte[] DecodeDataUri(string dataUri)
    {
        var comma = dataUri.IndexOf(',');
        return comma >= 0 ? Convert.FromBase64String(dataUri[(comma + 1)..]) : Array.Empty<byte>();
    }

    private async void OnChangeAvatarClicked(object? sender, EventArgs e)
    {
        try
        {
            var file = await FilePicker.Default.PickAsync(new PickOptions
            {
                PickerTitle = "Выберите аватар",
                FileTypes = FilePickerFileType.Images
            });
            if (file == null) return;

            await using var stream = await file.OpenReadAsync();
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            var bytes = ms.ToArray();
            if (bytes.Length > 5 * 1024 * 1024)
            {
                await DisplayAlert("Ошибка", "Изображение слишком большое (макс 5 МБ)", "OK");
                return;
            }

            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            var mime = ext switch
            {
                ".png" => "image/png",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                _ => "image/jpeg"
            };
            var dataUri = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";

            var resp = await _http.PostAsJsonAsync("/api/profile/avatar", new { DataUri = dataUri });
            if (resp.IsSuccessStatusCode)
                ShowAvatar(dataUri);
            else
                await DisplayAlert("Ошибка", "Не удалось загрузить аватар", "OK");
        }
        catch (Exception ex)
        {
            await DisplayAlert("Ошибка", "Не удалось выбрать изображение: " + ex.Message, "OK");
        }
    }

    private void OnColorClicked(object? sender, TappedEventArgs e)
    {
        if (e.Parameter is string color)
        {
            _selectedColor = color;
            BannerBox.Color = Color.FromArgb(color);
        }
    }

    private void OnStatusClicked(object? sender, EventArgs e)
    {
        if (sender is Button btn && btn.CommandParameter is string status)
            _selectedStatus = status;
    }

    private async void OnSaveClicked(object? sender, EventArgs e)
    {
        try
        {
            await _http.PutAsJsonAsync("/api/profile", new
            {
                DisplayName = DisplayNameEntry.Text?.Trim(),
                AboutMe = AboutMeEditor.Text?.Trim(),
                CustomStatus = CustomStatusEntry.Text?.Trim(),
                ProfileColor = _selectedColor,
                Status = _selectedStatus
            });
            await Navigation.PopModalAsync();
        }
        catch { }
    }

    private async void OnCancelClicked(object? sender, EventArgs e)
    {
        await Navigation.PopModalAsync();
    }
}

public record ProfileVm(int Id, string Username, string? DisplayName, string? AvatarUrl,
    string? AboutMe, string? Status, string? CustomStatus, string? ProfileColor, DateTime CreatedAt);
