using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using FFmpeg.AutoGen;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Texture = Vortice.Direct3D11.ID3D11Texture2D;
using Context = Vortice.Direct3D11.ID3D11DeviceContext;
using Format = Vortice.DXGI.Format;

namespace CIM.Infrastructure;

// Read the decoder's texture array on its own immediate context. A copy is
// submitted before the preceding staging texture is mapped, not after it.
internal sealed unsafe class HevcReadback : IDisposable
{
    private readonly Texture?[] _slots = new Texture?[2];
    private Texture? _source;
    private Vortice.Direct3D11.ID3D11Device? _device;
    private Context? _context;
    private Texture2DDescription _desc;
    private int _pending = -1;
    private bool _disabled;
    internal bool HasPending => _pending >= 0;
    internal void Discard() => _pending = -1;

    // For a final flush, the caller passes the retained AVFrame with submit=false.
    // Its device, callbacks and slice are all live until the caller unrefs it.
    internal bool TryRead(AVFrame* frame, nint target, int stride, bool submit, bool buffered)
    {
        if (_disabled || !Avx2.IsSupported || frame->width < 32 || frame->hw_frames_ctx == null ||
            frame->data[0] == null || frame->crop_top != 0 || frame->crop_left != 0) return false;
        var pool = (AVHWFramesContext*)frame->hw_frames_ctx->data;
        if (pool == null || pool->sw_format != AVPixelFormat.AV_PIX_FMT_NV12 || pool->device_ctx == null ||
            pool->device_ctx->type != AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA ||
            pool->width < frame->width || pool->height < frame->height ||
            pool->width > CIM.Core.ScreenProfile.MaxDimension || pool->height > CIM.Core.ScreenProfile.MaxDimension)
            return false;
        var device = (AVD3D11VADeviceContext*)pool->device_ctx->hwctx;
        if (device == null || device->device == null || device->device_context == null ||
            device->@lock.Pointer == 0 || device->unlock.Pointer == 0) return false;

        var enter = (delegate* unmanaged[Cdecl]<void*, void>)device->@lock.Pointer;
        var exit = (delegate* unmanaged[Cdecl]<void*, void>)device->unlock.Pointer;
        enter(device->lock_ctx);
        try
        {
            var texture = (nint)frame->data[0];
            var context = (nint)device->device_context;
            var slice = (nuint)frame->data[1];
            if (_source == null) Initialize(texture, context, (nint)device->device);
            if (_source!.NativePointer == texture && _context!.NativePointer == context &&
                _desc.Format == Format.NV12 && _desc.Width == pool->width && _desc.Height == pool->height &&
                _desc.MipLevels == 1 && _desc.SampleDescription.Count == 1 && slice < _desc.ArraySize)
            {
                var read = _pending;
                if (submit)
                {
                    int next = _pending == 0 ? 1 : 0;
                    var stage = _slots[next] ??= CreateStaging();
                    _context.CopySubresourceRegion(stage, 0, 0, 0, 0, _source, (uint)slice, null);
                    if (buffered)
                    {
                        _context.Flush(); // Submit the copy without waiting for completion.
                        _pending = next;
                        if (read < 0) return true;
                    }
                    else read = next;
                }
                if (read >= 0 && Convert(_slots[read]!, frame->width, frame->height, target, stride)) return true;
            }
        }
        catch (Exception ex) when (ex is SharpGenException or OverflowException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
        }
        finally { exit(device->lock_ctx); }

        // A different texture pool or an unsupported driver layout is handled
        // by FFmpeg's original transfer path for this and subsequent frames.
        Dispose();
        return false;
    }

    private void Initialize(nint texture, nint context, nint device)
    {
        // FFmpeg owns these COM pointers. Give Vortice separate references.
        Marshal.AddRef(texture);
        _source = new Texture(texture);
        _desc = _source.Description;
        Marshal.AddRef(context);
        _context = new Context(context);
        Marshal.AddRef(device);
        _device = new Vortice.Direct3D11.ID3D11Device(device);
    }

    private Texture CreateStaging()
    {
        return _device!.CreateTexture2D(new Texture2DDescription(Format.NV12, _desc.Width, _desc.Height,
            mipLevels: 1, bindFlags: BindFlags.None, usage: ResourceUsage.Staging, cpuAccessFlags: CpuAccessFlags.Read));
    }

    private bool Convert(Texture stage, int width, int height, nint target, int stride)
    {
        var mapped = _context!.Map(stage, 0, MapMode.Read, MapFlags.None);
        try
        {
            int pitch = checked((int)mapped.RowPitch);
            // UV starts after the padded texture height, not the visible height.
            int plane = checked(pitch * (int)_desc.Height);
            int length = checked(plane + plane / 2);
            if (mapped.DataPointer == 0 || pitch < _desc.Width || mapped.DepthPitch < length) return false;
            var src = mapped.AsSpan(length);
            var dst = new Span<byte>((void*)target, stride * (height - 1) + width * 4);
            return ScreenBgra.TryConvert(width, height, src[..plane], pitch, src[plane..], pitch, dst, stride);
        }
        finally { _context.Unmap(stage, 0); }
    }

    public void Dispose()
    {
        if (_disabled) return;
        _disabled = true;
        Discard();
        foreach (var stage in _slots) stage?.Dispose();
        _context?.Dispose();
        _source?.Dispose();
        _device?.Dispose();
    }
}
