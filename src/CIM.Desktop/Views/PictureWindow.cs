using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CIM.Core;

namespace CIM.Desktop;

public partial class MainWindow
{
    private async void PreviewMedia(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ChatMessage { LocalPath: { } path } } button) return;
        button.IsEnabled = false;
        try
        {
            Window preview;
            if (VideoPreviewWindow.IsVideoName(path))
            {
                if (!await Task.Run(() => VideoPreviewWindow.CanPreview(path)))
                    throw new InvalidDataException("无法预览该视频。请检查文件是否完整，或另存后查看。");
                if (_closed) return;
                preview = new VideoPreviewWindow(path);
            }
            else if (PictureDecoder.IsPicture(path))
            {
                var bitmap = await PictureDecoder.LoadAsync(path, false);
                if (bitmap == null) return;
                if (_closed) { bitmap.Dispose(); return; }
                preview = new PictureWindow(bitmap, path);
            }
            else return;
            preview.Show(this);
        }
        catch (InvalidDataException ex) { ShowNotice(ex.Message); }
        catch (Exception) { ShowNotice("无法打开预览，请检查本机副本是否仍然可用。"); }
        finally { button.IsEnabled = true; }
    }
}

internal sealed class PictureWindow : Window
{
    public PictureWindow(Bitmap bitmap, string path)
    {
        Title = System.IO.Path.GetFileName(path) + " · CIM";
        Width = 880;
        Height = 650;
        MinWidth = 420;
        MinHeight = 275;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brush.Parse("#F5F6F8");
        var picture = new Image { Source = bitmap, Stretch = Stretch.Uniform };
        var canvas = new ScrollViewer
        {
            Content = picture,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        var percent = new TextBlock { MinWidth = 60, TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center };
        bool fit = true;
        double scale = 1;
        void Zoom(double? value)
        {
            fit = !value.HasValue;
            if (canvas.Bounds.Width < 1 || canvas.Bounds.Height < 1) return;
            scale = fit ? Math.Min(1, Math.Min(canvas.Bounds.Width / bitmap.PixelSize.Width,
                canvas.Bounds.Height / bitmap.PixelSize.Height)) : Math.Clamp(value!.Value, 0.02, 8);
            picture.Width = bitmap.PixelSize.Width * scale;
            picture.Height = bitmap.PixelSize.Height * scale;
            percent.Text = scale.ToString("0%");
        }
        Button Tool(string label, Action action)
        {
            var button = new Button { Content = label, Padding = new Thickness(13, 6), MinWidth = 38 };
            button.Click += (_, _) => action();
            return button;
        }
        var tools = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center, Orientation = Orientation.Horizontal,
            Spacing = 6, Margin = new Thickness(0, 8), Children =
            {
                Tool("−", () => Zoom(scale / 1.25)), percent, Tool("＋", () => Zoom(scale * 1.25)),
                Tool("适应窗口", () => Zoom(null)), Tool("100%", () => Zoom(1)), Tool("关闭", Close)
            }
        };
        var strip = new Border { Background = Brushes.White, Child = tools };
        Grid.SetRow(strip, 1);
        Content = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Children = { canvas, strip } };
        canvas.SizeChanged += (_, _) => { if (fit) Zoom(null); };
        picture.DoubleTapped += (_, _) => Zoom(fit ? 1 : null);
        KeyDown += (_, args) => { if (args.Key == Key.Escape) Close(); };
        CancellationTokenSource? playback = null;
        void Stop()
        {
            playback?.Cancel();
            playback?.Dispose();
            playback = null;
            picture.Source = bitmap;
        }
        void Refresh()
        {
            if (!IsVisible || WindowState == WindowState.Minimized) Stop();
            else if (playback == null && System.IO.Path.GetExtension(path).Equals(".gif", StringComparison.OrdinalIgnoreCase))
                _ = GifPreview.PlayAsync(picture, path, false, (playback = new()).Token);
        }
        Opened += (_, _) => Refresh();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty || e.Property == IsVisibleProperty) Refresh();
        };
        Closed += (_, _) => { Stop(); picture.Source = null; bitmap.Dispose(); };
    }
}
