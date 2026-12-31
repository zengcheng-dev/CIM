using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using CIM.Core;

namespace CIM.Desktop;

public partial class MainWindow
{
    private bool CanSendFiles => _ready && !_closed && Workspace.IsEnabled && FileButton.IsEnabled &&
        !Overlay.IsVisible && !UpgradeOverlay.IsVisible && _filePickers == 0;

    private void ConfigureFileDrop()
    {
        // Avalonia raises these events on the bubble route, including drops on the editor.
        ConversationPane.AddHandler(DragDrop.DragOverEvent, FileDrag, RoutingStrategies.Bubble, true);
        ConversationPane.AddHandler(DragDrop.DragLeaveEvent, (_, _) => DropHint.IsVisible = false,
            RoutingStrategies.Bubble, true);
        ConversationPane.AddHandler(DragDrop.DropEvent, DropFiles, RoutingStrategies.Bubble, true);
    }

    private void FileDrag(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File)) return;
        e.Handled = true;
        e.DragEffects = CanSendFiles ? e.DragEffects & DragDropEffects.Copy : DragDropEffects.None;
        DropHint.IsVisible = e.DragEffects == DragDropEffects.Copy;
        if (DropHint.IsVisible) DropTarget.Text = $"发送给「{RoomName.Text}」";
    }

    private void DropFiles(object? sender, DragEventArgs e)
    {
        DropHint.IsVisible = false;
        if (!e.DataTransfer.Contains(DataFormat.File)) return;
        e.Handled = true;
        var copy = CanSendFiles && e.DragEffects.HasFlag(DragDropEffects.Copy);
        e.DragEffects = DragDropEffects.None;
        if (!copy) return;
        try
        {
            if (OfferFiles(_room, e.DataTransfer.TryGetFiles() ?? []))
                e.DragEffects = DragDropEffects.Copy;
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private async void ChooseFile(object? sender, RoutedEventArgs e)
    {
        if (!CanSendFiles) return;
        try
        {
            var room = _room;
            IReadOnlyList<IStorageFile> files;
            using (BeginFilePicker())
                files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                    { Title = "选择要发送的文件", AllowMultiple = true });
            if (files.Count != 0) OfferFiles(room, files);
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private bool OfferFiles(string room, IEnumerable<IStorageItem> items)
    {
        var paths = items.Select(item => item is IStorageFile && item.TryGetLocalPath() is { } path
            ? path : throw new IOException("只支持本地文件，文件夹请先打包再发送。"));
        return ConfirmFileBatch(room, paths);
    }

    internal bool ConfirmFileBatch(string room, IEnumerable<string> paths)
    {
        if (room != _room || !CanSendFiles) return false;
        if (room == ChatNode.Lobby ? _node.Online.Count == 0 : CurrentGroup is { } group
            ? !group.Members.Any(m => _node.Online.ContainsKey(m.Id)) : !_node.Online.ContainsKey(room))
        {
            ShowNotice("暂无在线接收方，请在对方上线后发送。");
            return false;
        }
        var files = new List<FileInfo>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.StartsWith("//"))
                throw new IOException("请选择本地文件。");
            var file = new FileInfo(path);
            if (!seen.Add(file.FullName)) continue;
            if (!file.Exists) throw new IOException($"找不到文件「{file.Name}」，文件夹请先打包。");
            if (file.Length > 16L * 1024 * 1024 * 1024) throw new IOException($"「{file.Name}」超过 16 GB。");
            if (Assistance.IsInvitation(file.Name) && !TrustedPeer(room))
                throw new InvalidOperationException("远程协助邀请只能在好友私聊中发送。");
            files.Add(file);
        }
        if (files.Count == 0) return false;
        var audience = room == ChatNode.Lobby ? "大厅里所有当前在线的人" : RoomName.Text;
        var names = string.Join("\n", files.Select(f => $"{f.Name}   ·   {Display.FileSize(f.Length)}"));
        DismissComposerPopups();
        Dialog("发送文件", $"发送给「{audience}」\n\n{names}\n\n共 {files.Count} 个文件，{Display.FileSize(files.Sum(f => f.Length))}。对方会自动下载，传输完成前请保持双方在线。",
            "发送", () => SendBatch(room, files));
        return true;
    }

    private void SendInvitation(string room, string path) => SendBatch(room, [new FileInfo(path)]);

    private async void SendBatch(string room, IReadOnlyList<FileInfo> files)
    {
        if (_closed || !FileButton.IsEnabled) return;
        FileButton.IsEnabled = false;
        int reached = 0;
        string? error = null;
        try
        {
            // Keep the original destination even if a notification switches conversations.
            foreach (var file in files)
            {
                if (_closed) return;
                try
                {
                    if (Assistance.IsInvitation(file.Name) && !TrustedPeer(room))
                        throw new InvalidOperationException("远程协助邀请只能发送给在线好友。");
                    ShowNotice($"正在发送「{file.Name}」…");
                    if (await _node.SendFileAsync(room, file.FullName) > 0) reached++;
                    else error ??= "请检查对方是否在线。";
                }
                catch (Exception ex) { error ??= ex.Message; }
            }
            if (!_closed) ShowNotice(reached == files.Count
                ? $"已发送 {reached} 个文件，传输完成前请保持在线。"
                : $"已发送 {reached}/{files.Count} 个文件。{error}");
        }
        finally { FileButton.IsEnabled = true; }
    }
}
