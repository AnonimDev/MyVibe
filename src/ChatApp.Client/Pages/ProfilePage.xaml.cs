using System.Net.Http.Json;
using ChatApp.Client.Services;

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
