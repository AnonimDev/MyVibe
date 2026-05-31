using System.Collections.ObjectModel;
using System.Net.Http.Json;
using ChatApp.Client.Services;
using ChatApp.Shared.Models;
using Microsoft.AspNetCore.SignalR.Client;

namespace ChatApp.Client;

public partial class MainPage : ContentPage
{
    private readonly AuthService _authService;
    private readonly ChatService _chatService;
    private readonly SoundService _soundService;
    private readonly HttpClient _http;
    private readonly ObservableCollection<ChannelMessageVm> _messages = new();
    private int? _currentServerId;
    private int? _currentChannelId;
    private string? _currentDmUser;

    public MainPage(AuthService authService, ChatService chatService, SoundService soundService)
    {
        InitializeComponent();
        _authService = authService;
        _chatService = chatService;
        _soundService = soundService;
        _http = new HttpClient
        {
            BaseAddress = new Uri(_authService.BaseUrl),
            DefaultRequestHeaders = { { "Authorization", $"Bearer {_authService.Token}" } }
        };

        UserLabel.Text = _authService.Username;
        UserAvatarLabel.Text = _authService.Username?[..2].ToUpper() ?? "?";
        MessagesView.ItemsSource = _messages;
        ShowMembersSidebar(false);

        MessageEntry.HandlerChanged += OnEditorHandlerChanged;
        ConnectAndLoad();
        _ = LoadOwnAvatarAsync();
    }

    // Load the current user's avatar (data URI) into the bottom user panel.
    private async Task LoadOwnAvatarAsync()
    {
        try
        {
            var profile = await _http.GetFromJsonAsync<Pages.ProfileVm>("/api/profile");
            ApplyOwnAvatar(profile?.AvatarUrl);
        }
        catch { }
    }

    private void ApplyOwnAvatar(string? avatar)
    {
        if (string.IsNullOrEmpty(avatar)) return;
        try
        {
            UserAvatarImage.Source = avatar.StartsWith("data:")
                ? ImageSource.FromStream(() => new MemoryStream(DecodeDataUri(avatar)))
                : ImageSource.FromUri(new Uri(avatar));
            UserAvatarImage.IsVisible = true;
            UserAvatarLabel.IsVisible = false;
        }
        catch { }
    }

    private static byte[] DecodeDataUri(string dataUri)
    {
        var comma = dataUri.IndexOf(',');
        return comma >= 0 ? Convert.FromBase64String(dataUri[(comma + 1)..]) : Array.Empty<byte>();
    }

    private async void ConnectAndLoad()
    {
        try
        {
            await _chatService.ConnectAsync(_authService.Token!, _authService.BaseUrl + "/chat");
            SetupHubHandlers();
            await LoadServers();
            await RefreshFriendBadgeAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Log("MainPage.ConnectAndLoad", ex);
        }
    }

    private void SetupHubHandlers()
    {
        _chatService.IncomingCall += offer =>
            MainThread.BeginInvokeOnMainThread(() => ShowIncomingCall(offer));

        _chatService.ChannelMessageReceived += msg =>
            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (msg.ChannelId == _currentChannelId)
                {
                    _messages.Add(CreateVm(msg.Id, msg.Username, msg.Text, msg.CreatedAt, replyToId: msg.ReplyToId));
                    ScrollToBottom();

                    if (msg.Username != _authService.Username)
                    {
                        // Mention check
                        if (msg.Text.Contains($"@{_authService.Username}", StringComparison.OrdinalIgnoreCase))
                            _ = _soundService.PlayPrivateAsync();
                        else
                            _ = _soundService.PlayMessageAsync();
                    }
                }
            });

        _chatService.DirectMessageReceived += msg =>
            MainThread.BeginInvokeOnMainThread(() =>
            {
                var peer = msg.Sender == _authService.Username ? msg.Recipient : msg.Sender;
                if (_currentDmUser == peer)
                {
                    _messages.Add(CreateVm(msg.Id, msg.Sender, msg.Text, msg.CreatedAt));
                    ScrollToBottom();
                }
                if (msg.Sender != _authService.Username)
                    _ = _soundService.PlayPrivateAsync();
            });

        _chatService.UserOnline += user =>
            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (_currentServerId.HasValue)
                    _ = LoadMembersList(_currentServerId.Value);
                else if (_currentDmUser == null)
                    OnDmClicked(null, EventArgs.Empty); // rebuild inline ЛС friends
                _friendsPage?.Refresh();
            });

        _chatService.UserOffline += user =>
            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (_currentServerId.HasValue)
                    _ = LoadMembersList(_currentServerId.Value);
                else if (_currentDmUser == null)
                    OnDmClicked(null, EventArgs.Empty); // rebuild inline ЛС friends
                _friendsPage?.Refresh();
            });

        _chatService.UserTyping += (channelId, username) =>
            MainThread.BeginInvokeOnMainThread(() => OnUserTyping(channelId, username));

        _chatService.VoiceChannelStateChanged += (channelId, users) =>
            MainThread.BeginInvokeOnMainThread(() => UpdateVoiceChannelUsers(channelId, users));

        _chatService.ChannelCreated += ch =>
            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (_currentServerId == ch.ServerId)
                    _ = SelectServer(_currentServerId.Value, ServerNameLabel.Text);
            });

        _chatService.ChannelUpdated += ch =>
            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (_currentServerId == ch.ServerId)
                    _ = SelectServer(_currentServerId.Value, ServerNameLabel.Text);
            });

        _chatService.ServerUpdated += s =>
            MainThread.BeginInvokeOnMainThread(() => ApplyServerIcon(s.Id, s.IconUrl));

        _chatService.FriendsUpdated += () =>
            MainThread.BeginInvokeOnMainThread(() =>
            {
                _friendsPage?.Refresh();
                _ = RefreshFriendBadgeAsync(notify: true);
                // Refresh the inline ЛС friends list if that's the current view.
                if (_currentServerId == null && _currentDmUser == null)
                    OnDmClicked(null, EventArgs.Empty);
            });

        // On transparent reconnect, re-join the active voice channel so the server
        // puts us back in the roster (it dropped us when the socket fell over).
        _chatService.Reconnected += () =>
            MainThread.BeginInvokeOnMainThread(async () =>
            {
                if (_activeCall?.VoiceChannelId is int chId)
                {
                    try { await _chatService.JoinVoiceChannelAsync(chId); }
                    catch (Exception ex) { AppLogger.Log("MainPage.RejoinVoice", ex); }
                }
            });
    }

    private async Task LoadServers()
    {
        try
        {
            var servers = await _http.GetFromJsonAsync<List<ServerVm>>("/api/servers");
            if (servers == null) return;

            foreach (var server in servers)
                AddServerIcon(server.Id, server.Name, server.IconUrl);
        }
        catch { }
    }

    private async Task SelectServer(int serverId, string serverName)
    {
        _currentServerId = serverId;
        _currentDmUser = null;
        ServerNameLabel.Text = serverName;
        ServerSettingsIcon.IsVisible = true;
        ServerSettingsPanel.IsVisible = false;
        CallBtn.IsVisible = false;
        ShowMembersSidebar(true);
        UpdateServerIndicators(serverId);
        _ = LoadMembersList(serverId);

        var channels = await _http.GetFromJsonAsync<List<ChannelVm>>($"/api/servers/{serverId}/channels");
        ChannelListPanel.Children.Clear();
        _voiceChannelContainers.Clear();
        if (channels == null) return;

        // Group by type: Text first, then Voice
        var textChannels = channels.Where(c => c.Type == 0).OrderBy(c => c.Position).ToList();
        var voiceChannels = channels.Where(c => c.Type == 1).OrderBy(c => c.Position).ToList();

        if (textChannels.Count > 0)
        {
            ChannelListPanel.Children.Add(new Label
            {
                Text = "▼  ТЕКСТОВЫЕ КАНАЛЫ", FontSize = 11, FontAttributes = FontAttributes.Bold,
                TextColor = Color.FromArgb("#B5BAC1"),
                Padding = new Thickness(8, 12, 8, 4)
            });
            foreach (var ch in textChannels)
                AddChannelButton(ch);
        }

        if (voiceChannels.Count > 0)
        {
            ChannelListPanel.Children.Add(new Label
            {
                Text = "▼  ГОЛОСОВЫЕ КАНАЛЫ", FontSize = 11, FontAttributes = FontAttributes.Bold,
                TextColor = Color.FromArgb("#B5BAC1"),
                Padding = new Thickness(8, 12, 8, 4)
            });
            foreach (var ch in voiceChannels)
                AddChannelButton(ch);
        }

        _ = UiEffects.FadeInAsync(ChannelListPanel);
    }

    private readonly Dictionary<int, VerticalStackLayout> _voiceChannelContainers = new();

    // Members list is server-only; collapse the right sidebar in DM mode so it
    // doesn't leave an empty rectangle.
    private void ShowMembersSidebar(bool show)
    {
        MembersSidebar.IsVisible = show;
        MembersColumn.Width = show ? new GridLength(240) : new GridLength(0);
    }

    // Left-align a sidebar button's content on Windows so rows line up evenly.
    private static void LeftAlign(Button btn)
    {
#if WINDOWS
        btn.HandlerChanged += (s, e) =>
        {
            if (btn.Handler?.PlatformView is Microsoft.UI.Xaml.Controls.Button native)
                native.HorizontalContentAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left;
        };
#endif
    }

    private void AddChannelButton(ChannelVm ch)
    {
        var prefix = ch.Type == 0 ? "#  " : "🔊  ";
        var hasIcon = !string.IsNullOrEmpty(ch.IconUrl);
        var btn = new Button
        {
            // When an icon image is shown, indent the text past it.
            Text = hasIcon ? "      " + ch.Name : prefix + ch.Name,
            BackgroundColor = Colors.Transparent,
            TextColor = Color.FromArgb("#B5BAC1"), FontSize = 14,
            Padding = new Thickness(8, 6), HorizontalOptions = LayoutOptions.Fill,
            CornerRadius = 4, LineBreakMode = LineBreakMode.TailTruncation
        };
        // Left-align the label so every row starts at the same x, like Discord.
        btn.ContentLayout = new Button.ButtonContentLayout(Button.ButtonContentLayout.ImagePosition.Left, 0);
        LeftAlign(btn);
        UiEffects.Hover(btn, Colors.Transparent, Color.FromArgb("#35373C"));
        var cid = ch.Id; var cname = ch.Name; var ctype = ch.Type;
        // Text channel: open the chat. Voice channel: join the call directly
        // (no separate Call button needed).
        if (ctype == 1)
            btn.Clicked += (s, e) => _ = JoinVoiceChannel(cid, $"🔊 {cname}");
        else
            btn.Clicked += (s, e) => _ = SelectChannel(cid, cname, ctype);

        var menu = new Microsoft.Maui.Controls.MenuFlyout();
        var renameItem = new MenuFlyoutItem { Text = "Переименовать" };
        renameItem.Clicked += async (s, e) =>
        {
            var newName = await DisplayPromptAsync("Переименовать канал", "Новое название:", initialValue: cname);
            if (!string.IsNullOrWhiteSpace(newName))
            {
                await _http.PutAsJsonAsync($"/api/channels/{cid}", new { Name = newName });
                if (_currentServerId.HasValue) _ = SelectServer(_currentServerId.Value, ServerNameLabel.Text);
            }
        };
        var iconItem = new MenuFlyoutItem { Text = "Изменить значок" };
        iconItem.Clicked += async (s, e) => await SetChannelIcon(cid);
        var deleteItem = new MenuFlyoutItem { Text = "Удалить" };
        deleteItem.Clicked += async (s, e) =>
        {
            var confirm = await DisplayAlert("Удалить канал?", $"Канал #{cname} будет удалён", "Удалить", "Отмена");
            if (confirm)
            {
                await _http.DeleteAsync($"/api/channels/{cid}");
                if (_currentServerId.HasValue) _ = SelectServer(_currentServerId.Value, ServerNameLabel.Text);
            }
        };
        menu.Add(renameItem);
        menu.Add(iconItem);
        menu.Add(deleteItem);
        FlyoutBase.SetContextFlyout(btn, menu);

        if (hasIcon)
        {
            // Overlay the channel icon on the left of the button row.
            var row = new Grid();
            row.Children.Add(btn);
            var icon = new Image
            {
                WidthRequest = 18, HeightRequest = 18, Aspect = Aspect.AspectFill,
                Margin = new Thickness(8, 0, 0, 0),
                HorizontalOptions = LayoutOptions.Start, VerticalOptions = LayoutOptions.Center,
                InputTransparent = true,
                Source = ch.IconUrl!.StartsWith("data:")
                    ? ImageSource.FromStream(() => new MemoryStream(DecodeDataUri(ch.IconUrl!)))
                    : ImageSource.FromUri(new Uri(ch.IconUrl!))
            };
            row.Children.Add(icon);
            ChannelListPanel.Children.Add(row);
        }
        else
        {
            ChannelListPanel.Children.Add(btn);
        }

        // Voice channel: add container for active users
        if (ch.Type == 1)
        {
            var voiceUsersPanel = new VerticalStackLayout
            {
                Padding = new Thickness(28, 0, 8, 0),
                Spacing = 2
            };
            _voiceChannelContainers[cid] = voiceUsersPanel;
            ChannelListPanel.Children.Add(voiceUsersPanel);
            _ = LoadVoiceChannelUsers(cid);
        }
    }

    // Pick an image, encode it as a data URI, and set it as the channel icon.
    private async Task SetChannelIcon(int channelId)
    {
        try
        {
            var file = await Microsoft.Maui.Storage.FilePicker.Default.PickAsync(new Microsoft.Maui.Storage.PickOptions
            {
                PickerTitle = "Значок канала",
                FileTypes = Microsoft.Maui.Storage.FilePickerFileType.Images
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

            var resp = await _http.PostAsJsonAsync($"/api/channels/{channelId}/icon", new { DataUri = dataUri });
            if (resp.IsSuccessStatusCode && _currentServerId.HasValue)
                _ = SelectServer(_currentServerId.Value, ServerNameLabel.Text);
            else if (!resp.IsSuccessStatusCode)
                await DisplayAlert("Ошибка", "Не удалось установить значок", "OK");
        }
        catch (Exception ex)
        {
            await DisplayAlert("Ошибка", "Не удалось выбрать изображение: " + ex.Message, "OK");
        }
    }

    // Pick an image and set it as the server's own avatar (owner only).
    private async Task SetServerIcon(int serverId)
    {
        try
        {
            var file = await Microsoft.Maui.Storage.FilePicker.Default.PickAsync(new Microsoft.Maui.Storage.PickOptions
            {
                PickerTitle = "Значок сервера",
                FileTypes = Microsoft.Maui.Storage.FilePickerFileType.Images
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

            var resp = await _http.PostAsJsonAsync($"/api/servers/{serverId}/icon", new { DataUri = dataUri });
            if (resp.IsSuccessStatusCode)
                ApplyServerIcon(serverId, dataUri);
            else if (resp.StatusCode == System.Net.HttpStatusCode.Forbidden)
                await DisplayAlert("Ошибка", "Только владелец сервера может изменить значок", "OK");
            else
                await DisplayAlert("Ошибка", "Не удалось установить значок", "OK");
        }
        catch (Exception ex)
        {
            await DisplayAlert("Ошибка", "Не удалось выбрать изображение: " + ex.Message, "OK");
        }
    }

    private async Task LoadVoiceChannelUsers(int channelId)
    {
        try
        {
            var users = await _http.GetFromJsonAsync<List<string>>($"/api/channels/{channelId}/voice-users");
            UpdateVoiceChannelUsers(channelId, users ?? new List<string>());
        }
        catch { }
    }

    private void UpdateVoiceChannelUsers(int channelId, List<string> users)
    {
        if (!_voiceChannelContainers.TryGetValue(channelId, out var panel)) return;

        panel.Children.Clear();
        foreach (var user in users)
        {
            var grid = new Grid
            {
                ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star) },
                ColumnSpacing = 6,
                Padding = new Thickness(6, 2)
            };
            grid.Add(new Frame
            {
                WidthRequest = 20, HeightRequest = 20, CornerRadius = 10,
                Padding = 0, BackgroundColor = Color.FromArgb("#5865F2"),
                BorderColor = Colors.Transparent, HasShadow = false,
                VerticalOptions = LayoutOptions.Center,
                Content = new Label
                {
                    Text = user.Length >= 2 ? user[..2].ToUpper() : user.ToUpper(),
                    FontSize = 9, FontAttributes = FontAttributes.Bold, TextColor = Colors.White,
                    HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center
                }
            }, 0, 0);
            grid.Add(new Label
            {
                Text = user, FontSize = 13,
                TextColor = Color.FromArgb("#B5BAC1"),
                VerticalOptions = LayoutOptions.Center
            }, 1, 0);
            panel.Children.Add(grid);
        }
    }

    private async Task LoadMembersList(int serverId)
    {
        try
        {
            var members = await _http.GetFromJsonAsync<List<MemberVm>>($"/api/servers/{serverId}/members");
            if (members == null) return;

            _serverMembers = members.Select(m => m.Username).ToList();
            MembersPanel.Children.Clear();

            // Group by online/offline (we don't track that yet, treat all as online)
            var header = new Label
            {
                Text = $"УЧАСТНИКИ — {members.Count}",
                FontSize = 11, FontAttributes = FontAttributes.Bold,
                TextColor = Color.FromArgb("#B5BAC1"),
                Padding = new Thickness(8, 8, 8, 4)
            };
            MembersPanel.Children.Add(header);

            foreach (var m in members.OrderByDescending(x => x.Role == "owner").ThenBy(x => x.Username))
            {
                var grid = new Grid
                {
                    ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star) },
                    ColumnSpacing = 10,
                    Padding = new Thickness(8, 4),
                    HeightRequest = 40
                };

                var avatarFrame = new Frame
                {
                    WidthRequest = 32, HeightRequest = 32, CornerRadius = 16,
                    Padding = 0, BackgroundColor = Color.FromArgb("#5865F2"),
                    BorderColor = Colors.Transparent, HasShadow = false,
                    VerticalOptions = LayoutOptions.Center,
                    Content = new Label
                    {
                        Text = m.Username.Length >= 2 ? m.Username[..2].ToUpper() : m.Username.ToUpper(),
                        FontSize = 11, FontAttributes = FontAttributes.Bold, TextColor = Colors.White,
                        HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center
                    }
                };
                grid.Add(avatarFrame, 0, 0);

                var nameStack = new HorizontalStackLayout
                {
                    Spacing = 4,
                    VerticalOptions = LayoutOptions.Center
                };
                nameStack.Add(new Label
                {
                    Text = m.Username, FontSize = 14,
                    TextColor = m.Role == "owner" ? Color.FromArgb("#F0B232") : Color.FromArgb("#F2F3F5"),
                    VerticalOptions = LayoutOptions.Center
                });
                if (m.Role == "owner")
                    nameStack.Add(new Label { Text = "👑", FontSize = 11, VerticalOptions = LayoutOptions.Center });
                grid.Add(nameStack, 1, 0);

                UiEffects.Hover(grid, Colors.Transparent, Color.FromArgb("#34363C"));
                MembersPanel.Children.Add(grid);
            }
            _ = UiEffects.FadeInAsync(MembersPanel);
        }
        catch { }
    }

    private async Task SelectChannel(int channelId, string name, int type)
    {
        _currentDmUser = null;
        HideCallOverlay();   // viewing a text channel: keep the call running but reveal the chat
        if (_currentChannelId.HasValue)
            await _chatService.LeaveChannelAsync(_currentChannelId.Value);

        _currentChannelId = channelId;
        ChatTitle.Text = type == 0 ? $"# {name}" : $"🔊 {name}";
        CallBtn.IsVisible = type == 1;
        PinnedBtn.IsVisible = true;
        SearchBtn.IsVisible = true;
        MessageEntry.Placeholder = type == 0 ? $"Написать в #{name}..." : "Голосовой канал";
        WelcomePanel.IsVisible = false;
        MessagesView.IsVisible = true;
        _typingUsers.Clear();
        UpdateTypingLabel();

        await _chatService.JoinChannelAsync(channelId);
        _messages.Clear();
        _hasMoreHistory = true;
        _loadingHistory = false;

        var msgs = await _http.GetFromJsonAsync<List<MessageVm>>($"/api/channels/{channelId}/messages");
        if (msgs != null)
        {
            if (msgs.Count < HistoryPageSize) _hasMoreHistory = false;
            foreach (var m in msgs)
            {
                var vm = CreateVm(m.Id, m.Username, m.Text, m.CreatedAt, m.IsEdited, m.IsPinned, m.ReplyToId);
                _messages.Add(vm);
            }
            // Load reactions in background without blocking
            _ = LoadAllReactionsAsync(_messages.ToList());
        }
        ScrollToBottom();
        _ = UiEffects.FadeInAsync(MessagesView);
    }

    private async Task LoadAllReactionsAsync(List<ChannelMessageVm> messages)
    {
        foreach (var vm in messages)
        {
            try { await LoadReactions(vm); }
            catch { }
            await Task.Delay(20); // throttle
        }
    }

    private void OnDmClicked(object? sender, EventArgs e)
    {
        _currentServerId = null; _currentChannelId = null;
        HideCallOverlay();
        ServerNameLabel.Text = "Личные сообщения";
        ServerSettingsIcon.IsVisible = false;
        ShowMembersSidebar(false);
        ChannelListPanel.Children.Clear();
        MembersPanel.Children.Clear();
        ChatTitle.Text = "Выберите чат";
        CallBtn.IsVisible = false;
        WelcomePanel.IsVisible = true;
        MessagesView.IsVisible = false;
        _messages.Clear();
        UpdateServerIndicators(null);

        // Search users button
        var searchBtn = new Button
        {
            Text = "🔍  Найти пользователя",
            BackgroundColor = Colors.Transparent,
            TextColor = Color.FromArgb("#3BA55C"),
            FontSize = 13, Padding = new Thickness(8, 6),
            HorizontalOptions = LayoutOptions.Fill, CornerRadius = 4
        };
        searchBtn.Clicked += async (s, ev) => await ShowUserSearch();
        LeftAlign(searchBtn);
        UiEffects.Hover(searchBtn, Colors.Transparent, Color.FromArgb("#35373C"));
        ChannelListPanel.Children.Add(searchBtn);

        // Friends button
        var friendsBtn = new Button
        {
            Text = "👥  Друзья",
            BackgroundColor = Colors.Transparent,
            TextColor = Color.FromArgb("#5865F2"),
            FontSize = 13, Padding = new Thickness(8, 6),
            HorizontalOptions = LayoutOptions.Fill, CornerRadius = 4
        };
        friendsBtn.Clicked += (s, ev) => OpenFriendsPage();
        LeftAlign(friendsBtn);
        UiEffects.Hover(friendsBtn, Colors.Transparent, Color.FromArgb("#35373C"));
        ChannelListPanel.Children.Add(friendsBtn);
        _friendsButton = friendsBtn;
        UpdateFriendsBadge();
        _ = RefreshFriendBadgeAsync();
        _ = LoadInlineFriends();
    }

    // Render the friends list directly in the ЛС sidebar (avatars + presence),
    // clickable to open a DM. The "Друзья" button still opens the full manager.
    private async Task LoadInlineFriends()
    {
        try
        {
            var data = await _http.GetFromJsonAsync<Pages.FriendsResponse>("/api/friends");
            if (data == null || _currentServerId != null) return; // left DM view meanwhile

            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (_currentServerId != null) return;

                ChannelListPanel.Children.Add(new Label
                {
                    Text = $"ДРУЗЬЯ — {data.friends.Count}",
                    FontSize = 11, FontAttributes = FontAttributes.Bold,
                    TextColor = Color.FromArgb("#B5BAC1"),
                    Padding = new Thickness(8, 12, 8, 4)
                });

                foreach (var f in data.friends
                             .OrderByDescending(x => x.Online).ThenBy(x => x.Username))
                    ChannelListPanel.Children.Add(BuildInlineFriendRow(f));

                if (data.friends.Count == 0)
                    ChannelListPanel.Children.Add(new Label
                    {
                        Text = "Пока нет друзей", FontSize = 12,
                        TextColor = Color.FromArgb("#6D6F78"),
                        Padding = new Thickness(8, 2)
                    });
            });
        }
        catch { }
    }

    private View BuildInlineFriendRow(Pages.FriendDto f)
    {
        var grid = new Grid
        {
            ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star) },
            ColumnSpacing = 8, Padding = new Thickness(8, 4), HeightRequest = 40
        };

        var avLabel = new Label
        {
            Text = f.Username.Length >= 2 ? f.Username[..2].ToUpper() : f.Username.ToUpper(),
            FontSize = 11, FontAttributes = FontAttributes.Bold, TextColor = Colors.White,
            HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center
        };
        var avImage = new Image { Aspect = Aspect.AspectFill, IsVisible = false };
        var avatar = new Frame
        {
            WidthRequest = 28, HeightRequest = 28, CornerRadius = 14, Padding = 0,
            BackgroundColor = Color.FromArgb("#5865F2"), BorderColor = Colors.Transparent,
            HasShadow = false, IsClippedToBounds = true, VerticalOptions = LayoutOptions.Center,
            Content = new Grid { Children = { avLabel, avImage } }
        };
        if (!string.IsNullOrEmpty(f.AvatarUrl))
        {
            try
            {
                avImage.Source = f.AvatarUrl.StartsWith("data:")
                    ? ImageSource.FromStream(() => new MemoryStream(DecodeDataUri(f.AvatarUrl)))
                    : ImageSource.FromUri(new Uri(f.AvatarUrl));
                avImage.IsVisible = true; avLabel.IsVisible = false;
            }
            catch { }
        }
        var avatarCell = new Grid { WidthRequest = 30, HeightRequest = 30, VerticalOptions = LayoutOptions.Center };
        avatarCell.Add(avatar);
        avatarCell.Add(new Frame
        {
            WidthRequest = 10, HeightRequest = 10, CornerRadius = 5, Padding = 0,
            BackgroundColor = f.Online ? Color.FromArgb("#23A559") : Color.FromArgb("#80848E"),
            BorderColor = Color.FromArgb("#2B2D31"), HasShadow = false,
            HorizontalOptions = LayoutOptions.End, VerticalOptions = LayoutOptions.End
        });
        grid.Add(avatarCell, 0, 0);

        var stack = new VerticalStackLayout { Spacing = 0, VerticalOptions = LayoutOptions.Center };
        stack.Add(new Label
        {
            Text = string.IsNullOrEmpty(f.DisplayName) ? f.Username : f.DisplayName,
            FontSize = 13, TextColor = f.Online ? Color.FromArgb("#F2F3F5") : Color.FromArgb("#80848E")
        });
        var status = f.Online
            ? (!string.IsNullOrEmpty(f.Status) ? f.Status : "В сети")
            : "Не в сети";
        stack.Add(new Label
        {
            Text = status, FontSize = 10,
            TextColor = f.Online ? Color.FromArgb("#23A559") : Color.FromArgb("#80848E"),
            LineBreakMode = LineBreakMode.TailTruncation
        });
        grid.Add(stack, 1, 0);

        var uname = f.Username;
        grid.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(() => _ = StartDm(uname)) });
        UiEffects.Hover(grid, Colors.Transparent, Color.FromArgb("#35373C"));
        return grid;
    }

    private Pages.FriendsPage? _friendsPage;
    private Button? _friendsButton;
    private int _pendingFriendCount;

    private async void OpenFriendsPage()
    {
        _friendsPage = new Pages.FriendsPage(_http)
        {
            OpenDm = name => MainThread.BeginInvokeOnMainThread(() => _ = StartDm(name))
        };
        _friendsPage.Disappearing += (s, e) => { _friendsPage = null; _ = RefreshFriendBadgeAsync(); };
        await Navigation.PushModalAsync(_friendsPage);
    }

    // Fetch the current incoming-request count and refresh the badge; play a sound
    // if new requests arrived since last check.
    private async Task RefreshFriendBadgeAsync(bool notify = false)
    {
        try
        {
            var data = await _http.GetFromJsonAsync<Pages.FriendsResponse>("/api/friends");
            int incoming = data?.incoming.Count ?? 0;
            bool increased = incoming > _pendingFriendCount;
            _pendingFriendCount = incoming;
            MainThread.BeginInvokeOnMainThread(UpdateFriendsBadge);
            if (notify && increased)
                _ = _soundService.PlayPrivateAsync();
        }
        catch { }
    }

    private void UpdateFriendsBadge()
    {
        if (_friendsButton == null) return;
        _friendsButton.Text = _pendingFriendCount > 0
            ? $"👥  Друзья  🔴 {_pendingFriendCount}"
            : "👥  Друзья";
    }

    private async Task ShowUserSearch()
    {
        var query = await DisplayPromptAsync("Найти пользователя", "Имя:");
        if (string.IsNullOrWhiteSpace(query) || query.Length < 2) return;

        try
        {
            var users = await _http.GetFromJsonAsync<List<UserSearchResult>>($"/api/users/search?q={Uri.EscapeDataString(query)}");
            if (users == null || users.Count == 0)
            {
                await DisplayAlert("Пользователи", "Никого не найдено", "OK");
                return;
            }

            var names = users.Select(u => u.Username).ToArray();
            var selected = await DisplayActionSheet("Выберите пользователя", "Отмена", null, names);
            if (selected == null || selected == "Отмена") return;

            await StartDm(selected);
        }
        catch { }
    }

    private async Task StartDm(string username)
    {
        _currentServerId = null; _currentChannelId = null;
        _currentDmUser = username;
        HideCallOverlay();
        ShowMembersSidebar(false);
        ChatTitle.Text = $"@ {username}";
        CallBtn.IsVisible = true;       // allow calling this friend
        PinnedBtn.IsVisible = false;
        SearchBtn.IsVisible = false;
        WelcomePanel.IsVisible = false;
        MessagesView.IsVisible = true;
        _messages.Clear();
        MessageEntry.Placeholder = $"Написать @{username}...";

        // Add to channel list
        var btn = new Button
        {
            Text = $"@  {username}",
            BackgroundColor = Color.FromArgb("#393C43"),
            TextColor = Color.FromArgb("#F2F3F5"), FontSize = 14,
            Padding = new Thickness(8, 6), HorizontalOptions = LayoutOptions.Fill, CornerRadius = 4
        };
        var u = username;
        btn.Clicked += (s, e) => _ = StartDm(u);
        LeftAlign(btn);
        UiEffects.Hover(btn, Color.FromArgb("#393C43"), Color.FromArgb("#41444C"));

        // Add only if not already in list
        var exists = ChannelListPanel.Children.OfType<Button>().Any(b => b.Text == btn.Text);
        if (!exists) ChannelListPanel.Children.Add(btn);

        // Load persisted DM history.
        _hasMoreHistory = true;
        _loadingHistory = false;
        try
        {
            var msgs = await _http.GetFromJsonAsync<List<DmHistoryVm>>(
                $"/api/dm/{Uri.EscapeDataString(username)}");
            if (msgs != null && _currentDmUser == username)
            {
                if (msgs.Count < HistoryPageSize) _hasMoreHistory = false;
                foreach (var m in msgs)
                    _messages.Add(CreateVm(m.Id, m.Sender, m.Text, m.CreatedAt));
                ScrollToBottom();
            }
        }
        catch { }
    }

    private async void OnServerBannerClicked(object? sender, EventArgs e)
    {
        if (!_currentServerId.HasValue) return;

        // Toggle settings panel
        if (ServerSettingsPanel.IsVisible)
        {
            ServerSettingsPanel.IsVisible = false;
            return;
        }

        ServerSettingsPanel.Children.Clear();
        var items = new[]
        {
            ("📋  Код приглашения", "invite"),
            ("➕  Создать канал", "channel"),
            ("🖼️  Значок канала", "channelicon"),
            ("🏠  Значок сервера", "servericon"),
            ("👥  Участники", "members"),
            ("✏️  Переименовать", "rename"),
            ("🗑️  Покинуть сервер", "leave")
        };

        foreach (var (text, action) in items)
        {
            var btn = new Button
            {
                Text = text,
                BackgroundColor = Colors.Transparent,
                TextColor = action == "leave" ? Color.FromArgb("#DA373C") : Color.FromArgb("#B5BAC1"),
                FontSize = 13,
                Padding = new Thickness(12, 8),
                HorizontalOptions = LayoutOptions.Fill,
                CornerRadius = 4
            };
            var act = action;
            btn.Clicked += async (s, ev) =>
            {
                ServerSettingsPanel.IsVisible = false;
                await HandleServerAction(act);
            };
            UiEffects.Hover(btn, Colors.Transparent, Color.FromArgb("#2E3035"));
            ServerSettingsPanel.Children.Add(btn);
        }
        ServerSettingsPanel.IsVisible = true;
    }

    private void ShowMembersPanel(List<MemberVm> members)
    {
        ServerSettingsPanel.Children.Clear();

        var header = new Label
        {
            Text = $"УЧАСТНИКИ — {members.Count}",
            FontSize = 11, FontAttributes = FontAttributes.Bold,
            TextColor = Color.FromArgb("#B5BAC1"),
            Padding = new Thickness(12, 6, 12, 4)
        };
        ServerSettingsPanel.Children.Add(header);

        foreach (var member in members.OrderByDescending(m => m.Role == "owner").ThenBy(m => m.Username))
        {
            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitionCollection { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto) },
                ColumnSpacing = 8,
                Padding = new Thickness(12, 6)
            };
            var avatar = new Frame
            {
                WidthRequest = 28, HeightRequest = 28, CornerRadius = 14,
                Padding = 0, BackgroundColor = Color.FromArgb("#5865F2"),
                BorderColor = Colors.Transparent, HasShadow = false,
                Content = new Label
                {
                    Text = member.Username.Length >= 2 ? member.Username[..2].ToUpper() : member.Username.ToUpper(),
                    FontSize = 11, FontAttributes = FontAttributes.Bold, TextColor = Colors.White,
                    HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center
                }
            };
            grid.Add(avatar, 0, 0);

            grid.Add(new Label
            {
                Text = member.Username, FontSize = 13,
                TextColor = Color.FromArgb("#F2F3F5"),
                VerticalOptions = LayoutOptions.Center
            }, 1, 0);

            if (member.Role == "owner")
            {
                grid.Add(new Label
                {
                    Text = "👑", FontSize = 12,
                    VerticalOptions = LayoutOptions.Center
                }, 2, 0);
            }

            ServerSettingsPanel.Children.Add(grid);
        }
        ServerSettingsPanel.IsVisible = true;
    }

    private async Task HandleServerAction(string action)
    {
        try
        {
            switch (action)
            {
                case "invite":
                    var servers = await _http.GetFromJsonAsync<List<ServerVm>>("/api/servers");
                    var server = servers?.FirstOrDefault(s => s.Id == _currentServerId);
                    if (server != null)
                    {
                        await Clipboard.SetTextAsync(server.InviteCode);
                        await DisplayAlert("Код приглашения", $"{server.InviteCode}\n\nСкопировано!", "OK");
                    }
                    break;

                case "channel":
                    var type = await DisplayActionSheet("Тип канала", "Отмена", null, "Текстовый", "Голосовой");
                    if (type == null || type == "Отмена") return;
                    var name = await DisplayPromptAsync("Новый канал", "Название:");
                    if (string.IsNullOrWhiteSpace(name)) return;
                    var channelType = type == "Голосовой" ? 1 : 0;
                    var resp = await _http.PostAsJsonAsync($"/api/servers/{_currentServerId}/channels",
                        new { Name = name, Type = channelType });
                    if (resp.IsSuccessStatusCode)
                        _ = SelectServer(_currentServerId.Value, ServerNameLabel.Text);
                    break;

                case "channelicon":
                    var chans = await _http.GetFromJsonAsync<List<ChannelVm>>($"/api/servers/{_currentServerId}/channels");
                    if (chans == null || chans.Count == 0) { await DisplayAlert("Каналы", "Нет каналов", "OK"); return; }
                    var chNames = chans.Select(c => (c.Type == 0 ? "# " : "🔊 ") + c.Name).ToArray();
                    var pick = await DisplayActionSheet("Выберите канал", "Отмена", null, chNames);
                    if (pick == null || pick == "Отмена") return;
                    var picked = chans[Array.IndexOf(chNames, pick)];
                    await SetChannelIcon(picked.Id);
                    break;

                case "servericon":
                    if (_currentServerId.HasValue)
                        await SetServerIcon(_currentServerId.Value);
                    break;

                case "members":
                    var members = await _http.GetFromJsonAsync<List<MemberVm>>($"/api/servers/{_currentServerId}/members");
                    ShowMembersPanel(members ?? new List<MemberVm>());
                    break;

                case "rename":
                    var newName = await DisplayPromptAsync("Переименовать", "Новое название:", initialValue: ServerNameLabel.Text);
                    if (!string.IsNullOrWhiteSpace(newName))
                    {
                        await _http.PutAsJsonAsync($"/api/servers/{_currentServerId}", new { Name = newName });
                        ServerNameLabel.Text = newName;
                    }
                    break;

                case "leave":
                    var confirm = await DisplayAlert("Покинуть", "Вы уверены?", "Да", "Нет");
                    if (confirm)
                    {
                        await _http.DeleteAsync($"/api/servers/{_currentServerId}/leave");
                        OnDmClicked(null, EventArgs.Empty);
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("MainPage.HandleServerAction", ex);
        }
    }

    private async void OnAddServerClicked(object? sender, EventArgs e)
    {
        try
        {
            var action = await DisplayActionSheet("Сервер", "Отмена", null, "Создать", "Присоединиться");
            if (action == "Создать")
            {
                var name = await DisplayPromptAsync("Новый сервер", "Название:");
                if (string.IsNullOrWhiteSpace(name)) return;
                var resp = await _http.PostAsJsonAsync("/api/servers", new { Name = name });
                if (resp.IsSuccessStatusCode)
                {
                    var result = await resp.Content.ReadFromJsonAsync<CreateServerResult>();
                    if (result != null)
                    {
                        await DisplayAlert("Готово", $"Код приглашения: {result.InviteCode}", "OK");
                        AddServerIcon(result.Id, result.Name);
                        _ = SelectServer(result.Id, result.Name);
                    }
                }
                else
                {
                    await DisplayAlert("Ошибка", "Не удалось создать сервер", "OK");
                }
            }
            else if (action == "Присоединиться")
            {
                var code = await DisplayPromptAsync("Присоединиться", "Код приглашения:");
                if (string.IsNullOrWhiteSpace(code)) return;
                var resp = await _http.PostAsJsonAsync("/api/servers/join", new { InviteCode = code });
                if (resp.IsSuccessStatusCode)
                {
                    var result = await resp.Content.ReadFromJsonAsync<JoinServerResult>();
                    if (result != null)
                    {
                        await DisplayAlert("Готово", "Вы присоединились!", "OK");
                        AddServerIcon(result.Id, result.Name);
                        _ = SelectServer(result.Id, result.Name);
                    }
                }
                else
                    await DisplayAlert("Ошибка", "Сервер не найден", "OK");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("MainPage.OnAddServerClicked", ex);
        }
    }

    private readonly Dictionary<int, (Frame icon, BoxView indicator, Image image, Label label)> _serverIcons = new();

    private void AddServerIcon(int serverId, string name, string? iconUrl = null)
    {
        var grid = new Grid
        {
            HeightRequest = 48,
            ColumnDefinitions = { new ColumnDefinition(4), new ColumnDefinition(GridLength.Star) }
        };

        var indicator = new BoxView
        {
            WidthRequest = 4, HeightRequest = 8,
            CornerRadius = new CornerRadius(0, 2, 0, 2),
            Color = Color.FromArgb("#F2F3F5"),
            HorizontalOptions = LayoutOptions.Start,
            VerticalOptions = LayoutOptions.Center,
            IsVisible = false
        };
        grid.Add(indicator, 0, 0);

        var frame = new Frame
        {
            WidthRequest = 48, HeightRequest = 48, CornerRadius = 24,
            Padding = 0, HasShadow = false, BorderColor = Colors.Transparent,
            BackgroundColor = Color.FromArgb("#36393F"), IsClippedToBounds = true,
            HorizontalOptions = LayoutOptions.Center
        };
        var iconLabel = new Label
        {
            Text = name[..Math.Min(2, name.Length)].ToUpper(),
            FontSize = 14, FontAttributes = FontAttributes.Bold, TextColor = Colors.White,
            HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center
        };
        var iconImage = new Image { Aspect = Aspect.AspectFill, IsVisible = false };
        frame.Content = new Grid { Children = { iconLabel, iconImage } };

        var sid = serverId; var sname = name;
        frame.GestureRecognizers.Add(new TapGestureRecognizer
        {
            Command = new Command(async () => { await UiEffects.PressAsync(frame); _ = SelectServer(sid, sname); })
        });
        grid.Add(frame, 1, 0);

        _serverIcons[serverId] = (frame, indicator, iconImage, iconLabel);

        // Insert before the "+" button (last item)
        var idx = ServerListPanel.Children.Count - 1;
        ServerListPanel.Children.Insert(idx, grid);
        _ = UiEffects.FadeInAsync(grid);

        if (!string.IsNullOrEmpty(iconUrl))
            ApplyServerIcon(serverId, iconUrl);
    }

    // Render a server's avatar image into its sidebar icon (or fall back to initials).
    private void ApplyServerIcon(int serverId, string? iconUrl)
    {
        if (!_serverIcons.TryGetValue(serverId, out var entry)) return;
        if (string.IsNullOrEmpty(iconUrl))
        {
            entry.image.IsVisible = false;
            entry.label.IsVisible = true;
            return;
        }
        try
        {
            entry.image.Source = iconUrl.StartsWith("data:")
                ? ImageSource.FromStream(() => new MemoryStream(DecodeDataUri(iconUrl)))
                : ImageSource.FromUri(new Uri(iconUrl));
            entry.image.IsVisible = true;
            entry.label.IsVisible = false;
        }
        catch { }
    }

    private void UpdateServerIndicators(int? activeServerId)
    {
        foreach (var (id, (icon, indicator, _, _)) in _serverIcons)
        {
            if (id == activeServerId)
            {
                indicator.HeightRequest = 40;
                indicator.IsVisible = true;
                icon.CornerRadius = 16; // squircle
                icon.BackgroundColor = Color.FromArgb("#5865F2");
            }
            else
            {
                indicator.HeightRequest = 8;
                indicator.IsVisible = false;
                icon.CornerRadius = 24; // circle
                icon.BackgroundColor = Color.FromArgb("#36393F");
            }
        }

        // DM indicator
        if (activeServerId == null)
        {
            DmIndicator.HeightRequest = 40;
            DmIcon.CornerRadius = 16;
        }
        else
        {
            DmIndicator.HeightRequest = 8;
            DmIcon.CornerRadius = 24;
        }
    }

    private Pages.CallView? _activeCall;
    private string? _activeCallTitle;

    private void OnCallClicked(object? sender, EventArgs e)
    {
        if (_currentChannelId.HasValue)
            _ = JoinVoiceChannel(_currentChannelId.Value, ChatTitle.Text);
        else if (_currentDmUser != null)
            StartDmCall(_currentDmUser);
    }

    // Join a voice channel and show the call embedded in the chat area. If a call
    // is already running, re-clicking the same channel just restores its view,
    // while clicking a different voice channel hangs up the old call and joins the new.
    private async Task JoinVoiceChannel(int channelId, string title)
    {
        if (_activeCall != null)
        {
            if (_activeCall.VoiceChannelId == channelId)
            {
                ShowCallOverlay();   // already in this channel — just restore the view
                return;
            }
            await _activeCall.HangUpAsync();   // switching channels: leave the current call first
        }

        await _chatService.JoinVoiceChannelAsync(channelId);

        var voip = new VoipService(_chatService, _authService.BaseUrl, _authService.Username!)
        {
            AudioInputDeviceIndex = MediaDeviceService.Shared.AudioInputDeviceIndex,
            AudioOutputDeviceIndex = MediaDeviceService.Shared.AudioOutputDeviceIndex,
            VideoDeviceName = MediaDeviceService.Shared.VideoDeviceName
        };

        var call = new Pages.CallView(_chatService, voip, _soundService, title,
            calling: false, voiceChannelId: channelId);
        call.CallEnded += () => MainThread.BeginInvokeOnMainThread(() => DetachCall(call));
        call.PopOutRequested += () => MainThread.BeginInvokeOnMainThread(() => PopOutCall(call, title));

        _activeCall = call;
        _activeCallTitle = title;
        CallHost.Content = call;
        ShowCallOverlay();
        VoiceStatusChannel.Text = title;
        VoiceStatusBar.IsVisible = true;
        AppLogger.Log("[MainPage] Voice channel joined, call embedded");
    }

    // Show the embedded call over the chat area.
    private void ShowCallOverlay() => CallHost.IsVisible = true;

    // Hide (minimize) the embedded call so the chat area is usable; call keeps running.
    private void HideCallOverlay() => CallHost.IsVisible = false;

    // Restore the minimized call view.
    private void OnReturnToCallClicked(object? sender, EventArgs e)
    {
        if (_activeCall != null) ShowCallOverlay();
    }

    // Disconnect from the active embedded call.
    private async void OnDisconnectCallClicked(object? sender, EventArgs e)
    {
        if (_activeCall != null) await _activeCall.HangUpAsync();
    }

    // Remove the embedded call from the chat area (call ended).
    private void DetachCall(Pages.CallView call)
    {
        if (_activeCall != call) return;
        _activeCall = null;
        _activeCallTitle = null;
        CallHost.Content = null;
        CallHost.IsVisible = false;
        VoiceStatusBar.IsVisible = false;
    }

    // Move the embedded call into its own window.
    private void PopOutCall(Pages.CallView call, string title)
    {
        if (_activeCall != call) return;
        _activeCall = null;
        _activeCallTitle = null;
        CallHost.Content = null;     // release from the embedded host before re-parenting
        CallHost.IsVisible = false;
        VoiceStatusBar.IsVisible = false;
        call.MarkPoppedOut();
        var window = new Window(new NavigationPage(new Pages.CallPage(call, title)));
        WindowChrome.Apply(window, title);
        Application.Current!.OpenWindow(window);
    }

    // Show an incoming 1:1 call as a modal over the main window and bring the app
    // to the foreground so the user notices it over other windows.
    private async void ShowIncomingCall(CallOffer offer)
    {
        try
        {
            BringAppToFront();
            var page = new Pages.IncomingCallPage(_chatService, _soundService, offer, _authService.Username!);
            await Navigation.PushModalAsync(page);
        }
        catch (Exception ex) { AppLogger.Log("MainPage.ShowIncomingCall", ex); }
    }

    // Start a 1:1 voice call with a friend from the DM view.
    private async void StartDmCall(string target)
    {
        try
        {
            await _chatService.StartVoipCallAsync(target);
            await _chatService.CallUserAsync(target, "voip", isVideo: false);

            var voip = new VoipService(_chatService, _authService.BaseUrl, _authService.Username!)
            {
                AudioInputDeviceIndex = MediaDeviceService.Shared.AudioInputDeviceIndex,
                AudioOutputDeviceIndex = MediaDeviceService.Shared.AudioOutputDeviceIndex,
                VideoDeviceName = MediaDeviceService.Shared.VideoDeviceName
            };
            var callView = new Pages.CallView(_chatService, voip, _soundService, target, calling: true);
            var window = new Window(new NavigationPage(new Pages.CallPage(callView, target)));
            WindowChrome.Apply(window, target);
            Application.Current!.OpenWindow(window);
        }
        catch (Exception ex) { AppLogger.Log("MainPage.StartDmCall", ex); }
    }

    private static void BringAppToFront()
    {
#if WINDOWS
        try
        {
            var win = Application.Current?.Windows.FirstOrDefault();
            if (win?.Handler?.PlatformView is Microsoft.UI.Xaml.Window w)
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(w);
                var id = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
                var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(id);
                if (appWindow?.Presenter is Microsoft.UI.Windowing.OverlappedPresenter p)
                    p.IsAlwaysOnTop = true; // briefly force to top
                appWindow?.Show();
                w.Activate();
                if (appWindow?.Presenter is Microsoft.UI.Windowing.OverlappedPresenter p2)
                    p2.IsAlwaysOnTop = false;
            }
        }
        catch (Exception ex) { AppLogger.Log("MainPage.BringAppToFront", ex); }
#endif
    }

    private void OnEditorHandlerChanged(object? sender, EventArgs e)
    {
#if WINDOWS
        if (MessageEntry.Handler?.PlatformView is Microsoft.UI.Xaml.Controls.TextBox textBox)
        {
            textBox.AcceptsReturn = false;
            textBox.KeyDown += (s, args) =>
            {
                if (args.Key == Windows.System.VirtualKey.Enter)
                {
                    var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift);
                    if ((shift & Windows.UI.Core.CoreVirtualKeyStates.Down) == 0)
                    { args.Handled = true; _ = SendMessage(); }
                }
            };
            textBox.Paste += async (s, args) =>
            {
                try
                {
                    var dp = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
                    if (!dp.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Bitmap))
                        return;

                    args.Handled = true;

                    // Atomic check: skip if already uploading
                    if (Interlocked.CompareExchange(ref _pasteInProgress, 1, 0) != 0)
                        return;

                    try
                    {
                        await PasteImageFromClipboard(dp);
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _pasteInProgress, 0);
                    }
                }
                catch (Exception ex)
                {
                    Interlocked.Exchange(ref _pasteInProgress, 0);
                    AppLogger.Log("MainPage.Paste", ex);
                }
            };
        }
#endif
    }

#if WINDOWS
    private async Task PasteImageFromClipboard(Windows.ApplicationModel.DataTransfer.DataPackageView dp)
    {
        var bitmapRef = await dp.GetBitmapAsync();
        using var stream = await bitmapRef.OpenReadAsync();
        using var ms = new MemoryStream();
        await stream.AsStreamForRead().CopyToAsync(ms);
        var bytes = ms.ToArray();
        ms.Position = 0;

        var (w, h) = TryGetImageSizeFromBytes(bytes);

        using var content = new MultipartFormDataContent();
        var streamContent = new StreamContent(ms);
        streamContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        content.Add(streamContent, "file", $"clipboard-{DateTime.Now:yyyyMMdd-HHmmss}.png");

        var resp = await _http.PostAsync("/api/files/upload", content);
        if (!resp.IsSuccessStatusCode) return;

        var result = await resp.Content.ReadFromJsonAsync<UploadResult>();
        if (result == null) return;

        var fullUrl = _authService.BaseUrl + result.url;
        var text = w > 0 ? $"[IMAGE:{fullUrl}|{w}|{h}]" : $"[IMAGE:{fullUrl}]";

        if (_currentChannelId.HasValue)
            await _chatService.SendChannelMessageAsync(_currentChannelId.Value, text);
        else if (_currentDmUser != null)
            await _chatService.SendDirectMessageAsync(_currentDmUser, text);
    }
#endif

    private async Task SendMessage()
    {
        var text = MessageEntry.Text?.Trim();
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            if (_currentChannelId.HasValue)
            {
                if (_replyToId.HasValue)
                {
                    await _chatService.SendChannelMessageWithReplyAsync(_currentChannelId.Value, text, _replyToId.Value);
                    _replyToId = null;
                    _replyToUsername = null;
                    ReplyBar.IsVisible = false;
                }
                else
                    await _chatService.SendChannelMessageAsync(_currentChannelId.Value, text);
            }
            else if (_currentDmUser != null)
                await _chatService.SendDirectMessageAsync(_currentDmUser, text);
            MessageEntry.Text = string.Empty;
        }
        catch (Exception ex)
        {
            AppLogger.Log("MainPage.SendMessage", ex);
            await DisplayAlert("Ошибка", "Не удалось отправить сообщение: " + ex.Message, "OK");
        }
    }

    private void ScrollToBottom()
    {
        if (_messages.Count == 0) return;
        // Defer so the freshly-added item is laid out before scrolling; otherwise
        // WinUI's CollectionView can jump to the top. Use End + no animation.
        var target = _messages[^1];
        MainThread.BeginInvokeOnMainThread(() =>
        {
            try { MessagesView.ScrollTo(target, position: ScrollToPosition.End, animate: false); }
            catch { }
        });
    }

    // --- Scroll-up history pagination ---
    private const int HistoryPageSize = 30;
    private bool _hasMoreHistory = true;
    private bool _loadingHistory;

    private void OnMessagesScrolled(object? sender, ItemsViewScrolledEventArgs e)
    {
        // Near the top and more to load -> fetch the previous page.
        if (e.FirstVisibleItemIndex <= 1 && _hasMoreHistory && !_loadingHistory && _messages.Count > 0)
            _ = LoadOlderMessagesAsync();
    }

    private async Task LoadOlderMessagesAsync()
    {
        if (_loadingHistory || !_hasMoreHistory || _messages.Count == 0) return;
        _loadingHistory = true;
        try
        {
            var oldestId = _messages[0].Id;
            var anchor = _messages[0];            // keep viewport stable after prepend
            List<ChannelMessageVm> older = new();

            if (_currentChannelId.HasValue)
            {
                var msgs = await _http.GetFromJsonAsync<List<MessageVm>>(
                    $"/api/channels/{_currentChannelId.Value}/messages?before={oldestId}");
                if (msgs != null)
                {
                    if (msgs.Count < HistoryPageSize) _hasMoreHistory = false;
                    foreach (var m in msgs)
                        older.Add(CreateVm(m.Id, m.Username, m.Text, m.CreatedAt, m.IsEdited, m.IsPinned, m.ReplyToId));
                }
            }
            else if (_currentDmUser != null)
            {
                var msgs = await _http.GetFromJsonAsync<List<DmHistoryVm>>(
                    $"/api/dm/{Uri.EscapeDataString(_currentDmUser)}?before={oldestId}");
                if (msgs != null)
                {
                    if (msgs.Count < HistoryPageSize) _hasMoreHistory = false;
                    foreach (var m in msgs)
                        older.Add(CreateVm(m.Id, m.Sender, m.Text, m.CreatedAt));
                }
            }
            else { return; }

            if (older.Count == 0) { _hasMoreHistory = false; return; }

            // Prepend in original order; KeepScrollOffset holds the viewport in place.
            for (int i = older.Count - 1; i >= 0; i--)
                _messages.Insert(0, older[i]);
            MessagesView.ScrollTo(anchor, position: ScrollToPosition.Start, animate: false);
        }
        catch { }
        finally { _loadingHistory = false; }
    }

    private bool _isMuted;
    private bool _isDeafened;

    private async void OnMuteToggleClicked(object? sender, EventArgs e)
    {
        _isMuted = !_isMuted;
        MuteSlash.IsVisible = _isMuted;
        MuteIcon.TextColor = _isMuted ? Color.FromArgb("#ED4245") : Color.FromArgb("#B5BAC1");
        await Pulse(MuteBtn);
    }

    private async void OnDeafenToggleClicked(object? sender, EventArgs e)
    {
        _isDeafened = !_isDeafened;
        DeafenSlash.IsVisible = _isDeafened;
        DeafenIcon.TextColor = _isDeafened ? Color.FromArgb("#ED4245") : Color.FromArgb("#B5BAC1");
        await Pulse(DeafenBtn);
    }

    // Quick scale "pop" so toggles feel tactile.
    private static async Task Pulse(VisualElement v)
    {
        await v.ScaleTo(0.82, 70, Easing.CubicOut);
        await v.ScaleTo(1.0, 110, Easing.SpringOut);
    }

    private DateTime _lastTypingSent = DateTime.MinValue;
    private readonly Dictionary<string, DateTime> _typingUsers = new();
    private IDispatcherTimer? _typingTimer;

    private ChannelMessageVm CreateVm(long id, string username, string text, DateTime createdAt, bool isEdited = false, bool isPinned = false, long? replyToId = null)
    {
        var vm = new ChannelMessageVm(id, username, text, createdAt);
        if (text.Contains($"@{_authService.Username}", StringComparison.OrdinalIgnoreCase))
            vm.IsMention = true;
        vm.IsEdited = isEdited;
        vm.IsPinned = isPinned;
        vm.ReplyToId = replyToId;
        if (replyToId.HasValue)
        {
            var replyMsg = _messages.FirstOrDefault(m => m.Id == replyToId.Value);
            if (replyMsg != null)
                vm.ReplyText = $"↩ {replyMsg.Username}: {(replyMsg.Text.Length > 60 ? replyMsg.Text[..60] + "..." : replyMsg.Text)}";
            else
                vm.ReplyText = "↩ ...";
        }
        return vm;
    }

    private async void OnProfileClicked(object? sender, TappedEventArgs e)
    {
        var page = new Pages.ProfilePage(_http, _authService.Username!);
        page.Disappearing += (s, ev) => _ = LoadOwnAvatarAsync();
        await Navigation.PushModalAsync(page);
    }

    private List<string> _serverMembers = new();

    private void OnMessageTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_currentChannelId.HasValue) return;
        var now = DateTime.UtcNow;
        if ((now - _lastTypingSent).TotalSeconds >= 3)
        {
            _lastTypingSent = now;
            _ = _chatService.StartTypingAsync(_currentChannelId.Value);
        }

        // Mention autocomplete
        var text = e.NewTextValue ?? "";
        var atIdx = text.LastIndexOf('@');
        if (atIdx >= 0 && (atIdx == 0 || char.IsWhiteSpace(text[atIdx - 1])))
        {
            var query = text[(atIdx + 1)..].Trim();
            if (query.Length >= 0 && !query.Contains(' '))
            {
                ShowMentionPopup(query);
                return;
            }
        }
        MentionPopup.IsVisible = false;
    }

    private void ShowMentionPopup(string query)
    {
        var matches = _serverMembers
            .Where(m => string.IsNullOrEmpty(query) || m.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            .Take(5).ToList();

        if (matches.Count == 0)
        {
            MentionPopup.IsVisible = false;
            return;
        }

        MentionList.Children.Clear();
        foreach (var name in matches)
        {
            var btn = new Button
            {
                Text = $"@{name}",
                BackgroundColor = Colors.Transparent,
                TextColor = Color.FromArgb("#F2F3F5"),
                FontSize = 13,
                Padding = new Thickness(8, 4),
                HorizontalOptions = LayoutOptions.Fill,
                CornerRadius = 4
            };
            var n = name;
            btn.Clicked += (s, e) => InsertMention(n);
            MentionList.Children.Add(btn);
        }
        MentionPopup.IsVisible = true;
    }

    private void InsertMention(string username)
    {
        var text = MessageEntry.Text ?? "";
        var atIdx = text.LastIndexOf('@');
        if (atIdx < 0) return;
        MessageEntry.Text = text[..atIdx] + $"@{username} ";
        MentionPopup.IsVisible = false;
    }

    private void OnUserTyping(int channelId, string username)
    {
        if (channelId != _currentChannelId || username == _authService.Username) return;

        _typingUsers[username] = DateTime.UtcNow;
        UpdateTypingLabel();

        if (_typingTimer == null)
        {
            _typingTimer = Dispatcher.CreateTimer();
            _typingTimer.Interval = TimeSpan.FromSeconds(1);
            _typingTimer.Tick += (s, e) =>
            {
                var cutoff = DateTime.UtcNow.AddSeconds(-5);
                var expired = _typingUsers.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList();
                foreach (var u in expired) _typingUsers.Remove(u);
                UpdateTypingLabel();
            };
            _typingTimer.Start();
        }
    }

    private void UpdateTypingLabel()
    {
        if (_typingUsers.Count == 0)
        {
            TypingLabel.IsVisible = false;
            return;
        }
        var names = string.Join(", ", _typingUsers.Keys);
        TypingLabel.Text = _typingUsers.Count == 1 ? $"{names} печатает..." : $"{names} печатают...";
        TypingLabel.IsVisible = true;
    }

    private DateTime _lastFileUpload = DateTime.MinValue;
    private const int FileUploadCooldownMs = 2000;
    private int _pasteInProgress;

    private async void OnAttachClicked(object? sender, EventArgs e)
    {
        if (!_currentChannelId.HasValue && _currentDmUser == null) return;

        if (Interlocked.CompareExchange(ref _pasteInProgress, 1, 0) != 0) return;

        try
        {
            var file = await FilePicker.Default.PickAsync();
            if (file == null) return;

            var fileInfo = new FileInfo(file.FullPath);
            if (fileInfo.Length > 100 * 1024 * 1024)
            {
                await DisplayAlert("Ошибка", "Файл больше 100MB", "OK");
                return;
            }

            using var stream = await file.OpenReadAsync();
            using var content = new MultipartFormDataContent();
            content.Add(new StreamContent(stream), "file", file.FileName);

            var resp = await _http.PostAsync("/api/files/upload", content);
            if (!resp.IsSuccessStatusCode)
            {
                await DisplayAlert("Ошибка", "Не удалось загрузить файл", "OK");
                return;
            }

            var result = await resp.Content.ReadFromJsonAsync<UploadResult>();
            if (result == null) return;

            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            var fullUrl = _authService.BaseUrl + result.url;
            string text;
            if (ext is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp")
            {
                var (w, h) = TryGetImageSize(file.FullPath);
                text = w > 0 ? $"[IMAGE:{fullUrl}|{w}|{h}]" : $"[IMAGE:{fullUrl}]";
            }
            else
                text = $"[FILE:{fullUrl}|{result.fileName}|{result.size}]";

            if (_currentChannelId.HasValue)
                await _chatService.SendChannelMessageAsync(_currentChannelId.Value, text);
            else if (_currentDmUser != null)
                await _chatService.SendDirectMessageAsync(_currentDmUser, text);
        }
        catch (Exception ex)
        {
            AppLogger.Log("MainPage.OnAttachClicked", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _pasteInProgress, 0);
        }
    }

    private static (int w, int h) TryGetImageSize(string filePath)
    {
        try
        {
            using var bmp = System.Drawing.Image.FromFile(filePath);
            return (bmp.Width, bmp.Height);
        }
        catch { return (0, 0); }
    }

    private static (int w, int h) TryGetImageSizeFromBytes(byte[] data)
    {
        try
        {
            using var ms = new MemoryStream(data);
            using var bmp = System.Drawing.Image.FromStream(ms);
            return (bmp.Width, bmp.Height);
        }
        catch { return (0, 0); }
    }

    private async void OnFileClicked(object? sender, TappedEventArgs e)
    {
        if (sender is Frame f && f.BindingContext is ChannelMessageVm vm && !string.IsNullOrEmpty(vm.FileUrl))
        {
            await Launcher.Default.OpenAsync(new Uri(vm.FileUrl));
        }
    }

    private async void OnMessageDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Label label && !string.IsNullOrEmpty(label.Text))
            await Clipboard.SetTextAsync(label.Text);
    }

    private async void OnMessageGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Grid g && g.BindingContext is ChannelMessageVm vm)
            await Clipboard.SetTextAsync(vm.Text);
    }

    private async void OnCopyClicked(object? sender, EventArgs e)
    {
        if (MenuVm(sender) is ChannelMessageVm vm)
            await Clipboard.SetTextAsync(vm.Text);
    }

    private async void OnReactClicked(object? sender, EventArgs e)
    {
        if (MenuVm(sender) is not ChannelMessageVm vm) return;

        var emoji = await DisplayActionSheet("Реакция", "Отмена", null, "👍", "❤", "😂", "😮", "😢", "🔥", "🎉", "👀");
        if (emoji == null || emoji == "Отмена") return;

        try
        {
            var resp = await _http.PostAsJsonAsync($"/api/messages/{vm.Id}/reactions", new { Emoji = emoji });
            await LoadReactions(vm);
        }
        catch (Exception ex) { AppLogger.Log("React.Post", ex); }
    }

    private async void OnDeleteMessageClicked(object? sender, EventArgs e)
    {
        if (MenuVm(sender) is not ChannelMessageVm vm) return;
        if (vm.Username != _authService.Username)
        {
            await DisplayAlert("Ошибка", "Можно удалять только свои сообщения", "OK");
            return;
        }

        var confirm = await DisplayAlert("Удалить?", "Удалить это сообщение?", "Удалить", "Отмена");
        if (!confirm) return;

        try
        {
            var resp = await _http.DeleteAsync($"/api/messages/{vm.Id}");
            if (resp.IsSuccessStatusCode)
                _messages.Remove(vm);
        }
        catch { }
    }

    private async void OnEditClicked(object? sender, EventArgs e)
    {
        if (MenuVm(sender) is not ChannelMessageVm vm) return;
        if (vm.Username != _authService.Username)
        {
            await DisplayAlert("Ошибка", "Можно редактировать только свои сообщения", "OK");
            return;
        }

        var newText = await DisplayPromptAsync("Редактирование", "Новый текст:", initialValue: vm.Text);
        if (string.IsNullOrWhiteSpace(newText) || newText == vm.Text) return;

        try
        {
            await _http.PutAsJsonAsync($"/api/messages/{vm.Id}", new { Text = newText });
            // Replace VM in collection
            var idx = _messages.IndexOf(vm);
            if (idx >= 0)
            {
                var newVm = CreateVm(vm.Id, vm.Username, newText, DateTime.UtcNow);
                newVm.IsEdited = true;
                newVm.IsPinned = vm.IsPinned;
                _messages[idx] = newVm;
            }
        }
        catch { }
    }

    private long? _replyToId;
    private string? _replyToUsername;

    // Resolve the message a context-menu item or hover-toolbar button refers to.
    // MenuFlyoutItem in WinUI needs CommandParameter="{Binding}" (BindingContext is
    // unreliable there); a Button/VisualElement in the DataTemplate inherits the
    // row's BindingContext, which IS reliable (see OnMessageGridDoubleTapped).
    private static ChannelMessageVm? MenuVm(object? sender)
    {
        if (sender is MenuFlyoutItem item)
            return item.CommandParameter as ChannelMessageVm ?? item.BindingContext as ChannelMessageVm;
        if (sender is BindableObject b)
            return b.BindingContext as ChannelMessageVm;
        return null;
    }

    private void OnReplyClicked(object? sender, EventArgs e)
    {
        if (MenuVm(sender) is not ChannelMessageVm vm) return;
        _replyToId = vm.Id;
        _replyToUsername = vm.Username;
        ReplyLabel.Text = $"Ответ для {vm.Username}: {(vm.Text.Length > 50 ? vm.Text[..50] + "..." : vm.Text)}";
        ReplyBar.IsVisible = true;
        MessageEntry.Focus();
    }

    private void OnCancelReply(object? sender, EventArgs e)
    {
        _replyToId = null;
        _replyToUsername = null;
        ReplyBar.IsVisible = false;
    }

    private async void OnPinClicked(object? sender, EventArgs e)
    {
        if (MenuVm(sender) is not ChannelMessageVm vm) return;
        try
        {
            await _http.PostAsync($"/api/messages/{vm.Id}/pin", null);
            vm.IsPinned = !vm.IsPinned;
        }
        catch { }
    }

    private async void OnShowPinnedClicked(object? sender, EventArgs e)
    {
        if (!_currentChannelId.HasValue) return;
        try
        {
            var pinned = await _http.GetFromJsonAsync<List<MessageVm>>($"/api/channels/{_currentChannelId}/pinned");
            if (pinned == null || pinned.Count == 0)
            {
                await DisplayAlert("Закреплённые", "В этом канале нет закреплённых сообщений", "OK");
                return;
            }

            var text = string.Join("\n\n", pinned.Select(m =>
                $"📌 {m.Username} ({m.CreatedAt.ToLocalTime():dd.MM HH:mm}):\n{m.Text}"));
            await DisplayAlert($"Закреплённые сообщения ({pinned.Count})", text, "OK");
        }
        catch { }
    }

    private async void OnSearchClicked(object? sender, EventArgs e)
    {
        if (!_currentChannelId.HasValue) return;
        var query = await DisplayPromptAsync("Поиск", "Текст для поиска:");
        if (string.IsNullOrWhiteSpace(query)) return;

        try
        {
            var results = await _http.GetFromJsonAsync<List<MessageVm>>($"/api/channels/{_currentChannelId}/search?q={Uri.EscapeDataString(query)}");
            if (results == null || results.Count == 0)
            {
                await DisplayAlert("Поиск", "Ничего не найдено", "OK");
                return;
            }

            var text = string.Join("\n\n", results.Take(10).Select(m =>
                $"{m.Username} ({m.CreatedAt.ToLocalTime():dd.MM HH:mm}):\n{m.Text}"));
            var more = results.Count > 10 ? $"\n\n... и ещё {results.Count - 10}" : "";
            await DisplayAlert($"Найдено: {results.Count}", text + more, "OK");
        }
        catch { }
    }

    private async Task LoadReactions(ChannelMessageVm vm)
    {
        try
        {
            var resp = await _http.GetAsync($"/api/messages/{vm.Id}/reactions");
            var json = await resp.Content.ReadAsStringAsync();
            AppLogger.Log($"[React] GET status={resp.StatusCode} body={json}");

            var options = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var reactions = System.Text.Json.JsonSerializer.Deserialize<List<ReactionVm>>(json, options);
            if (reactions == null) return;

            MainThread.BeginInvokeOnMainThread(() =>
            {
                vm.ReactionsText = string.Join("   ", reactions.Select(r => $"{r.Emoji} {r.Count}"));
                AppLogger.Log($"[React] ReactionsText={vm.ReactionsText} HasReactions={vm.HasReactions}");
            });
        }
        catch (Exception ex) { AppLogger.Log("React.Load", ex); }
    }
}

public record ServerVm(int Id, string Name, string? IconUrl, string InviteCode, int OwnerId);
public record ChannelVm(int Id, string Name, int Type, int Position, string? IconUrl = null);
public record MessageVm(long Id, string Username, string Text, DateTime CreatedAt, bool IsEdited = false, bool IsPinned = false, long? ReplyToId = null);
public record DmHistoryVm(long Id, string Sender, string Text, DateTime CreatedAt);
public record CreateServerResult(int Id, string Name, string InviteCode);
public record JoinServerResult(int Id, string Name);
public record MemberVm(int Id, string Username, string Role);
public record UserSearchResult(int Id, string Username, string? DisplayName, string? AvatarUrl);
public record ReactionVm(string Emoji, int Count);
public record UploadResult(string fileId, string fileName, long size, string contentType, string url);

public class ChannelMessageVm : System.ComponentModel.INotifyPropertyChanged
{
    public long Id { get; }
    public string Username { get; }
    public string Text { get; }
    public string Time { get; }
    public string Initials { get; }
    public string? FileName { get; }
    public string? FileSize { get; }
    public string? FileUrl { get; }
    public string? ImageUrl { get; }
    public double MediaWidth { get; } = -1;
    public double MediaHeight { get; } = -1;
    public bool IsMention { get; set; }
    public Color BackgroundColor => IsMention ? Color.FromArgb("#3D2F2F") : Colors.Transparent;
    public Color HoverColor => IsMention ? Color.FromArgb("#46352F") : Color.FromArgb("#2E3035");

    private bool _isEdited;
    public bool IsEdited
    {
        get => _isEdited;
        set { _isEdited = value; PropertyChanged?.Invoke(this, new(nameof(IsEdited))); }
    }

    private bool _isPinned;
    public bool IsPinned
    {
        get => _isPinned;
        set { _isPinned = value; PropertyChanged?.Invoke(this, new(nameof(IsPinned))); }
    }

    private string _displayText = "";
    public string DisplayText
    {
        get => string.IsNullOrEmpty(_displayText) ? Text : _displayText;
        set { _displayText = value; PropertyChanged?.Invoke(this, new(nameof(DisplayText))); }
    }

    private string _reactionsText = "";
    public string ReactionsText
    {
        get => _reactionsText;
        set { _reactionsText = value; PropertyChanged?.Invoke(this, new(nameof(ReactionsText))); PropertyChanged?.Invoke(this, new(nameof(HasReactions))); }
    }
    public bool HasReactions => !string.IsNullOrEmpty(_reactionsText);

    public long? ReplyToId { get; set; }
    public string? ReplyText { get; set; }
    public bool HasReply => !string.IsNullOrEmpty(ReplyText);

    public bool HasText => !string.IsNullOrEmpty(Text);
    public bool IsImage => !string.IsNullOrEmpty(ImageUrl);
    public bool IsFile => !string.IsNullOrEmpty(FileUrl) && !IsImage;

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public ChannelMessageVm(long id, string username, string text, DateTime createdAt)
    {
        Id = id;
        Username = username; Text = text;
        var local = createdAt.ToLocalTime();
        Time = local.Date == DateTime.Today ? local.ToString("HH:mm")
             : local.Date == DateTime.Today.AddDays(-1) ? $"Вчера {local:HH:mm}"
             : local.ToString("dd.MM.yyyy HH:mm");
        Initials = username.Length >= 2 ? username[..2].ToUpper() : username.ToUpper();

        if (text.StartsWith("[IMAGE:"))
        {
            var end = text.IndexOf(']');
            if (end > 0)
            {
                var parts = text.Substring(7, end - 7).Split('|');
                ImageUrl = parts[0];
                if (parts.Length >= 3 && int.TryParse(parts[1], out var w) && int.TryParse(parts[2], out var h))
                {
                    // Scale to fit max 600x500 keeping aspect
                    double maxW = 600, maxH = 500;
                    double scale = Math.Min(maxW / w, maxH / h);
                    if (scale > 1) scale = 1;
                    MediaWidth = w * scale;
                    MediaHeight = h * scale;
                }
                Text = text.Substring(end + 1).Trim();
            }
        }
        else if (text.StartsWith("[FILE:"))
        {
            var end = text.IndexOf(']');
            if (end > 0)
            {
                var parts = text.Substring(6, end - 6).Split('|');
                if (parts.Length >= 3)
                {
                    FileUrl = parts[0];
                    FileName = parts[1];
                    var bytes = long.Parse(parts[2]);
                    FileSize = FormatSize(bytes);
                    Text = text.Substring(end + 1).Trim();
                }
            }
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }
}