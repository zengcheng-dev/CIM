using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using LibVLCSharp.Shared;

namespace CIM.Desktop;

// Both covers and playback use the same decoder. LibVLC reads a validated local or shared stream
// and writes into an aligned, reusable buffer. No shell handlers or native child windows.
internal sealed class VideoPlayer : IDisposable
{
    private static readonly Lazy<LibVLC> Engine = new(() =>
    {
        LibVLCSharp.Shared.Core.Initialize(Path.Combine(AppContext.BaseDirectory, "libvlc", "win-x64"));
        return new LibVLC("--ignore-config", "--no-plugins-cache", "--no-video-title-show",
            "--no-sub-autodetect-file", "--no-spu", "--no-osd", "--avcodec-hw=none", "--quiet");
    });

    private readonly Stream _file;
    private readonly VideoStreamInput _input;
    private readonly Media _media;
    private readonly MediaPlayer _player;
    private readonly int _limit;
    private readonly SemaphoreSlim _writing = new(1, 1);
    private byte[]? _pixels;
    private int _offset, _stride, _width, _height;
    private bool _disposed;
    private volatile bool _newFrame;
    private double? _aspect;
    public event Action? FrameReady;
    public event Action? StateChanged;

    public VideoPlayer(string path, bool cover = false)
        : this(LocalVideo.Open(path), cover) { }

    // Takes ownership, including on initialization failure.
    internal VideoPlayer(Stream stream, bool cover = false)
    {
        _limit = cover ? PictureDecoder.ThumbnailLimit : 1920;
        _file = stream;
        try
        {
            _input = new VideoStreamInput(_file);
            _media = new Media(Engine.Value, _input);
            if (cover) _media.AddOption(":no-audio");
            _player = new MediaPlayer(_media);
            _player.EndReached += OnStateChanged;
            _player.EncounteredError += OnStateChanged;
            _player.Paused += OnStateChanged;
            _player.Playing += OnStateChanged;
            _player.SetVideoFormatCallbacks(Format, null);
            _player.SetVideoCallbacks(Lock, Unlock, Display);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public VLCState State => _player.State;
    // Revocation also closes an idle shared stream, even with a paused or buffered video.
    public bool ReadFailed => _input.Failed || !_file.CanRead;
    private void OnStateChanged(object? sender, EventArgs e) => StateChanged?.Invoke();
    public long Length => Math.Max(0, _player.Length);
    public long Time => Math.Max(0, _player.Time);
    public bool Seekable => _player.IsSeekable;
    public void SetVolume(double volume) => _player.Volume = (int)Math.Round(Math.Clamp(volume, 0, 1) * 100);

    public void Play()
    {
        if (State == VLCState.Ended)
        {
            _player.Stop();
            _file.Position = 0;
        }
        if (!_player.Play()) throw new InvalidDataException("无法启动内置播放器。");
    }
    public void SetPaused(bool paused) => _player.SetPause(paused);
    public void Seek(long milliseconds) => _player.Time = Math.Clamp(milliseconds, 0, Length);

    private uint Format(ref nint opaque, nint chroma, ref uint width, ref uint height, ref uint pitch, ref uint lines)
    {
        if (width is 0 or > 16384 || height is 0 or > 16384) return 0;
        double scale = Math.Min(1, (double)_limit / Math.Max(width, height));
        width = Math.Max(1, (uint)Math.Round(width * scale));
        height = Math.Max(1, (uint)Math.Round(height * scale));
        pitch = (width * 4 + 31) & ~31u;
        lines = (height + 31) & ~31u;
        Marshal.WriteInt32(chroma, 0x32335652); // RV32, BGRX in little endian
        _writing.Wait();
        try
        {
            _width = (int)width;
            _height = (int)height;
            _stride = (int)pitch;
            _pixels = GC.AllocateArray<byte>((int)(pitch * lines) + 31, pinned: true);
            _offset = (int)(-Marshal.UnsafeAddrOfPinnedArrayElement(_pixels, 0) & 31);
            _newFrame = false;
            return 1;
        }
        catch (OutOfMemoryException) { return 0; }
        finally { _writing.Release(); }
    }

    private nint Lock(nint opaque, nint planes)
    {
        _writing.Wait();
        Marshal.WriteIntPtr(planes, Marshal.UnsafeAddrOfPinnedArrayElement(_pixels!, _offset));
        return 0;
    }

    private void Unlock(nint opaque, nint picture, nint planes) => _writing.Release();

    private void Display(nint opaque, nint picture)
    {
        _newFrame = true;
        FrameReady?.Invoke();
    }

    private double DisplayAspect()
    {
        // vmem negotiates the decoder's padded size (e.g. 1920x1090 for 1080p).
        // Use the visible track dimensions, sample aspect and phone rotation for layout.
        var video = _media.Tracks.FirstOrDefault(t => t.TrackType == TrackType.Video).Data.Video;
        double aspect = (double)video.Width / video.Height;
        if (video.SarNum > 0 && video.SarDen > 0) aspect *= (double)video.SarNum / video.SarDen;
        if (video.Orientation >= VideoOrientation.LeftTop) aspect = 1 / aspect;
        return aspect is >= 0.05 and <= 20 ? aspect : (double)_width / _height;
    }

    // Never block a UI frame on the decoder or queue old frames behind a busy window.
    public bool CopyLatest(ref WriteableBitmap? destination)
    {
        if (!_newFrame) return false;
        // Query LibVLC outside the frame lock. The decoder can be waiting to write.
        var aspect = _aspect ??= DisplayAspect();
        if (!_writing.Wait(0)) return false;
        try
        {
            if (!_newFrame || _pixels == null) return false;
            var size = new PixelSize(_width, _height);
            if (destination?.PixelSize != size)
            {
                destination?.Dispose();
                var dpi = new Vector(96, 96 * aspect * _height / _width);
                destination = new WriteableBitmap(size, dpi, PixelFormat.Bgra8888, AlphaFormat.Opaque);
            }
            using var target = destination.Lock();
            if (target.RowBytes == _stride)
                Marshal.Copy(_pixels, _offset, target.Address, _stride * _height);
            else
                for (int row = 0; row < _height; row++)
                    Marshal.Copy(_pixels, _offset + row * _stride, target.Address + row * target.RowBytes, _width * 4);
            _newFrame = false;
            return true;
        }
        finally { _writing.Release(); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        FrameReady = null;
        StateChanged = null;
        _player?.Stop();
        _player?.Dispose();
        _media?.Dispose();
        _input?.Dispose();
        _file.Dispose();
        _pixels = null;
        _writing.Dispose();
    }
}
