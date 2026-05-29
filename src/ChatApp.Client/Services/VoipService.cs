using System.Collections.Concurrent;
using System.Net.WebSockets;
using Concentus;
using Concentus.Enums;
using NAudio.Wave;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;
using System.Drawing;
using System.Drawing.Imaging;
using DrawingImageFormat = System.Drawing.Imaging.ImageFormat;

namespace ChatApp.Client.Services;

public class VoipService : IDisposable
{
    private readonly ChatService _chatService;
    private WaveInEvent? _waveIn;
    private WaveOutEvent? _waveOut;
    private BufferedWaveProvider? _playBuffer;
    private IOpusEncoder? _encoder;
    private IOpusDecoder? _decoder;
    private bool _muted;
    private bool _running;

    // Video
    private HardwareEncoder? _videoEncoder;
    private HardwareDecoder? _videoDecoder;
    private SIPSorceryMedia.Windows.WindowsVideoEndPoint? _cameraEndPoint;
    private bool _videoActive;
    private DateTime _lastVideoSend;

    // Screen share
    private ScreenCaptureService? _screenCapture;
    private HardwareEncoder? _screenEncoder;
    private bool _screenSharing;
    private DateTime _lastScreenSend;

    // Media WebSocket (binary, no SignalR overhead)
    private ClientWebSocket? _mediaWs;
    private string? _mediaServerUrl;
    private string? _username;

    // Reusable encoding buffers
    private Bitmap? _cameraBmp;
    private Bitmap? _screenBmp;
    private MemoryStream _jpegStream = new();
    private ImageCodecInfo? _jpegCodec;
    private EncoderParameters? _encoderParams;
    private int _lastScreenWidth;
    private int _lastScreenHeight;

    private const int SampleRate = 16000;
    private const int Channels = 1;
    private const int FrameMs = 20;
    private const int FrameSamples = SampleRate * FrameMs / 1000;
    private const int KeyFrameEvery = 30;

    // Adaptive FPS + backpressure
    private int _currentVideoFps = 15;
    private int _jpegQuality = 60;
    private int _slowSendCount;
    private int _fastSendCount;
    private volatile bool _videoSending;
    private volatile bool _screenSending;

    public bool IsMuted => _muted;
    public bool IsVideoActive => _videoActive;
    public bool IsScreenSharing => _screenSharing;
    public event Action? OnCallConnected;
    public event Action? OnCallEnded;
    public event Action<byte[], int, int>? OnRemoteVideoFrame;
    public event Action<byte[], int, int>? OnLocalVideoFrame;

    public int AudioInputDeviceIndex { get; set; } = -1;
    public int AudioOutputDeviceIndex { get; set; } = -1;

    public VoipService(ChatService chatService, string serverUrl, string username)
    {
        _chatService = chatService;
        _username = username;
        // Convert http(s) to ws(s)
        _mediaServerUrl = serverUrl.Replace("https://", "wss://").Replace("http://", "ws://").TrimEnd('/') + "/media?user=" + Uri.EscapeDataString(username);
    }

    public void Start(string peerUsername)
    {
        _encoder = OpusCodecFactory.CreateEncoder(SampleRate, Channels, OpusApplication.OPUS_APPLICATION_VOIP);
        _decoder = OpusCodecFactory.CreateDecoder(SampleRate, Channels);

        _playBuffer = new BufferedWaveProvider(new WaveFormat(SampleRate, 16, Channels))
        {
            BufferDuration = TimeSpan.FromSeconds(2),
            DiscardOnBufferOverflow = true
        };

        _waveOut = new WaveOutEvent
        {
            DeviceNumber = AudioOutputDeviceIndex >= 0 ? AudioOutputDeviceIndex : -1
        };
        _waveOut.Init(_playBuffer);
        _waveOut.Play();

        _waveIn = new WaveInEvent
        {
            DeviceNumber = AudioInputDeviceIndex >= 0 ? AudioInputDeviceIndex : 0,
            WaveFormat = new WaveFormat(SampleRate, 16, Channels),
            BufferMilliseconds = FrameMs
        };
        _waveIn.DataAvailable += OnMicData;
        _waveIn.StartRecording();

        _chatService.AudioDataReceived += OnAudioReceived;
        _running = true;

        // Init H.264 decoder
        try
        {
            _videoDecoder = new HardwareDecoder();
            if (!_videoDecoder.Initialize())
            {
                _videoDecoder = null;
                AppLogger.Log("[Voip] H.264 decoder init failed, using JPEG fallback");
            }
            else
            {
                AppLogger.Log("[Voip] H.264 decoder ready");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("Voip.DecoderInit", ex);
            _videoDecoder = null;
        }

        _ = ConnectMediaWebSocketAsync();

        AppLogger.Log("[Voip] Started");
        OnCallConnected?.Invoke();
    }

    private async Task ConnectMediaWebSocketAsync()
    {
        try
        {
            _mediaWs = new ClientWebSocket();
            await _mediaWs.ConnectAsync(new Uri(_mediaServerUrl!), CancellationToken.None);
            AppLogger.Log("[Voip] Media WebSocket connected");
            _ = ReceiveMediaLoopAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Voip.ConnectMediaWs", ex);
        }
    }

    private async Task ReceiveMediaLoopAsync()
    {
        var buffer = new byte[2 * 1024 * 1024];
        try
        {
            while (_running && _mediaWs?.State == WebSocketState.Open)
            {
                var result = await _mediaWs.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close) break;
                if (result.Count <= 1) continue;

                if (_videoDecoder != null)
                {
                    // H.264 mode: first byte is type, rest is H.264 data
                    var h264 = new byte[result.Count - 1];
                    Array.Copy(buffer, 1, h264, 0, h264.Length);

                    var bgr = _videoDecoder.Decode(h264, out int w, out int h);
                    if (bgr != null && w > 0 && h > 0)
                        OnRemoteVideoFrame?.Invoke(bgr, w, h);
                }
                else
                {
                    // JPEG fallback
                    var data = new byte[result.Count];
                    Array.Copy(buffer, data, result.Count);
                    OnRemoteVideoFrame?.Invoke(data, 0, 0);
                }
            }
        }
        catch { }
    }

    private void OnMicData(object? sender, WaveInEventArgs e)
    {
        if (_muted || !_running || _encoder == null) return;

        try
        {
            var pcm = new short[e.BytesRecorded / 2];
            Buffer.BlockCopy(e.Buffer, 0, pcm, 0, e.BytesRecorded);

            var encoded = new byte[1000];
            int len = _encoder.Encode(pcm.AsSpan(), FrameSamples, encoded.AsSpan(), encoded.Length);
            if (len > 0)
            {
                var packet = new byte[len];
                Array.Copy(encoded, packet, len);
                _ = _chatService.SendAudioAsync(packet);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("Voip.OnMicData", ex);
        }
    }

    private void OnAudioReceived(byte[] opusData)
    {
        if (!_running || _decoder == null || _playBuffer == null) return;

        try
        {
            var pcm = new short[FrameSamples];
            int samples = _decoder.Decode(opusData.AsSpan(), pcm.AsSpan(), FrameSamples, false);
            if (samples > 0)
            {
                var bytes = new byte[samples * 2];
                Buffer.BlockCopy(pcm, 0, bytes, 0, bytes.Length);
                _playBuffer.AddSamples(bytes, 0, bytes.Length);
            }
        }
        catch { }
    }

    public void ToggleMute()
    {
        _muted = !_muted;
    }

    public void Stop()
    {
        _running = false;
        StopVideo();
        StopScreenShare();
        _chatService.AudioDataReceived -= OnAudioReceived;

        try { _mediaWs?.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); } catch { }
        _mediaWs?.Dispose();
        _mediaWs = null;

        _waveIn?.StopRecording();
        _waveIn?.Dispose();
        _waveIn = null;

        _waveOut?.Stop();
        _waveOut?.Dispose();
        _waveOut = null;

        _playBuffer = null;
        _encoder = null;
        _decoder = null;
        _videoDecoder?.Dispose(); _videoDecoder = null;
        _videoEncoder?.Dispose(); _videoEncoder = null;
        _screenEncoder?.Dispose(); _screenEncoder = null;
        _cameraBmp?.Dispose(); _cameraBmp = null;
        _screenBmp?.Dispose(); _screenBmp = null;

        AppLogger.Log("[Voip] Stopped");
        OnCallEnded?.Invoke();
    }

    // --- Video ---

    public void StartVideo()
    {
        if (_videoActive) return;
        _currentVideoFps = 30;

        var dummyEncoder = new SIPSorceryMedia.Encoders.VpxVideoEncoder();
        _cameraEndPoint = new SIPSorceryMedia.Windows.WindowsVideoEndPoint(dummyEncoder, null, 1280, 720, 30);

        var formats = _cameraEndPoint.GetVideoSourceFormats();
        if (formats.Count > 0)
            _cameraEndPoint.SetVideoSourceFormat(formats[0]);

        _cameraEndPoint.OnVideoSourceRawSample += OnCameraFrame;
        _ = _cameraEndPoint.StartVideo();
        _videoActive = true;
        AppLogger.Log($"[Voip] Video started (H.264)");
    }

    public void StopVideo()
    {
        if (!_videoActive) return;
        _videoActive = false;
        try { _cameraEndPoint?.CloseVideo(); } catch { }
        _cameraEndPoint = null;
        _videoEncoder = null;
        AppLogger.Log("[Voip] Video stopped");
    }

    public void ToggleVideo()
    {
        if (_videoActive) StopVideo();
        else StartVideo();
    }

    private int _localFrameCount;
    private int _encodedFrameCount;

    private void OnCameraFrame(uint durationMs, int width, int height, byte[] sample, VideoPixelFormatsEnum pixelFormat)
    {
        var c = Interlocked.Increment(ref _localFrameCount);
        if (c <= 2) return; // Skip first frames (may be green/uninitialized)

        // Show local preview (every other frame to reduce UI load)
        if (c % 2 == 0)
        {
            if (pixelFormat == VideoPixelFormatsEnum.Bgr)
                OnLocalVideoFrame?.Invoke(sample, width, height);
            else if (pixelFormat == VideoPixelFormatsEnum.Bgra)
            {
                var bgr = new byte[width * height * 3];
                for (int i = 0, j = 0; i < sample.Length && j < bgr.Length; i += 4, j += 3)
                {
                    bgr[j] = sample[i]; bgr[j + 1] = sample[i + 1]; bgr[j + 2] = sample[i + 2];
                }
                OnLocalVideoFrame?.Invoke(bgr, width, height);
            }
        }

        // Encode and send
        if (!_videoActive) return;
        if (pixelFormat != VideoPixelFormatsEnum.Bgr) return;
        if (_videoSending) return;

        var now = DateTime.UtcNow;
        int intervalMs = 1000 / _currentVideoFps;
        if ((now - _lastVideoSend).TotalMilliseconds < intervalMs) return;
        _lastVideoSend = now;

        try
        {
            var ec = Interlocked.Increment(ref _encodedFrameCount);

            // Try H.264 encoder, fallback to JPEG
            byte[]? encoded = null;
            if (_videoEncoder == null)
            {
                try
                {
                    _videoEncoder = new HardwareEncoder { Bitrate = 8_000_000, KeyFrameInterval = 60 };
                    if (!_videoEncoder.Initialize(width, height, _currentVideoFps))
                    {
                        _videoEncoder.Dispose();
                        _videoEncoder = null;
                        AppLogger.Log("[Voip] H.264 encoder failed, using JPEG");
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Log("Voip.EncoderInit", ex);
                    _videoEncoder?.Dispose();
                    _videoEncoder = null;
                }
            }

            if (_videoEncoder != null)
                encoded = _videoEncoder.EncodeBgr(sample, width, height);

            // Fallback to JPEG if H.264 failed
            if (encoded == null || encoded.Length <= 1)
                encoded = EncodeBgrToJpeg(sample, width, height, _jpegQuality);

            if (encoded != null && encoded.Length > 1)
            {
                _videoSending = true;
                _ = SendMediaAsync(encoded).ContinueWith(t =>
                {
                    _videoSending = false;
                    AdaptBitrate(now);
                });

                if (ec <= 3 || ec % 200 == 0)
                    AppLogger.Log($"[Voip] Video #{ec} size={encoded.Length} fps={_currentVideoFps}");
            }
        }
        catch { }
    }

    private void AdaptBitrate(DateTime sendStart)
    {
        var elapsed = (DateTime.UtcNow - sendStart).TotalMilliseconds;
        if (elapsed > 100)
        {
            _slowSendCount++;
            _fastSendCount = 0;
            if (_slowSendCount >= 3)
            {
                _jpegQuality = Math.Max(20, _jpegQuality - 5);
                _currentVideoFps = Math.Max(5, _currentVideoFps - 2);
                _slowSendCount = 0;
            }
        }
        else if (elapsed < 40)
        {
            _fastSendCount++;
            _slowSendCount = 0;
            if (_fastSendCount >= 10)
            {
                _jpegQuality = Math.Min(80, _jpegQuality + 3);
                _currentVideoFps = Math.Min(30, _currentVideoFps + 1);
                _fastSendCount = 0;
            }
        }
    }

    private void OnCameraEncoded(uint durationRtp, byte[] encoded)
    {
    }

    // --- Screen Share ---

    private int _screenMaxWidth = 1280;
    private int _screenMaxHeight = 720;
    private int _screenFps = 30;

    public async Task<bool> StartScreenShareAsync(nint hwnd, int maxWidth = 1280, int maxHeight = 720, int fps = 30)
    {
        if (_screenSharing) return true;
        _screenMaxWidth = maxWidth;
        _screenMaxHeight = maxHeight;
        _screenFps = fps;
        _screenCapture = new ScreenCaptureService();

        _screenCapture.OnFrameCaptured += OnScreenFrame;
        var started = await _screenCapture.StartCaptureAsync(hwnd);
        if (started)
        {
            _screenSharing = true;
            AppLogger.Log("[Voip] Screen share started");
        }
        else
        {
            _screenCapture.Dispose();
            _screenCapture = null;
            _screenEncoder = null;
        }
        return started;
    }

    public void StopScreenShare()
    {
        if (!_screenSharing) return;
        _screenSharing = false;
        try { _screenCapture?.StopCapture(); } catch { }
        try { _screenCapture?.Dispose(); } catch { }
        _screenCapture = null;
        _screenEncoder = null;
        AppLogger.Log("[Voip] Screen share stopped");
    }

    private int _screenFrameCount;

    private void OnScreenFrame(byte[] bgra, int width, int height)
    {
        if (!_screenSharing) return;
        if (width < 128 || height < 128) return; // Too small for H.264
        var now = DateTime.UtcNow;
        int intervalMs = 1000 / _screenFps;
        if ((now - _lastScreenSend).TotalMilliseconds < intervalMs) return;
        _lastScreenSend = now;

        try
        {
            int encWidth = width;
            int encHeight = height;

            // Always cap at 1080p for encoding - receiver can't handle 4K decode fast enough
            int maxW = _screenMaxWidth > 0 ? Math.Min(_screenMaxWidth, 1920) : 1920;
            int maxH = _screenMaxHeight > 0 ? Math.Min(_screenMaxHeight, 1080) : 1080;

            if (width > maxW || height > maxH)
            {
                float scale = Math.Min((float)maxW / width, (float)maxH / height);
                encWidth = (int)(width * scale);
                encHeight = (int)(height * scale);
                encWidth -= encWidth % 2;
                encHeight -= encHeight % 2;
                bgra = ScaleBgra(bgra, width, height, encWidth, encHeight);
            }
            else
            {
                // Ensure even dimensions
                encWidth -= encWidth % 2;
                encHeight -= encHeight % 2;
                if (encWidth != width || encHeight != height)
                    bgra = ScaleBgra(bgra, width, height, encWidth, encHeight);
            }

            var c = Interlocked.Increment(ref _screenFrameCount);
            if (c <= 3 || c % 50 == 0)
                AppLogger.Log($"[Voip] ScreenEncode #{c} {encWidth}x{encHeight}");

            // Try H.264, fallback to JPEG
            byte[]? encoded = null;
            if (_screenEncoder == null)
            {
                try
                {
                    int bitrate = encWidth >= 1900 ? 15_000_000 : encWidth >= 1200 ? 10_000_000 : 6_000_000;
                    _screenEncoder = new HardwareEncoder { Bitrate = bitrate, KeyFrameInterval = 120 };
                    if (!_screenEncoder.Initialize(encWidth, encHeight, _screenFps))
                    {
                        _screenEncoder.Dispose();
                        _screenEncoder = null;
                    }
                }
                catch
                {
                    _screenEncoder?.Dispose();
                    _screenEncoder = null;
                }
            }

            if (_screenEncoder != null)
                encoded = _screenEncoder.EncodeBgra(bgra, encWidth, encHeight);

            if (encoded == null || encoded.Length <= 1)
                encoded = EncodeBgraToJpeg(bgra, encWidth, encHeight, 25);

            if (encoded != null && encoded.Length > 1)
            {
                if (c <= 3 || c % 50 == 0)
                    AppLogger.Log($"[Voip] ScreenSend #{c} size={encoded.Length}");
                _screenSending = true;
                _ = SendMediaAsync(encoded).ContinueWith(_ => _screenSending = false);
            }
        }
        catch (Exception ex)
        {
            if (_screenFrameCount <= 5)
                AppLogger.Log("Voip.OnScreenFrame", ex);
        }
    }

    private async Task SendMediaAsync(byte[] data)
    {
        if (_mediaWs?.State == WebSocketState.Open)
        {
            await _mediaWs.SendAsync(data, WebSocketMessageType.Binary, true, CancellationToken.None);
        }
    }

    private void OnVideoReceived(byte[] jpegData)
    {
        if (!_running) return;
        OnRemoteVideoFrame?.Invoke(jpegData, 0, 0);
    }

    private void OnScreenReceived(byte[] jpegData)
    {
        if (!_running) return;
        OnRemoteVideoFrame?.Invoke(jpegData, 0, 0);
    }

    private static byte[] ScaleBgra(byte[] src, int srcW, int srcH, int dstW, int dstH)
    {
        var dst = new byte[dstW * dstH * 4];
        float xRatio = (float)srcW / dstW;
        float yRatio = (float)srcH / dstH;
        for (int y = 0; y < dstH; y++)
        {
            int srcY = (int)(y * yRatio);
            for (int x = 0; x < dstW; x++)
            {
                int srcX = (int)(x * xRatio);
                int si = (srcY * srcW + srcX) * 4;
                int di = (y * dstW + x) * 4;
                dst[di] = src[si]; dst[di + 1] = src[si + 1];
                dst[di + 2] = src[si + 2]; dst[di + 3] = src[si + 3];
            }
        }
        return dst;
    }

    private byte[]? EncodeBgrToJpeg(byte[] bgr, int width, int height, int quality)
    {
        try
        {
            if (_cameraBmp == null || _cameraBmp.Width != width || _cameraBmp.Height != height)
            {
                _cameraBmp?.Dispose();
                _cameraBmp = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            }
            var bmpData = _cameraBmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            int stride = bmpData.Stride;
            int rowBytes = width * 3;
            for (int y = 0; y < height; y++)
                System.Runtime.InteropServices.Marshal.Copy(bgr, y * rowBytes, bmpData.Scan0 + y * stride, rowBytes);
            _cameraBmp.UnlockBits(bmpData);

            _jpegStream.SetLength(0);
            EnsureJpegCodec(quality);
            _cameraBmp.Save(_jpegStream, _jpegCodec!, _encoderParams!);
            return _jpegStream.ToArray();
        }
        catch { return null; }
    }

    private byte[]? EncodeBgraToJpeg(byte[] bgra, int width, int height, int quality)
    {
        try
        {
            if (_screenBmp == null || _screenBmp.Width != width || _screenBmp.Height != height)
            {
                _screenBmp?.Dispose();
                _screenBmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            }
            var bmpData = _screenBmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            int stride = bmpData.Stride;
            int rowBytes = width * 4;
            for (int y = 0; y < height; y++)
                System.Runtime.InteropServices.Marshal.Copy(bgra, y * rowBytes, bmpData.Scan0 + y * stride, rowBytes);
            _screenBmp.UnlockBits(bmpData);

            _jpegStream.SetLength(0);
            EnsureJpegCodec(quality);
            _screenBmp.Save(_jpegStream, _jpegCodec!, _encoderParams!);
            return _jpegStream.ToArray();
        }
        catch { return null; }
    }

    private void EnsureJpegCodec(int quality)
    {
        if (_jpegCodec == null)
            _jpegCodec = ImageCodecInfo.GetImageEncoders().First(e => e.FormatID == DrawingImageFormat.Jpeg.Guid);
        _encoderParams ??= new EncoderParameters(1);
        _encoderParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
    }

    public void Dispose() => Stop();
}
