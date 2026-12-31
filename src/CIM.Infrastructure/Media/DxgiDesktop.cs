using System.Runtime.InteropServices;
using SharpGen.Runtime;
using SkiaSharp;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using MapFlags = Vortice.Direct3D11.MapFlags;
using ResultCode = Vortice.DXGI.ResultCode;

namespace CIM.Infrastructure;

// Capture-thread only. Keep a clean staging texture, never a DIB on which
// ScreenPointer might already have drawn the cursor.
internal sealed class DxgiDesktop : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IDXGIOutputDuplication _duplication;
    private readonly ID3D11Texture2D _staging;
    private readonly nint _monitor;
    private readonly int _width, _height;
    private FrameState _state;
    private bool _disposed;

    internal static DxgiDesktop? TryCreate(int width, int height)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 2) || width <= 0 || height <= 0) return null;
        try
        {
            // The primary output may belong to a different GPU from adapter 0.
            var primary = PrimaryMonitor();
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
            {
                using var gpu = adapter;
                for (uint o = 0; gpu.EnumOutputs(o, out var output).Success; o++)
                {
                    using var candidate = output;
                    if (MatchesPrimary(candidate.Description, primary, width, height))
                        return new DxgiDesktop(gpu, candidate, primary, width, height);
                }
            }
        }
        catch (Exception ex) when (ex is SharpGenException or DllNotFoundException or
                                   EntryPointNotFoundException or BadImageFormatException)
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
        }
        return null;
    }

    internal static bool MatchesPrimary(OutputDescription output, nint primary, int width, int height)
    {
        var rect = output.DesktopCoordinates;
        return primary != 0 && output.Monitor == primary && output.AttachedToDesktop &&
            output.Rotation == ModeRotation.Identity && rect.Left == 0 && rect.Top == 0 &&
            rect.Right == width && rect.Bottom == height;
    }

    private DxgiDesktop(IDXGIAdapter adapter, IDXGIOutput output, nint monitor, int width, int height)
    {
        (_monitor, _width, _height) = (monitor, width, height);
        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0],
            out _device, out _context).CheckError();
        try
        {
            using var output1 = output.QueryInterface<IDXGIOutput1>();
            _duplication = output1.DuplicateOutput(_device);
            var description = _duplication.Description;
            if (description.Rotation != ModeRotation.Identity ||
                description.ModeDescription.Width != width || description.ModeDescription.Height != height)
                throw new InvalidOperationException("主屏幕方向或分辨率已变化。");
            _staging = _device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm,
                (uint)width, (uint)height, mipLevels: 1, bindFlags: BindFlags.None,
                usage: ResourceUsage.Staging, cpuAccessFlags: CpuAccessFlags.Read));
        }
        catch
        {
            _duplication?.Dispose();
            _context.Dispose();
            _device.Dispose();
            throw;
        }
    }

    internal bool TryCopy(SKPixmap destination, out bool separatePointer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        separatePointer = false;
        if (destination.Width != _width || destination.Height != _height || PrimaryMonitor() != _monitor)
            throw new InvalidOperationException("主屏幕已变化。");
        var result = _duplication.AcquireNextFrame(_state.Initialized ? 0u : 30u, out var info, out var resource);
        if (result == ResultCode.WaitTimeout && _state.Initialized) return false;
        result.CheckError();
        try
        {
            using var frame = resource;
            if (!_state.Update(info, out bool refresh)) return false;
            if (refresh)
            {
                using var texture = frame.QueryInterface<ID3D11Texture2D>();
                var source = texture.Description;
                if (source.Width != _width || source.Height != _height || source.Format != Format.B8G8R8A8_UNorm ||
                    source.MipLevels != 1 || source.ArraySize != 1 || source.SampleDescription.Count != 1)
                    throw new InvalidOperationException("桌面纹理格式或尺寸不匹配。");
                _context.CopyResource(_staging, texture);
            }
        }
        finally { _duplication.ReleaseFrame().CheckError(); }

        var mapped = _context.Map(_staging, 0, MapMode.Read, MapFlags.None);
        try
        {
            int pitch = checked((int)mapped.RowPitch);
            CopyRows(mapped.AsSpan(checked((_height - 1) * pitch + _width * 4)), pitch, destination);
        }
        finally { _context.Unmap(_staging, 0); }
        separatePointer = _state.SeparatePointer;
        return true;
    }

    internal struct FrameState
    {
        internal bool Initialized { get; private set; }
        internal bool SeparatePointer { get; private set; }

        internal bool Update(in OutduplFrameInfo info, out bool refresh)
        {
            // A zero mouse timestamp means unchanged, not hidden. Recopy the
            // clean staging image on pointer-only updates, including a hide.
            refresh = !Initialized || info.LastPresentTime != 0;
            bool mouse = info.LastMouseUpdateTime != 0;
            if (!Initialized || mouse) SeparatePointer = info.PointerPosition.Visible;
            Initialized = true;
            return refresh || mouse || info.PointerShapeBufferSize != 0;
        }
    }

    internal static void CopyRows(ReadOnlySpan<byte> source, int pitch, SKPixmap destination)
    {
        int row = checked(destination.Width * 4), height = destination.Height, stride = destination.RowBytes;
        if (destination.ColorType != SKColorType.Bgra8888 || row <= 0 || height <= 0 || pitch < row ||
            stride < row || source.Length < checked((height - 1) * pitch + row))
            throw new InvalidDataException("共享画面像素格式或行距无效。");
        // SKPixmap.GetPixelSpan<byte>() reports width * height * 4 even when
        // rows have padding. Map the actual DIB extent, excluding final padding.
        var address = destination.GetPixels();
        if (address == 0) throw new InvalidDataException("没有可用的共享画面缓冲区。");
        var target = new MappedSubresource(address).AsSpan(checked((height - 1) * stride + row));
        if (pitch == row && stride == row)
        {
            source[..(row * height)].CopyTo(target);
            return;
        }
        for (int y = 0; y < height; y++)
            source.Slice(y * pitch, row).CopyTo(target.Slice(y * stride, row));
    }

    private static nint PrimaryMonitor() => MonitorFromPoint(default, 1);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(System.Drawing.Point point, uint flags);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _staging.Dispose();
        _duplication.Dispose();
        _context.Dispose();
        _device.Dispose();
    }
}
