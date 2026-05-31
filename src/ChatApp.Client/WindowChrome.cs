using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;

namespace ChatApp.Client;

// Builds a branded, theme-coloured window title bar so the OS chrome blends with
// the dark Discord-style UI instead of showing the default light caption.
public static class WindowChrome
{
    static readonly Color BarColor = Color.FromArgb("#1E1F22");
    static readonly Color TextColor = Color.FromArgb("#F2F3F5");

    public static void Apply(Window window, string title = "MyVibe")
    {
        try
        {
            window.TitleBar = new TitleBar
            {
                Title = title,
                BackgroundColor = BarColor,
                ForegroundColor = TextColor,
                HeightRequest = 48,
                Icon = null,
                Content = new Label
                {
                    Text = title,
                    TextColor = TextColor,
                    FontSize = 18,
                    FontAttributes = FontAttributes.Bold,
                    VerticalOptions = LayoutOptions.Center,
                    HorizontalOptions = LayoutOptions.Center,
                    InputTransparent = true
                }
            };
        }
        catch
        {
            // TitleBar isn't supported on every platform/runtime; ignore gracefully.
        }
    }
}
