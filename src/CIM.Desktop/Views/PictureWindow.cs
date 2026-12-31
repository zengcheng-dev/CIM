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
        if (sender is not Button { Tag: ChatMessage message } button) return;
        button.IsEnabled = false;
        try { await PreviewAttachmentAsync(message); }
        finally { button.IsEnabled = true; }
    }

    private async Task PreviewAttachmentAsync(ChatMessage message)
    {
        if (message.LocalPath is not { } path || _closed) return;
        try
        {
            Window preview;
            if (VideoPreviewWindow.IsVideoName(path))
            {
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
            if (!IsVisible || _closed) { preview.Close(); return; }
            preview.Show(this);
        }
        catch (InvalidDataException ex) { ShowNotice(ex.Message); }
        catch (FileNotFoundException) { ShowNotice("找不到附件，请检查文件是否已移动或删除。"); }
        catch (UnauthorizedAccessException) { ShowNotice("没有读取此文件的权限。"); }
        catch (Exception ex) { ShowNotice($"无法打开预览窗口（{ex.GetType().Name}），请重试或另存为。"); }
    }

    internal async Task PreviewSharedAsync(string peerId, SharedFolder folder, ShareEntry entry, CancellationToken token)
    {
        if (_closed || !IsVisible || entry.IsDirectory || token.IsCancellationRequested) return;
        try
        {
            if (VideoPreviewWindow.IsSupported && VideoPreviewWindow.IsVideoName(entry.Name))
            {
                // The player owns its cancellation token. Switching browse pages must
                // not abort playback. Closing the player interrupts in-flight reads.
                var player = new VideoPreviewWindow(entry.Name,
                    cancel => _node.OpenSharedFileAsync(peerId, folder, entry, cancel));
                player.Show(this);
                return;
            }
            if (!PictureDecoder.IsPicture(entry.Name)) return;
            if (entry.Size is <= 0 or > 64 * 1024 * 1024)
                throw new InvalidDataException("仅支持预览 64 MB 以内的图片，请另存后查看。");

            // Read only the requested image, into memory. Never resolve a peer's
            // relative name against the local file system, even for animated GIFs.
            byte[] data = new byte[(int)entry.Size];
            await using (var source = await _node.OpenSharedFileAsync(peerId, folder, entry, token))
                await source.ReadExactlyAsync(data, token);
            var bitmap = await PictureDecoder.OnWorkerAsync(() =>
            {
                using var input = new MemoryStream(data, writable: false);
                return PictureDecoder.Decode(input, 4096);
            }, token);
            if (_closed || !IsVisible || token.IsCancellationRequested) { bitmap.Dispose(); return; }
            try { new PictureWindow(bitmap, entry.Name, data).Show(this); }
            catch { bitmap.Dispose(); throw; }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (InvalidDataException ex) { if (!_closed) ShowNotice(ex.Message); }
        catch (Exception) { if (!_closed) ShowNotice("无法打开共享文件，请刷新目录并确认共享仍在开启。"); }
    }
}

internal sealed class PictureWindow : Window
{
    public PictureWindow(Bitmap bitmap, string path, byte[]? sharedImage = null)
    {
        Title = sharedImage == null ? "图片预览 · CIM" : System.IO.Path.GetFileName(path) + " · CIM";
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
                _ = GifPreview.PlayAsync(picture, path, false, (playback = new()).Token, sharedImage);
        }
        Opened += (_, _) => Refresh();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty || e.Property == IsVisibleProperty) Refresh();
        };
        Closed += (_, _) => { Stop(); picture.Source = null; bitmap.Dispose(); };
    }
}
