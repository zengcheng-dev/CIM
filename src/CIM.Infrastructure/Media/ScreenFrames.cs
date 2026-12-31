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
    private ImageCodecInfo? _jpeg;
    private readonly MemoryStream _output = new(ScreenProfile.FullHd.MaxBytes);
    private readonly StringBuilder _desktopName = new(64);
    private DesktopBuffer? _screen;
    private SKBitmap? _scaled;
    private SKPixmap? _scaledPixels;
    private ScreenProfile? _profile;
    private int _quality, _width;
    private byte[] _previous = [];
    private byte[]? _jpegFrame;
    private long _lastSent;

    internal byte[]? Capture(ScreenProfile profile, long now, CancellationToken token)
    {
        EnsureInteractiveDesktop();
        int width = GetSystemMetrics(0), height = GetSystemMetrics(1); // Primary monitor only
        if (width <= 0 || height <= 0) throw new InvalidOperationException("未检测到主屏幕。");
        if (_screen == null || _screen.Pixels.Width != width || _screen.Pixels.Height != height)
        {
            _screen?.Dispose();
            _screen = new DesktopBuffer(width, height);
        }
        token.ThrowIfCancellationRequested();
        _screen.CopyDesktop();
        // A lock screen or UAC prompt may have appeared during the copy.
        EnsureInteractiveDesktop();
        token.ThrowIfCancellationRequested();
        return Encode(_screen.Pixels, profile, now);
    }

    internal byte[]? Encode(SKPixmap source, ScreenProfile profile, long now)
    {
        double scale = Math.Min(1, Math.Min((double)profile.Width / source.Width, (double)profile.Height / source.Height));
        if (scale < 1)
        {
            var width = Math.Max(1, (int)Math.Round(source.Width * scale));
            var height = Math.Max(1, (int)Math.Round(source.Height * scale));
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
        }

        // Compare every output pixel. Small edits must be visible even when most of a slide is still.
        var pixels = source.GetPixelSpan();
        if (_profile == profile && _jpegFrame != null && source.Width == _width && pixels.SequenceEqual(_previous))
        {
            if (now - _lastSent < 1000) return null;
            _lastSent = now;
            return _jpegFrame; // Refresh late joiners without encoding another copy.
        }
        if (_profile != profile) _quality = profile.Quality;
        _profile = profile;
        _width = source.Width;
        if (_previous.Length != pixels.Length) _previous = GC.AllocateUninitializedArray<byte>(pixels.Length);
        pixels.CopyTo(_previous);

        // The bitmap borrows the DIB or the scaled surface, keeping the full-size frame out of the managed heap.
        using var image = _encoder != null ? null : new Bitmap(source.Width, source.Height, source.RowBytes,
            PixelFormat.Format32bppRgb, source.GetPixels());
        using var settings = _encoder != null ? null : new EncoderParameters(1);
        int quality = _quality;
        for (int attempt = 0; ; attempt++)
        {
            int length;
            if (_encoder != null) length = _encoder.Compress(source, quality);
            else
            {
                _jpeg ??= ImageCodecInfo.GetImageEncoders().Single(c => c.FormatID == ImageFormat.Jpeg.Guid);
                _output.SetLength(0);
                settings!.Param[0]?.Dispose();
                settings.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                image!.Save(_output, _jpeg, settings);
                length = checked((int)_output.Length);
            }
            if (length <= profile.MaxBytes)
            {
                // A slide following a video should immediately regain the profile's text quality.
                if (attempt == 0 && quality < profile.Quality && length < profile.MaxBytes / 3)
                {
                    quality = profile.Quality;
                    continue;
                }
                _quality = length < profile.MaxBytes * 0.72 ? Math.Min(profile.Quality, quality + 4) : quality;
                _lastSent = now;
                return _jpegFrame = _encoder?.Copy() ?? _output.ToArray();
            }
            // Lower quality proportionally, remembering it across frames to avoid repeated retries.
            if (quality == 1) { _jpegFrame = null; return null; }
            quality = attempt >= 2 ? 1 : Math.Max(1, (int)(quality * 0.88 * profile.MaxBytes / length));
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
                if (!BitBlt(_dc, 0, 0, Pixels.Width, Pixels.Height, desktop, 0, 0, 0x00CC0020) || !GdiFlush())
                    throw new InvalidOperationException("无法读取主屏幕。");
            }
            finally { ReleaseDC(0, desktop); }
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
        _screen?.Dispose();
        _scaledPixels?.Dispose();
        _scaled?.Dispose();
        _encoder?.Dispose();
        _output.Dispose();
    }
}
