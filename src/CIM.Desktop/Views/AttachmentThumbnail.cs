using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;

namespace CIM.Desktop;

public sealed class AttachmentThumbnail : Border
{
    private CancellationTokenSource? _request;
    private bool _visible;
    private Bitmap? _bitmap;

    public AttachmentThumbnail()
    {
        DataContextChanged += (_, _) => { Reset(); Load(); };
        DetachedFromVisualTree += (_, _) => { _visible = false; Reset(); };
        EffectiveViewportChanged += (_, e) =>
        {
            bool visible = e.EffectiveViewport.Intersects(new Rect(Bounds.Size));
            if (_visible == visible) return;
            _visible = visible;
            if (visible) Load();
            else Reset();
        };
    }

    private void Reset()
    {
        _request?.Cancel();
        _request?.Dispose();
        _request = null;
        Child = null;
        _bitmap?.Dispose();
        _bitmap = null;
    }

    private async void Load()
    {
        if (!_visible || !this.IsAttachedToVisualTree() || _request != null ||
            DataContext is not Bubble { HasPreview: true, Message.LocalPath: { } path } bubble) return;
        var token = (_request = new()).Token;
        Background = bubble.IsVideo ? Brush.Parse("#283E58") : Brushes.Transparent;
        try
        {
            var picture = await PictureDecoder.LoadAsync(path, true, token);
            if (token.IsCancellationRequested) { picture?.Dispose(); return; }
            if (picture != null)
            {
                _bitmap = picture;
                Child = new Image { Source = picture, Stretch = Stretch.UniformToFill };
            }
        }
        catch (Exception)
        {
            if (token.IsCancellationRequested || bubble.IsVideo) return;
            Child = new TextBlock { Text = "无法预览图片", HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center, Foreground = Brush.Parse("#55677B") };
        }
    }
}
