using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using CIM.Core;

namespace CIM.Desktop;

public partial class MainWindow
{
    internal Func<Uri, Task<bool>>? BrowserLauncher { get; set; }

    private void OpenRepository(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        OpenWebLink(new Uri("https://github.com/zengcheng-dev/CIM"));

    internal async void OpenWebLink(Uri uri)
    {
        if (_closed || !uri.IsAbsoluteUri || uri.Scheme is not ("https" or "http") ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0) return;
        try
        {
            if (await (BrowserLauncher?.Invoke(uri) ?? Launcher.LaunchUriAsync(uri))) return;
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
        ShowNotice("无法打开浏览器，请复制链接后打开。");
    }

    private async void CopyMessageText(string text)
    {
        try
        {
            var clipboard = Clipboard ?? throw new IOException();
            await clipboard.SetTextAsync(text);
            ShowNotice("已复制");
        }
        catch (Exception) { ShowNotice("无法复制，请检查系统剪贴板。"); }
    }

    private ContextMenu TextMenu(Control target, Bubble bubble, ContextRequestedEventArgs e)
    {
        var body = target.FindDescendantOfType<MessageTextBlock>();
        var link = body != null && e.TryGetPosition(body, out var point) ? body.LinkAt(point) : null;
        var text = bubble.Message.Text;
        var selected = body?.SelectedText;
        var menu = new ContextMenu();
        void Add(string label, Glyph glyph, Action action)
        {
            var item = new MenuItem { Header = label, Icon = new LineIcon { Kind = glyph, Size = 16 } };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        if (!string.IsNullOrEmpty(selected) && selected != text)
            Add("复制选中内容", Glyph.Copy, () => CopyMessageText(selected));
        Add("复制", Glyph.Copy, () => CopyMessageText(text));
        if (link is { } hit)
        {
            Add("复制链接", Glyph.Copy, () => CopyMessageText(text.Substring(hit.Start, hit.Length)));
            Add("打开链接", Glyph.Forward, () => OpenWebLink(hit.Uri));
        }
        return menu;
    }
}
