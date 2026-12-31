using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using CIM.Core;

namespace CIM.Desktop;

public partial class MainWindow
{
    private void OpenArchive(object? sender, RoutedEventArgs e)
        => OpenLocalDirectory(_node.FilesDirectory);

    private void OpenProfileFolder(object? sender, RoutedEventArgs e)
        => OpenLocalDirectory(_node.ProfileDirectory);

    private async void ChooseArchive(object? sender, RoutedEventArgs e)
    {
        try
        {
            using var picker = BeginFilePicker();
            var selected = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                { Title = "选择收发文件保存位置", AllowMultiple = false });
            if (selected.Count == 0) return;
            ArchivePath.Text = selected[0].TryGetLocalPath() ?? throw new IOException("请选择本地文件夹。");
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private void ResetArchive(object? sender, RoutedEventArgs e) => ArchivePath.Text = _node.DefaultFilesDirectory;

    private void PreviewSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_closed || BrowsingHistory || e.NewSize.Height <= e.PreviousSize.Height || sender is not Control { DataContext: Bubble bubble }
            || _bubbles.LastOrDefault() != bubble) return;
        // Keep a freshly downloaded picture visible when its real height replaces the placeholder.
        if (Transcript.Extent.Height - Transcript.Viewport.Height - Transcript.Offset.Y <
            55 + e.NewSize.Height - e.PreviousSize.Height)
            ScrollToLatestWhenLoaded();
    }

    private void MessageOptions(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control { DataContext: Bubble bubble } target) return;
        var menu = bubble.File ? FileMenu(bubble) : TextMenu(target, bubble, e);
        if (menu.Items.Count == 0) return;
        e.Handled = true;
        menu.Open(target);
    }

    private void OpenFileCard(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Bubble bubble }) return;
        if (bubble.CanOpen) OpenDocument(bubble.Message);
        else if (bubble.Archived) ShowNotice("此类型不支持直接打开，请右键选择「打开所在文件夹」并确认文件来源。");
        else if (bubble.CanRetry) ShowNotice("文件尚未保存，请右键选择「" + bubble.RetryText + "」。");
        else ShowNotice("文件正在传输，请等待保存完成。");
    }

    internal Func<IStorageFile, Task<bool>>? DocumentLauncher { get; set; }

    private async void OpenDocument(ChatMessage message)
    {
        try
        {
            var path = AttachmentOpener.Validate(RequireAttachment(message), message.FileName!);
            using var file = await StorageProvider.TryGetFileFromPathAsync(path);
            if (!_closed && (file == null || !await (DocumentLauncher?.Invoke(file) ?? Launcher.LaunchFileAsync(file))))
                ShowNotice("未能打开文件，请设置默认应用或右键打开所在文件夹。");
        }
        catch (IOException ex) { ShowNotice(ex.Message); }
        catch (Exception) { ShowNotice("无法打开文件，请检查访问权限和默认应用。"); }
    }

    internal ContextMenu FileMenu(Bubble bubble)
    {
        var message = bubble.Message;
        var menu = new ContextMenu();
        void Add(string title, Glyph icon, Action action)
        {
            var item = new MenuItem { Header = title, Icon = new LineIcon { Kind = icon, Size = 16 } };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        if (!bubble.Archived)
        {
            if (bubble.CanRetry) Add(bubble.RetryText, Glyph.Refresh, () => RetryFile(message));
            if (bubble.CanCancel) Add("取消下载", Glyph.Close, () => _node.CancelReceive(message));
            return menu;
        }
        if (bubble.HasPreview)
            Add(bubble.IsVideo ? "播放视频" : "查看大图", bubble.IsVideo ? Glyph.Video : Glyph.Picture,
                () => _ = PreviewAttachmentAsync(message));
        else if (bubble.CanOpen) Add("打开", Glyph.File, () => OpenDocument(message));
        Add("复制文件", Glyph.Copy, () => CopyAttachment(message, false));
        Add("复制文件路径", Glyph.File, () => CopyAttachment(message, true));
        Add("打开所在文件夹", Glyph.Folder, () => RevealAttachment(message));
        Add("另存为…", Glyph.Archive, () => SaveAttachment(message));
        return menu;
    }

    private static string RequireAttachment(ChatMessage message)
    {
        if (message.LocalPath is not { } path || !File.Exists(path))
            throw new IOException("找不到本机副本，请检查文件是否已移走。");
        return path;
    }

    private async void CopyAttachment(ChatMessage message, bool pathOnly)
    {
        try
        {
            var path = RequireAttachment(message);
            var clipboard = Clipboard ?? throw new IOException("当前系统的剪贴板不可用。");
            if (pathOnly) await clipboard.SetTextAsync(path);
            else
            {
                var file = await StorageProvider.TryGetFileFromPathAsync(path)
                    ?? throw new IOException("系统无法读取这个文件。");
                await clipboard.SetFileAsync(file);
            }
            ShowNotice(pathOnly ? "已复制文件路径。" : "已复制文件，可在文件夹中粘贴。");
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private void RevealAttachment(ChatMessage message)
    {
        try
        {
            var path = RequireAttachment(message);
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.Windows), "explorer.exe")) { ArgumentList = { "/select,", path } });
            else if (OperatingSystem.IsMacOS())
                Process.Start(new ProcessStartInfo("/usr/bin/open") { ArgumentList = { "-R", path } });
            else OpenLocalDirectory(Path.GetDirectoryName(path)!);
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private void OpenLocalDirectory(string directory)
    {
        try
        {
            var dir = Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo(dir.FullName) { UseShellExecute = true });
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private async void SaveAttachment(ChatMessage message)
    {
        try
        {
            var source = RequireAttachment(message);
            using var picker = BeginFilePicker();
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                { Title = "将本机副本另存为", SuggestedFileName = message.FileName });
            if (file == null) return;
            var destination = file.TryGetLocalPath() ?? throw new IOException("请选择本机目录。");
            if (File.Exists(destination)) throw new IOException("为保留原文件，请换一个未使用的文件名。");
            await Task.Run(() => File.Copy(source, destination, overwrite: false));
            ShowNotice("文件已另存为 " + destination);
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }
}
