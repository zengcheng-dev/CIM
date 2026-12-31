using System.Numerics;
using CIM.Core;
using FFmpeg.AutoGen;

namespace CIM.Infrastructure;

// One decoder per screen stream, used serially on its decode worker. The caller
// owns and locks the BGRA surface for the duration of Decode.
internal sealed unsafe class HevcDecoder : IDisposable
{
    private readonly int _width, _height;
    private readonly AVCodecContext_get_format _selectFormat;
    private readonly byte*[] _input = new byte*[4], _output = new byte*[4];
    private readonly int[] _strides = new int[4], _outputStride = new int[4];
    private AVCodecContext* _context;
    private AVFrame* _frame;
    private AVFrame* _download;
    private AVFrame* _held;
    private readonly HevcReadback _readback = new();
    private AVPacket* _packet;
    private SwsContext* _conversion;
    private int _poolWidth, _poolHeight;
    private byte[]? _chroma;
    private bool _started;

    internal string Name { get; private set; } = "HEVC";

    internal HevcDecoder(int width, int height, bool hardware = true)
    {
        if (width is < 2 or > ScreenProfile.MaxDimension || height is < 2 or > ScreenProfile.MaxDimension ||
            (width | height) % 2 != 0 || width * height > ScreenProfile.MaxPixels)
            throw new InvalidDataException("共享画面尺寸无效。");
        _width = width;
        _height = height;
        _selectFormat = SelectFormat; // Keep the native callback alive until avcodec_free_context.
        try
        {
            _frame = ffmpeg.av_frame_alloc();
            _download = ffmpeg.av_frame_alloc();
            _held = ffmpeg.av_frame_alloc();
            _packet = ffmpeg.av_packet_alloc();
            if (_frame == null || _download == null || _held == null || _packet == null) throw new OutOfMemoryException();
            Open(hardware);
        }
        catch { Dispose(); throw; }
    }

    private void Open(bool hardware)
    {
        var codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_HEVC);
        if (codec == null) throw new InvalidOperationException("未找到 HEVC 解码器。");
        _context = ffmpeg.avcodec_alloc_context3(codec);
        if (_context == null) throw new OutOfMemoryException();
        _context->max_pixels = ScreenProfile.MaxPixels;
        _context->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
        _context->err_recognition = ffmpeg.AV_EF_EXPLODE;
        _context->thread_count = 2;
        _context->thread_type = ffmpeg.FF_THREAD_SLICE; // Never queue frames for frame threading.
        _context->get_format = _selectFormat;
        if (hardware && OperatingSystem.IsWindows())
        {
            for (int i = 0; ; i++)
            {
                var config = ffmpeg.avcodec_get_hw_config(codec, i);
                if (config == null) break;
                if (config->pix_fmt != AVPixelFormat.AV_PIX_FMT_D3D11 ||
                    (config->methods & (int)AvCodecHwConfigMethod.AV_CODEC_HW_CONFIG_METHOD_HW_DEVICE_CTX) == 0)
                    continue;
                AVBufferRef* device = null;
                if (ffmpeg.av_hwdevice_ctx_create(&device, config->device_type, null, null, 0) >= 0)
                    _context->hw_device_ctx = device; // The codec context takes ownership.
                break;
            }
        }
        if (ffmpeg.avcodec_open2(_context, codec, null) < 0)
        {
            if (_context->hw_device_ctx == null) throw new InvalidOperationException("无法打开 HEVC 解码器。");
            FreeCodec();
            Open(false);
        }
    }

    private AVPixelFormat SelectFormat(AVCodecContext* ctx, AVPixelFormat* offered)
    {
        // Reject incompatible streams before creating the driver's surface pool.
        if (ctx->width != _width || ctx->height != _height || ctx->profile != ffmpeg.AV_PROFILE_HEVC_MAIN ||
            ctx->coded_width > ScreenProfile.MaxDimension || ctx->coded_height > ScreenProfile.MaxDimension ||
            ctx->sw_pix_fmt != AVPixelFormat.AV_PIX_FMT_YUV420P) return AVPixelFormat.AV_PIX_FMT_NONE;
        var fallback = AVPixelFormat.AV_PIX_FMT_NONE;
        for (; *offered != AVPixelFormat.AV_PIX_FMT_NONE; offered++)
        {
            if (*offered == AVPixelFormat.AV_PIX_FMT_D3D11 && ctx->hw_device_ctx != null) return *offered;
            if (*offered == AVPixelFormat.AV_PIX_FMT_YUV420P) fallback = *offered;
        }
        return fallback;
    }

    // A reference-only frame stays on the decoder. In particular, do not
    // stall the GPU for a texture download when a fresher frame is waiting.
    internal bool Advance(ReadOnlySpan<byte> annexB) => Process(annexB, 0, 0, false);

    private bool ValidTarget(nint target, int rowBytes) =>
        target != 0 && rowBytes >= _width * 4 && rowBytes <= 65536 && rowBytes % 4 == 0 &&
        (nuint)target <= nuint.MaxValue - (nuint)(rowBytes * _height);

    internal bool Decode(ReadOnlySpan<byte> annexB, nint target, int rowBytes) =>
        ValidTarget(target, rowBytes) && Process(annexB, target, rowBytes, false);

    internal bool HasPending => _readback.HasPending;

    internal void DiscardPending()
    {
        _readback.Discard();
        if (_held != null && _held->data[0] != null) ffmpeg.av_frame_unref(_held);
    }

    // If an image is ready, it belongs to the previous submission while
    // HasPending is true, otherwise to this one (CPU or synchronous fallback).
    internal bool DecodeBuffered(ReadOnlySpan<byte> annexB, nint target, int rowBytes, out bool ready)
    {
        bool hadPrevious = HasPending;
        bool ok = ValidTarget(target, rowBytes) && Process(annexB, target, rowBytes, true);
        ready = ok && (hadPrevious || !HasPending);
        return ok;
    }

    internal bool Flush(nint target, int rowBytes)
    {
        if (!HasPending || !ValidTarget(target, rowBytes)) return false;
        try
        {
            return _readback.TryRead(_held, target, rowBytes, submit: false, buffered: false) ||
                ConvertFrame(_held, target, rowBytes, gpu: true);
        }
        finally { DiscardPending(); }
    }

    private bool Process(ReadOnlySpan<byte> annexB, nint target, int rowBytes, bool buffered)
    {
        ObjectDisposedException.ThrowIf(_context == null, this);
        if (annexB.Length is < 6 or > ScreenProfile.MaxFrameBytes ||
            annexB is not ([0, 0, 1, ..] or [0, 0, 0, 1, ..])) return false;

        // A decoder can read AV_INPUT_BUFFER_PADDING_SIZE bytes beyond the packet.
        // av_new_packet allocates that zeroed tail even for a tightly packed span.
        if (ffmpeg.av_new_packet(_packet, annexB.Length) < 0) throw new OutOfMemoryException();
        try
        {
            annexB.CopyTo(new Span<byte>(_packet->data, annexB.Length));
            var ok = ReadFrame(target, rowBytes, buffered);
            // A working D3D11 device need not support HEVC. Only replay the first
            // independent access unit; midstream failures require a fresh keyframe.
            if (!ok && !_started && _context->hw_device_ctx != null)
            {
                FreeCodec();
                Open(false);
                ok = ReadFrame(target, rowBytes, buffered);
            }
            _started |= ok;
            return ok;
        }
        finally { ffmpeg.av_packet_unref(_packet); }
    }

    private bool ReadFrame(nint target, int rowBytes, bool buffered)
    {
        try
        {
            if (ffmpeg.avcodec_send_packet(_context, _packet) < 0 ||
                ffmpeg.avcodec_receive_frame(_context, _frame) < 0) return false;
            if (_frame->width != _width || _frame->height != _height || _context->has_b_frames != 0 ||
                _frame->pict_type is not (AVPictureType.AV_PICTURE_TYPE_I or AVPictureType.AV_PICTURE_TYPE_P) ||
                (_frame->flags & (ffmpeg.AV_FRAME_FLAG_CORRUPT | ffmpeg.AV_FRAME_FLAG_INTERLACED)) != 0 ||
                _frame->decode_error_flags != 0 ||
                _frame->colorspace is not (AVColorSpace.AVCOL_SPC_UNSPECIFIED or AVColorSpace.AVCOL_SPC_BT709) ||
                _frame->color_range is not (AVColorRange.AVCOL_RANGE_UNSPECIFIED or AVColorRange.AVCOL_RANGE_MPEG) ||
                _frame->color_primaries is not (AVColorPrimaries.AVCOL_PRI_UNSPECIFIED or AVColorPrimaries.AVCOL_PRI_BT709) ||
                _frame->color_trc is not (AVColorTransferCharacteristic.AVCOL_TRC_UNSPECIFIED or AVColorTransferCharacteristic.AVCOL_TRC_BT709))
                return false;

            bool gpu = _frame->format == (int)AVPixelFormat.AV_PIX_FMT_D3D11;
            if (target == 0) return true;
            if (!buffered) DiscardPending();
            if (gpu && _readback.TryRead(_frame, target, rowBytes, submit: true, buffered: buffered))
            {
                if (buffered)
                {
                    // Retain just the most recent slice, including its FFmpeg
                    // device lock and a fallback if the final Map fails.
                    ffmpeg.av_frame_unref(_held);
                    ffmpeg.av_frame_move_ref(_held, _frame);
                }
                Name = "D3D11VA";
                return true;
            }
            DiscardPending();
            return ConvertFrame(_frame, target, rowBytes, gpu);
        }
        finally { ffmpeg.av_frame_unref(_frame); }
    }

    private bool ConvertFrame(AVFrame* frame, nint target, int rowBytes, bool gpu)
    {
        var pixels = frame;
        if (gpu)
        {
            if (!Download(frame)) return false;
            pixels = _download;
        }
        var format = gpu ? AVPixelFormat.AV_PIX_FMT_NV12 : AVPixelFormat.AV_PIX_FMT_YUV420P;
        if (pixels->format != (int)format || pixels->width != _width || pixels->height != _height)
            return false;
        for (uint i = 0; i < (gpu ? 2 : 3); i++)
        {
            if (pixels->data[i] == null || pixels->linesize[i] < (i == 0 || gpu ? _width : _width / 2))
                return false;
            _input[i] = pixels->data[i];
            _strides[i] = pixels->linesize[i];
        }
        if (gpu && ScreenBgra.TryConvert(_width, _height,
            new ReadOnlySpan<byte>(_input[0], checked(_strides[0] * (_height - 1) + _width)), _strides[0],
            new ReadOnlySpan<byte>(_input[1], checked(_strides[1] * (_height / 2 - 1) + _width)), _strides[1],
            new Span<byte>((void*)target, rowBytes * (_height - 1) + _width * 4), rowBytes))
        {
            Name = "D3D11VA";
            return true;
        }
        if (_conversion == null) SetConversion();
        int pitch = (_width / 2 + 31) & ~31;
        int plane = pitch * (_height / 2) + 64; // Padding for swscale's vector reads.
        if (gpu) _chroma ??= new byte[plane * 2];
        fixed (byte* u = _chroma)
        {
            if (gpu) SplitChroma(u, u + plane, pitch);
            _output[0] = (byte*)target;
            _outputStride[0] = rowBytes;
            if (ffmpeg.sws_scale(_conversion, _input, _strides, 0, _height, _output, _outputStride) != _height)
                return false;
        }
        Name = gpu ? "D3D11VA" : "CPU";
        return true;
    }

    private bool Download(AVFrame* frame)
    {
        if (frame->hw_frames_ctx == null) return false;
        var pool = (AVHWFramesContext*)frame->hw_frames_ctx->data;
        if (pool == null || pool->sw_format != AVPixelFormat.AV_PIX_FMT_NV12 ||
            pool->width < _width || pool->height < _height ||
            pool->width > ScreenProfile.MaxDimension || pool->height > ScreenProfile.MaxDimension)
            return false;
        // FFmpeg allocates for the underlying texture, which may include rows
        // below the visible rectangle. Reuse only while that geometry matches.
        if (_poolWidth != pool->width || _poolHeight != pool->height)
        {
            ffmpeg.av_frame_unref(_download);
            _poolWidth = pool->width;
            _poolHeight = pool->height;
            _download->format = (int)AVPixelFormat.AV_PIX_FMT_NV12;
        }
        return ffmpeg.av_hwframe_transfer_data(_download, frame, 0) >= 0;
    }

    // Windows NV12 stores each UV pair as the low and high bytes of a word.
    // Splitting only chroma lets swscale use its faster planar BGRA conversion
    // without duplicating the luma plane or allocating a second full frame.
    private void SplitChroma(byte* u, byte* v, int pitch)
    {
        int half = _width / 2, step = Vector<byte>.Count;
        for (int y = 0; y < _height / 2; y++)
        {
            var pairs = new ReadOnlySpan<ushort>(_input[1] + y * _strides[1], half);
            var us = new Span<byte>(u + y * pitch, half);
            var vs = new Span<byte>(v + y * pitch, half);
            int x = 0;
            for (; x <= half - step; x += step)
            {
                var a = new Vector<ushort>(pairs[x..]);
                var b = new Vector<ushort>(pairs[(x + step / 2)..]);
                Vector.Narrow(a, b).CopyTo(us[x..]);
                Vector.Narrow(a >> 8, b >> 8).CopyTo(vs[x..]);
            }
            for (; x < half; x++)
            {
                us[x] = (byte)(pairs[x] & 255);
                vs[x] = (byte)(pairs[x] >> 8);
            }
        }
        _input[1] = u;
        _input[2] = v;
        _strides[1] = _strides[2] = pitch;
    }

    private void SetConversion()
    {
        var flags = SwsFlags.SWS_FAST_BILINEAR;
        if (_width % 8 != 0) flags |= SwsFlags.SWS_FULL_CHR_H_INT;
        _conversion = ffmpeg.sws_getContext(_width, _height, AVPixelFormat.AV_PIX_FMT_YUV420P,
            _width, _height, AVPixelFormat.AV_PIX_FMT_BGRA, (int)flags, null, null, null);
        if (_conversion == null) throw new InvalidOperationException("无法初始化共享画面转换。");
        var matrix = *(int_array4*)ffmpeg.sws_getCoefficients(ffmpeg.SWS_CS_ITU709);
        if (ffmpeg.sws_setColorspaceDetails(_conversion, in matrix, 0, in matrix, 1, 0, 65536, 65536) < 0)
            throw new InvalidOperationException("无法设置共享画面色彩。");
    }

    private void FreeCodec()
    {
        _readback.Dispose();
        DiscardPending();
        fixed (AVCodecContext** codec = &_context) ffmpeg.avcodec_free_context(codec);
        GC.KeepAlive(_selectFormat);
    }

    public void Dispose()
    {
        if (_conversion != null) ffmpeg.sws_freeContext(_conversion);
        _conversion = null;
        _chroma = null;
        fixed (AVPacket** packet = &_packet) ffmpeg.av_packet_free(packet);
        fixed (AVFrame** frame = &_frame) ffmpeg.av_frame_free(frame);
        fixed (AVFrame** download = &_download) ffmpeg.av_frame_free(download);
        FreeCodec();
        fixed (AVFrame** held = &_held) ffmpeg.av_frame_free(held);
    }
}
