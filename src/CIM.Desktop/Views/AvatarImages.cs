using System.Runtime.CompilerServices;
using Avalonia.Media.Imaging;
using CIM.Core;
using SkiaSharp;

namespace CIM;

internal static class AvatarImages
{
    private const int Size = 128;
    private const int MaxBytes = 24 * 1024;
    private static readonly ConditionalWeakTable<byte[], Cached> Cache = new();
    private sealed record Cached(WeakReference<Bitmap>? Image);

    // The node reuses the same bytes until the peer changes their avatar.
    // Views own their strong references. A scroll off screen can free the decoded pixels.
    public static Bitmap? Get(ChatNode node, string id)
    {
        if (node.Avatar(id) is not { } bytes) return null;
        if (Cache.TryGetValue(bytes, out var cached))
        {
            if (cached.Image == null) return null;
            if (cached.Image.TryGetTarget(out var image)) return image;
        }
        var bitmap = Decode(bytes);
        Cache.AddOrUpdate(bytes, new Cached(bitmap == null ? null : new(bitmap)));
        return bitmap;
    }

    // Editor previews own this bitmap. Never dispose a shared Get() result from a view.
    public static Bitmap? Decode(byte[]? jpeg)
    {
        if (jpeg is not { Length: > 0 and <= MaxBytes }) return null;
        try
        {
            using var codec = SKCodec.Create(new MemoryStream(jpeg, false));
            if (codec == null || codec.EncodedFormat != SKEncodedImageFormat.Jpeg ||
                codec.Info.Width != Size || codec.Info.Height != Size) return null;
            using var stream = new MemoryStream(jpeg, false);
            return new Bitmap(stream);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    public static Task<byte[]> PrepareAsync(string path) => Task.Run(() =>
    {
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length > 32 * 1024 * 1024) throw new InvalidOperationException("请选择 32 MB 以内的图片。");
            using var codec = SKCodec.Create(file) ?? throw new InvalidDataException();
            var info = codec.Info;
            if (info.Width is < 1 or > 32768 || info.Height is < 1 or > 32768 ||
                (long)info.Width * info.Height > 64_000_000)
                throw new InvalidOperationException("图片尺寸过大，请先裁剪。");
            if (codec.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png or
                SKEncodedImageFormat.Webp or SKEncodedImageFormat.Gif or SKEncodedImageFormat.Bmp))
                throw new InvalidDataException();

            // Subsample photos while decoding. Bound the scratch space for formats without subsampling.
            var scale = Math.Min(1f, 2f * Size / Math.Min(info.Width, info.Height));
            var sample = codec.GetScaledDimensions(scale);
            if ((long)sample.Width * sample.Height > 16_000_000)
                throw new InvalidOperationException("图片解码尺寸过大，请先裁剪。");
            using var source = new SKBitmap(sample.Width, sample.Height, SKColorType.Bgra8888,
                info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul);
            if (codec.GetPixels(source.Info, source.GetPixels()) != SKCodecResult.Success)
                throw new InvalidDataException();

            // Draw onto a clean surface so neither EXIF nor the filename travels with the avatar.
            using var square = new SKBitmap(Size, Size, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var canvas = new SKCanvas(square);
            using var paint = new SKPaint { FilterQuality = SKFilterQuality.Medium };
            canvas.Clear(SKColors.White);
            canvas.Translate(Size / 2f, Size / 2f);
            var origin = codec.EncodedOrigin;
            canvas.RotateDegrees(origin switch
            {
                SKEncodedOrigin.BottomRight or SKEncodedOrigin.BottomLeft => 180,
                SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom => 90,
                SKEncodedOrigin.LeftTop or SKEncodedOrigin.LeftBottom => -90,
                _ => 0
            });
            if (origin is SKEncodedOrigin.TopRight or SKEncodedOrigin.BottomLeft or
                SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightBottom) canvas.Scale(-1, 1);
            var factor = (float)Size / Math.Min(source.Width, source.Height);
            var x = source.Width * factor / 2;
            var y = source.Height * factor / 2;
            canvas.DrawBitmap(source, new SKRect(-x, -y, x, y), paint);
            canvas.Flush();
            using var data = square.Encode(SKEncodedImageFormat.Jpeg, 86);
            if (data == null || data.Size is <= 0 or > MaxBytes) throw new InvalidDataException();
            return data.ToArray();
        }
        catch (Exception e) when (e is not (InvalidOperationException or OutOfMemoryException))
        {
            throw new InvalidOperationException("无法读取图片，请换用 JPG、PNG 或 WebP。", e);
        }
    });
}
