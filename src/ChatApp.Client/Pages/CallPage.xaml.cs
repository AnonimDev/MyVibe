using ChatApp.Client.Services;
using ChatApp.Shared.Models;

namespace ChatApp.Client.Pages;

public partial class CallPage : ContentPage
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

    // One tile per stream id ("sender:kind"); "local" is our own preview.
    private const string LocalStreamId = "local";
    private readonly Dictionary<string, VideoTile> _tiles = new();

    public CallPage(ChatService chatService, VoipService voipService, SoundService soundService,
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

        _voipService.OnCallConnected += () => MainThread.BeginInvokeOnMainThread(OnConnected);
        _voipService.OnRemoteVideoFrame += OnRemoteFrame;
        _voipService.OnRemoteStreamRemoved += OnRemoteStreamRemoved;
        _voipService.OnLocalVideoFrame += OnLocalFrame;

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
    }

    private void OnRemoteCallEnded() => MainThread.BeginInvokeOnMainThread(() =>
    {
        _voipService.Stop();
        EndAndGoBack();
    });

    private void OnRemoteCallDeclined() => MainThread.BeginInvokeOnMainThread(() =>
    {
        _soundService.StopLooping();
        _voipService.Stop();
        EndAndGoBack();
    });

    private void OnCallAnswered(CallAnswer answer) => MainThread.BeginInvokeOnMainThread(() =>
    {
        _soundService.StopLooping();
        _chatService.CallAnswered -= OnCallAnswered;
        _voipService.Start(_peerUsername);
    });

    // --- Remote frames ---

    private void OnRemoteFrame(string streamId, string sender, int kind, byte[] data, int width, int height)
    {
        if (_disposed) return;

        byte[] displayData = width > 0 && height > 0
            ? ConvertBgrToBmp(data, width, height)
            : data; // JPEG bytes display directly

        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_disposed) return;
            var tile = GetOrCreateTile(streamId, TileLabel(sender, kind));
            tile.LastFrame = DateTime.UtcNow; // liveness for the reaper

            // Throttle actual rendering to ~30 fps per tile to protect the UI thread.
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
        MainThread.BeginInvokeOnMainThread(() => RemoveTile(streamId));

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

    // --- Tile management ---

    private VideoTile GetOrCreateTile(string streamId, string label)
    {
        if (_tiles.TryGetValue(streamId, out var existing))
        {
            existing.SetLabel(label);
            return existing;
        }

        var tile = new VideoTile(label);
        _tiles[streamId] = tile;
        VideoGrid.Children.Add(tile.Root);
        ReflowGrid();
        return tile;
    }

    private void RemoveTile(string streamId)
    {
        if (!_tiles.TryGetValue(streamId, out var tile)) return;
        _tiles.Remove(streamId);
        VideoGrid.Children.Remove(tile.Root);
        ReflowGrid();
    }

    // Arrange tiles into the most square grid that fits the count.
    private void ReflowGrid()
    {
        int n = _tiles.Count;
        VideoGrid.RowDefinitions.Clear();
        VideoGrid.ColumnDefinitions.Clear();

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
            Grid.SetColumn(tile.Root, i % cols);
            Grid.SetRow(tile.Root, i / cols);
            i++;
        }
    }

    // Drop tiles that stopped sending frames (e.g. sender crashed without a
    // clean "stopped" signal). The explicit stop path handles graceful cases.
    private void StartReaper()
    {
        _reaperTimer = Dispatcher.CreateTimer();
        _reaperTimer.Interval = TimeSpan.FromSeconds(2);
        _reaperTimer.Tick += (_, _) =>
        {
            var cutoff = DateTime.UtcNow.AddSeconds(-6);
            var stale = _tiles
                .Where(kv => kv.Key != LocalStreamId && kv.Value.LastFrame < cutoff)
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

    private void OnMuteClicked(object? sender, EventArgs e)
    {
        _voipService.ToggleMute();
        if (_voipService.IsMuted)
        {
            MuteBtn.BackgroundColor = Color.FromArgb("#E94560");
            MuteLabel.Text = "Микрофон выкл";
        }
        else
        {
            MuteBtn.BackgroundColor = Color.FromArgb("#16213E");
            MuteLabel.Text = "Микрофон вкл";
        }
    }

    private void OnVideoClicked(object? sender, EventArgs e)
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
            RemoveTile(LocalStreamId);
        }
    }

    private async void OnScreenShareClicked(object? sender, EventArgs e)
    {
        if (_voipService.IsScreenSharing)
        {
            _voipService.StopScreenShare();
            ScreenShareBtn.BackgroundColor = Color.FromArgb("#16213E");
            ScreenShareLabel.Text = "Экран";
        }
        else
        {
            var resolution = await DisplayActionSheet("Разрешение", "Отмена", null, "720p", "1080p", "1440p", "Оригинал");
            if (resolution == null || resolution == "Отмена") return;

            var fpsChoice = await DisplayActionSheet("FPS", "Отмена", null, "60", "30", "15");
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

    private void OnSettingsClicked(object? sender, EventArgs e) { }

    private async void OnHangupClicked(object? sender, EventArgs e)
    {
        _voipService.Stop();
        if (_voiceChannelId.HasValue)
            await _chatService.LeaveVoiceChannelAsync(_voiceChannelId.Value);
        else
        {
            await _chatService.EndCallAsync(_peerUsername);
            await _chatService.EndVoipCallAsync();
        }
        EndAndGoBack();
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

    private void EndAndGoBack()
    {
        if (_disposed) return;
        _disposed = true;
        _timer?.Stop();
        _reaperTimer?.Stop();

        _chatService.CallEnded -= OnRemoteCallEnded;
        _chatService.CallDeclined -= OnRemoteCallDeclined;
        _chatService.CallAnswered -= OnCallAnswered;
        _voipService.OnRemoteVideoFrame -= OnRemoteFrame;
        _voipService.OnRemoteStreamRemoved -= OnRemoteStreamRemoved;
        _voipService.OnLocalVideoFrame -= OnLocalFrame;

        try
        {
            var currentWindow = Application.Current?.Windows
                .FirstOrDefault(w => w.Page is NavigationPage nav && nav.CurrentPage == this);
            if (currentWindow != null && Application.Current!.Windows.Count > 1)
                Application.Current.CloseWindow(currentWindow);
        }
        catch (Exception ex)
        {
            AppLogger.Log("CallPage.EndAndGoBack", ex);
        }
    }
}
