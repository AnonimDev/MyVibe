using ChatApp.Client.Services;

namespace ChatApp.Client.Pages;

public partial class LoginPage : ContentPage
{
    private readonly AuthService _authService;
    private readonly SoundService _soundService;

    public LoginPage(AuthService authService, SoundService soundService)
    {
        InitializeComponent();
        _authService = authService;
        _soundService = soundService;
        LoadSavedCredentials();
        Loaded += OnPageLoaded;
    }

    private void OnPageLoaded(object? sender, EventArgs e)
    {
#if WINDOWS
        try
        {
            var platformView = PasswordEntry.Handler?.PlatformView;
            if (platformView is Microsoft.UI.Xaml.Controls.PasswordBox passBox)
            {
                passBox.KeyDown += (s, args) =>
                {
                    if (args.Key == Windows.System.VirtualKey.Enter)
                    {
                        args.Handled = true;
                        OnLoginClicked(null, EventArgs.Empty);
                    }
                };
            }
            else if (platformView is Microsoft.UI.Xaml.Controls.TextBox textBox)
            {
                textBox.KeyDown += (s, args) =>
                {
                    if (args.Key == Windows.System.VirtualKey.Enter)
                    {
                        args.Handled = true;
                        OnLoginClicked(null, EventArgs.Empty);
                    }
                };
            }

            var userView = UsernameEntry.Handler?.PlatformView;
            if (userView is Microsoft.UI.Xaml.Controls.TextBox userBox)
            {
                userBox.KeyDown += (s, args) =>
                {
                    if (args.Key == Windows.System.VirtualKey.Enter)
                    {
                        args.Handled = true;
                        PasswordEntry.Focus();
                    }
                };
            }
        }
        catch { }
#endif
    }

    private void LoadSavedCredentials()
    {
        var saved = CredentialStore.Load();
        if (saved == null) return;

        if (!string.IsNullOrEmpty(saved.Username))
            UsernameEntry.Text = saved.Username;
        if (!string.IsNullOrEmpty(saved.Password))
        {
            PasswordEntry.Text = saved.Password;
            RememberCheck.IsChecked = true;
        }
    }

    private async void OnLoginClicked(object? sender, EventArgs e)
    {
        ErrorLabel.IsVisible = false;

        var username = UsernameEntry.Text?.Trim() ?? "";
        var password = PasswordEntry.Text ?? "";

        try
        {
            var result = await _authService.LoginAsync(username, password);

            if (result.Success)
            {
                CredentialStore.Save(
                    "",
                    username,
                    RememberCheck.IsChecked ? password : null);

                var chatService = new ChatService();
                Application.Current!.Windows[0].Page = new NavigationPage(
                    new MainPage(_authService, chatService, _soundService));
            }
            else
            {
                ErrorLabel.Text = result.Error;
                ErrorLabel.IsVisible = true;
            }
        }
        catch (Exception ex)
        {
            ErrorLabel.Text = $"Не удалось подключиться: {ex.Message}";
            ErrorLabel.IsVisible = true;
        }
    }

    private async void OnRegisterTapped(object? sender, EventArgs e)
    {
        await Navigation.PushAsync(new RegisterPage(_authService, _soundService));
    }
}
