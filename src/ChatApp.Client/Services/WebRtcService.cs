using System.Collections.Concurrent;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using SIPSorcery.Media;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;
using SIPSorceryMedia.Windows;

namespace ChatApp.Client.Services;

public class WebRtcService
{
    private RTCPeerConnection? _peerConnection;
    private WindowsAudioEndPoint? _audioEndPoint;
    private WindowsVideoEndPoint? _videoEndPoint;
    private VpxVideoEncoder? _videoDecoder;
    private bool _audioMuted;
    private bool _videoPaused;
    private ScreenCaptureService? _screenCapture;
    private VpxVideoEncoder? _screenEncoder;
    private bool _isScreenSharing;
    private uint _screenFrameTimestamp;
    private WasapiLoopbackCapture? _loopbackCapture;
    private WaveFormatConversionStream? _loopbackResampler;
    private ConcurrentQueue<(System.Net.IPEndPoint ep, uint ssrc, uint seqnum, uint ts, int pt, bool marker, byte[] payload)>? _audioQueue;
    private ConcurrentQueue<(uint durationRtp, byte[] sample)>? _audioSendQueue;
    private Thread? _audioPlaybackThread;
    private Thread? _audioSendThread;
    private volatile bool _audioRunning;

    public event Action<RTCIceCandidate>? OnIceCandidate;
    public event Action? OnCallConnected;
    public event Action? OnCallEnded;
    public event Action<byte[], int, int>? OnRemoteVideoFrame;
    public event Action<byte[], int, int>? OnLocalVideoFrame;

    public bool IsMuted => _audioMuted;
    public bool IsVideoPaused => _videoPaused;
    public bool IsScreenSharing => _isScreenSharing;

    public int AudioInputDeviceIndex { get; set; } = -1;
    public int AudioOutputDeviceIndex { get; set; } = -1;
    public string? VideoDeviceName { get; set; }

    public static List<(int index, string name)> GetAudioInputDevices()
    {
        var result = new List<(int, string)>();
        for (int i = 0; i < WaveInEvent.DeviceCount; i++)
        {
            var caps = WaveInEvent.GetCapabilities(i);
            result.Add((i, caps.ProductName));
        }
        return result;
    }

    public static List<(int index, string name)> GetAudioOutputDevices()
    {
        var result = new List<(int, string)>();
        for (int i = 0; i < WaveOut.DeviceCount; i++)
        {
            var caps = WaveOut.GetCapabilities(i);
            result.Add((i, caps.ProductName));
        }
        return result;
    }

    public static async Task<List<string>> GetVideoDevicesAsync()
    {
        try
        {
            var devices = await WindowsVideoEndPoint.GetVideoCatpureDevices();
            var result = new List<string>();
            foreach (var d in devices)
                result.Add(d.Name);
            return result;
        }
        catch { return []; }
    }

    public async Task<string> CreateOfferAsync(bool isVideo)
    {
        await InitPeerConnection(isVideo);
        var offer = _peerConnection!.createOffer();
        await _peerConnection.setLocalDescription(offer);
        return offer.sdp;
    }

    public async Task<string> CreateAnswerAsync(string remoteSdp, bool isVideo)
    {
        await InitPeerConnection(isVideo);

        _peerConnection!.setRemoteDescription(new RTCSessionDescriptionInit
        {
            type = RTCSdpType.offer,
            sdp = remoteSdp
        });

        var answer = _peerConnection.createAnswer();
        await _peerConnection.setLocalDescription(answer);
        return answer.sdp;
    }

    public void SetRemoteAnswer(string remoteSdp)
    {
        _peerConnection?.setRemoteDescription(new RTCSessionDescriptionInit
        {
            type = RTCSdpType.answer,
            sdp = remoteSdp
        });
    }

    public void AddIceCandidate(string candidate, string? sdpMid, int sdpMLineIndex)
    {
        _peerConnection?.addIceCandidate(new RTCIceCandidateInit
        {
            candidate = candidate,
            sdpMid = sdpMid ?? "0",
            sdpMLineIndex = (ushort)sdpMLineIndex
        });
    }

    public void ToggleMute()
    {
        if (_audioEndPoint == null) return;
        _audioMuted = !_audioMuted;
        if (_audioMuted)
            _audioEndPoint.PauseAudio();
        else
            _audioEndPoint.ResumeAudio();
    }

    public void ToggleVideo()
    {
        if (_videoEndPoint == null) return;

        if (_videoPaused)
        {
            _videoPaused = false;
            _ = _videoEndPoint.StartVideo();
        }
        else
        {
            _videoPaused = true;
            _videoEndPoint.PauseVideo();
        }
    }

    public async Task<bool> StartScreenShareAsync(nint hwnd, int maxWidth = 1280, int maxHeight = 720, int fps = 30)
    {
        AppLogger.Log($"[WebRtc] StartScreenShareAsync hwnd={hwnd} pc={_peerConnection != null} sharing={_isScreenSharing} {maxWidth}x{maxHeight}@{fps}fps");
        if (_peerConnection == null || _isScreenSharing) return false;

        _screenCapture = new ScreenCaptureService();
        _screenEncoder = new VpxVideoEncoder();
        _screenEncoder.TargetKbps = 6000;
        var lastFrameTime = DateTime.MinValue;
        var frameCount = 0;
        int frameIntervalMs = 1000 / fps;

        _screenCapture.OnFrameCaptured += (bgra, width, height) =>
        {
            try
            {
                var now = DateTime.UtcNow;
                if ((now - lastFrameTime).TotalMilliseconds < frameIntervalMs) return;
                lastFrameTime = now;
                frameCount++;

                int encWidth = width;
                int encHeight = height;
                int srcStride = width * 4;
                var srcData = bgra;

                if (maxWidth > 0 && maxHeight > 0 && (width > maxWidth || height > maxHeight))
                {
                    float scale = Math.Min((float)maxWidth / width, (float)maxHeight / height);
                    encWidth = (int)(width * scale);
                    encHeight = (int)(height * scale);
                    encWidth -= encWidth % 2;
                    encHeight -= encHeight % 2;
                    srcData = ScaleBgra(bgra, width, height, encWidth, encHeight);
                    srcStride = encWidth * 4;
                }
                else
                {
                    encWidth -= encWidth % 2;
                    encHeight -= encHeight % 2;
                }

                if (frameCount <= 3)
                    AppLogger.Log($"[WebRtc] ScreenFrame #{frameCount} {encWidth}x{encHeight}");

                var i420 = PixelConverter.BGRAtoI420(srcData, encWidth, encHeight, srcStride, srcStride);
                var encoded = _screenEncoder.EncodeVideo(encWidth, encHeight, i420, VideoPixelFormatsEnum.I420, VideoCodecsEnum.VP8);
                if (encoded != null)
                {
                    uint duration = (uint)(90000 / fps);
                    _screenFrameTimestamp += duration;
                    _peerConnection?.SendVideo(duration, encoded);
                }
            }
            catch (Exception ex)
            {
                if (frameCount <= 5)
                    AppLogger.Log("WebRtc.ScreenFrame", ex);
            }
        };

        var started = await _screenCapture.StartCaptureAsync(hwnd);
        AppLogger.Log($"[WebRtc] ScreenCapture.StartCaptureAsync returned {started}");
        if (started)
        {
            _videoEndPoint?.PauseVideo();
            _isScreenSharing = true;
            StartLoopbackCapture();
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
        if (!_isScreenSharing) return;
        _isScreenSharing = false;
        StopLoopbackCapture();
        try { _screenCapture?.StopCapture(); } catch (Exception ex) { AppLogger.Log("WebRtc.StopScreenShare.StopCapture", ex); }
        try { _screenCapture?.Dispose(); } catch (Exception ex) { AppLogger.Log("WebRtc.StopScreenShare.Dispose", ex); }
        _screenCapture = null;
        _screenEncoder = null;
        _videoEndPoint?.ResumeVideo();
    }

    private void StartLoopbackCapture()
    {
        try
        {
            _loopbackCapture = new WasapiLoopbackCapture();
            _loopbackCapture.DataAvailable += OnLoopbackDataAvailable;
            _loopbackCapture.StartRecording();
            AppLogger.Log("[WebRtc] Loopback capture started");
        }
        catch (Exception ex)
        {
            AppLogger.Log("WebRtc.StartLoopbackCapture", ex);
        }
    }

    private void StopLoopbackCapture()
    {
        _loopbackCapture?.StopRecording();
        _loopbackCapture?.Dispose();
        _loopbackCapture = null;
    }

    private int _inLoopbackProcessing;
    private int _inAudioSend;
    private int _inRtpReceive;
    private int _inVideoDecoding;

    private void OnLoopbackDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (_peerConnection == null || e.BytesRecorded == 0 || _audioEndPoint == null) return;
        if (Interlocked.CompareExchange(ref _inLoopbackProcessing, 1, 0) != 0) return;

        try
        {
            var srcFormat = _loopbackCapture!.WaveFormat;
            int sampleCount = e.BytesRecorded / (srcFormat.BitsPerSample / 8);
            var pcm16 = new byte[sampleCount * 2 / srcFormat.Channels];
            int outIdx = 0;

            for (int i = 0; i < e.BytesRecorded && outIdx < pcm16.Length - 1; i += srcFormat.BlockAlign)
            {
                float sample = BitConverter.ToSingle(e.Buffer, i);
                short pcmSample = (short)(Math.Clamp(sample, -1f, 1f) * 32767);
                pcm16[outIdx++] = (byte)(pcmSample & 0xFF);
                pcm16[outIdx++] = (byte)((pcmSample >> 8) & 0xFF);
            }

            uint durationRtp = (uint)(pcm16.Length / 2 * 90000 / srcFormat.SampleRate);
            _peerConnection.SendAudio(durationRtp, pcm16);
        }
        catch (Exception ex) { AppLogger.Log("WebRtc.OnLoopbackDataAvailable", ex); }
        finally { Interlocked.Exchange(ref _inLoopbackProcessing, 0); }
    }

    private static byte[] ScaleBgra(byte[] src, int srcW, int srcH, int dstW, int dstH)
    {
        var dst = new byte[dstW * dstH * 4];
        float xRatio = (float)srcW / dstW;
        float yRatio = (float)srcH / dstH;

        for (int y = 0; y < dstH; y++)
        {
            int srcY = (int)(y * yRatio);
            int srcRowOffset = srcY * srcW * 4;
            int dstRowOffset = y * dstW * 4;

            for (int x = 0; x < dstW; x++)
            {
                int srcX = (int)(x * xRatio);
                int srcIdx = srcRowOffset + srcX * 4;
                int dstIdx = dstRowOffset + x * 4;

                dst[dstIdx] = src[srcIdx];
                dst[dstIdx + 1] = src[srcIdx + 1];
                dst[dstIdx + 2] = src[srcIdx + 2];
                dst[dstIdx + 3] = src[srcIdx + 3];
            }
        }
        return dst;
    }

    public void EndCall()
    {
        _audioRunning = false;
        try { StopScreenShare(); } catch (Exception ex) { AppLogger.Log("WebRtc.EndCall.StopScreenShare", ex); }
        try { _audioEndPoint?.CloseAudio(); } catch (Exception ex) { AppLogger.Log("WebRtc.EndCall.CloseAudio", ex); }
        try { _audioEndPoint?.CloseAudioSink(); } catch (Exception ex) { AppLogger.Log("WebRtc.EndCall.CloseAudioSink", ex); }
        try { _videoEndPoint?.CloseVideo(); } catch (Exception ex) { AppLogger.Log("WebRtc.EndCall.CloseVideo", ex); }
        try { _peerConnection?.close(); } catch (Exception ex) { AppLogger.Log("WebRtc.EndCall.close", ex); }
        _peerConnection = null;
        _audioEndPoint = null;
        _videoEndPoint = null;
        _videoDecoder = null;
        _audioQueue = null;
        _audioSendQueue = null;
    }

    private async Task InitPeerConnection(bool isVideo)
    {
        var config = new RTCConfiguration
        {
            iceServers = new List<RTCIceServer>
            {
                new RTCIceServer { urls = "stun:stun.l.google.com:19302" }
            },
            X_BindAddress = System.Net.IPAddress.Any
        };

        _peerConnection = new RTCPeerConnection(config, bindPort: 10000);

        var audioEncoder = new AudioEncoder();
        _audioEndPoint = new WindowsAudioEndPoint(audioEncoder,
            AudioInputDeviceIndex >= 0 ? AudioInputDeviceIndex : -1,
            AudioOutputDeviceIndex >= 0 ? AudioOutputDeviceIndex : -1);

        var audioTrack = new MediaStreamTrack(_audioEndPoint.GetAudioSourceFormats(), MediaStreamStatusEnum.SendRecv);
        _peerConnection.addTrack(audioTrack);

        // Always add video track for SDP negotiation, but don't start camera
        var videoEncoder = new VpxVideoEncoder();
        videoEncoder.TargetKbps = 4000;
        _videoEndPoint = new WindowsVideoEndPoint(videoEncoder, null, 0, 0, 0);
        _videoDecoder = new VpxVideoEncoder();
        _videoPaused = true;
        var videoTrack = new MediaStreamTrack(_videoEndPoint.GetVideoSourceFormats(), MediaStreamStatusEnum.SendRecv);
        _peerConnection.addTrack(videoTrack);

        _peerConnection.OnAudioFormatsNegotiated += formats =>
        {
            _audioEndPoint.SetAudioSourceFormat(formats.First());
            _audioEndPoint.SetAudioSinkFormat(formats.First());
        };

        _peerConnection.OnVideoFormatsNegotiated += formats =>
        {
            _videoEndPoint.SetVideoSourceFormat(formats.First());
        };

        _peerConnection.onicecandidate += candidate =>
            OnIceCandidate?.Invoke(candidate);

        _peerConnection.onconnectionstatechange += state =>
        {
            AppLogger.Log($"[WebRtc] Connection state: {state}");
            if (state == RTCPeerConnectionState.connected)
                OnCallConnected?.Invoke();
            else if (state is RTCPeerConnectionState.closed or RTCPeerConnectionState.failed or RTCPeerConnectionState.disconnected)
                OnCallEnded?.Invoke();
        };

        int rtpCount = 0;
        int videoCount = 0;
        int audioSendCount = 0;

        _peerConnection.OnRtpPacketReceived += (ep, media, pkt) =>
        {
            if (media == SDPMediaTypesEnum.audio && _audioQueue != null)
            {
                var c = Interlocked.Increment(ref rtpCount);
                if (c <= 3 || c % 500 == 0)
                    AppLogger.Log($"[WebRtc] RTP audio #{c}");
                _audioQueue.Enqueue((ep, pkt.Header.SyncSource, pkt.Header.SequenceNumber, pkt.Header.Timestamp, pkt.Header.PayloadType, pkt.Header.MarkerBit == 1, pkt.Payload));
            }
        };

        _peerConnection.OnVideoFrameReceived += (ep, timestamp, encodedFrame, format) =>
        {
            var c = Interlocked.Increment(ref videoCount);
            if (c <= 3 || c % 100 == 0)
                AppLogger.Log($"[WebRtc] Video frame #{c} size={encodedFrame.Length}");
            if (Interlocked.CompareExchange(ref _inVideoDecoding, 1, 0) != 0) return;
            try
            {
                if (_videoDecoder == null) return;
                var decoded = _videoDecoder.DecodeVideo(encodedFrame, VideoPixelFormatsEnum.Bgr, format.Codec);
                if (decoded != null)
                {
                    var frame = decoded.FirstOrDefault();
                    if (frame.Sample != null)
                        OnRemoteVideoFrame?.Invoke(frame.Sample, (int)frame.Width, (int)frame.Height);
                }
            }
            catch (Exception ex) { AppLogger.Log("WebRtc.OnVideoFrameReceived", ex); }
            finally { Interlocked.Exchange(ref _inVideoDecoding, 0); }
        };

        _audioEndPoint.OnAudioSourceEncodedSample += (durationRtp, sample) =>
        {
            _audioSendQueue?.Enqueue((durationRtp, sample));
        };

        _videoEndPoint.OnVideoSourceEncodedSample += (durationRtp, sample) =>
            _peerConnection?.SendVideo(durationRtp, sample);

        _videoEndPoint.OnVideoSourceRawSample += (durationMs, width, height, sample, pixelFormat) =>
        {
            OnLocalVideoFrame?.Invoke(sample, (int)width, (int)height);
        };

        await _audioEndPoint.StartAudio();
        await _audioEndPoint.StartAudioSink();
        AppLogger.Log("[WebRtc] Audio started, creating playback thread");

        _audioQueue = new ConcurrentQueue<(System.Net.IPEndPoint, uint, uint, uint, int, bool, byte[])>();
        _audioSendQueue = new ConcurrentQueue<(uint, byte[])>();
        _audioRunning = true;
        _audioPlaybackThread = new Thread(AudioPlaybackLoop)
        {
            IsBackground = true,
            Name = "AudioPlayback"
        };
        _audioPlaybackThread.Start();
        _audioSendThread = new Thread(AudioSendLoop)
        {
            IsBackground = true,
            Name = "AudioSend"
        };
        _audioSendThread.Start();
    }

    private void AudioSendLoop()
    {
        int sendCount = 0;
        AppLogger.Log("[WebRtc] AudioSendLoop started");
        while (_audioRunning)
        {
            if (_audioSendQueue != null && _audioSendQueue.TryDequeue(out var pkt))
            {
                sendCount++;
                if (sendCount <= 3 || sendCount % 500 == 0)
                    AppLogger.Log($"[WebRtc] AudioSend #{sendCount}");
                try
                {
                    _peerConnection?.SendAudio(pkt.durationRtp, pkt.sample);
                }
                catch (Exception ex)
                {
                    if (sendCount <= 10)
                        AppLogger.Log("WebRtc.AudioSendLoop", ex);
                }
            }
            else
            {
                Thread.Sleep(1);
            }
        }
        AppLogger.Log("[WebRtc] AudioSendLoop ended");
    }

    private void AudioPlaybackLoop()
    {
        int playCount = 0;
        AppLogger.Log("[WebRtc] AudioPlaybackLoop started");
        while (_audioRunning)
        {
            if (_audioQueue != null && _audioQueue.TryDequeue(out var pkt))
            {
                playCount++;
                if (playCount <= 3 || playCount % 500 == 0)
                    AppLogger.Log($"[WebRtc] AudioPlayback #{playCount}");
                try
                {
                    _audioEndPoint?.GotAudioRtp(pkt.ep, pkt.ssrc, pkt.seqnum, pkt.ts, pkt.pt, pkt.marker, pkt.payload);
                }
                catch (Exception ex)
                {
                    if (playCount <= 10)
                        AppLogger.Log("WebRtc.AudioPlaybackLoop", ex);
                }
            }
            else
            {
                Thread.Sleep(1);
            }
        }
        AppLogger.Log("[WebRtc] AudioPlaybackLoop ended");
    }
}
