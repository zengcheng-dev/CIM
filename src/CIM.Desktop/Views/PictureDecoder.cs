using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace CIM.Desktop;

internal static class PictureDecoder
{
    internal const int ThumbnailLimit = 540;
    private static readonly SemaphoreSlim Workers = new(2);

    internal static bool IsPicture(string name) => Path.GetExtension(name).ToLowerInvariant()
        is ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp";

    public static Task<Bitmap?> LoadAsync(string path, bool thumbnail, CancellationToken token = default) =>
        OnWorkerAsync(() =>
        {
            if (OperatingSystem.IsWindows() && thumbnail && VideoPreviewWindow.IsVideoName(path))
                return VideoCover.Create(path, token);
            using var input = OpenLocal(path);
            return Decode(input, thumbnail ? ThumbnailLimit : 4096);
        }, token);

    internal static async Task<T> OnWorkerAsync<T>(Func<T> decode, CancellationToken token)
    {
        await Workers.WaitAsync(token).ConfigureAwait(false);
        try { return await Task.Run(decode, token).ConfigureAwait(false); }
        finally { Workers.Release(); }
    }

    internal static FileStream OpenLocal(string path)
    {
        if (!IsPicture(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\", StringComparison.Ordinal))
            throw new InvalidDataException("只支持本机图片。");
        return File.OpenRead(path);
    }

    internal static Bitmap Decode(Stream file, int limit)
    {
        if (file.Length > 64 * 1024 * 1024) throw new InvalidDataException("超过 64 MB 的图片请另存后查看。");
        using var codec = SKCodec.Create(file) ?? throw new InvalidDataException("图片格式不正确。");
        var info = codec.Info;
        if (info.Width is < 1 or > 32768 || info.Height is < 1 or > 32768 ||
            (long)info.Width * info.Height > 40_000_000 ||
            codec.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png or
                SKEncodedImageFormat.Bmp or SKEncodedImageFormat.Webp or SKEncodedImageFormat.Gif))
            throw new InvalidDataException("图片过大或格式不支持，建议另存后查看。");

        // Ask the codec to subsample large JPEGs during decode. Limit the retained bitmap
        // for other codecs as well. Render the first frame with its EXIF orientation.
        float scale = Math.Min(1f, (float)limit / Math.Max(info.Width, info.Height));
        int w = Math.Max(1, (int)Math.Round(info.Width * scale));
        int h = Math.Max(1, (int)Math.Round(info.Height * scale));
        var sample = codec.GetScaledDimensions(scale);
        using var source = new SKBitmap(sample.Width, sample.Height, SKColorType.Bgra8888,
            info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul);
        if (codec.GetPixels(source.Info, source.GetPixels()) != SKCodecResult.Success)
            throw new InvalidDataException("图片解码失败，文件可能已损坏。");
        var origin = codec.EncodedOrigin;
        bool swap = (int)origin >= 5;
        using var surface = new SKBitmap(swap ? h : w, swap ? w : h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(surface);
        using var paint = new SKPaint { FilterQuality = SKFilterQuality.Medium };
        canvas.Clear(SKColors.Transparent);
        canvas.Translate(surface.Width / 2f, surface.Height / 2f);
        canvas.RotateDegrees(origin switch
        {
            SKEncodedOrigin.BottomRight or SKEncodedOrigin.BottomLeft => 180,
            SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom => 90,
            SKEncodedOrigin.LeftTop or SKEncodedOrigin.LeftBottom => -90,
            _ => 0
        });
        if (origin is SKEncodedOrigin.TopRight or SKEncodedOrigin.BottomLeft or
            SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightBottom) canvas.Scale(-1, 1);
        canvas.DrawBitmap(source, new SKRect(-w / 2f, -h / 2f, w / 2f, h / 2f), paint);
        canvas.Flush();
        return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, surface.GetPixels(),
            new PixelSize(surface.Width, surface.Height), new Vector(96, 96), surface.RowBytes);
    }
}
