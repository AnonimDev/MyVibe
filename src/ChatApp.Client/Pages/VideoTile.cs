using Microsoft.Maui.Controls.Shapes;

namespace ChatApp.Client.Pages;

// A single participant tile in the call grid: video image with a name overlay,
// plus an avatar placeholder shown until the first frame arrives. The outer Border
// doubles as the active-speaker highlight.
internal sealed class VideoTile
{
    public Border Root { get; }
    public Image Image { get; }
    public DateTime LastFrame { get; set; } = DateTime.UtcNow;
    public DateTime LastRender { get; set; } = DateTime.MinValue;

    // True once the stream was cleanly stopped (camera off). Such a tile shows the
    // avatar and must survive the liveness reaper until the participant leaves.
    public bool Stopped { get; set; }

    // Raised when the tile is tapped, so the page can toggle focus (fullscreen) mode.
    public event Action<VideoTile>? Tapped;

    private readonly Frame _avatarFrame;
    private readonly Label _avatarLabel;
    private readonly Label _nameLabel;

    public VideoTile(string label)
    {
        Image = new Image
        {
            Aspect = Aspect.AspectFit,
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Fill,
            IsVisible = false
        };

        _avatarLabel = new Label
        {
            FontSize = 40, FontAttributes = FontAttributes.Bold, TextColor = Colors.White,
            HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center
        };
        _avatarFrame = new Frame
        {
            WidthRequest = 96, HeightRequest = 96, CornerRadius = 48, Padding = 0,
            BackgroundColor = Color.FromArgb("#5865F2"), BorderColor = Colors.Transparent,
            HasShadow = false, HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center,
            Content = _avatarLabel
        };

        _nameLabel = new Label
        {
            FontSize = 12, TextColor = Colors.White,
            BackgroundColor = Color.FromArgb("#99000000"),
            Padding = new Thickness(8, 3),
            HorizontalOptions = LayoutOptions.Start, VerticalOptions = LayoutOptions.End,
            Margin = new Thickness(6)
        };

        var inner = new Grid
        {
            BackgroundColor = Color.FromArgb("#16161F"),
            Children = { Image, _avatarFrame, _nameLabel }
        };

        Root = new Border
        {
            Content = inner,
            Padding = 0,
            StrokeShape = new RoundRectangle { CornerRadius = 8 },
            Stroke = Colors.Transparent,
            StrokeThickness = 0,
            BackgroundColor = Colors.Transparent
        };

        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, _) => Tapped?.Invoke(this);
        Root.GestureRecognizers.Add(tap);

        SetLabel(label);
    }

    // Green glow border when this participant is speaking.
    public void SetSpeaking(bool speaking)
    {
        Root.Stroke = speaking ? Color.FromArgb("#3BA55C") : Colors.Transparent;
        Root.StrokeThickness = speaking ? 3 : 0;
    }

    public void SetLabel(string label)
    {
        _nameLabel.Text = label;
        _avatarLabel.Text = label.Length >= 2 ? label[..2].ToUpper() : label.ToUpper();
    }

    public void ShowVideo()
    {
        if (!Image.IsVisible)
        {
            Image.IsVisible = true;
            _avatarFrame.IsVisible = false;
        }
    }

    public void ShowAvatar()
    {
        Image.IsVisible = false;
        Image.Source = null;
        _avatarFrame.IsVisible = true;
    }
}
