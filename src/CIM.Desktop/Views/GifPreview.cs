using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace CIM.Desktop;

// Keep a single compositing canvas for each visible GIF. The thumbnail and viewer
// have separate slots so a busy conversation cannot block the full-size preview.
internal sealed class GifPreview : IDisposable
{
    private static readonly SemaphoreSlim Thumbnails = new(6);
    private static readonly SemaphoreSlim Viewers = new(2);
    private readonly SKCodec _codec;
    private readonly SKCodecFrameInfo[] _frames;
    private readonly SKBitmap _canvas;
    private SKBitmap? _scaled;
    private readonly bool _thumbnail;
    private int _next;

    private GifPreview(SKCodec codec, bool thumbnail)
    {
        _codec = codec;
        _thumbnail = thumbnail;
        _frames = codec.FrameInfo;
        _canvas = new SKBitmap(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
    }

    internal static GifPreview? Open(Stream stream, bool thumbnail)
    {
        if (stream.Length is < 1 or > 8 * 1024 * 1024) return null;
        using var data = SKData.Create(stream, stream.Length);
        SKCodec? codec = SKCodec.Create(data);
        try
        {
            if (codec == null || codec.EncodedFormat != SKEncodedImageFormat.Gif ||
                codec.Info.Width is < 1 or > 4096 || codec.Info.Height is < 1 or > 4096 ||
                codec.Info.Width * codec.Info.Height > 2_100_000 ||
                codec.FrameCount is < 2 or > 300) return null;
            var gif = new GifPreview(codec, thumbnail);
            codec = null; // Ownership transferred to the player.
            return gif;
        }
        finally { codec?.Dispose(); }
    }

    internal int DelayMilliseconds { get; private set; }

    // The caller borrows the returned bitmap until the next frame or disposal.
    internal SKBitmap DecodeNext()
    {
        int i = _next;
        var frame = _frames[i];
        var options = new SKCodecOptions(i);
        // For restore-previous frames the canvas no longer holds the dependency.
        // Let Skia rebuild it, including transparency and background disposal.
        if (i > 0 && frame.RequiredFrame >= 0 &&
            _frames[i - 1].DisposalMethod != SKCodecAnimationDisposalMethod.RestorePrevious)
            options.PriorFrame = i - 1;
        if (_codec.GetPixels(_canvas.Info, _canvas.GetPixels(), options) != SKCodecResult.Success)
            throw new InvalidDataException("GIF 动画帧损坏。");
        _next = (i + 1) % _frames.Length;
        DelayMilliseconds = Math.Max(50, frame.Duration);

        int longest = Math.Max(_canvas.Width, _canvas.Height);
        if (!_thumbnail || longest <= PictureDecoder.ThumbnailLimit) return _canvas;
        double scale = (double)PictureDecoder.ThumbnailLimit / longest;
        _scaled ??= new SKBitmap(Math.Max(1, (int)Math.Round(_canvas.Width * scale)),
            Math.Max(1, (int)Math.Round(_canvas.Height * scale)), SKColorType.Bgra8888, SKAlphaType.Premul);
        if (!_canvas.ScalePixels(_scaled, SKFilterQuality.Low))
            throw new InvalidDataException("GIF 动画缩放失败。");
        return _scaled;
    }

    public static async Task PlayAsync(Image image, string path, bool thumbnail, CancellationToken token,
        byte[]? sharedImage = null)
    {
        if (!Path.GetExtension(path).Equals(".gif", StringComparison.OrdinalIgnoreCase)) return;
        var slots = thumbnail ? Thumbnails : Viewers;
        var first = image.Source;
        try
        {
            await slots.WaitAsync(token);
            try
            {
                using var gif = await PictureDecoder.OnWorkerAsync(() =>
                {
                    using Stream stream = sharedImage == null
                        ? PictureDecoder.OpenLocal(path) : new MemoryStream(sharedImage, writable: false);
                    return Open(stream, thumbnail);
                }, token);
                if (gif == null || token.IsCancellationRequested) return;

                var frame = await PictureDecoder.OnWorkerAsync(gif.DecodeNext, token);
                using var bitmap = new WriteableBitmap(new PixelSize(frame.Width, frame.Height), new Vector(96, 96),
                    PixelFormat.Bgra8888, AlphaFormat.Premul);
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        var started = Stopwatch.GetTimestamp();
                        int delay = gif.DelayMilliseconds;
                        frame = await PictureDecoder.OnWorkerAsync(gif.DecodeNext, token);
                        var remaining = TimeSpan.FromMilliseconds(delay) - Stopwatch.GetElapsedTime(started);
                        if (remaining > TimeSpan.Zero) await Task.Delay(remaining, token);
                        token.ThrowIfCancellationRequested();
                        using (var target = bitmap.Lock())
                        using (var pixels = frame.PeekPixels())
                            if (!pixels.ReadPixels(frame.Info, target.Address, target.RowBytes)) return;
                        image.Source = bitmap;
                        image.InvalidateVisual();
                    }
                }
                finally
                {
                    if (ReferenceEquals(image.Source, bitmap)) image.Source = first;
                }
            }
            finally { slots.Release(); }
        }
        catch (Exception)
        {
            // Animation is optional. The separately decoded still remains usable.
        }
    }

    public void Dispose()
    {
        _scaled?.Dispose();
        _canvas.Dispose();
        _codec.Dispose();
    }
}
