using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace CIM.Desktop;

internal static class ScreenDecoder
{
    private const int DecompressMode = 1, Bgra = 8;
    private const int Width = 5, Height = 6, ScanLimit = 13, MaxMemory = 23, MaxPixels = 24;
    private const int PixelLimit = 1920 * 1080;
    private static volatile bool _accelerated = OperatingSystem.IsWindows() &&
        RuntimeInformation.ProcessArchitecture == Architecture.X64;

    // Called on the decode worker, only for JPEGs accepted by MeetingFrame.ValidJpeg.
    internal static Bitmap Decode(byte[] frame)
    {
        if (_accelerated)
        {
            try { return DecodeNative(frame); }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            {
                _accelerated = false;
            }
        }
        using var stream = new MemoryStream(frame, writable: false);
        return new Bitmap(stream);
    }

    private static WriteableBitmap DecodeNative(byte[] frame)
    {
        var decoder = tj3Init(DecompressMode);
        if (decoder == 0) throw new InvalidOperationException("无法初始化共享画面。");
        try
        {
            var length = (nuint)frame.Length;
            if (tj3Set(decoder, MaxPixels, PixelLimit) != 0 || tj3Set(decoder, MaxMemory, 32) != 0 ||
                tj3Set(decoder, ScanLimit, 64) != 0 || tj3DecompressHeader(decoder, frame, length) != 0)
                throw new InvalidDataException("无法读取共享画面。");
            int width = tj3Get(decoder, Width), height = tj3Get(decoder, Height);
            if (width is < 1 or > 1920 || height is < 1 or > 1920 || width * height > PixelLimit)
                throw new InvalidDataException("共享画面尺寸超出限制。");

            // Decode the same immutable frame straight into a fresh render surface.
            // The previous surface can still be in use by the compositor.
            var image = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Opaque);
            try
            {
                using var target = image.Lock();
                if (target.RowBytes < width * 4 || target.Size.Height != height ||
                    tj3Decompress8(decoder, frame, length, target.Address, target.RowBytes, Bgra) != 0)
                    throw new InvalidDataException("共享画面解码失败。");
                return image;
            }
            catch { image.Dispose(); throw; }
        }
        finally { tj3Destroy(decoder); }
    }

    [DllImport("turbojpeg")] private static extern nint tj3Init(int mode);
    [DllImport("turbojpeg")] private static extern void tj3Destroy(nint handle);
    [DllImport("turbojpeg")] private static extern int tj3Set(nint handle, int param, int value);
    [DllImport("turbojpeg")] private static extern int tj3Get(nint handle, int param);
    [DllImport("turbojpeg")] private static extern int tj3DecompressHeader(nint handle, byte[] data, nuint size);
    [DllImport("turbojpeg")] private static extern int tj3Decompress8(nint handle, byte[] data, nuint size,
        nint output, int pitch, int format);
}
