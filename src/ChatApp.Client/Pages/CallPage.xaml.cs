using ChatApp.Client.Services;
using ChatApp.Shared.Models;

namespace ChatApp.Client.Pages;

public partial class CallPage : ContentPage
{
    private readonly ChatService _chatService;
    private readonly VoipService _voipService;
    private readonly SoundService _soundService;
    private readonly string _peerUsername;
    private DateTime _callStart;
    private IDispatcherTimer? _timer;
    private DateTime _lastRemoteRender;
    private bool _disposed;

    public CallPage(ChatService chatService, VoipService voipService, SoundService soundService, string peerUsername, bool calling = false)
    {
        InitializeComponent();
        _chatService = chatService;
        _voipService = voipService;
        _soundService = soundService;
        _peerUsername = peerUsername;

        PeerLabel.Text = peerUsername;
        CenterAvatar.Text = peerUsername.Length >= 2
            ? peerUsername[..2].ToUpper()
            : peerUsername.ToUpper();

        VideoPanel.IsVisible = true;
        ScreenSharePanel.IsVisible = true;

        _chatService.CallEnded += () =>
            MainThread.BeginInvokeOnMainThread(() =>
            {
                _voipService.Stop();
                EndAndGoBack();
            });

        _chatService.CallDeclined += () =>
            MainThread.BeginInvokeOnMainThread(() =>
            {
                _soundService.StopLooping();
                _voipService.Stop();
                EndAndGoBack();
            });

        _voipService.OnCallConnected += () =>
            MainThread.BeginInvokeOnMainThread(OnConnected);

        _voipService.OnRemoteVideoFrame += OnRemoteFrame;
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

    private void OnCallAnswered(CallAnswer answer)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            _soundService.StopLooping();
            _chatService.CallAnswered -= OnCallAnswered;
            _voipService.Start(_peerUsername);
        });
    }

    private byte[]? _remoteBmpBuffer;
    private int _remoteBmpWidth;
    private int _remoteBmpHeight;

    private void OnRemoteFrame(byte[] data, int width, int height)
    {
        if (_disposed) return;
        var now = DateTime.UtcNow;
        if ((now - _lastRemoteRender).TotalMilliseconds < 33) return;
        _lastRemoteRender = now;

        byte[] displayData;
        if (width > 0 && height > 0)
        {
            displayData = ConvertBgrToBmpFast(data, width, height);
        }
        else
        {
            displayData = data;
        }

        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_disposed) return;
            try
            {
                RemoteVideoImage.Source = ImageSource.FromStream(() => new MemoryStream(displayData));
                RemoteVideoImage.IsVisible = true;
                AvatarFrame.IsVisible = false;
            }
            catch { }
        });
    }

    private byte[] ConvertBgrToBmpFast(byte[] bgr, int width, int height)
    {
        int rowSize = ((width * 3 + 3) / 4) * 4;
        int imageSize = rowSize * height;
        int fileSize = 54 + imageSize;

        // Reuse buffer if same size
        if (_remoteBmpBuffer == null || _remoteBmpWidth != width || _remoteBmpHeight != height)
        {
            _remoteBmpBuffer = new byte[fileSize];
            _remoteBmpWidth = width;
            _remoteBmpHeight = height;

            _remoteBmpBuffer[0] = 0x42; _remoteBmpBuffer[1] = 0x4D;
            BitConverter.GetBytes(fileSize).CopyTo(_remoteBmpBuffer, 2);
            BitConverter.GetBytes(54).CopyTo(_remoteBmpBuffer, 10);
            BitConverter.GetBytes(40).CopyTo(_remoteBmpBuffer, 14);
            BitConverter.GetBytes(width).CopyTo(_remoteBmpBuffer, 18);
            BitConverter.GetBytes(-height).CopyTo(_remoteBmpBuffer, 22);
            _remoteBmpBuffer[26] = 1;
            _remoteBmpBuffer[28] = 24;
            BitConverter.GetBytes(imageSize).CopyTo(_remoteBmpBuffer, 34);
        }

        // Copy pixel data (fast path if stride == width*3)
        if (rowSize == width * 3)
        {
            Buffer.BlockCopy(bgr, 0, _remoteBmpBuffer, 54, Math.Min(bgr.Length, imageSize));
        }
        else
        {
            int srcIdx = 0;
            int dstIdx = 54;
            int rowBytes = width * 3;
            for (int y = 0; y < height; y++)
            {
                Buffer.BlockCopy(bgr, srcIdx, _remoteBmpBuffer, dstIdx, rowBytes);
                srcIdx += rowBytes;
                dstIdx += rowSize;
            }
        }

        return _remoteBmpBuffer;
    }

    private void OnLocalFrame(byte[] rawData, int width, int height)
    {
        if (_disposed) return;

        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_disposed) return;
            try
            {
                // Local preview is BGR - convert to BMP
                var bmpData = ConvertBgrToBmp(rawData, width, height);
                LocalVideoImage.Source = ImageSource.FromStream(() => new MemoryStream(bmpData));
                LocalVideoFrame.IsVisible = true;
            }
            catch { }
        });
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
        for (int y = 0; y < height; y++)
        {
            int rowBytes = Math.Min(width * 3, bgr.Length - srcIdx);
            if (rowBytes > 0)
                Buffer.BlockCopy(bgr, srcIdx, bmp, dstIdx, rowBytes);
            srcIdx += width * 3;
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
        _timer.Tick += (s, e) =>
        {
            var elapsed = DateTime.Now - _callStart;
            TimerLabel.Text = elapsed.ToString(@"mm\:ss");
        };
        _timer.Start();
    }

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
            LocalVideoFrame.IsVisible = false;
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
            var resolution = await DisplayActionSheet(
                "Разрешение", "Отмена", null,
                "720p", "1080p", "1440p", "Оригинал");
            if (resolution == null || resolution == "Отмена") return;

            var fpsChoice = await DisplayActionSheet(
                "FPS", "Отмена", null,
                "60", "30", "15");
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
        await _chatService.EndCallAsync(_peerUsername);
        await _chatService.EndVoipCallAsync();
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
        _disposed = true;
        _timer?.Stop();

        try
        {
            var currentWindow = Application.Current?.Windows
                .FirstOrDefault(w => w.Page is NavigationPage nav && nav.CurrentPage == this);
            if (currentWindow != null && Application.Current!.Windows.Count > 1)
            {
                Application.Current.CloseWindow(currentWindow);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("CallPage.EndAndGoBack", ex);
        }
    }
}
