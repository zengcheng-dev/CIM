using System.Runtime.InteropServices;
using SkiaSharp;

namespace CIM.Infrastructure;

// One instance per capture loop. The native output buffer is reused, including over-budget
// retries. Only the final bounded JPEG is copied to the managed network queue.
internal sealed partial class ScreenEncoder : IDisposable
{
    private const int CompressMode = 0, Quality = 3, Subsampling = 4, Yuv444 = 0, Yuv420 = 2, Bgrx = 3, RestartRows = 19;
    private nint _handle, _output;
    private nuint _length;

    private ScreenEncoder() { }

    internal static ScreenEncoder? Create()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return null;
        var encoder = new ScreenEncoder();
        try
        {
            encoder._handle = tj3Init(CompressMode);
            if (encoder._handle != 0 && tj3Set(encoder._handle, Subsampling, Yuv420) == 0) return encoder;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException) { }
        encoder.Dispose();
        return null;
    }

    internal int Compress(SKPixmap source, int quality, bool fullChroma = false)
    {
        if (source.ColorType != SKColorType.Bgra8888 ||
            tj3Set(_handle, Subsampling, fullChroma ? Yuv444 : Yuv420) != 0 ||
            // 32-pixel bands start with independent predictors. A mouse move
            // can then leave every other compressed band byte-identical.
            tj3Set(_handle, RestartRows, ScreenBand.Rows / (fullChroma ? 8 : 16)) != 0 ||
            tj3Set(_handle, Quality, quality) != 0 ||
            tj3Compress8(_handle, source.GetPixels(), source.Width, source.RowBytes, source.Height,
                Bgrx, ref _output, ref _length) != 0 || _length == 0)
            throw new InvalidOperationException("无法编码共享画面。");
        GC.KeepAlive(source);
        return checked((int)_length);
    }

    internal byte[] Copy()
    {
        var bytes = GC.AllocateUninitializedArray<byte>(checked((int)_length));
        Marshal.Copy(_output, bytes, 0, bytes.Length);
        return bytes;
    }

    public void Dispose()
    {
        if (_output != 0) tj3Free(_output);
        if (_handle != 0) tj3Destroy(_handle);
        _output = _handle = 0;
    }

    [DllImport("turbojpeg")] private static extern nint tj3Init(int mode);
    [DllImport("turbojpeg")] private static extern void tj3Destroy(nint handle);
    [DllImport("turbojpeg")] private static extern void tj3Free(nint buffer);
    [DllImport("turbojpeg")] private static extern int tj3Set(nint handle, int param, int value);
    [DllImport("turbojpeg")] private static extern int tj3Compress8(nint handle, nint source, int width,
        int pitch, int height, int format, ref nint output, ref nuint size);
}
