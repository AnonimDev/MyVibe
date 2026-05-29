namespace ChatApp.Client.Pages;

// A single participant tile in the call grid: video image with a name overlay,
// plus an avatar placeholder shown until the first frame arrives.
internal sealed class VideoTile
{
    public Grid Root { get; }
    public Image Image { get; }
    public DateTime LastFrame { get; set; } = DateTime.UtcNow;
    public DateTime LastRender { get; set; } = DateTime.MinValue;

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

        Root = new Grid
        {
            BackgroundColor = Color.FromArgb("#16161F"),
            Children = { Image, _avatarFrame, _nameLabel }
        };

        SetLabel(label);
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
}
