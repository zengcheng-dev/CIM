using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using CIM.Core;
using SkiaSharp;

namespace CIM.Infrastructure;

[SupportedOSPlatform("windows")]
internal sealed class ScreenFrames : IDisposable
{
    private readonly ScreenEncoder? _encoder = ScreenEncoder.Create();
    private readonly ScreenMotion _motion = new();
    internal string Codec => _motion.Name ?? "JPEG";
    internal Action<TimeSpan, TimeSpan>? VideoEncoded { get; init; }
    private ImageCodecInfo? _jpeg;
    private readonly MemoryStream _output = new();
    private readonly StringBuilder _desktopName = new(64);
    private readonly DesktopBuffer?[] _screens = new DesktopBuffer?[2];
    private DxgiDesktop? _duplication;
    private (int Width, int Height) _captureSize;
    private DesktopBuffer? _latestBuffer;
    private SKBitmap? _scaled;
    private SKPixmap? _scaledPixels;
    private ScreenProfile? _profile;
    internal const int SettleMs = 150;
    private bool _motionColor;
    private int _previousBudget;
    private int _motionQuality;
    private long _lastChange;
    private bool _sharpen;
    private byte[]? _jpegFrame;
    private long _lastSent;

    // Capture into the alternate DIB while the previous one is compressed. Both
    // sides may read the previous DIB, but only the capture thread writes to it.
    // At most one frame can wait behind the encoder, including during shutdown.
    internal void Run(Func<int, CancellationToken, SKPixmap> capture, Func<ScreenProfile>? select,
        Action<ScreenProfile, byte[]> send, CancellationToken token)
    {
        using var pacer = new ScreenPacer(token);
        var load = new CaptureLoad();
        long deadline = Stopwatch.GetTimestamp();
        int slot = 0;
        SKPixmap? previous = null;
        ScreenProfile? active = null;
        Task<TimeSpan>? pending = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                pacer.WaitUntil(deadline);
                long start = Stopwatch.GetTimestamp();
                var source = capture(slot, token);
                var change = ScreenBand.Changed(source, previous);
                bool same = change == default;
                // Never reuse the old buffer while its reader is still active.
                var encodeTime = pending?.GetAwaiter().GetResult() ?? TimeSpan.Zero;
                pending = null;
                token.ThrowIfCancellationRequested();
                if (active != null)
                    load.Observe(active, encodeTime);
                // A slow desktop read cannot be sped up by blurring the JPEG. Only
                // encoder work should influence the CPU ceiling. Restore detail at rest.
                var network = select?.Invoke() ?? ScreenProfile.Native;
                var ceiling = same ? network : load.Select(network);
                var (width, height) = ceiling.SizeFor(source.Width, source.Height);
                if (active == null || active.Width != width || active.Height != height || active.Level != ceiling.Level ||
                    active.MotionBytesPerSecond != ceiling.MotionBytesPerSecond || active.PreferDetail != ceiling.PreferDetail)
                    active = ceiling with { Width = width, Height = height };
                var profile = active;
                long now = Environment.TickCount64;
                if (!same || _motion.Active || _jpegFrame == null || ceiling != _profile || RefreshDue(now))
                {
                    pending = Task.Run(() =>
                    {
                        long encoding = Stopwatch.GetTimestamp();
                        token.ThrowIfCancellationRequested();
                        var frame = EncodeScreen(source, network, ceiling, now, change);
                        var elapsed = Stopwatch.GetElapsedTime(encoding);
                        if (frame != null && !token.IsCancellationRequested)
                        {
                            if (VideoEncoded != null && _motion.Active)
                                VideoEncoded(Stopwatch.GetElapsedTime(start, encoding), elapsed);
                            send(profile, frame);
                        }
                        return elapsed;
                    }, token);
                }
                previous = source;
                slot ^= 1;
                deadline = NextDeadline(deadline, start);
            }
        }
        finally { pending?.GetAwaiter().GetResult(); }
    }

    // Anchor the 60 Hz clock to the session. A stall skips expired slots, rather
    // than adding timer drift to every frame or trying to catch up in a burst.
    internal static long NextDeadline(long deadline, long started)
    {
        const int fps = ScreenProfile.TargetFps;
        long interval = (Stopwatch.Frequency + fps / 2) / fps;
        return deadline + (1 + Math.Max(0, started - deadline) / interval) * interval;
    }

    internal static bool Identical(SKPixmap source, SKPixmap? previous) =>
        ScreenBand.Changed(source, previous) == default;

    internal SKPixmap Capture(int slot, CancellationToken token)
    {
        EnsureInteractiveDesktop();
        int width = GetSystemMetrics(0), height = GetSystemMetrics(1); // Primary monitor only
        if (width <= 0 || height <= 0) throw new InvalidOperationException("未检测到主屏幕。");
        if (width > 16384 || height > 16384 || (long)width * height > 8192 * 4320)
            throw new InvalidOperationException("主屏幕尺寸超出采集上限。");
        // A DXGI timeout reuses the previous pixels. The next capture must still
        // target the other DIB, even when the encoder is finishing a sharp still.
        if (_latestBuffer != null && _screens[slot] == _latestBuffer) slot ^= 1;
        ref var screen = ref _screens[slot];
        if (screen == null || screen.Pixels.Width != width || screen.Pixels.Height != height)
        {
            screen?.Dispose();
            screen = new DesktopBuffer(width, height);
        }
        token.ThrowIfCancellationRequested();
        if (_captureSize != (width, height))
        {
            _captureSize = (width, height);
            _duplication?.Dispose();
            _duplication = null;
            _latestBuffer = null;
            try { _duplication = DxgiDesktop.TryCreate(width, height); }
            catch (Exception ex) { Debug.WriteLine(ex.Message); }
        }
        if (_duplication != null)
        {
            try
            {
                if (_duplication.TryCopy(screen.Pixels, out var drawPointer))
                {
                    if (drawPointer) screen.DrawPointer();
                    _latestBuffer = screen;
                }
            }
            catch (Exception ex)
            {
                // A driver or mode change can invalidate the duplication interface.
                Debug.WriteLine(ex.Message);
                _duplication.Dispose();
                _duplication = null;
                EnsureInteractiveDesktop();
            }
        }
        if (_duplication == null || _latestBuffer == null)
        {
            screen.CopyDesktop();
            _latestBuffer = screen;
        }
        // A lock screen or UAC prompt may have appeared during the copy.
        EnsureInteractiveDesktop();
        token.ThrowIfCancellationRequested();
        return _latestBuffer.Pixels;
    }

    internal byte[]? EncodeScreen(SKPixmap source, ScreenProfile network, ScreenProfile ceiling,
        long now, ScreenBand change)
    {
        if (_motion.TryEncode(source, network, change, now, out var packet))
        {
            _jpegFrame = null;
            return packet;
        }
        return Encode(source, ceiling, now, change == default, change);
    }

    private bool RefreshDue(long now) => _sharpen ? now - _lastChange >= SettleMs : now - _lastSent >= 1000;

    internal byte[]? Encode(SKPixmap source, ScreenProfile profile, long now, bool same = false, ScreenBand change = default)
    {
        if (same && _profile == profile && _jpegFrame != null)
        {
            if (!RefreshDue(now)) return null;
            if (!_sharpen)
            {
                _lastSent = now;
                return _jpegFrame; // Refresh late joiners without scaling or encoding again.
            }
        }
        var (width, height) = profile.SizeFor(source.Width, source.Height);
        if (width != source.Width || height != source.Height)
        {
            if (_scaledPixels == null || _scaledPixels.Width != width || _scaledPixels.Height != height)
            {
                _scaledPixels?.Dispose();
                _scaled?.Dispose();
                _scaled = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
                _scaledPixels = _scaled.PeekPixels();
            }
            if (!source.ScalePixels(_scaledPixels, SKFilterQuality.Low))
                throw new InvalidOperationException("无法缩放屏幕画面。");
            source = _scaledPixels;
            change = default; // Resampling can affect rows outside the original band.
        }

        bool moving = !same && _jpegFrame != null && now - _lastChange is >= 0 and < SettleMs;
        if (!same) _lastChange = now;

        // The bitmap borrows the DIB or the scaled surface, keeping the full-size frame out of the managed heap.
        using var image = _encoder != null ? null : new Bitmap(source.Width, source.Height, source.RowBytes,
            PixelFormat.Format32bppRgb, source.GetPixels());
        using var settings = _encoder != null ? null : new EncoderParameters(1);
        // 4:2:0 loses the color of thin text strokes before JPEG quantization.
        // Preserve every chroma sample on stills and while the link has headroom.
        // For mostly stationary documents only the changed bands cross the wire.
        // Spending the per-frame network allowance on the whole image blurs
        // otherwise unchanged text whenever the pointer moves.
        int target = profile.PreferDetail ? ScreenProfile.MaxFrameBytes * 7 / 8 :
            profile.MotionBytesPerSecond / ScreenProfile.TargetFps;
        int motionCeiling = profile.PreferDetail ? Math.Min(76, profile.Quality) : profile.Level == 0 ? 88 : profile.Quality;
        int floor = width * height >= 4_000_000 ? 16 : 6;
        bool faster = target > _previousBudget;
        int quality = moving ? Math.Min(motionCeiling, _motionQuality + (faster ? 12 : 0)) : 93;
        bool resetDetail = profile.PreferDetail && (faster || _profile?.Level != profile.Level);
        if (resetDetail && moving) quality = motionCeiling;
        bool keepColor = (profile.PreferDetail || profile.Level == 0) && (_motionColor || faster || resetDetail);
        bool color = _encoder != null && (!moving || (keepColor && quality >= 52 && width * height <= 4_000_000));
        _profile = profile;
        _previousBudget = target;
        for (int attempt = 0; ; attempt++)
        {
            int length;
            byte[]? patched = null;
            if (_encoder != null)
            {
                if (attempt == 0 && moving && _jpegFrame != null)
                    patched = _encoder.TryPatch(source, quality, color, _jpegFrame, change);
                length = patched?.Length ?? _encoder.Compress(source, quality, color);
            }
            else
            {
                _jpeg ??= ImageCodecInfo.GetImageEncoders().Single(c => c.FormatID == ImageFormat.Jpeg.Guid);
                _output.SetLength(0);
                settings!.Param[0]?.Dispose();
                settings.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                image!.Save(_output, _jpeg, settings);
                length = checked((int)_output.Length);
            }
            // During motion only the hard wire limit justifies a second compression.
            // On a large monitor even a nearly blank JPEG can fill one frame's budget.
            if (length <= ScreenProfile.MaxFrameBytes && (moving || length <= profile.MaxBytes || quality <= floor))
            {
                // Use hysteresis to avoid changing chroma mode back and forth
                // while scrolling a page whose size is near the budget.
                _motionColor = color ? length < target * 1.35 : length < target * 0.62 && quality >= 72;
                var next = length > target
                    ? (int)(quality * Math.Max(0.45, 0.97 * target / length))
                    : length < target * 0.92 ? quality + (length < target * 0.7 ? 6 : 2) : quality;
                // A change to the JPEG tables would invalidate every unchanged
                // strip. Keep the successful setting until motion actually grows.
                if (moving && profile.PreferDetail)
                {
                    _motionColor = color;
                    _motionQuality = quality;
                }
                else _motionQuality = Math.Clamp(next, floor, motionCeiling);
                _sharpen = moving;
                _lastSent = now;
                return _jpegFrame = patched ?? _encoder?.Copy() ?? _output.ToArray();
            }
            // Only take the last-resort Q1 path when the hard packet limit requires it.
            if (quality == 1) { _jpegFrame = null; return null; }
            bool hard = length > ScreenProfile.MaxFrameBytes;
            var ratio = (double)(hard ? ScreenProfile.MaxFrameBytes : profile.MaxBytes) / length;
            // Give a detailed still another chance before going to the lowest
            // quality. For motion, don't spend the next frame's time on retries.
            if (color && !moving && attempt == 0)
            {
                color = ratio > 0.62 && width * height <= 4_000_000;
                quality = Math.Clamp((int)(quality * Math.Sqrt(ratio)), 8, 80);
                continue;
            }
            color = false;
            quality = hard && attempt >= (moving ? 1 : 2) ? 1 :
                Math.Max(hard ? 1 : floor, (int)(quality * ratio * (ratio < 0.2 ? 0.35 : 0.85)));
        }
    }

    private void EnsureInteractiveDesktop()
    {
        var desktop = OpenInputDesktop(0, false, 1); // DESKTOP_READOBJECTS
        if (desktop != 0)
        {
            try
            {
                _desktopName.Clear();
                if (GetUserObjectInformationW(desktop, 2, _desktopName, _desktopName.Capacity * 2, out _) &&
                    _desktopName.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase)) return;
            }
            finally { CloseDesktop(desktop); }
        }
        throw new InvalidOperationException("当前桌面不可共享，请返回桌面后重新开启。");
    }

    // A top-down 32-bit DIB lets GDI, Skia and the JPEG encoder share the same native memory.
    // Create, copy and release the memory DC on the dedicated capture thread.
    private sealed class DesktopBuffer : IDisposable
    {
        private nint _dc, _bitmap, _saved;
        internal SKPixmap Pixels { get; private set; } = null!;

        public DesktopBuffer(int width, int height)
        {
            try
            {
                _dc = CreateCompatibleDC(0);
                if (_dc == 0) throw new InvalidOperationException("无法初始化屏幕共享。");
                var header = new BitmapHeader { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
                _bitmap = CreateDIBSection(_dc, ref header, 0, out var bits, 0, 0);
                if (_bitmap == 0 || bits == 0) throw new InvalidOperationException("无法分配共享画面缓冲区。");
                _saved = SelectObject(_dc, _bitmap);
                if (_saved == 0) throw new InvalidOperationException("无法连接共享画面缓冲区。");
                var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
                Pixels = new SKPixmap(info, bits, info.RowBytes);
            }
            catch { Dispose(); throw; }
        }

        public void CopyDesktop()
        {
            var desktop = GetDC(0);
            if (desktop == 0) throw new InvalidOperationException("无法访问主屏幕。");
            try
            {
                if (!BitBlt(_dc, 0, 0, Pixels.Width, Pixels.Height, desktop, 0, 0, 0x00CC0020))
                    throw new InvalidOperationException("无法读取主屏幕。");
                DrawPointer();
            }
            finally { ReleaseDC(0, desktop); }
        }

        public void DrawPointer()
        {
            ScreenPointer.DrawCurrent(_dc, Pixels.Width, Pixels.Height);
            if (!GdiFlush()) throw new InvalidOperationException("无法读取主屏幕。");
        }

        public void Dispose()
        {
            if (_dc == 0) return;
            Pixels?.Dispose();
            if (_saved != 0) SelectObject(_dc, _saved);
            if (_bitmap != 0) DeleteObject(_bitmap);
            DeleteDC(_dc);
            _dc = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct BitmapHeader
    {
        internal int Size, Width, Height;
        internal ushort Planes, Bits;
    }

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint device);
    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint device, ref BitmapHeader header, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint device, nint bitmap);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint handle);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint device);
    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(nint target, int x, int y, int width, int height, nint source, int sx, int sy, uint operation);
    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();
    [DllImport("user32.dll")]
    private static extern nint GetDC(nint window);
    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint window, nint device);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")]
    private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetUserObjectInformationW(nint handle, int index, StringBuilder name, int length, out int needed);
    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(nint desktop);

    public void Dispose()
    {
        _duplication?.Dispose();
        foreach (var screen in _screens) screen?.Dispose();
        _scaledPixels?.Dispose();
        _scaled?.Dispose();
        _motion.Dispose();
        _encoder?.Dispose();
        _output.Dispose();
    }
}
