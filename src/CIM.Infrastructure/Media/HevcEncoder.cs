using System.Diagnostics;
using System.Runtime.InteropServices;
using CIM.Core;
using FFmpeg.AutoGen;
using SkiaSharp;

namespace CIM.Infrastructure;

// One capture stream, one owner. The application initializes FFmpeg's native
// library path before probing. Never let FFmpeg choose a software HEVC encoder.
internal sealed unsafe class HevcEncoder : IDisposable
{
    private const int Fps = ScreenProfile.TargetFps, MaxPending = 4;
    // Reserve some headroom for the parameter sets and the hardware rate
    // controller's occasional overshoot. The packet size is still checked below.
    private const int MaxPictureBits = (ScreenProfile.MaxFrameBytes - 64 * 1024) * 8;
    private AVCodecContext* _codec;
    private SwsContext* _convert;
    private AVFrame* _frame;
    private AVPacket* _packet;
    private readonly byte*[] _source = new byte*[4], _planes = new byte*[4];
    private readonly int[] _stride = new int[4], _pitches = new int[4];
    private long _next;
    private int _pending;
    internal int Pending => _pending;
    internal string Name { get; }

    internal static HevcEncoder? TryCreate(int width, int height, int bitsPerSecond)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            width is <= 0 or > ScreenProfile.MaxDimension || height is <= 0 or > ScreenProfile.MaxDimension ||
            ((width | height) & 1) != 0 || width * height > ScreenProfile.MaxPixels || bitsPerSecond <= 0)
            return null;

        foreach (string name in new[] { "hevc_nvenc", "hevc_amf", "hevc_qsv" })
        {
            try
            {
                var codec = ffmpeg.avcodec_find_encoder_by_name(name);
                if (codec == null) continue;
                // Reuse an already primed device only if all probe pictures
                // have been consumed. Delayed encoders need a clean session.
                var test = new HevcEncoder(codec, name, width, height, bitsPerSecond);
                try
                {
                    test.Probe();
                    if (test.Pending == 0) return test;
                }
                catch { test.Dispose(); throw; }
                test.Dispose();
                return new HevcEncoder(codec, name, width, height, bitsPerSecond);
            }
            catch (Exception ex) { Debug.WriteLine($"{name}: {ex.Message}"); }
        }
        return null;
    }

    private HevcEncoder(AVCodec* codec, string name, int width, int height, int rate)
    {
        Name = name;
        try
        {
            _codec = ffmpeg.avcodec_alloc_context3(codec);
            if (_codec == null) throw new OutOfMemoryException();
            _codec->width = width;
            _codec->height = height;
            _codec->pix_fmt = AVPixelFormat.AV_PIX_FMT_NV12;
            _codec->profile = ffmpeg.AV_PROFILE_HEVC_MAIN;
            _codec->time_base = new AVRational { num = 1, den = Fps };
            _codec->framerate = new AVRational { num = Fps, den = 1 };
            _codec->gop_size = Fps;
            _codec->max_b_frames = 0;
            _codec->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
            _codec->bit_rate = _codec->rc_max_rate = rate;
            _codec->rc_buffer_size = Math.Min(rate / 6, MaxPictureBits);
            _codec->color_range = AVColorRange.AVCOL_RANGE_MPEG;
            _codec->colorspace = AVColorSpace.AVCOL_SPC_BT709;
            _codec->color_primaries = AVColorPrimaries.AVCOL_PRI_BT709;
            _codec->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_BT709;
            Configure();
            Check(ffmpeg.avcodec_open2(_codec, codec, null));
            if (_codec->has_b_frames != 0 || _codec->max_b_frames > 0)
                throw new InvalidOperationException("硬件编码器未禁用 B 帧。");

            _frame = ffmpeg.av_frame_alloc();
            _packet = ffmpeg.av_packet_alloc();
            if (_frame == null || _packet == null) throw new OutOfMemoryException();
            _frame->format = (int)_codec->pix_fmt;
            _frame->width = width;
            _frame->height = height;
            _frame->color_range = _codec->color_range;
            _frame->colorspace = _codec->colorspace;
            _frame->color_primaries = _codec->color_primaries;
            _frame->color_trc = _codec->color_trc;
            Check(ffmpeg.av_frame_get_buffer(_frame, 32));
            // No resize: preserve the luma sample at each source pixel. The
            // fast bilinear path can interpolate even across an unscaled row.
            if (ScreenNv12.Supported) return;
            _convert = ffmpeg.sws_getContext(width, height, AVPixelFormat.AV_PIX_FMT_BGRA,
                width, height, _codec->pix_fmt, (int)SwsFlags.SWS_POINT, null, null, null);
            if (_convert == null) throw new InvalidOperationException("无法初始化 NV12 转换。");
            var coefficients = *(int_array4*)ffmpeg.sws_getCoefficients(ffmpeg.SWS_CS_ITU709);
            Check(ffmpeg.sws_setColorspaceDetails(_convert, coefficients, 1, coefficients, 0, 0, 1 << 16, 1 << 16));
        }
        catch { Dispose(); throw; }
    }

    private void Configure()
    {
        void Set(string key, string value) => Check(ffmpeg.av_opt_set(_codec->priv_data, key, value, 0));
        switch (Name)
        {
            case "hevc_nvenc":
                Set("preset", "p2");
                Set("tune", "ull");
                Set("zerolatency", "1");
                Set("delay", "0");
                Set("forced-idr", "1");
                Set("rc", "cbr");
                break;
            case "hevc_amf":
                Set("usage", "ultralowlatency");
                Set("quality", "speed");
                Set("latency", "1");
                Set("async_depth", "1");
                Set("rc", "cbr");
                Set("skip_frame", "0");
                Check(ffmpeg.av_opt_set_int(_codec->priv_data, "max_au_size", MaxPictureBits, 0));
                Set("header_insertion_mode", "idr");
                Set("forced_idr", "1");
                break;
            case "hevc_qsv":
                // Restrict oneVPL/Media SDK to a hardware implementation.
                AVBufferRef* device = null;
                Check(ffmpeg.av_hwdevice_ctx_create(&device, AVHWDeviceType.AV_HWDEVICE_TYPE_QSV, "hw_any", null, 0));
                _codec->hw_device_ctx = device;
                Set("preset", "veryfast");
                Set("async_depth", "1");
                Set("gpb", "0");
                Set("forced_idr", "1");
                break;
        }
    }

    private void Probe()
    {
        using var blank = new SKBitmap(_codec->width, _codec->height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        blank.Erase(SKColors.Black);
        using var pixels = blank.PeekPixels();
        for (int i = 0; i <= MaxPending; i++)
        {
            var accessUnit = Encode(pixels, i == 0, out bool key);
            if (accessUnit == null) continue;
            if (!key) break;
            // Require one complete Annex B picture with in-band VPS, SPS and PPS.
            _ = ScreenHevc.Pack(accessUnit, pixels.Width, pixels.Height, 0, true);
            return;
        }
        throw new InvalidOperationException("硬件编码器没有输出可独立解码的 HEVC 首帧。");
    }

    internal byte[]? Encode(SKPixmap source, bool forceKey, out bool key)
    {
        ObjectDisposedException.ThrowIf(_codec == null, this);
        key = false;
        if (source.ColorType != SKColorType.Bgra8888 || source.Width != _codec->width ||
            source.Height != _codec->height || source.RowBytes < source.Width * 4 || source.GetPixels() == 0)
            throw new ArgumentException("共享画面尺寸或颜色格式变化。", nameof(source));
        Check(ffmpeg.av_frame_make_writable(_frame));
        _source[0] = (byte*)source.GetPixels();
        _stride[0] = source.RowBytes;
        for (uint i = 0; i < 2; i++)
        {
            _planes[i] = _frame->data[i];
            _pitches[i] = _frame->linesize[i];
        }
        if (ScreenNv12.Supported)
            ScreenNv12.Convert(source.GetPixelSpan<byte>(), source.RowBytes, source.Width, source.Height,
                new Span<byte>(_planes[0], checked(_pitches[0] * source.Height)), _pitches[0],
                new Span<byte>(_planes[1], checked(_pitches[1] * (source.Height / 2))), _pitches[1]);
        else if (ffmpeg.sws_scale(_convert, _source, _stride, 0, source.Height, _planes, _pitches) != _codec->height)
            throw new InvalidOperationException("NV12 画面转换不完整。");
        GC.KeepAlive(source);
        forceKey |= _next % Fps == 0;
        _frame->pts = _next++;
        _frame->duration = 1;
        _frame->pict_type = forceKey ? AVPictureType.AV_PICTURE_TYPE_I : AVPictureType.AV_PICTURE_TYPE_NONE;
        _frame->flags = forceKey ? ffmpeg.AV_FRAME_FLAG_KEY : 0;
        Check(ffmpeg.avcodec_send_frame(_codec, _frame));
        _pending++;
        int result = ffmpeg.avcodec_receive_packet(_codec, _packet);
        if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) && _pending <= MaxPending) return null;
        Check(result);
        _pending--;
        try
        {
            if (_packet->size <= 0 || _packet->size > ScreenProfile.MaxFrameBytes - ScreenHevc.HeaderSize)
                throw new InvalidDataException("HEVC 编码帧为空或超出单帧限制。");
            key = (_packet->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0;
            return new ReadOnlySpan<byte>(_packet->data, _packet->size).ToArray();
        }
        finally { ffmpeg.av_packet_unref(_packet); }
    }

    private static void Check(int status)
    {
        if (status >= 0) return;
        byte* text = stackalloc byte[128];
        string? message = ffmpeg.av_strerror(status, text, 128) == 0 ? Marshal.PtrToStringUTF8((nint)text) : null;
        throw new InvalidOperationException(message ?? $"HEVC 编码失败 ({status})");
    }

    public void Dispose()
    {
        if (_convert != null) { ffmpeg.sws_freeContext(_convert); _convert = null; }
        fixed (AVPacket** packet = &_packet) ffmpeg.av_packet_free(packet);
        fixed (AVFrame** frame = &_frame) ffmpeg.av_frame_free(frame);
        fixed (AVCodecContext** codec = &_codec) ffmpeg.avcodec_free_context(codec);
    }
}
