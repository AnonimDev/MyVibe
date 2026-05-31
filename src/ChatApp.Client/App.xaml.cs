using ChatApp.Client.Pages;
using ChatApp.Client.Services;

namespace ChatApp.Client;

public partial class App : Application
{
    private readonly AuthService _authService;
    private readonly SoundService _soundService;

    public App(AuthService authService, SoundService soundService)
    {
        InitializeComponent();
        _authService = authService;
        _soundService = soundService;

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLogger.Log("UnhandledException", e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString()));

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppLogger.Log("UnobservedTaskException", e.Exception);
            e.SetObserved();
        };
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        var window = new Window(new NavigationPage(new LoginPage(_authService, _soundService)));
        WindowChrome.Apply(window, "MyVibe");
        return window;
    }
}
