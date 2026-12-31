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
    private Rect _viewport;
    private Size _size = new(224, 126);
    private Bitmap? _bitmap;
    private Window? _window;
    private bool _wasVisible, _watching;

    public AttachmentThumbnail()
    {
        DataContextChanged += (_, _) =>
        {
            Reset();
            _size = new Size(224, 126);
            InvalidateMeasure();
            UpdateSubscriptions();
            Refresh();
        };
        AttachedToVisualTree += (_, _) =>
        {
            _window = TopLevel.GetTopLevel(this) as Window;
            UpdateSubscriptions();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            StopWatching();
            _window = null;
            _viewport = default;
            Reset();
        };
    }

    // A preview can lose its data context before it leaves the visual tree.
    private void UpdateSubscriptions()
    {
        if (_window == null || DataContext is not Bubble { HasPreview: true }) { StopWatching(); return; }
        if (_watching) return;
        _watching = true;
        _window.PropertyChanged += WindowChanged;
        EffectiveViewportChanged += ViewportChanged;
        SizeChanged += ThumbnailResized;
        LayoutUpdated += LayoutChanged;
    }

    private void StopWatching()
    {
        if (!_watching) return;
        _watching = false;
        _window!.PropertyChanged -= WindowChanged;
        EffectiveViewportChanged -= ViewportChanged;
        SizeChanged -= ThumbnailResized;
        LayoutUpdated -= LayoutChanged;
        _viewport = default;
    }

    private void ViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        _viewport = e.EffectiveViewport;
        Refresh();
    }

    private void ThumbnailResized(object? sender, SizeChangedEventArgs e) => Refresh();
    private void LayoutChanged(object? sender, EventArgs e)
    {
        // Collapsing a parent does not necessarily change the effective viewport.
        if (_wasVisible != IsEffectivelyVisible) Refresh();
    }

    private void WindowChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == Window.WindowStateProperty || args.Property == IsVisibleProperty) Refresh();
    }

    // Keep only the measured size off-screen so releasing a bitmap cannot
    // collapse the row or shift the scroll position.
    protected override Size MeasureOverride(Size availableSize)
    {
        double scale = Math.Min(1, Math.Min(availableSize.Width / _size.Width, availableSize.Height / _size.Height));
        var size = new Size(Math.Max(1, _size.Width * scale), Math.Max(1, _size.Height * scale));
        base.MeasureOverride(size);
        return size;
    }

    private void Refresh()
    {
        _wasVisible = IsEffectivelyVisible;
        if (_wasVisible && _window?.WindowState != WindowState.Minimized &&
            _viewport.Intersects(new Rect(Bounds.Size))) Load();
        else Reset();
    }

    private void Reset()
    {
        _request?.Cancel();
        _request?.Dispose();
        _request = null;
        if (Child is Image image) image.Source = null;
        Child = null;
        _bitmap?.Dispose();
        _bitmap = null;
    }

    private async void Load()
    {
        if (_request != null || !this.IsAttachedToVisualTree() ||
            DataContext is not Bubble { HasPreview: true, IsAudio: false, Message.LocalPath: { } path } bubble) return;
        var token = (_request = new()).Token;
        Background = bubble.IsVideo ? Brush.Parse("#283E58") : Brushes.Transparent;
        try
        {
            var picture = await PictureDecoder.LoadAsync(path, true, token);
            if (token.IsCancellationRequested) { picture?.Dispose(); return; }
            if (picture != null)
            {
                _bitmap = picture;
                _size = picture.Size;
                var image = new Image { Source = picture, Stretch = Stretch.Uniform };
                Child = image;
                await GifPreview.PlayAsync(image, path, true, token);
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
