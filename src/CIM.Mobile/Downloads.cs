using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Mobile;

public sealed partial class MobileShell
{
    private readonly HashSet<(string Peer, string Folder, string Path)> _downloading = [];
    private readonly DispatcherTimer _downloadTimer = new() { Interval = TimeSpan.FromSeconds(7) };
    private readonly Border _downloadNotice = new()
    {
        IsVisible = false, VerticalAlignment = VerticalAlignment.Bottom, Margin = new(12, 8, 12, 20),
        Padding = new(12, 7, 2, 7), MaxWidth = 416, CornerRadius = new(17), Background = Brush.Parse("#23344F")
    };

    private Button DownloadRow(string id, SharedFolder folder, ShareEntry item)
    {
        var size = MobileBubble.SizeOf(item.Size);
        var status = Label($"{size}  ·  点按下载", 13, Muted);
        var row = MakeRow(new Entry(item.RelativePath, item.Name, "", "download"), () => { }, status);
        row.Name = "SharedFile";
        MobileDownload? saved = null;
        row.Click += async (_, _) =>
        {
            if (_disposed || !row.IsEnabled) return;
            if (saved != null)
            {
                if (!await OpenDownloadAsync(saved))
                {
                    saved = null;
                    status.Text = $"{size}  ·  重新下载";
                }
                return;
            }
            // The directory can be closed and revisited while a transfer is running.
            var key = (id, folder.Id, item.RelativePath);
            if (!_downloading.Add(key)) { Notify("该文件正在下载"); return; }
            row.IsEnabled = false;
            status.Text = "准备下载…";
            var progress = new Progress<int>(value =>
            {
                if (!_disposed && !row.IsEnabled)
                    status.Text = value < 100 ? $"正在下载 {value}%  ·  {size}" : "正在保存…";
            });
            try
            {
                saved = await _platform.SaveDownloadAsync(AttachmentFiles.AndroidName(item.Name), item.Size,
                    (target, token) => _node.CopySharedFileToAsync(id, folder, item, target, progress, token),
                    _lifetime.Token);
                if (_disposed) return;
                status.Text = "已下载  ·  点按打开";
                status.Foreground = Brush.Parse(Blue);
                ShowDownload(saved);
            }
            catch (OperationCanceledException) when (_disposed) { }
            catch (Exception ex)
            {
                if (_disposed) return;
                status.Text = $"{size}  ·  重试下载";
                Notify(ex is InvalidOperationException ? ex.Message : "下载失败，请检查网络、共享状态和可用空间");
            }
            finally
            {
                _downloading.Remove(key);
                if (!_disposed) row.IsEnabled = true;
            }
        };
        return row;
    }

    private async Task<bool> OpenDownloadAsync(MobileDownload file)
    {
        try { await _platform.OpenDownloadAsync(file); }
        catch (FileNotFoundException) { Notify("下载的文件已移动或删除"); return false; }
        catch (InvalidOperationException ex) { Notify(ex.Message); }
        catch (Exception) { Notify("无法打开，请在系统“下载”中查看"); }
        return true;
    }

    private void ShowDownload(MobileDownload file)
    {
        var check = new Border
        {
            Width = 28, Height = 28, CornerRadius = new(14), Background = Brush.Parse("#17BD86"),
            Child = MobileIcon.Make("check", 19, "White")
        };
        var title = Label("下载完成", 15, "White", true);
        var name = Label(file.Name, 12, "#D4E3FD");
        var text = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center,
            Margin = new(10, 0, 7, 0), Children = { title, name } };
        var action = new Border { CornerRadius = new(10), Background = Brush.Parse("#E7F0FF"),
            Padding = new(12, 7), VerticalAlignment = VerticalAlignment.Center, Child = Label("打开", 14, Blue, true) };
        var body = new Grid { ColumnDefinitions = new("Auto,*,Auto"), Children = { check, Place(text, 1), Place(action, 2) } };
        var open = Tap("OpenDownload", "打开 " + file.Name, body);
        open.HorizontalAlignment = open.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        open.Click += async (_, _) =>
        {
            DismissDownload();
            await OpenDownloadAsync(file);
        };
        var close = Tap("DismissDownload", "关闭下载提示", MobileIcon.Make("close", 18, "#C6D5EA"), DismissDownload);
        _downloadNotice.Child = new Grid { ColumnDefinitions = new("*,Auto"), Children = { open, Place(close, 1) } };
        _downloadNotice.IsVisible = true;
        _downloadTimer.Stop();
        _downloadTimer.Interval = TimeSpan.FromSeconds(file.Notified ? 6 : 10);
        if (_active) _downloadTimer.Start();
    }

    private void DismissDownload()
    {
        _downloadTimer.Stop();
        _downloadNotice.IsVisible = false;
        _downloadNotice.Child = null;
    }
}
