using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using Concentus;
using Concentus.Enums;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SIPSorceryMedia.Abstractions;
using System.Drawing;
using System.Drawing.Imaging;
using DrawingImageFormat = System.Drawing.Imaging.ImageFormat;

namespace ChatApp.Client.Services;

// Group-call media engine.
//
// Wire protocol (binary WebSocket /media):
//   client -> server:  [kind:1][type:1][payload...]
//   server -> client:  [nameLen:1][name][kind:1][type:1][payload...]
//
//   kind: 0 = camera, 1 = screen share
//   type: 0 = H.264 keyframe, 1 = H.264 delta, 2 = JPEG, 3 = stream stopped
//
// Every remote stream (sender + kind) gets its own decoder so frames from
// different participants never collapse onto a single surface. Audio is decoded
// per-sender and summed through a mixer, so simultaneous speakers don't clobber
// each other.
public class VoipService : IDisposable
{
    public const byte KindCamera = 0;
    public const byte KindScreen = 1;
    private const byte TypeKeyframe = 0;
    private const byte TypeDelta = 1;
    private const byte TypeJpeg = 2;
    private const byte TypeStopped = 3;

    private readonly ChatService _chatService;
    private WaveInEvent? _waveIn;
    private WaveOutEvent? _waveOut;
    private IOpusEncoder? _encoder;
    private bool _muted;
    private bool _running;

    // Per-sender audio decode + mix
    private MixingSampleProvider? _mixer;
    private readonly Dictionary<string, IOpusDecoder> _audioDecoders = new();
    private readonly Dictionary<string, BufferedWaveProvider> _audioBuffers = new();
    private readonly object _audioLock = new();

    // System-audio (loopback) capture, mixed into the outgoing mic stream while
    // screen sharing so e.g. a shared YouTube tab is heard by the other party.
    private WasapiLoopbackCapture? _loopbackCapture;
    private BufferedWaveProvider? _loopbackBuffer;   // raw device-format samples
    private ISampleProvider? _loopback16k;           // downmixed + resampled to call format
    private float[]? _loopbackReadBuf;
    private readonly object _loopbackLock = new();
    public bool CaptureScreenAudio { get; set; } = true;
    // Modest boost so shared media is audible without clipping. (Summing stereo at
    // full volume + a 2x gain previously caused clipping that sounded "doubled".)
    private const float LoopbackGain = 1.3f;
    private long _loopbackBytesIn;

    // Per-(sender:kind) video decoders
    private readonly ConcurrentDictionary<string, HardwareDecoder?> _videoDecoders = new();

    // Video
    private HardwareEncoder? _videoEncoder;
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
    // ClientWebSocket.SendAsync is not safe to call concurrently. Camera frames,
    // screen frames and stop signals all share one socket, so serialize sends —
    // otherwise overlapping sends throw and a "stream stopped" signal can be lost,
    // leaving a frozen last frame on the receiver.
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private string? _mediaServerUrl;
    private string? _username;

    // Reusable encoding buffers
    private Bitmap? _cameraBmp;
    private Bitmap? _screenBmp;
    private MemoryStream _jpegStream = new();
    private ImageCodecInfo? _jpegCodec;
    private EncoderParameters? _encoderParams;

    private const int SampleRate = 16000;
    private const int Channels = 1;
    private const int FrameMs = 20;
    private const int FrameSamples = SampleRate * FrameMs / 1000;

    // Adaptive FPS + backpressure
    private int _currentVideoFps = 15;
    private int _jpegQuality = 60;
    private int _slowSendCount;
    private int _fastSendCount;
    private volatile bool _videoSending;
    private volatile bool _screenSending;

    public string Username => _username ?? "";
    public bool IsMuted => _muted;
    public bool IsVideoActive => _videoActive;
    public bool IsScreenSharing => _screenSharing;
    public event Action? OnCallConnected;
    public event Action? OnCallEnded;

    // streamId = "sender:kind"; data is BGR (w,h>0) or JPEG (w==h==0)
    public event Action<string, string, int, byte[], int, int>? OnRemoteVideoFrame;
    public event Action<string>? OnRemoteStreamRemoved;

    // Raised when a participant's speaking state changes. The string is the sender
    // username ("" / Username for the local user); bool is whether they're speaking.
    public event Action<string, bool>? OnSpeakingChanged;
    private readonly Dictionary<string, bool> _speaking = new();
    private readonly Dictionary<string, DateTime> _lastVoiceAt = new();
    private const double SpeakingRmsThreshold = 600; // 16-bit PCM RMS
    public event Action<byte[], int, int>? OnLocalVideoFrame;
    // Local screen-share preview (BGRA). Lets the sharer see their own screen tile.
    public event Action<byte[], int, int>? OnLocalScreenFrame;

    public int AudioInputDeviceIndex { get; set; } = -1;
    public int AudioOutputDeviceIndex { get; set; } = -1;
    public string? VideoDeviceName { get; set; }

    public VoipService(ChatService chatService, string serverUrl, string username)
    {
        _chatService = chatService;
        _username = username;
        _mediaServerUrl = serverUrl.Replace("https://", "wss://").Replace("http://", "ws://").TrimEnd('/')
            + "/media?user=" + Uri.EscapeDataString(username);
    }

    private static string StreamId(string sender, int kind) => $"{sender}:{kind}";

    public void Start(string peerUsername)
    {
        _encoder = OpusCodecFactory.CreateEncoder(SampleRate, Channels, OpusApplication.OPUS_APPLICATION_VOIP);

        _mixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels))
        {
            ReadFully = true // keep playing silence so inputs are never auto-removed mid-call
        };

        _waveOut = new WaveOutEvent
        {
            DeviceNumber = AudioOutputDeviceIndex >= 0 ? AudioOutputDeviceIndex : -1
        };
        _waveOut.Init(_mixer.ToWaveProvider16());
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
        var buffer = new byte[4 * 1024 * 1024];
        try
        {
            while (_running && _mediaWs?.State == WebSocketState.Open)
            {
                // A single WebSocket message can span multiple ReceiveAsync reads.
                // Large screen-share keyframes don't fit in one read, so accumulate
                // until EndOfMessage — otherwise the H.264 payload is truncated and
                // never decodes (camera frames are small enough to slip through).
                int total = 0;
                WebSocketReceiveResult result;
                do
                {
                    int space = buffer.Length - total;
                    if (space <= 0) break; // oversized message; drop it
                    result = await _mediaWs.ReceiveAsync(
                        new ArraySegment<byte>(buffer, total, space), CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    if (result.MessageType != WebSocketMessageType.Binary) { total = 0; break; }
                    total += result.Count;
                } while (!result.EndOfMessage);

                if (total < 3) continue;

                // [nameLen][name][kind][type][payload]
                int nameLen = buffer[0];
                if (total < 1 + nameLen + 2) continue;
                var sender = Encoding.UTF8.GetString(buffer, 1, nameLen);
                int kind = buffer[1 + nameLen];
                int type = buffer[1 + nameLen + 1];
                int payloadOffset = 1 + nameLen + 2;
                int payloadLen = total - payloadOffset;

                var streamId = StreamId(sender, kind);

                if (type == TypeStopped)
                {
                    RemoveRemoteStream(streamId);
                    continue;
                }

                if (payloadLen <= 0) continue;

                if (type == TypeJpeg)
                {
                    var jpeg = new byte[payloadLen];
                    Buffer.BlockCopy(buffer, payloadOffset, jpeg, 0, payloadLen);
                    OnRemoteVideoFrame?.Invoke(streamId, sender, kind, jpeg, 0, 0);
                    continue;
                }

                // H.264 (keyframe or delta). The sender already stripped the
                // encoder's type byte, so the payload is raw H.264 NAL data.
                // Keyframes carry in-band SPS/PPS (no global-header flag set on
                // the encoder), so a replayed keyframe decodes standalone for
                // late joiners.
                var decoder = GetOrCreateVideoDecoder(streamId);
                if (decoder == null) continue; // decoder unavailable -> skip

                var h264 = new byte[payloadLen];
                Buffer.BlockCopy(buffer, payloadOffset, h264, 0, payloadLen);
                var bgr = decoder.Decode(h264, out int w, out int h);
                if (bgr != null && w > 0 && h > 0)
                    OnRemoteVideoFrame?.Invoke(streamId, sender, kind, bgr, w, h);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("Voip.ReceiveMediaLoop", ex);
        }
    }

    private HardwareDecoder? GetOrCreateVideoDecoder(string streamId)
    {
        return _videoDecoders.GetOrAdd(streamId, _ =>
        {
            try
            {
                var dec = new HardwareDecoder();
                if (dec.Initialize()) return dec;
                dec.Dispose();
            }
            catch (Exception ex) { AppLogger.Log("Voip.DecoderInit", ex); }
            return null;
        });
    }

    private void RemoveRemoteStream(string streamId)
    {
        if (_videoDecoders.TryRemove(streamId, out var dec))
            dec?.Dispose();
        OnRemoteStreamRemoved?.Invoke(streamId);
    }

    // --- Audio ---

    private void OnMicData(object? sender, WaveInEventArgs e)
    {
        if (!_running || _encoder == null) return;
        // When muted we normally drop the frame, but if screen audio is being
        // shared it must keep flowing — so substitute silence for the mic and let
        // the loopback mix fill the frame instead.
        bool loopbackActive;
        lock (_loopbackLock) loopbackActive = _loopback16k != null;
        if (_muted && !loopbackActive) return;
        try
        {
            var pcm = new short[e.BytesRecorded / 2];
            if (!_muted)
                Buffer.BlockCopy(e.Buffer, 0, pcm, 0, e.BytesRecorded);
            // else: pcm stays zeroed (mic muted), loopback fills it below

            if (loopbackActive)
                MixLoopbackInto(pcm, pcm.Length);

            UpdateSpeaking(Username, pcm, pcm.Length);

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

    // Compute RMS of a PCM frame and raise OnSpeakingChanged on rising/falling
    // edges. A short hangover keeps the highlight from flickering between syllables.
    private void UpdateSpeaking(string who, short[] pcm, int count)
    {
        if (count <= 0) return;
        double sum = 0;
        for (int i = 0; i < count; i++) sum += (double)pcm[i] * pcm[i];
        double rms = Math.Sqrt(sum / count);

        var now = DateTime.UtcNow;
        bool changed;
        bool isSpeaking;
        lock (_speaking)
        {
            if (rms >= SpeakingRmsThreshold) _lastVoiceAt[who] = now;
            isSpeaking = _lastVoiceAt.TryGetValue(who, out var t) &&
                         (now - t).TotalMilliseconds < 350;
            bool wasSpeaking = _speaking.TryGetValue(who, out var s) && s;
            changed = isSpeaking != wasSpeaking;
            if (changed) _speaking[who] = isSpeaking;
        }
        if (changed) OnSpeakingChanged?.Invoke(who, isSpeaking);
    }

    private void OnAudioReceived(string sender, byte[] opusData)
    {
        if (!_running || string.IsNullOrEmpty(sender)) return;
        try
        {
            IOpusDecoder decoder;
            BufferedWaveProvider buffer;
            lock (_audioLock)
            {
                if (!_audioDecoders.TryGetValue(sender, out decoder!))
                {
                    decoder = OpusCodecFactory.CreateDecoder(SampleRate, Channels);
                    _audioDecoders[sender] = decoder;

                    buffer = new BufferedWaveProvider(new WaveFormat(SampleRate, 16, Channels))
                    {
                        BufferDuration = TimeSpan.FromSeconds(2),
                        DiscardOnBufferOverflow = true
                    };
                    _audioBuffers[sender] = buffer;
                    _mixer?.AddMixerInput(buffer.ToSampleProvider());
                }
                else
                {
                    buffer = _audioBuffers[sender];
                }
            }

            var pcm = new short[FrameSamples];
            int samples = decoder.Decode(opusData.AsSpan(), pcm.AsSpan(), FrameSamples, false);
            if (samples > 0)
            {
                UpdateSpeaking(sender, pcm, samples);
                var bytes = new byte[samples * 2];
                Buffer.BlockCopy(pcm, 0, bytes, 0, bytes.Length);
                buffer.AddSamples(bytes, 0, bytes.Length);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("Voip.OnAudioReceived", ex);
        }
    }

    public void ToggleMute() => _muted = !_muted;

    // --- Live device switching ---
    // Settings changed mid-call: rebuild the affected NAudio/camera objects in place
    // so the new device takes effect without ending and rejoining the call.

    public void SetAudioInputDevice(int index)
    {
        AudioInputDeviceIndex = index;
        if (!_running) return;
        try
        {
            if (_waveIn != null)
            {
                _waveIn.DataAvailable -= OnMicData;
                try { _waveIn.StopRecording(); } catch { }
                _waveIn.Dispose();
            }
            _waveIn = new WaveInEvent
            {
                DeviceNumber = index >= 0 ? index : 0,
                WaveFormat = new WaveFormat(SampleRate, 16, Channels),
                BufferMilliseconds = FrameMs
            };
            _waveIn.DataAvailable += OnMicData;
            _waveIn.StartRecording();
            AppLogger.Log($"[Voip] Switched mic to device {index}");
        }
        catch (Exception ex) { AppLogger.Log("Voip.SetAudioInputDevice", ex); }
    }

    public void SetAudioOutputDevice(int index)
    {
        AudioOutputDeviceIndex = index;
        if (!_running || _mixer == null) return;
        try
        {
            try { _waveOut?.Stop(); } catch { }
            _waveOut?.Dispose();
            _waveOut = new WaveOutEvent
            {
                DeviceNumber = index >= 0 ? index : -1
            };
            _waveOut.Init(_mixer.ToWaveProvider16());
            _waveOut.Play();
            AppLogger.Log($"[Voip] Switched speaker to device {index}");
        }
        catch (Exception ex) { AppLogger.Log("Voip.SetAudioOutputDevice", ex); }
    }

    public void SetVideoDevice(string? name)
    {
        if (name == VideoDeviceName) return;
        VideoDeviceName = name;
        if (_videoActive)
        {
            StopVideo();
            StartVideo();
            AppLogger.Log($"[Voip] Switched camera to {name}");
        }
    }

    // --- System audio (loopback) capture for screen share ---

    // Capture the default render device via WASAPI loopback and resample it to the
    // call's 16 kHz mono format. The samples are pulled and summed into each
    // outgoing mic frame, so the shared system audio rides the existing Opus
    // stream rather than spawning a second per-user stream (the receiver mixes
    // audio per username, so two streams under one name would clash).
    private void StartLoopbackCapture()
    {
        if (!CaptureScreenAudio) return;
        try
        {
            lock (_loopbackLock)
            {
                _loopbackCapture = new WasapiLoopbackCapture();
                var srcFmt = _loopbackCapture.WaveFormat;
                _loopbackBuffer = new BufferedWaveProvider(srcFmt)
                {
                    BufferDuration = TimeSpan.FromSeconds(2),
                    DiscardOnBufferOverflow = true,
                    ReadFully = false
                };

                // device float -> mono -> 16 kHz. Average the two channels (0.5/0.5)
                // so the mono mix isn't doubled in amplitude.
                ISampleProvider src = _loopbackBuffer.ToSampleProvider();
                if (src.WaveFormat.Channels > 1)
                    src = new StereoToMonoSampleProvider(src) { LeftVolume = 0.5f, RightVolume = 0.5f };
                _loopback16k = src.WaveFormat.SampleRate != SampleRate
                    ? new WdlResamplingSampleProvider(src, SampleRate)
                    : src;

                _loopbackBytesIn = 0;
                _loopbackCapture.DataAvailable += OnLoopbackData;
                _loopbackCapture.StartRecording();
            }
            AppLogger.Log($"[Voip] Loopback capture started: {_loopbackCapture.WaveFormat}");
        }
        catch (Exception ex)
        {
            AppLogger.Log("Voip.StartLoopback", ex);
            StopLoopbackCapture();
        }
    }

    private void OnLoopbackData(object? sender, WaveInEventArgs e)
    {
        lock (_loopbackLock)
        {
            _loopbackBuffer?.AddSamples(e.Buffer, 0, e.BytesRecorded);
        }
        var total = Interlocked.Add(ref _loopbackBytesIn, e.BytesRecorded);
        if (total - e.BytesRecorded == 0 || total % (1 << 20) < e.BytesRecorded)
            AppLogger.Log($"[Voip] Loopback captured {total} bytes total");
    }

    private void StopLoopbackCapture()
    {
        lock (_loopbackLock)
        {
            if (_loopbackCapture != null)
            {
                try { _loopbackCapture.DataAvailable -= OnLoopbackData; } catch { }
                try { _loopbackCapture.StopRecording(); } catch { }
                try { _loopbackCapture.Dispose(); } catch { }
                _loopbackCapture = null;
            }
            _loopbackBuffer = null;
            _loopback16k = null;
            _loopbackReadBuf = null;
        }
    }

    // Pull up to `count` resampled loopback samples and add them into `pcm` (16-bit).
    // Returns silently if loopback isn't running or has no buffered audio.
    private void MixLoopbackInto(short[] pcm, int count)
    {
        ISampleProvider? lb;
        lock (_loopbackLock) lb = _loopback16k;
        if (lb == null) return;

        if (_loopbackReadBuf == null || _loopbackReadBuf.Length < count)
            _loopbackReadBuf = new float[count];

        int read;
        try { read = lb.Read(_loopbackReadBuf, 0, count); }
        catch { return; }

        for (int i = 0; i < read; i++)
        {
            int s = pcm[i] + (int)(_loopbackReadBuf[i] * 32767f * LoopbackGain);
            pcm[i] = (short)Math.Clamp(s, short.MinValue, short.MaxValue);
        }
    }

    public void Stop()
    {
        if (!_running && _waveOut == null) return;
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

        lock (_audioLock)
        {
            _mixer?.RemoveAllMixerInputs();
            _mixer = null;
            _audioDecoders.Clear();
            _audioBuffers.Clear();
        }

        foreach (var kv in _videoDecoders) kv.Value?.Dispose();
        _videoDecoders.Clear();

        _encoder = null;
        _videoEncoder?.Dispose(); _videoEncoder = null;
        _screenEncoder?.Dispose(); _screenEncoder = null;
        _cameraBmp?.Dispose(); _cameraBmp = null;
        _screenBmp?.Dispose(); _screenBmp = null;

        AppLogger.Log("[Voip] Stopped");
        OnCallEnded?.Invoke();
    }

    // --- Video (camera) ---

    public void StartVideo()
    {
        if (_videoActive) return;
        _currentVideoFps = 30;

        var dummyEncoder = new SIPSorceryMedia.Encoders.VpxVideoEncoder();
        _cameraEndPoint = new SIPSorceryMedia.Windows.WindowsVideoEndPoint(dummyEncoder, VideoDeviceName, 1280, 720, 30);

        var formats = _cameraEndPoint.GetVideoSourceFormats();
        if (formats.Count > 0)
            _cameraEndPoint.SetVideoSourceFormat(formats[0]);

        _cameraEndPoint.OnVideoSourceRawSample += OnCameraFrame;
        _ = _cameraEndPoint.StartVideo();
        _videoActive = true;
        AppLogger.Log("[Voip] Video started (H.264)");
    }

    public void StopVideo()
    {
        if (!_videoActive) return;
        _videoActive = false;
        try { _cameraEndPoint?.CloseVideo(); } catch { }
        _cameraEndPoint = null;
        _videoEncoder?.Dispose();
        _videoEncoder = null;
        _ = SendStreamStopped(KindCamera);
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

        // Local preview (every other frame to reduce UI load)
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

            byte[]? encoded = null;
            byte type = TypeJpeg;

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
            {
                var h264 = _videoEncoder.EncodeBgr(sample, width, height);
                if (h264 != null && h264.Length > 1)
                {
                    // h264[0] is keyframe flag (0=key,1=delta) from the encoder
                    type = h264[0] == 0 ? TypeKeyframe : TypeDelta;
                    encoded = new byte[h264.Length - 1];
                    Buffer.BlockCopy(h264, 1, encoded, 0, encoded.Length);
                }
            }

            if (encoded == null)
            {
                encoded = EncodeBgrToJpeg(sample, width, height, _jpegQuality);
                type = TypeJpeg;
            }

            if (encoded != null && encoded.Length > 0)
            {
                _videoSending = true;
                _ = SendMediaAsync(KindCamera, type, encoded).ContinueWith(t =>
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

    // --- Screen share ---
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
            StartLoopbackCapture();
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
        StopLoopbackCapture();
        try { _screenCapture?.StopCapture(); } catch { }
        try { _screenCapture?.Dispose(); } catch { }
        _screenCapture = null;
        _screenEncoder?.Dispose();
        _screenEncoder = null;
        _ = SendStreamStopped(KindScreen);
        AppLogger.Log("[Voip] Screen share stopped");
    }

    private int _screenFrameCount;

    private void OnScreenFrame(byte[] bgra, int width, int height)
    {
        if (!_screenSharing) return;
        if (width < 128 || height < 128) return;
        if (_screenSending) return;
        var now = DateTime.UtcNow;
        int intervalMs = 1000 / _screenFps;
        if ((now - _lastScreenSend).TotalMilliseconds < intervalMs) return;
        _lastScreenSend = now;

        try
        {
            int encWidth = width;
            int encHeight = height;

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
                encWidth -= encWidth % 2;
                encHeight -= encHeight % 2;
                if (encWidth != width || encHeight != height)
                    bgra = ScaleBgra(bgra, width, height, encWidth, encHeight);
            }

            var c = Interlocked.Increment(ref _screenFrameCount);

            // Local preview so the sharer sees their own screen as a tile.
            OnLocalScreenFrame?.Invoke(bgra, encWidth, encHeight);

            byte[]? encoded = null;
            byte type = TypeJpeg;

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
            {
                var h264 = _screenEncoder.EncodeBgra(bgra, encWidth, encHeight);
                if (h264 != null && h264.Length > 1)
                {
                    type = h264[0] == 0 ? TypeKeyframe : TypeDelta;
                    encoded = new byte[h264.Length - 1];
                    Buffer.BlockCopy(h264, 1, encoded, 0, encoded.Length);
                }
            }

            if (encoded == null)
            {
                encoded = EncodeBgraToJpeg(bgra, encWidth, encHeight, 25);
                type = TypeJpeg;
            }

            if (encoded != null && encoded.Length > 0)
            {
                if (c <= 3 || c % 50 == 0)
                    AppLogger.Log($"[Voip] ScreenSend #{c} {encWidth}x{encHeight} size={encoded.Length}");
                _screenSending = true;
                _ = SendMediaAsync(KindScreen, type, encoded).ContinueWith(_ => _screenSending = false);
            }
        }
        catch (Exception ex)
        {
            if (_screenFrameCount <= 5)
                AppLogger.Log("Voip.OnScreenFrame", ex);
        }
    }

    // --- Send helpers ---

    private async Task SendMediaAsync(byte kind, byte type, byte[] payload)
    {
        if (_mediaWs?.State != WebSocketState.Open) return;
        var packet = new byte[2 + payload.Length];
        packet[0] = kind;
        packet[1] = type;
        Buffer.BlockCopy(payload, 0, packet, 2, payload.Length);
        await _sendLock.WaitAsync();
        try
        {
            if (_mediaWs?.State == WebSocketState.Open)
                await _mediaWs.SendAsync(packet, WebSocketMessageType.Binary, true, CancellationToken.None);
        }
        catch { }
        finally { _sendLock.Release(); }
    }

    private async Task SendStreamStopped(byte kind)
    {
        if (_mediaWs?.State != WebSocketState.Open) return;
        await _sendLock.WaitAsync();
        try
        {
            if (_mediaWs?.State == WebSocketState.Open)
                await _mediaWs.SendAsync(new byte[] { kind, TypeStopped }, WebSocketMessageType.Binary, true, CancellationToken.None);
        }
        catch { }
        finally { _sendLock.Release(); }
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
