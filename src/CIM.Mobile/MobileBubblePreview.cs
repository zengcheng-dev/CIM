using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace CIM.Mobile;

// Retain thumbnails near the viewport only. Loading older history must not keep an
// entire conversation's decoded images in the Android process.
internal sealed class MobileBubblePreview : Grid
{
    private static readonly SemaphoreSlim Worker = new(1);
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly StackPanel _placeholder;
    private readonly string _path;
    private CancellationTokenSource? _loading;
    private Bitmap? _bitmap;
    private bool _unavailable;

    internal MobileBubblePreview(string path)
    {
        _path = path;
        Width = 170;
        Height = 116;
        ClipToBounds = true;
        _placeholder = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Spacing = 6,
            Children =
            {
                MobileIcon.Make("image", 26, "#5284D4"),
                new TextBlock { Text = "查看图片", FontSize = 12, Foreground = Brush.Parse("#536781") }
            }
        };
        Children.Add(_placeholder);
        Children.Add(_image);
        EffectiveViewportChanged += (_, e) =>
        {
            if (!e.EffectiveViewport.Intersects(new Rect(Bounds.Size).Inflate(160))) Release();
            else if (_loading == null && _bitmap == null && !_unavailable) Load();
        };
        DetachedFromVisualTree += (_, _) => Release();
    }

    private void Release()
    {
        _loading?.Cancel();
        _loading = null;
        _image.Source = null;
        _bitmap?.Dispose();
        _bitmap = null;
        _placeholder.IsVisible = true;
    }

    private async void Load()
    {
        using var load = new CancellationTokenSource();
        _loading = load;
        try
        {
            await Worker.WaitAsync(load.Token);
            Bitmap bitmap;
            try { bitmap = await Task.Run(() => Decode(_path), load.Token); }
            finally { Worker.Release(); }
            if (load.IsCancellationRequested) { bitmap.Dispose(); return; }
            var scale = Math.Min(220d / bitmap.PixelSize.Width, 220d / bitmap.PixelSize.Height);
            Width = double.NaN;
            MaxWidth = Math.Max(48, Math.Round(bitmap.PixelSize.Width * scale));
            MinWidth = Math.Min(144, MaxWidth);
            Height = Math.Max(48, Math.Round(bitmap.PixelSize.Height * scale));
            _placeholder.IsVisible = false;
            _image.Source = _bitmap = bitmap;
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception) { if (!load.IsCancellationRequested) _unavailable = true; }
        finally { if (_loading == load) _loading = null; }
    }

    private static Bitmap Decode(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !MobileBubble.IsImage(path) ||
            File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        using var file = File.OpenRead(path);
        if (file.Length is 0 or > 64 * 1024 * 1024) throw new InvalidDataException();
        using var codec = SKCodec.Create(file) ?? throw new InvalidDataException();
        var info = codec.Info;
        if (info.Width is <= 0 or > 32768 || info.Height is <= 0 or > 32768 ||
            (long)info.Width * info.Height > 64_000_000 ||
            codec.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png or
                SKEncodedImageFormat.Gif or SKEncodedImageFormat.Bmp or SKEncodedImageFormat.Webp or SKEncodedImageFormat.Heif))
            throw new InvalidDataException();

        // JPEG codecs can downsample while decoding. For formats requiring a full
        // decode, fall back to the file opener rather than allocating huge surfaces.
        float scale = Math.Min(1f, 480f / Math.Max(info.Width, info.Height));
        var size = codec.GetScaledDimensions(scale);
        if ((long)size.Width * size.Height is <= 0 or > 12_000_000) throw new InvalidDataException();
        using var source = new SKBitmap(size.Width, size.Height, SKColorType.Bgra8888,
            info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul);
        if (codec.GetPixels(source.Info, source.GetPixels()) != SKCodecResult.Success)
            throw new InvalidDataException();
        int w = Math.Max(1, (int)Math.Round(info.Width * scale));
        int h = Math.Max(1, (int)Math.Round(info.Height * scale));
        var origin = codec.EncodedOrigin;
        bool swap = (int)origin >= 5;
        using var result = new SKBitmap(swap ? h : w, swap ? w : h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(result);
        using var paint = new SKPaint { FilterQuality = SKFilterQuality.Medium };
        canvas.Clear(SKColors.Transparent);
        canvas.Translate(result.Width / 2f, result.Height / 2f);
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
        return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, result.GetPixels(),
            new PixelSize(result.Width, result.Height), new Vector(96, 96), result.RowBytes);
    }
}
