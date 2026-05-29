using ChatApp.Client.Services;

namespace ChatApp.Client.Pages;

public partial class RegisterPage : ContentPage
{
    private readonly AuthService _authService;
    private readonly SoundService _soundService;

    public RegisterPage(AuthService authService, SoundService soundService)
    {
        InitializeComponent();
        _authService = authService;
        _soundService = soundService;
        Loaded += OnPageLoaded;
    }

    private void OnPageLoaded(object? sender, EventArgs e)
    {
#if WINDOWS
        try
        {
            var platformView = ConfirmPasswordEntry.Handler?.PlatformView;
            if (platformView is Microsoft.UI.Xaml.Controls.PasswordBox passBox)
            {
                passBox.KeyDown += (s, args) =>
                {
                    if (args.Key == Windows.System.VirtualKey.Enter)
                    {
                        args.Handled = true;
                        OnRegisterClicked(null, EventArgs.Empty);
                    }
                };
            }
        }
        catch { }
#endif
    }

    private async void OnRegisterClicked(object? sender, EventArgs e)
    {
        ErrorLabel.IsVisible = false;

        if (PasswordEntry.Text != ConfirmPasswordEntry.Text)
        {
            ErrorLabel.Text = "Пароли не совпадают";
            ErrorLabel.IsVisible = true;
            return;
        }

        try
        {
            var result = await _authService.RegisterAsync(
                UsernameEntry.Text?.Trim() ?? "",
                PasswordEntry.Text ?? "");

            if (result.Success)
            {
                Application.Current!.Windows[0].Page = new NavigationPage(
                    new MainPage(_authService, new ChatService(), _soundService));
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

    private async void OnBackToLoginTapped(object? sender, EventArgs e)
    {
        await Navigation.PopAsync();
    }
}
