using ChatApp.Client.Services;
using ChatApp.Shared.Models;

namespace ChatApp.Client.Pages;

// Embeddable group-call view. Hosted inside MainPage's chat column so the server
// list, channel list and members stay visible during a call. Can also be popped
// out into its own window.
public partial class CallView : ContentView
{
    private readonly ChatService _chatService;
    private readonly VoipService _voipService;
    private readonly SoundService _soundService;
    private readonly string _peerUsername;
    private readonly int? _voiceChannelId;
    private DateTime _callStart;
    private IDispatcherTimer? _timer;
    private IDispatcherTimer? _reaperTimer;
    private bool _disposed;

    private const string LocalStreamId = "local";
    private const string LocalScreenStreamId = "local:screen";
    private readonly Dictionary<string, VideoTile> _tiles = new();
    private string? _focusedStreamId;

    // Raised when the call ends (hangup or remote end), so the host can tear down.
    public event Action? CallEnded;
    // Raised when the user clicks pop-out, so the host can detach this view into a window.
    public event Action? PopOutRequested;

    public int? VoiceChannelId => _voiceChannelId;

    public CallView(ChatService chatService, VoipService voipService, SoundService soundService,
                    string peerUsername, bool calling = false, int? voiceChannelId = null)
    {
        InitializeComponent();
        _chatService = chatService;
        _voipService = voipService;
        _soundService = soundService;
        _peerUsername = peerUsername;
        _voiceChannelId = voiceChannelId;

        PeerLabel.Text = peerUsername;
        VideoPanel.IsVisible = true;
        ScreenSharePanel.IsVisible = true;

        _chatService.CallEnded += OnRemoteCallEnded;
        _chatService.CallDeclined += OnRemoteCallDeclined;
        if (voiceChannelId.HasValue)
            _chatService.VoiceChannelStateChanged += OnVoiceChannelStateChanged;

        _voipService.OnCallConnected += () => MainThread.BeginInvokeOnMainThread(OnConnected);
        _voipService.OnRemoteVideoFrame += OnRemoteFrame;
        _voipService.OnRemoteStreamRemoved += OnRemoteStreamRemoved;
        _voipService.OnLocalVideoFrame += OnLocalFrame;
        _voipService.OnLocalScreenFrame += OnLocalScreenFrame;
        _voipService.OnSpeakingChanged += OnSpeakingChanged;

        if (calling)
        {
            StatusLabel.Text = "Вызов...";
            _ = _soundService.StartLoopingAsync("dialtone.wav");
            _chatService.CallAnswered += OnCallAnswered;
        }
        else
        {
            _voipService.Start(peerUsername);
        }

        SeedParticipantTiles();
    }

    // Hide the pop-out button once detached (the view is already in its own window).
    public void MarkPoppedOut() => PopOutPanel.IsVisible = false;

    private void SeedParticipantTiles()
    {
        EnsureAvatarTile(LocalStreamId, "Вы");
        if (_voiceChannelId.HasValue)
        {
            foreach (var user in _chatService.GetVoiceRoster(_voiceChannelId.Value))
                if (user != _voipService.Username)
                    EnsureAvatarTile(StreamKey(user, VoipService.KindCamera), user);
        }
    }

    private static string StreamKey(string sender, int kind) => $"{sender}:{kind}";

    private void EnsureAvatarTile(string streamId, string label)
    {
        var tile = GetOrCreateTile(streamId, label);
        tile.Stopped = true;
        tile.ShowAvatar();
    }

    private void OnRemoteCallEnded() => MainThread.BeginInvokeOnMainThread(() =>
    {
        _voipService.Stop();
        EndCall();
    });

    private void OnRemoteCallDeclined() => MainThread.BeginInvokeOnMainThread(() =>
    {
        _soundService.StopLooping();
        _voipService.Stop();
        EndCall();
    });

    private void OnCallAnswered(CallAnswer answer) => MainThread.BeginInvokeOnMainThread(() =>
    {
        _soundService.StopLooping();
        _chatService.CallAnswered -= OnCallAnswered;
        _voipService.Start(_peerUsername);
    });

    private void OnVoiceChannelStateChanged(int channelId, List<string> users) =>
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_disposed || channelId != _voiceChannelId) return;
            var present = users.ToHashSet();

            // Play a soft chime when others join or leave (skip our own entry and
            // the very first roster snapshot, so we don't blast a sound on open).
            if (_knownVoiceUsers != null)
            {
                foreach (var u in present)
                    if (u != _voipService.Username && !_knownVoiceUsers.Contains(u))
                        _ = _soundService.PlayJoinAsync();
                foreach (var u in _knownVoiceUsers)
                    if (u != _voipService.Username && !present.Contains(u))
                        _ = _soundService.PlayLeaveAsync();
            }
            _knownVoiceUsers = present;

            foreach (var user in users)
                if (user != _voipService.Username &&
                    !_tiles.ContainsKey(StreamKey(user, VoipService.KindCamera)))
                    EnsureAvatarTile(StreamKey(user, VoipService.KindCamera), user);

            var gone = _tiles.Keys
                .Where(id => id != LocalStreamId && !present.Contains(SenderOf(id)))
                .ToList();
            foreach (var id in gone) RemoveTile(id);
        });

    // Last seen voice roster, for join/leave sound diffing. Null until first state.
    private HashSet<string>? _knownVoiceUsers;

    private static string SenderOf(string streamId)
    {
        int sep = streamId.LastIndexOf(':');
        return sep > 0 ? streamId[..sep] : streamId;
    }

    private void OnSpeakingChanged(string who, bool speaking) =>
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_disposed) return;
            // Local speaking lights the "local" tile; remote speaking lights that
            // sender's camera tile.
            var id = who == _voipService.Username ? LocalStreamId : StreamKey(who, VoipService.KindCamera);
            if (_tiles.TryGetValue(id, out var tile)) tile.SetSpeaking(speaking);
        });

    // --- Remote frames ---

    private void OnRemoteFrame(string streamId, string sender, int kind, byte[] data, int width, int height)
    {
        if (_disposed) return;

        byte[] displayData = width > 0 && height > 0
            ? ConvertBgrToBmp(data, width, height)
            : data;

        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_disposed) return;
            var tile = GetOrCreateTile(streamId, TileLabel(sender, kind));
            tile.LastFrame = DateTime.UtcNow;
            tile.Stopped = false;

            var now = DateTime.UtcNow;
            if ((now - tile.LastRender).TotalMilliseconds < 33) return;
            tile.LastRender = now;
            try
            {
                tile.Image.Source = ImageSource.FromStream(() => new MemoryStream(displayData));
                tile.ShowVideo();
            }
            catch { }
        });
    }

    private void OnRemoteStreamRemoved(string streamId) =>
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (streamId.EndsWith(":" + VoipService.KindCamera))
            {
                if (_tiles.TryGetValue(streamId, out var tile))
                {
                    tile.Stopped = true;
                    tile.ShowAvatar();
                }
            }
            else
            {
                RemoveTile(streamId);
            }
        });

    private void OnLocalFrame(byte[] bgr, int width, int height)
    {
        if (_disposed) return;
        var bmp = ConvertBgrToBmp(bgr, width, height);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_disposed) return;
            if (!_voipService.IsVideoActive) return;
            var tile = GetOrCreateTile(LocalStreamId, "Вы");
            tile.LastFrame = DateTime.UtcNow;
            try
            {
                tile.Image.Source = ImageSource.FromStream(() => new MemoryStream(bmp));
                tile.ShowVideo();
            }
            catch { }
        });
    }

    private static string TileLabel(string sender, int kind) =>
        kind == VoipService.KindScreen ? $"{sender} (экран)" : sender;

    private void OnLocalScreenFrame(byte[] bgra, int width, int height)
    {
        if (_disposed) return;
        var bmp = ConvertBgraToBmp(bgra, width, height);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_disposed || !_voipService.IsScreenSharing) return;
            var tile = GetOrCreateTile(LocalScreenStreamId, "Вы (экран)");
            tile.LastFrame = DateTime.UtcNow;
            tile.Stopped = false;
            var now = DateTime.UtcNow;
            if ((now - tile.LastRender).TotalMilliseconds < 33) return;
            tile.LastRender = now;
            try
            {
                tile.Image.Source = ImageSource.FromStream(() => new MemoryStream(bmp));
                tile.ShowVideo();
            }
            catch { }
        });
    }

    // --- Tile management ---

    private VideoTile GetOrCreateTile(string streamId, string label)
    {
        if (_tiles.TryGetValue(streamId, out var existing))
        {
            existing.SetLabel(label);
            return existing;
        }

        var tile = new VideoTile(label);
        tile.Tapped += OnTileTapped;
        _tiles[streamId] = tile;
        VideoGrid.Children.Add(tile.Root);
        ReflowGrid();
        return tile;
    }

    private string StreamIdOf(VideoTile tile) =>
        _tiles.FirstOrDefault(kv => kv.Value == tile).Key;

    private void OnTileTapped(VideoTile tile)
    {
        var id = StreamIdOf(tile);
        if (id == null) return;
        _focusedStreamId = _focusedStreamId == id ? null : id;
        ReflowGrid();
    }

    private void RemoveTile(string streamId)
    {
        if (!_tiles.TryGetValue(streamId, out var tile)) return;
        tile.Tapped -= OnTileTapped;
        _tiles.Remove(streamId);
        VideoGrid.Children.Remove(tile.Root);
        if (_focusedStreamId == streamId) _focusedStreamId = null;
        ReflowGrid();
    }

    private void ReflowGrid()
    {
        VideoGrid.RowDefinitions.Clear();
        VideoGrid.ColumnDefinitions.Clear();

        if (_focusedStreamId != null && _tiles.ContainsKey(_focusedStreamId))
        {
            VideoGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            VideoGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            foreach (var (id, tile) in _tiles)
            {
                bool focused = id == _focusedStreamId;
                tile.Root.IsVisible = focused;
                if (focused) { Grid.SetColumn(tile.Root, 0); Grid.SetRow(tile.Root, 0); }
            }
            return;
        }

        int n = _tiles.Count;
        if (n == 0) return;

        int cols = (int)Math.Ceiling(Math.Sqrt(n));
        int rows = (int)Math.Ceiling(n / (double)cols);

        for (int c = 0; c < cols; c++)
            VideoGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        for (int r = 0; r < rows; r++)
            VideoGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star));

        int i = 0;
        foreach (var tile in _tiles.Values)
        {
            tile.Root.IsVisible = true;
            Grid.SetColumn(tile.Root, i % cols);
            Grid.SetRow(tile.Root, i / cols);
            i++;
        }
    }

    private void StartReaper()
    {
        _reaperTimer = Dispatcher.CreateTimer();
        _reaperTimer.Interval = TimeSpan.FromSeconds(2);
        _reaperTimer.Tick += (_, _) =>
        {
            var cutoff = DateTime.UtcNow.AddSeconds(-6);
            var stale = _tiles
                .Where(kv => kv.Key != LocalStreamId && !kv.Value.Stopped && kv.Value.LastFrame < cutoff)
                .Select(kv => kv.Key).ToList();
            foreach (var id in stale) RemoveTile(id);
        };
        _reaperTimer.Start();
    }

    private static byte[] ConvertBgrToBmp(byte[] bgr, int width, int height)
    {
        int rowSize = ((width * 3 + 3) / 4) * 4;
        int imageSize = rowSize * height;
        int fileSize = 54 + imageSize;

        var bmp = new byte[fileSize];
        bmp[0] = 0x42; bmp[1] = 0x4D;
        BitConverter.GetBytes(fileSize).CopyTo(bmp, 2);
        BitConverter.GetBytes(54).CopyTo(bmp, 10);
        BitConverter.GetBytes(40).CopyTo(bmp, 14);
        BitConverter.GetBytes(width).CopyTo(bmp, 18);
        BitConverter.GetBytes(-height).CopyTo(bmp, 22);
        bmp[26] = 1;
        bmp[28] = 24;
        BitConverter.GetBytes(imageSize).CopyTo(bmp, 34);

        int srcIdx = 0;
        int dstIdx = 54;
        int rowBytes = width * 3;
        for (int y = 0; y < height; y++)
        {
            int copy = Math.Min(rowBytes, bgr.Length - srcIdx);
            if (copy > 0) Buffer.BlockCopy(bgr, srcIdx, bmp, dstIdx, copy);
            srcIdx += rowBytes;
            dstIdx += rowSize;
        }
        return bmp;
    }

    private static byte[] ConvertBgraToBmp(byte[] bgra, int width, int height)
    {
        int rowSize = width * 4;
        int imageSize = rowSize * height;
        int fileSize = 54 + imageSize;

        var bmp = new byte[fileSize];
        bmp[0] = 0x42; bmp[1] = 0x4D;
        BitConverter.GetBytes(fileSize).CopyTo(bmp, 2);
        BitConverter.GetBytes(54).CopyTo(bmp, 10);
        BitConverter.GetBytes(40).CopyTo(bmp, 14);
        BitConverter.GetBytes(width).CopyTo(bmp, 18);
        BitConverter.GetBytes(-height).CopyTo(bmp, 22);
        bmp[26] = 1;
        bmp[28] = 32;
        BitConverter.GetBytes(imageSize).CopyTo(bmp, 34);
        Buffer.BlockCopy(bgra, 0, bmp, 54, Math.Min(imageSize, bgra.Length));
        return bmp;
    }

    private void OnConnected()
    {
        StatusLabel.Text = "На связи";
        TimerLabel.IsVisible = true;
        _callStart = DateTime.Now;

        _timer = Dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += (s, e) => TimerLabel.Text = (DateTime.Now - _callStart).ToString(@"mm\:ss");
        _timer.Start();

        StartReaper();
    }

    // --- Controls ---

    private async void OnMuteClicked(object? sender, EventArgs e)
    {
        _voipService.ToggleMute();
        if (_voipService.IsMuted)
        {
            MuteBtn.TextColor = Color.FromArgb("#ED4245");
            MuteSlash.IsVisible = true;
            MuteLabel.Text = "Микрофон выкл";
        }
        else
        {
            MuteBtn.TextColor = Colors.White;
            MuteSlash.IsVisible = false;
            MuteLabel.Text = "Микрофон вкл";
        }
        await Pulse(MuteBtn);
    }

    private static async Task Pulse(VisualElement v)
    {
        await v.ScaleTo(0.82, 70, Easing.CubicOut);
        await v.ScaleTo(1.0, 110, Easing.SpringOut);
    }

    private async void OnVideoClicked(object? sender, EventArgs e)
    {
        _voipService.ToggleVideo();
        if (_voipService.IsVideoActive)
        {
            VideoBtn.BackgroundColor = Color.FromArgb("#E94560");
            VideoLabel.Text = "Камера вкл";
        }
        else
        {
            VideoBtn.BackgroundColor = Color.FromArgb("#16213E");
            VideoLabel.Text = "Камера выкл";
            if (_tiles.TryGetValue(LocalStreamId, out var localTile))
            {
                localTile.Stopped = true;
                localTile.ShowAvatar();
            }
        }
        await Pulse(VideoBtn);
    }

    // ContentView has no DisplayActionSheet/Navigation of its own; route through
    // the page that currently hosts this view.
    private Page? HostPage =>
        Application.Current?.Windows
            .Select(w => w.Page)
            .FirstOrDefault(p => p != null);

    private async void OnScreenShareClicked(object? sender, EventArgs e)
    {
        var page = HostPage;
        if (page == null) return;

        if (_voipService.IsScreenSharing)
        {
            _voipService.StopScreenShare();
            ScreenShareBtn.BackgroundColor = Color.FromArgb("#16213E");
            ScreenShareLabel.Text = "Экран";
            RemoveTile(LocalScreenStreamId);
        }
        else
        {
            var resolution = await page.DisplayActionSheet("Разрешение", "Отмена", null, "720p", "1080p", "1440p", "Оригинал");
            if (resolution == null || resolution == "Отмена") return;

            var fpsChoice = await page.DisplayActionSheet("FPS", "Отмена", null, "60", "30", "15");
            if (fpsChoice == null || fpsChoice == "Отмена") return;

            int maxWidth = 1280, maxHeight = 720;
            switch (resolution)
            {
                case "1080p": maxWidth = 1920; maxHeight = 1080; break;
                case "1440p": maxWidth = 2560; maxHeight = 1440; break;
                case "Оригинал": maxWidth = 0; maxHeight = 0; break;
            }
            int fps = int.Parse(fpsChoice);

            var hwnd = GetWindowHandle();
            var started = await _voipService.StartScreenShareAsync(hwnd, maxWidth, maxHeight, fps);
            if (started)
            {
                ScreenShareBtn.BackgroundColor = Color.FromArgb("#E94560");
                ScreenShareLabel.Text = "Экран вкл";
            }
        }
    }

    private async void OnSettingsClicked(object? sender, EventArgs e)
    {
        try
        {
            var page = HostPage;
            if (page != null)
                await page.Navigation.PushModalAsync(new DeviceSettingsPage(MediaDeviceService.Shared, _voipService));
        }
        catch (Exception ex)
        {
            AppLogger.Log("CallView.OnSettingsClicked", ex);
        }
    }

    private void OnPopOutClicked(object? sender, EventArgs e) => PopOutRequested?.Invoke();

    private bool _isFullscreen;

    // "Fullscreen" here means: enlarge the screen-share (or first remote) tile so it
    // fills the call view, NOT put the whole OS window into fullscreen. The window
    // chrome and call controls stay visible; only the demonstration tile is focused.
    private void OnFullscreenClicked(object? sender, EventArgs e)
    {
        _isFullscreen = !_isFullscreen;
        FullscreenLabel.Text = _isFullscreen ? "Свернуть" : "Во весь экран";

        if (_isFullscreen)
        {
            // Prefer a screen-share tile; fall back to the first non-local tile.
            var target = _tiles.Keys.FirstOrDefault(k => k.EndsWith(":" + VoipService.KindScreen))
                         ?? _tiles.Keys.FirstOrDefault(k => k != LocalStreamId && k != LocalScreenStreamId)
                         ?? _tiles.Keys.FirstOrDefault();
            _focusedStreamId = target;
        }
        else
        {
            _focusedStreamId = null;
        }
        ReflowGrid();
    }

    private async void OnHangupClicked(object? sender, EventArgs e) => await HangUpAsync();

    // Full teardown: stop media, leave the voice channel / signal the peer, then
    // tear down subscriptions. Safe to call from the host when switching channels.
    public async Task HangUpAsync()
    {
        _voipService.Stop();
        if (_voiceChannelId.HasValue)
            await _chatService.LeaveVoiceChannelAsync(_voiceChannelId.Value);
        else
        {
            await _chatService.EndCallAsync(_peerUsername);
            await _chatService.EndVoipCallAsync();
        }
        EndCall();
    }

    private static nint GetWindowHandle()
    {
#if WINDOWS
        try
        {
            var windows = Application.Current?.Windows;
            if (windows != null)
            {
                for (int i = windows.Count - 1; i >= 0; i--)
                {
                    if (windows[i].Handler?.PlatformView is Microsoft.UI.Xaml.Window win)
                        return WinRT.Interop.WindowNative.GetWindowHandle(win);
                }
            }
        }
        catch { }
        return System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
#else
        return 0;
#endif
    }

    // Tear down event subscriptions and notify the host. Idempotent.
    public void EndCall()
    {
        if (_disposed) return;
        _disposed = true;
        _timer?.Stop();
        _reaperTimer?.Stop();

        _chatService.CallEnded -= OnRemoteCallEnded;
        _chatService.CallDeclined -= OnRemoteCallDeclined;
        _chatService.CallAnswered -= OnCallAnswered;
        _chatService.VoiceChannelStateChanged -= OnVoiceChannelStateChanged;
        _voipService.OnRemoteVideoFrame -= OnRemoteFrame;
        _voipService.OnRemoteStreamRemoved -= OnRemoteStreamRemoved;
        _voipService.OnLocalVideoFrame -= OnLocalFrame;
        _voipService.OnLocalScreenFrame -= OnLocalScreenFrame;
        _voipService.OnSpeakingChanged -= OnSpeakingChanged;

        CallEnded?.Invoke();
    }
}
