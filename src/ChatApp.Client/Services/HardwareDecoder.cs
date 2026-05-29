using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace ChatApp.Client.Services;

public unsafe class HardwareDecoder : IDisposable
{
    private AVCodecContext* _ctx;
    private AVFrame* _frame;
    private AVPacket* _pkt;
    private SwsContext* _sws;
    private int _lastWidth;
    private int _lastHeight;
    private bool _disposed;
    private readonly object _lock = new();

    public bool Initialize()
    {
        lock (_lock)
        {
            // Use software decoder - h264_cuvid outputs to GPU memory which sws_scale can't read
            AVCodec* codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_H264);
            if (codec == null)
            {
                AppLogger.Log("[Decoder] No H.264 decoder found");
                return false;
            }

            _ctx = ffmpeg.avcodec_alloc_context3(codec);
            _ctx->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
            _ctx->thread_count = 4;

            if (ffmpeg.avcodec_open2(_ctx, codec, null) < 0)
            {
                AppLogger.Log("[Decoder] Failed to open decoder");
                return false;
            }

            _frame = ffmpeg.av_frame_alloc();
            _pkt = ffmpeg.av_packet_alloc();

            AppLogger.Log("[Decoder] Initialized (software, 4 threads)");
            return true;
        }
    }

    private int _decodeCount;

    public byte[]? Decode(byte[] h264Data, out int width, out int height)
    {
        width = 0;
        height = 0;

        lock (_lock)
        {
            if (_ctx == null || _frame == null || _pkt == null) return null;

            fixed (byte* ptr = h264Data)
            {
                _pkt->data = ptr;
                _pkt->size = h264Data.Length;

                int ret = ffmpeg.avcodec_send_packet(_ctx, _pkt);
                if (ret < 0)
                {
                    if (_decodeCount < 5)
                        AppLogger.Log($"[Decoder] send_packet failed: {ret}");
                    return null;
                }

                ret = ffmpeg.avcodec_receive_frame(_ctx, _frame);
                if (ret < 0)
                {
                    if (_decodeCount < 5)
                        AppLogger.Log($"[Decoder] receive_frame failed: {ret}");
                    return null;
                }

                _decodeCount++;
                if (_decodeCount <= 3)
                    AppLogger.Log($"[Decoder] Frame #{_decodeCount} {_frame->width}x{_frame->height} fmt={(AVPixelFormat)_frame->format}");

                width = _frame->width;
                height = _frame->height;

                return ConvertToBgr(width, height);
            }
        }
    }

    private byte[]? ConvertToBgr(int width, int height)
    {
        if (_sws == null || _lastWidth != width || _lastHeight != height)
        {
            if (_sws != null) ffmpeg.sws_freeContext(_sws);
            _sws = ffmpeg.sws_getContext(width, height, (AVPixelFormat)_frame->format,
                width, height, AVPixelFormat.AV_PIX_FMT_BGR24,
                1, null, null, null);
            _lastWidth = width;
            _lastHeight = height;
        }

        if (_sws == null) return null;

        var bgrSize = width * height * 3;
        var bgr = new byte[bgrSize];

        fixed (byte* dstPtr = bgr)
        {
            var dstData = new byte_ptrArray4();
            dstData[0] = dstPtr;
            var dstLinesize = new int_array4();
            dstLinesize[0] = width * 3;

            var srcData = new byte_ptrArray4();
            srcData[0] = _frame->data[0];
            srcData[1] = _frame->data[1];
            srcData[2] = _frame->data[2];
            srcData[3] = _frame->data[3];
            var srcLinesize = new int_array4();
            srcLinesize[0] = _frame->linesize[0];
            srcLinesize[1] = _frame->linesize[1];
            srcLinesize[2] = _frame->linesize[2];
            srcLinesize[3] = _frame->linesize[3];

            ffmpeg.sws_scale(_sws, srcData, srcLinesize, 0, height, dstData, dstLinesize);
        }

        return bgr;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_lock)
        {
            if (_sws != null) { ffmpeg.sws_freeContext(_sws); _sws = null; }
            if (_pkt != null) { var p = _pkt; ffmpeg.av_packet_free(&p); _pkt = null; }
            if (_frame != null) { var f = _frame; ffmpeg.av_frame_free(&f); _frame = null; }
            if (_ctx != null) { var c = _ctx; ffmpeg.avcodec_free_context(&c); _ctx = null; }
        }
    }
}
