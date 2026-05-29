using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace ChatApp.Client.Services;

public unsafe class HardwareEncoder : IDisposable
{
    private AVCodecContext* _ctx;
    private AVFrame* _frame;
    private AVPacket* _pkt;
    private SwsContext* _sws;
    private int _width;
    private int _height;
    private int _frameCount;
    private bool _disposed;
    private readonly object _lock = new();

    public int Bitrate { get; set; } = 4_000_000;
    public int KeyFrameInterval { get; set; } = 60;

    public bool Initialize(int width, int height, int fps)
    {
        lock (_lock)
        {
            try
            {
                Cleanup();
                _width = width;
                _height = height;

            // Try NVENC first, fallback to libx264
            AVCodec* codec = ffmpeg.avcodec_find_encoder_by_name("h264_nvenc");
            if (codec == null)
            {
                AppLogger.Log("[Encoder] NVENC not found, trying libx264");
                codec = ffmpeg.avcodec_find_encoder_by_name("libx264");
            }
            if (codec == null)
            {
                codec = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_H264);
            }
            if (codec == null)
            {
                AppLogger.Log("[Encoder] No H.264 encoder found");
                return false;
            }

            AppLogger.Log($"[Encoder] Using codec: {Marshal.PtrToStringAnsi((nint)codec->name)}");

            _ctx = ffmpeg.avcodec_alloc_context3(codec);
            _ctx->width = width;
            _ctx->height = height;
            _ctx->time_base = new AVRational { num = 1, den = fps };
            _ctx->framerate = new AVRational { num = fps, den = 1 };
            _ctx->pix_fmt = AVPixelFormat.AV_PIX_FMT_NV12;
            _ctx->bit_rate = Bitrate;
            _ctx->gop_size = KeyFrameInterval;
            _ctx->max_b_frames = 0;

            // Low latency settings
            ffmpeg.av_opt_set(_ctx->priv_data, "preset", "p1", 0); // NVENC fastest
            ffmpeg.av_opt_set(_ctx->priv_data, "tune", "ull", 0); // Ultra low latency
            ffmpeg.av_opt_set(_ctx->priv_data, "zerolatency", "1", 0);
            ffmpeg.av_opt_set(_ctx->priv_data, "rc", "vbr", 0);

            if (ffmpeg.avcodec_open2(_ctx, codec, null) < 0)
            {
                AppLogger.Log("[Encoder] Failed to open codec, trying without NVENC options");
                // Retry with generic options (for libx264)
                ffmpeg.av_opt_set(_ctx->priv_data, "preset", "ultrafast", 0);
                ffmpeg.av_opt_set(_ctx->priv_data, "tune", "zerolatency", 0);
                _ctx->bit_rate = Bitrate;
                if (ffmpeg.avcodec_open2(_ctx, codec, null) < 0)
                {
                    AppLogger.Log("[Encoder] Failed to open codec");
                    Cleanup();
                    return false;
                }
            }

            _frame = ffmpeg.av_frame_alloc();
            _frame->format = (int)AVPixelFormat.AV_PIX_FMT_NV12;
            _frame->width = width;
            _frame->height = height;
            ffmpeg.av_frame_get_buffer(_frame, 0);

            _pkt = ffmpeg.av_packet_alloc();
            _frameCount = 0;

            AppLogger.Log($"[Encoder] Initialized {width}x{height}@{fps}fps bitrate={Bitrate}");
            return true;
            }
            catch (Exception ex)
            {
                AppLogger.Log("Encoder.Initialize", ex);
                Cleanup();
                return false;
            }
        }
    }

    public byte[]? EncodeBgr(byte[] bgr, int width, int height)
    {
        lock (_lock)
        {
            if (_ctx == null || _frame == null || _pkt == null) return null;
            if (width != _width || height != _height)
            {
                Initialize(width, height, _ctx->framerate.num);
                if (_ctx == null) return null;
            }

            // Convert BGR to NV12
            ConvertBgrToNv12(bgr, width, height);
            return EncodeFrame();
        }
    }

    public byte[]? EncodeBgra(byte[] bgra, int width, int height)
    {
        lock (_lock)
        {
            if (_ctx == null || _frame == null || _pkt == null) return null;
            if (width != _width || height != _height)
            {
                Initialize(width, height, _ctx->framerate.num);
                if (_ctx == null) return null;
            }

            // Copy BGRA directly into frame (sws converts to NV12)
            fixed (byte* srcPtr = bgra)
            {
                var srcData = new byte_ptrArray4();
                srcData[0] = srcPtr;
                var srcLinesize = new int_array4();
                srcLinesize[0] = width * 4;

                EnsureSwsBgra(width, height);

                var dstData = new byte_ptrArray4();
                dstData[0] = _frame->data[0];
                dstData[1] = _frame->data[1];
                var dstLinesize = new int_array4();
                dstLinesize[0] = _frame->linesize[0];
                dstLinesize[1] = _frame->linesize[1];

                ffmpeg.sws_scale(_swsBgra, srcData, srcLinesize, 0, height, dstData, dstLinesize);
            }
            return EncodeFrame();
        }
    }

    private SwsContext* _swsBgra;

    private void EnsureSwsBgra(int width, int height)
    {
        if (_swsBgra != null) return;
        _swsBgra = ffmpeg.sws_getContext(width, height, AVPixelFormat.AV_PIX_FMT_BGRA,
            width, height, AVPixelFormat.AV_PIX_FMT_NV12,
            1, null, null, null);
    }

    private byte[]? EncodeFrame()
    {
        _frame->pts = _frameCount++;

        int ret = ffmpeg.avcodec_send_frame(_ctx, _frame);
        if (ret < 0) return null;

        ret = ffmpeg.avcodec_receive_packet(_ctx, _pkt);
        if (ret < 0) return null;

        var data = new byte[_pkt->size + 1];
        // First byte: 0 = keyframe, 1 = delta
        data[0] = (_pkt->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0 ? (byte)0 : (byte)1;
        Marshal.Copy((nint)_pkt->data, data, 1, _pkt->size);
        ffmpeg.av_packet_unref(_pkt);
        return data;
    }

    private void ConvertBgrToNv12(byte[] bgr, int width, int height)
    {
        fixed (byte* srcPtr = bgr)
        {
            var srcData = new byte_ptrArray4();
            srcData[0] = srcPtr;
            var srcLinesize = new int_array4();
            srcLinesize[0] = width * 3;

            EnsureSws(width, height, AVPixelFormat.AV_PIX_FMT_BGR24);

            var dstData = new byte_ptrArray4();
            dstData[0] = _frame->data[0];
            dstData[1] = _frame->data[1];
            var dstLinesize = new int_array4();
            dstLinesize[0] = _frame->linesize[0];
            dstLinesize[1] = _frame->linesize[1];

            ffmpeg.sws_scale(_sws, srcData, srcLinesize, 0, height, dstData, dstLinesize);
        }
    }

    private void ConvertBgraToNv12(byte[] bgra, int width, int height)
    {
        fixed (byte* srcPtr = bgra)
        {
            var srcData = new byte_ptrArray4();
            srcData[0] = srcPtr;
            var srcLinesize = new int_array4();
            srcLinesize[0] = width * 4;

            EnsureSws(width, height, AVPixelFormat.AV_PIX_FMT_BGRA);

            var dstData = new byte_ptrArray4();
            dstData[0] = _frame->data[0];
            dstData[1] = _frame->data[1];
            var dstLinesize = new int_array4();
            dstLinesize[0] = _frame->linesize[0];
            dstLinesize[1] = _frame->linesize[1];

            ffmpeg.sws_scale(_sws, srcData, srcLinesize, 0, height, dstData, dstLinesize);
        }
    }

    private void EnsureSws(int width, int height, AVPixelFormat srcFmt)
    {
        if (_sws != null) return;
        _sws = ffmpeg.sws_getContext(width, height, srcFmt,
            width, height, AVPixelFormat.AV_PIX_FMT_NV12,
            1, null, null, null);
    }

    public void SetBitrate(int bitrate)
    {
        lock (_lock)
        {
            Bitrate = bitrate;
            if (_ctx != null)
                _ctx->bit_rate = bitrate;
        }
    }

    private void Cleanup()
    {
        if (_sws != null) { ffmpeg.sws_freeContext(_sws); _sws = null; }
        if (_swsBgra != null) { ffmpeg.sws_freeContext(_swsBgra); _swsBgra = null; }
        if (_pkt != null) { var p = _pkt; ffmpeg.av_packet_free(&p); _pkt = null; }
        if (_frame != null) { var f = _frame; ffmpeg.av_frame_free(&f); _frame = null; }
        if (_ctx != null) { var c = _ctx; ffmpeg.avcodec_free_context(&c); _ctx = null; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_lock) { Cleanup(); }
    }
}