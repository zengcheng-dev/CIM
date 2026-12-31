using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using CIM.Core;

namespace CIM.Desktop;

public partial class MainWindow
{
    private bool _openingSharedPreview;

    private void ClearListing()
    {
        _listing?.Cancel();
        _listing?.Dispose();
        _listing = null;
        _shownShare = null;
        _relativePath = "";
        _nextOffset = null;
        _offset = 0;
        _preceding.Clear();
        ShareFiles.ItemsSource = null;
    }

    private void ParentShareFolder(object? sender, RoutedEventArgs e)
    {
        int slash = _relativePath.LastIndexOf('/');
        ListDirectory(slash < 0 ? "" : _relativePath[..slash]);
    }

    private void RootShareFolder(object? sender, RoutedEventArgs e) => ListDirectory("");
    private void ReloadShareFolder(object? sender, RoutedEventArgs e) => ListDirectory(_relativePath, _offset);

    private void PreviousSharePage(object? sender, RoutedEventArgs e)
    {
        if (_preceding.TryPop(out var previous)) ListDirectory(_relativePath, previous);
    }

    private void NextSharePage(object? sender, RoutedEventArgs e)
    {
        if (_nextOffset is not { } next) return;
        _preceding.Push(_offset);
        ListDirectory(_relativePath, next);
    }

    private async void ListDirectory(string path, int offset = 0)
    {
        if (_shareOwner is not { } owner || _shownShare is not { } folder || _closed) return;
        _listing?.Cancel();
        _listing?.Dispose();
        _listing = new CancellationTokenSource();
        var token = _listing.Token;
        if (path != _relativePath || offset == 0) _preceding.Clear();
        _offset = offset;
        _relativePath = path;
        _nextOffset = null;
        SharePath.Text = path.Length == 0 ? "全部文件" : "全部文件   /   " + path.Replace("/", "   /   ");
        ToolTip.SetTip(SharePath, path.Length == 0 ? folder.Name : folder.Name + "/" + path);
        ShareBack.IsVisible = path.Length != 0;
        ToolTip.SetTip(ShareRoot, path.Length == 0 ? "全部文件" : "返回全部文件");
        ShareFiles.ItemsSource = null;
        ShareNext.IsVisible = SharePrevious.IsVisible = false;
        ShareListHint.IsVisible = true;
        ShareListHint.Text = "正在读取目录…";
        ShareFileCount.Text = "";
        ShareScroll.ScrollToHome();
        try
        {
            var page = await _node.BrowseShareAsync(owner, folder, path, offset, token);
            if (token.IsCancellationRequested || _closed) return;
            _nextOffset = page.NextOffset;
            ShareFiles.ItemsSource = page.Entries.Select(entry => new SharedItem(owner, folder, entry, _wideList)).ToArray();
            ShareListHint.IsVisible = page.Entries.Count == 0;
            ShareListHint.Text = "此目录下暂无可浏览的文件";
            ShareNext.IsVisible = page.NextOffset.HasValue;
            SharePrevious.IsVisible = _preceding.Count != 0;
            ShareFileCount.Text = ShareNext.IsVisible || SharePrevious.IsVisible ?
                $"第 {_preceding.Count + 1} 页  ·  {page.Entries.Count} 项" : $"共 {page.Entries.Count} 项";
            if (ShareFiles.ItemsSource is SharedItem[] items && items.Any(i => i.Preview))
                ShareFileCount.Text += VideoPreviewWindow.IsSupported ? "    ·    点击图片或视频可预览" : "    ·    点击图片可预览";
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            ShareListHint.Text = "目录暂不可用，请刷新或返回上一级。";
            SharePrevious.IsVisible = _preceding.Count != 0;
            CheckShare(owner);
        }
    }

    private bool CurrentItem(SharedItem item) =>
        !_closed && _tab == Shares && _shareOwner == item.Owner && _shownShare == item.Folder &&
        ShareFiles.ItemsSource is SharedItem[] rows && rows.Contains(item);

    private async void OpenSharedEntry(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SharedItem item } || !CurrentItem(item)) return;
        if (item.Entry.IsDirectory) ListDirectory(item.Entry.RelativePath);
        else if (item.Preview && _listing != null)
        {
            if (_openingSharedPreview) return;
            _openingSharedPreview = true;
            try { await PreviewSharedAsync(item.Owner, item.Folder, item.Entry, _listing.Token); }
            finally { _openingSharedPreview = false; }
        }
        else SaveSharedEntry(sender, e);
    }

    private async void SaveSharedEntry(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SharedItem item } || !CurrentItem(item)) return;
        if (item.Entry.IsDirectory) { ListDirectory(item.Entry.RelativePath); return; }
        if (_shareDownload != null) { ShowNotice("请等待当前文件保存完成。"); return; }
        try
        {
            string? path;
            using (BeginFilePicker())
            {
                var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                    { Title = "将共享文件另存为", SuggestedFileName = item.Entry.Name });
                if (file == null || _closed) return;
                path = file.TryGetLocalPath() ?? throw new IOException("请选择本机保存位置。");
            }
            if (!CurrentItem(item)) { ShowNotice("共享目录已变化，请刷新后重新选择文件。"); return; }
            await SaveSharedAsync(item, path);
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    internal async Task SaveSharedAsync(SharedItem item, string path)
    {
        if (_shareDownload != null || item.Entry.IsDirectory || !CurrentItem(item)) return;
        using var work = _shareDownload = new CancellationTokenSource();
        ShareTransferName.Text = "正在保存  " + item.Entry.Name;
        SharePercent.Text = "0%";
        ShareProgress.Value = 0;
        ShareTransfer.IsVisible = true;
        try
        {
            var progress = new Progress<int>(value =>
            {
                if (_closed || work != _shareDownload || ShareProgress.Value == value) return;
                ShareProgress.Value = value;
                SharePercent.Text = $"{value}%";
            });
            await _node.DownloadSharedFileAsync(item.Owner, item.Folder, item.Entry, path, progress, work.Token);
            ShowNotice("已保存到 " + path);
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { ShowNotice("已取消保存。"); }
        catch (Exception ex) { ShowNotice("无法保存共享文件。" + ex.Message); }
        finally
        {
            _shareDownload = null;
            if (!_closed) ShareTransfer.IsVisible = false;
        }
    }

    private void CancelShareDownload(object? sender, RoutedEventArgs e) => _shareDownload?.Cancel();
}
