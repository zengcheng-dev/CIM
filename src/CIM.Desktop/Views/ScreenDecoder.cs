using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CIM.Core;
using CIM.Infrastructure;

namespace CIM.Desktop;

// One spare per viewer. The UI retires a displayed surface after it has
// replaced Image.Source. The decoder may also return an unused surface.
// WriteableBitmap.Lock synchronizes with Skia's draw/snapshot lock.
internal sealed class ScreenSurfaces : IDisposable
{
    private WriteableBitmap? _spare;

    internal WriteableBitmap Rent(int width, int height)
    {
        var size = new PixelSize(width, height);
        var reuse = Interlocked.Exchange(ref _spare, null);
        if (reuse?.PixelSize == size) return reuse;
        reuse?.Dispose();
        return new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
    }

    internal void Retire(Bitmap? old)
    {
        if (old is WriteableBitmap writable) Interlocked.Exchange(ref _spare, writable)?.Dispose();
        else old?.Dispose();
    }

    public void Dispose() => Interlocked.Exchange(ref _spare, null)?.Dispose();
}

internal sealed class ScreenDecoder(ScreenSurfaces? surfaces = null) : IDisposable
{
    private readonly ScreenSurfaces _surfaces = surfaces ?? new();
    private const int DecompressMode = 1, Bgra = 8;
    private const int Width = 5, Height = 6, FastUpsample = 9, ScanLimit = 13, MaxMemory = 23, MaxPixels = 24;
    private nint _decoder;
    private HevcDecoder? _video;
    private Task<HevcDecoder?>? _preparing;
    private bool _triedPrepare;
    private (int Width, int Height) _size;
    private uint? _sequence;
    private long _lastConversion;
    private ScreenDecodePolicy _policy = new(Environment.ProcessorCount);
    internal string Codec => _sequence == null ? "JPEG" : "H.265 · " + (_video?.Name == "D3D11VA" ? "D3D11VA 硬解" : "CPU 解码");
    internal bool HasPending => _video?.HasPending == true;

    internal void DiscardPending() => _video?.DiscardPending();

    // The first desktop JPEG already supplies the expected dimensions.
    // Initialize the device during JPEG playback, once per viewer, so a slow
    // driver cannot stall the first group of dependent video frames.
    internal void PrepareVideo(PixelSize size)
    {
        if (_triedPrepare || _video != null || size.Width < 640 || size.Height < 360 ||
            ((size.Width | size.Height) & 1) != 0 || !ScreenCodecs.Available) return;
        _triedPrepare = true;
        _size = (size.Width, size.Height);
        _preparing = Task.Run(() =>
        {
            try { return new HevcDecoder(size.Width, size.Height); }
            catch (Exception ex) { Debug.WriteLine(ex.Message); return null; }
        });
    }

    internal Bitmap FlushVideo()
    {
        if (_video?.HasPending != true) throw new InvalidOperationException("没有等待显示的画面。");
        var image = _surfaces.Rent(_size.Width, _size.Height);
        try
        {
            using var target = image.Lock();
            if (target.Size != image.PixelSize || !_video.Flush(target.Address, target.RowBytes))
                throw new InvalidDataException("共享画面读取失败。");
            return image;
        }
        catch { image.Dispose(); ResetVideo(); throw; }
    }

    // Drop dependent frames until a fresh random access point after resuming
    // a minimized viewer or overrunning the local decode queue.
    internal Bitmap? DecodeVideo(byte[] frame, out bool refresh, bool behind = false, bool buffered = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        refresh = false;
        if (!ScreenCodecs.Available || !ScreenHevc.TryRead(frame, out int width, out int height, out uint sequence, out bool key))
            throw new InvalidDataException("共享视频格式无效。");
        if (!key && (_size != (width, height) || _sequence == null || sequence != unchecked(_sequence.Value + 1)))
        {
            _sequence = null;
            DiscardPending();
            refresh = true;
            return null;
        }
        if (_size != (width, height))
        {
            ResetVideo();
            _size = (width, height);
        }
        if (key && _video != null && _policy.SwitchAtKey())
        {
            // Only change device at an independent picture. A busy GPU or
            // expensive readback can make the CPU faster at this resolution.
            _video.Dispose();
            _video = null;
        }
        if (_preparing != null)
        {
            _video = _preparing.GetAwaiter().GetResult();
            _preparing = null;
        }
        _video ??= new HevcDecoder(width, height, hardware: _policy.UseHardware);
        // A busy GPU can stay a frame behind indefinitely. Still produce a
        // visible image at least every other tick when decoding can keep up.
        long start = Stopwatch.GetTimestamp();
        if (behind && !key && _lastConversion != 0 &&
            Stopwatch.GetElapsedTime(_lastConversion, start).TotalMilliseconds < 2000d / ScreenProfile.TargetFps)
        {
            _video.DiscardPending();
            if (!_video.Advance(frame.AsSpan(ScreenHevc.HeaderSize)))
                throw new InvalidDataException("共享视频参考帧无效。");
            _sequence = sequence;
            return null;
        }
        var image = _surfaces.Rent(width, height);
        try
        {
            var data = frame.AsSpan(ScreenHevc.HeaderSize);
            bool ready = true;
            using (var target = image.Lock())
            {
                if (target.Size != image.PixelSize || !(buffered
                    ? _video.DecodeBuffered(data, target.Address, target.RowBytes, out ready)
                    : _video.Decode(data, target.Address, target.RowBytes)))
                    throw new InvalidDataException("共享视频解码失败。");
            }
            _sequence = sequence;
            if (!ready)
            {
                _surfaces.Retire(image);
                return null;
            }
            _lastConversion = start;
            if (!key) _policy.Observe(_video.Name == "D3D11VA", Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            return image;
        }
        catch { image.Dispose(); ResetVideo(); throw; }
    }

    internal void ResetVideo()
    {
        if (_preparing != null)
        {
            _ = _preparing.ContinueWith(task => task.Result?.Dispose(), TaskScheduler.Default);
            _preparing = null;
        }
        _sequence = null;
        _policy = new(Environment.ProcessorCount);
        _lastConversion = 0;
        _video?.Dispose();
        _video = null;
    }

    private ScreenRegion? _region;
    internal int CroppedFrames { get; private set; }
    private bool _disposed;
    private static volatile bool _accelerated = OperatingSystem.IsWindows() &&
        RuntimeInformation.ProcessArchitecture == Architecture.X64;

    internal Bitmap Decode(byte[] frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _sequence = null;
        DiscardPending();
        if (!MeetingFrame.ValidJpeg(frame)) throw new InvalidDataException("共享画面格式或尺寸无效。");
        if (_accelerated)
        {
            try { return DecodeNative(frame); }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            {
                Reset();
                _accelerated = false;
            }
            catch { Reset(); throw; }
        }
        using var stream = new MemoryStream(frame, writable: false);
        return new Bitmap(stream);
    }

    private WriteableBitmap DecodeNative(byte[] frame)
    {
        if (_decoder == 0)
        {
            _decoder = tj3Init(DecompressMode);
            if (_decoder == 0 || tj3Set(_decoder, MaxPixels, ScreenProfile.MaxPixels) != 0 ||
                tj3Set(_decoder, MaxMemory, 32) != 0 || tj3Set(_decoder, ScanLimit, 64) != 0 ||
                tj3Set(_decoder, FastUpsample, 1) != 0)
                throw new InvalidOperationException("无法初始化共享画面。");
        }
        var length = (nuint)frame.Length;
        if (tj3DecompressHeader(_decoder, frame, length) != 0)
            throw new InvalidDataException("无法读取共享画面。");
        int width = tj3Get(_decoder, Width), height = tj3Get(_decoder, Height);
        if (width is < 1 or > ScreenProfile.MaxDimension || height is < 1 or > ScreenProfile.MaxDimension ||
            width * height > ScreenProfile.MaxPixels)
            throw new InvalidDataException("共享画面尺寸超出限制。");

        var image = _surfaces.Rent(width, height);
        try
        {
            using var target = image.Lock();
            if (target.RowBytes < width * 4 || target.Size.Height != height)
                throw new InvalidDataException("共享画面行距无效。");
            _region ??= new ScreenRegion();
            bool crop = _region.Prepare(frame, width, height, target.RowBytes, out int top, out int rows);
            if ((crop && tj3SetCroppingRegion(_decoder, new(0, top, width, rows)) != 0) ||
                tj3Decompress8(_decoder, frame, length, target.Address, target.RowBytes, Bgra) != 0 ||
                (crop && tj3SetCroppingRegion(_decoder, default) != 0))
                throw new InvalidDataException("共享画面解码失败。");
            _region.Complete(target.Address, checked(target.RowBytes * height), crop);
            if (crop) CroppedFrames++;
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    private void Reset()
    {
        if (_decoder != 0) tj3Destroy(_decoder);
        _decoder = 0;
        _region = null;
    }

    public void Dispose()
    {
        _disposed = true;
        ResetVideo();
        Reset();
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Region(int X, int Y, int Width, int Height);
    [DllImport("turbojpeg")] private static extern int tj3SetCroppingRegion(nint handle, Region region);
    [DllImport("turbojpeg")] private static extern nint tj3Init(int mode);
    [DllImport("turbojpeg")] private static extern void tj3Destroy(nint handle);
    [DllImport("turbojpeg")] private static extern int tj3Set(nint handle, int param, int value);
    [DllImport("turbojpeg")] private static extern int tj3Get(nint handle, int param);
    [DllImport("turbojpeg")] private static extern int tj3DecompressHeader(nint handle, byte[] data, nuint size);
    [DllImport("turbojpeg")] private static extern int tj3Decompress8(nint handle, byte[] data, nuint size,
        nint output, int pitch, int format);
}

// Compare at most once per resolution. A failed hardware probe must not
// cause a new device to be created on every subsequent key picture.
internal sealed class ScreenDecodePolicy(int processors)
{
    private enum Phase { MeasureGpu, SwitchToCpu, MeasureCpu, RestoreGpu, Complete }
    private Phase _phase;
    private int _measured, _late;
    private double _time, _gpuTime;
    internal bool UseHardware { get; private set; } = true;

    internal bool SwitchAtKey()
    {
        if (_phase is not (Phase.SwitchToCpu or Phase.RestoreGpu)) return false;
        UseHardware = _phase == Phase.RestoreGpu;
        _phase = UseHardware ? Phase.Complete : Phase.MeasureCpu;
        return true;
    }

    internal void Observe(bool hardware, double milliseconds)
    {
        if (processors < 4 || _phase is not (Phase.MeasureGpu or Phase.MeasureCpu)) return;
        if (hardware != UseHardware) { _phase = Phase.Complete; return; }
        _time += milliseconds;
        if (milliseconds > 25) _late++;
        if (++_measured < 48) return;
        if (!hardware) _phase = _time >= _gpuTime ? Phase.RestoreGpu : Phase.Complete;
        else if (_late >= 24)
        {
            _gpuTime = _time;
            _phase = Phase.SwitchToCpu;
        }
        _measured = _late = 0;
        _time = 0;
    }
}
