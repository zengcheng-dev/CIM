using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using LibVLCSharp.Shared;

namespace CIM.Desktop;

internal static class VideoCover
{
    private static readonly CoverCache Recent = new();

    public static Bitmap? Create(string path, CancellationToken token)
        => Recent.Get(path, token, Decode);

    private static WriteableBitmap? Decode(FileStream file, CancellationToken token)
    {
        using var ready = new ManualResetEventSlim();
        using var player = new VideoPlayer(file, cover: true);
        player.FrameReady += ready.Set;
        player.Play();
        var start = Environment.TickCount64;
        WriteableBitmap? frame = null;
        while (Environment.TickCount64 - start < 4000 && player.State != VLCState.Error)
        {
            ready.Wait(80, token);
            ready.Reset();
            if (player.CopyLatest(ref frame)) return frame;
            if (player.State == VLCState.Ended) break;
        }
        return null;
    }
}

// Scroll-back reuses up to eight local covers (at most ~9 MiB). Store only pixels, never
// a decoder, file handle or shared bitmap. Each visual owns and disposes its own copy.
internal sealed class CoverCache
{
    private sealed record Key(string File, long Length, DateTime Modified);
    private sealed record Cover(Key Key, PixelSize Size, Vector Dpi, byte[] Pixels);
    private readonly LinkedList<Cover> _recent = [];
    private readonly Lock _gate = new();

    public WriteableBitmap? Get(string path, CancellationToken token, Func<FileStream, CancellationToken, WriteableBitmap?> decode)
    {
        token.ThrowIfCancellationRequested();
        using var file = LocalVideo.Open(path);
        var key = new Key(file.Name, file.Length, File.GetLastWriteTimeUtc(file.SafeFileHandle));
        Cover? hit;
        lock (_gate)
        {
            hit = _recent.FirstOrDefault(c => c.Key == key);
            if (hit != null)
            {
                _recent.Remove(hit);
                _recent.AddFirst(hit);
            }
        }
        token.ThrowIfCancellationRequested();
        if (hit != null)
        {
            var copy = new WriteableBitmap(hit.Size, hit.Dpi, PixelFormat.Bgra8888, AlphaFormat.Opaque);
            try
            {
                using var target = copy.Lock();
                if (target.RowBytes * hit.Size.Height != hit.Pixels.Length)
                    throw new InvalidOperationException("封面缓冲区大小不匹配。");
                Marshal.Copy(hit.Pixels, 0, target.Address, hit.Pixels.Length);
                return copy;
            }
            catch { copy.Dispose(); throw; }
        }
        var frame = decode(file, token);
        if (frame == null || token.IsCancellationRequested) return frame;
        using var source = frame.Lock();
        var pixels = new byte[source.RowBytes * source.Size.Height];
        Marshal.Copy(source.Address, pixels, 0, pixels.Length);
        lock (_gate)
        {
            if (_recent.Count == 8) _recent.RemoveLast();
            _recent.AddFirst(new Cover(key, frame.PixelSize, frame.Dpi, pixels));
        }
        return frame;
    }
}
