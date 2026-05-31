using System.Net.Http.Json;

namespace ChatApp.Client.Pages;

public partial class FriendsPage : ContentPage
{
    private readonly HttpClient _http;

    // Raised when the user clicks a friend to open a DM with them.
    public Action<string>? OpenDm { get; set; }

    public FriendsPage(HttpClient http)
    {
        InitializeComponent();
        _http = http;
        LoadFriends();
    }

    private async void LoadFriends()
    {
        try
        {
            var data = await _http.GetFromJsonAsync<FriendsResponse>("/api/friends");
            if (data == null) return;

            IncomingPanel.Children.Clear();
            OutgoingPanel.Children.Clear();
            FriendsPanel.Children.Clear();

            IncomingHeader.IsVisible = data.incoming.Count > 0;
            foreach (var f in data.incoming)
                IncomingPanel.Children.Add(BuildRow(f, RowKind.Incoming));

            OutgoingHeader.IsVisible = data.outgoing.Count > 0;
            foreach (var f in data.outgoing)
                OutgoingPanel.Children.Add(BuildRow(f, RowKind.Outgoing));

            foreach (var f in data.friends)
                FriendsPanel.Children.Add(BuildRow(f, RowKind.Friend));

            EmptyLabel.IsVisible = data.friends.Count == 0;
        }
        catch (Exception ex) { ShowError("Не удалось загрузить друзей: " + ex.Message); }
    }

    private enum RowKind { Friend, Incoming, Outgoing }

    private View BuildRow(FriendDto f, RowKind kind)
    {
        var grid = new Grid
        {
            ColumnDefinitions =
            {
                new(GridLength.Auto), new(GridLength.Star),
                new(GridLength.Auto), new(GridLength.Auto)
            },
            ColumnSpacing = 8,
            Padding = new Thickness(8, 6),
            BackgroundColor = Color.FromArgb("#1E1F22")
        };

        var avatarLabel = new Label
        {
            Text = f.Username.Length >= 2 ? f.Username[..2].ToUpper() : f.Username.ToUpper(),
            FontSize = 11, FontAttributes = FontAttributes.Bold, TextColor = Colors.White,
            HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center
        };
        var avatarImage = new Image { Aspect = Aspect.AspectFill, IsVisible = false };
        var avatar = new Frame
        {
            WidthRequest = 32, HeightRequest = 32, CornerRadius = 16, Padding = 0,
            BackgroundColor = Color.FromArgb("#5865F2"), BorderColor = Colors.Transparent,
            HasShadow = false, IsClippedToBounds = true, VerticalOptions = LayoutOptions.Center,
            Content = new Grid { Children = { avatarLabel, avatarImage } }
        };
        if (!string.IsNullOrEmpty(f.AvatarUrl))
        {
            try
            {
                avatarImage.Source = f.AvatarUrl.StartsWith("data:")
                    ? ImageSource.FromStream(() => new MemoryStream(DecodeDataUri(f.AvatarUrl)))
                    : ImageSource.FromUri(new Uri(f.AvatarUrl));
                avatarImage.IsVisible = true;
                avatarLabel.IsVisible = false;
            }
            catch { }
        }
        // Presence dot (only meaningful for accepted friends).
        var avatarCell = new Grid { WidthRequest = 34, HeightRequest = 34, VerticalOptions = LayoutOptions.Center };
        avatarCell.Add(avatar);
        if (kind == RowKind.Friend)
        {
            avatarCell.Add(new Frame
            {
                WidthRequest = 11, HeightRequest = 11, CornerRadius = 6, Padding = 0,
                BackgroundColor = f.Online ? Color.FromArgb("#23A559") : Color.FromArgb("#80848E"),
                BorderColor = Color.FromArgb("#1E1F22"), HasShadow = false,
                HorizontalOptions = LayoutOptions.End, VerticalOptions = LayoutOptions.End
            });
        }
        grid.Add(avatarCell, 0, 0);

        var nameStatus = new VerticalStackLayout { Spacing = 1, VerticalOptions = LayoutOptions.Center };
        nameStatus.Add(new Label
        {
            Text = string.IsNullOrEmpty(f.DisplayName) ? f.Username : $"{f.DisplayName} ({f.Username})",
            FontSize = 14,
            TextColor = kind == RowKind.Friend && !f.Online
                ? Color.FromArgb("#80848E") : Color.FromArgb("#F2F3F5")
        });
        if (kind == RowKind.Friend)
        {
            var statusText = f.Online
                ? (!string.IsNullOrEmpty(f.Status) ? f.Status : "В сети")
                : "Не в сети";
            nameStatus.Add(new Label
            {
                Text = statusText, FontSize = 11,
                TextColor = f.Online ? Color.FromArgb("#23A559") : Color.FromArgb("#80848E")
            });
        }
        grid.Add(nameStatus, 1, 0);

        if (kind == RowKind.Friend)
        {
            // Click row -> open DM
            grid.GestureRecognizers.Add(new TapGestureRecognizer
            {
                Command = new Command(async () =>
                {
                    OpenDm?.Invoke(f.Username);
                    await Navigation.PopModalAsync();
                })
            });
            grid.Add(MakeButton("💬", "#5865F2", () => { OpenDm?.Invoke(f.Username); _ = Navigation.PopModalAsync(); }), 2, 0);
            grid.Add(MakeButton("✕", "#ED4245", () => RemoveFriend(f.Username)), 3, 0);
        }
        else if (kind == RowKind.Incoming)
        {
            grid.Add(MakeButton("✓", "#23A559", () => AcceptFriend(f.Username)), 2, 0);
            grid.Add(MakeButton("✕", "#ED4245", () => RemoveFriend(f.Username)), 3, 0);
        }
        else // Outgoing
        {
            grid.Add(new Label
            {
                Text = "ожидает", FontSize = 11, TextColor = Color.FromArgb("#6D6F78"),
                VerticalOptions = LayoutOptions.Center
            }, 2, 0);
            grid.Add(MakeButton("✕", "#ED4245", () => RemoveFriend(f.Username)), 3, 0);
        }

        UiEffects.Hover(grid, Color.FromArgb("#1E1F22"), Color.FromArgb("#2A2C30"));
        return grid;
    }

    private Button MakeButton(string text, string color, Action onClick)
    {
        var btn = new Button
        {
            Text = text, FontSize = 14, BackgroundColor = Colors.Transparent,
            TextColor = Color.FromArgb(color), WidthRequest = 36, HeightRequest = 36,
            Padding = 0, CornerRadius = 4
        };
        btn.Clicked += async (s, e) => { await UiEffects.PressAsync(btn); onClick(); };
        return btn;
    }

    private async void OnAddClicked(object? sender, EventArgs e)
    {
        var name = AddEntry.Text?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        try
        {
            var resp = await _http.PostAsJsonAsync("/api/friends/request", new { Username = name });
            if (resp.IsSuccessStatusCode)
            {
                AddEntry.Text = "";
                StatusLabel.IsVisible = false;
                LoadFriends();
            }
            else
            {
                var msg = await resp.Content.ReadAsStringAsync();
                ShowError(string.IsNullOrEmpty(msg) ? "Не удалось отправить запрос" : msg.Trim('"'));
            }
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void AcceptFriend(string username)
    {
        try
        {
            await _http.PostAsJsonAsync("/api/friends/accept", new { Username = username });
            LoadFriends();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void RemoveFriend(string username)
    {
        try
        {
            await _http.PostAsJsonAsync("/api/friends/remove", new { Username = username });
            LoadFriends();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    // Called by the host when the server pushes a FriendsUpdated ping.
    public void Refresh() => MainThread.BeginInvokeOnMainThread(LoadFriends);

    private void ShowError(string msg)
    {
        StatusLabel.Text = msg;
        StatusLabel.IsVisible = true;
    }

    private async void OnCloseClicked(object? sender, EventArgs e) => await Navigation.PopModalAsync();

    private static byte[] DecodeDataUri(string dataUri)
    {
        var comma = dataUri.IndexOf(',');
        return comma >= 0 ? Convert.FromBase64String(dataUri[(comma + 1)..]) : Array.Empty<byte>();
    }
}

public record FriendDto(int Id, string Username, string? DisplayName, string? AvatarUrl, string? Status, bool Online);
public record FriendsResponse(List<FriendDto> friends, List<FriendDto> incoming, List<FriendDto> outgoing);
