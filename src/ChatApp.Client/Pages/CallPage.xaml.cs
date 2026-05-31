namespace ChatApp.Client.Pages;

// Thin window host for a CallView that has been popped out of the main window.
// The CallView carries all the call logic; this page just provides a Page/Window
// for it to live in and closes the window when the call ends.
public partial class CallPage : ContentPage
{
    private readonly CallView _callView;

    public CallPage(CallView callView, string title)
    {
        InitializeComponent();
        _callView = callView;
        Title = title;
        Content = callView;
        callView.CallEnded += OnCallEnded;
    }

    private void OnCallEnded() => MainThread.BeginInvokeOnMainThread(() =>
    {
        callViewCleanup();
        try
        {
            var window = Application.Current?.Windows
                .FirstOrDefault(w => w.Page is NavigationPage nav && nav.CurrentPage == this);
            if (window != null && Application.Current!.Windows.Count > 1)
                Application.Current.CloseWindow(window);
        }
        catch (Exception ex)
        {
            Services.AppLogger.Log("CallPage.OnCallEnded", ex);
        }
    });

    private void callViewCleanup() => _callView.CallEnded -= OnCallEnded;
}
