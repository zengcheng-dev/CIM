using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Desktop;

public partial class MainWindow
{
    private Action? _confirm, _alternative;
    private bool _sending, _changingFriendship;

    private void HandleKeys(object? sender, KeyEventArgs e)
    {
        if (UpgradeOverlay.IsVisible)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseUpdates(sender, e);
            }
            return;
        }
        if (Overlay.IsVisible && e.Key == Key.Escape)
        {
            e.Handled = true;
            Dismiss(sender, e);
        }
        else if (_ready && !Overlay.IsVisible && e.Key == Key.F && e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta)
        {
            e.Handled = true;
            Search.Focus();
            Search.SelectAll();
        }
        else if (Draft.IsFocused) DraftKeyDown(sender, e);
    }

    private void DraftKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None) return;
        e.Handled = true;
        SendText(sender, e);
    }

    private void SetupEmoji()
    {
        foreach (var emoji in "😀 😄 😆 😂 😊 😍 😎 🥳 🤔 😮 😅 🥹 😭 😴 🫡 🙌 👍 👏 🤝 🙏 ❤️ 🎉 🔥 🚀".Split(' '))
        {
            var button = new Button { Content = emoji, Width = 40, Height = 40, FontSize = 19, Padding = new(0) };
            button.Click += (_, _) =>
            {
                EmojiButton.Flyout?.Hide();
                Draft.Focus();
                if ((Draft.Text?.Length ?? 0) + emoji.Length <= Draft.MaxLength) Draft.SelectedText = emoji;
            };
            EmojiList.Children.Add(button);
        }
    }

    private async void SendText(object? sender, RoutedEventArgs e)
    {
        if (_sending || string.IsNullOrWhiteSpace(Draft.Text)) return;
        var text = Draft.Text;
        var room = _room;
        var delivered = false;
        try
        {
            _sending = true;
            SendButton.IsEnabled = false;
            var pending = _node.SendTextAsync(room, text);
            Draft.Text = "";
            Draft.Focus();
            Dispatcher.UIThread.Post(Transcript.ScrollToEnd, DispatcherPriority.Loaded);
            delivered = await pending > 0;
            if (!delivered)
                ShowNotice("消息未送达，请检查对方是否在线或防火墙是否允许连接。");
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
        finally
        {
            _sending = false;
            SendButton.IsEnabled = true;
            if (!delivered)
            {
                if (_room == room && string.IsNullOrEmpty(Draft.Text))
                {
                    Draft.Text = text;
                    Draft.CaretIndex = text.Length;
                }
                else if (_room != room && string.IsNullOrEmpty(_drafts.GetValueOrDefault(room))) _drafts[room] = text;
            }
        }
    }

    private async void ChooseFile(object? sender, RoutedEventArgs e)
    {
        try
        {
            var room = _room;
            if (room == ChatNode.Lobby ? _node.Online.Count == 0 : CurrentGroup is { } group
                ? !group.Members.Any(m => _node.Online.ContainsKey(m.Id)) : !_node.Online.ContainsKey(room))
            {
                ShowNotice("暂无在线接收方，请在对方上线后发送。");
                return;
            }
            using var picker = BeginFilePicker();
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                { Title = "选择要发送的文件", AllowMultiple = false });
            if (files.Count == 0) return;
            var path = files[0].TryGetLocalPath() ?? throw new IOException("请选择本地文件。");
            var file = new FileInfo(path);
            if (Assistance.IsInvitation(file.Name) && !TrustedPeer(room))
                throw new InvalidOperationException("远程协助邀请只能在好友私聊中发送。");
            var audience = room == ChatNode.Lobby ? "大厅里所有当前在线的人" : RoomName.Text;
            Dialog("发送文件", $"{file.Name}  ·  {Display.FileSize(file.Length)}\n\n发送至「{audience}」。新版 CIM 会自动接收并保存文件，传输完成前请保持双方在线。",
                "发送文件", () => SendInvitation(room, file.FullName));
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private async void SendInvitation(string room, string path)
    {
        try
        {
            FileButton.IsEnabled = false;
            ShowNotice("正在保存本机副本并发送…");
            var delivered = await _node.SendFileAsync(room, path);
            if (delivered == 0) ShowNotice("文件消息未送达，请检查网络连接。");
            else ShowNotice("已通知接收方，传输完成前请保持在线。");
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
        finally { FileButton.IsEnabled = true; }
    }


    private void HandleFriend(object? sender, RoutedEventArgs e)
    {
        if (_node.GetContact(_room).Relation == Relationship.Outgoing)
            Dialog("好友申请", "申请已发送。对方在线时，可以撤回这条申请。", "撤回申请", () => ChangeFriend(false));
        else ChangeFriend(true);
    }

    private void DeclineFriend(object? sender, RoutedEventArgs e) => ChangeFriend(false);

    private async void ChangeFriend(bool add)
    {
        if (_changingFriendship) return;
        var id = _room;
        try
        {
            _changingFriendship = true;
            await _node.ChangeFriendshipAsync(id, add);
            var friend = _node.GetContact(id).Relation == Relationship.Friend;
            ShowNotice(!add ? "好友关系已更新。" : friend ? "你们已成为好友。" : "好友申请已发送。");
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
        finally { _changingFriendship = false; }
    }

    private void Dialog(string title, string text, string button, Action confirm, string? device = null,
        string alt = "取消", Action? alternative = null, bool editing = false)
    {
        _confirm = confirm;
        _alternative = alternative;
        DialogTitle.Text = title;
        DialogText.Text = text;
        ConfirmButton.Content = button;
        AltButton.Content = alt;
        EditName.IsVisible = editing;
        ExitButton.IsVisible = editing;
        ProfileFolder.IsVisible = editing;
        ProfileUpdates.IsVisible = editing && UpdateButton.IsVisible;
        LaunchAtLogin.IsVisible = editing && _startup != null;
        LaunchAtLogin.IsChecked = _startup?.Enabled == true;
        EditName.Text = _node.Name;
        IdBox.IsVisible = device != null;
        DeviceId.Text = device;
        Workspace.IsEnabled = false;
        Overlay.IsVisible = true;
        if (editing) { EditName.Focus(); EditName.SelectAll(); }
        else AltButton.Focus();
    }

    private void Dismiss(object? sender, RoutedEventArgs e)
    {
        Overlay.IsVisible = false;
        Workspace.IsEnabled = true;
        _confirm = _alternative = null;
        RefreshLayout();
        Draft.Focus();
        // Let a confirmation finish working on the original conversation before navigating.
        Dispatcher.UIThread.Post(ResumeNotification, DispatcherPriority.Background);
    }

    private void Confirm(object? sender, RoutedEventArgs e)
    {
        if (EditName.IsVisible && string.IsNullOrWhiteSpace(EditName.Text)) { ShowNotice("请输入昵称。"); return; }
        var action = _confirm;
        Dismiss(sender, e);
        try { action?.Invoke(); }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private void Alternative(object? sender, RoutedEventArgs e)
    {
        var action = _alternative;
        Dismiss(sender, e);
        action?.Invoke();
    }

    private void EditProfile(object? sender, RoutedEventArgs e) =>
        Dialog("个人设置", $"附近的人会看到你的昵称和设备 ID。修改昵称不会影响已有好友。\n当前端口为 UDP 45873 和 TCP {_node.Port}。",
            "保存", SaveProfile, _node.Id, editing: true);

    private void SaveProfile()
    {
        _node.Rename(EditName.Text!);
        if (_startup != null && LaunchAtLogin.IsChecked is bool enabled && enabled != _startup.Enabled)
            _startup.SetEnabled(enabled);
    }

    private void RoomDetails(object? sender, RoutedEventArgs e)
    {
        string room = _room;
        bool lobby = room == ChatNode.Lobby;
        var group = CurrentGroup;
        bool friend = group == null && !lobby && _node.GetContact(room).Relation == Relationship.Friend;
        string detail = group != null ? $"本群有 {group.Members.Count} 位成员。点击群聊右上角的成员按钮查看名单。消息仅发送给在线群成员。" : lobby
            ? "大厅消息和文件仅发送给当前在线的设备。后来加入的人看不到之前的消息。"
            : "昵称可能重复。发送重要内容前，请和对方核对下方设备 ID。";
        void Clear() => Dialog("清空聊天记录", "将清空本机的这段聊天记录，并停止提供此会话中的文件下载。已保存的文件会保留。",
            "确认清空", () => { _node.ClearHistory(room); _bubbles.Clear(); });
        void Remove() => Dialog("删除好友", "将解除双方的好友关系，聊天记录会保留。需要对方在线。", "删除好友", () => ChangeFriend(false));
        Dialog(RoomName.Text!, detail, friend ? "删除好友" : "知道了", friend ? Remove : () => { },
            lobby || group != null ? null : room, "清空记录", Clear);
    }
}
