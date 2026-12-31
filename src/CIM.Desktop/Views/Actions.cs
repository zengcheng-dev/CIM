using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Desktop;

public partial class MainWindow
{
    private Action? _confirm, _alternative;
    private bool _sending, _changingFriendship;

    private void HandleKeys(object? sender, KeyEventArgs e)
    {
        if (HistoryOverlay.Child is HistoryPanel history)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                history.GoBack();
            }
            return;
        }
        if (_ready && !DialogOpen && _tab != Shares && e.Key == Key.F &&
            e.KeyModifiers is (KeyModifiers.Control | KeyModifiers.Shift) or (KeyModifiers.Meta | KeyModifiers.Shift))
        {
            e.Handled = true;
            OpenHistory(sender, e);
            return;
        }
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
            if (BrowsingHistory) ReturnToLatest(sender, e);
            else ScrollToLatestWhenLoaded();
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

    private void Dialog(string title, string text, string button, Action? confirm, string? device = null,
        string alt = "取消", Action? alternative = null, bool editing = false)
    {
        _confirm = confirm;
        _alternative = alternative;
        DialogTitle.Text = title;
        DialogText.Text = text;
        ConfirmButton.Content = button;
        AltButton.Content = alt;
        DialogText.IsVisible = !editing;
        RoomSettings.IsVisible = DetailsHistory.IsVisible = DetailsRemark.IsVisible = RemarkEditor.IsVisible = false;
        DialogCard.Width = editing ? 560 : 410;
        SettingsTabs.IsVisible = ExitButton.IsVisible = editing;
        IdBox.IsVisible = device != null;
        DeviceId.Text = device;
        Workspace.IsEnabled = false;
        Overlay.IsVisible = true;
        if (!editing) AltButton.Focus();
        else Dispatcher.UIThread.Post(() =>
        {
            if (!EditName.IsEffectivelyVisible || !SettingsTabs.IsVisible || SettingsTabs.SelectedIndex != 0 ||
                !Overlay.IsVisible) return;
            EditName.Focus();
            EditName.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    private void Dismiss(object? sender, RoutedEventArgs e)
    {
        if (SettingsTabs.IsVisible) EndAvatarEdit();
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
        if (!ConfirmButton.IsEnabled) return;
        if (SettingsTabs.IsVisible && !SaveProfile()) return;
        if (RemarkEditor.IsVisible)
        {
            try { _node.SetRemark(_remarkPeer, EditRemark.Text ?? ""); }
            catch (Exception ex) { ShowNotice(ex.Message); EditRemark.Focus(); return; }
        }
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

    private void EditProfile(object? sender, RoutedEventArgs e)
    {
        SettingsTabs.SelectedIndex = 0;
        EditName.Text = _node.Name;
        BeginAvatarEdit();
        ArchivePath.Text = _node.FilesDirectory;
        MessageSound.IsChecked = _sound.Enabled;
        StartupRow.IsVisible = _startup != null;
        LaunchAtLogin.IsChecked = _startup?.Enabled == true;
        ProfileUpdates.IsVisible = UpdateButton.IsVisible;
        ProfileId.Text = _node.Id;
        ProfileVersion.Text = $"版本 {Installed.ToString(3)}";
        ProfilePorts.Text = $"局域网端口     UDP 45873    ·    TCP {_node.Port}";
        Dialog("个人设置", "", "保存", null, editing: true);
    }

    private bool SaveProfile()
    {
        var name = EditName.Text?.Trim();
        if (!ChatNode.IsValidNickname(name))
        {
            SettingsTabs.SelectedIndex = 0;
            EditName.Focus();
            ShowNotice("请填写 1 到 24 个字符的昵称。");
            return false;
        }

        if (ArchivePath.Text is { } path && path != _node.FilesDirectory)
        {
            try { _node.ChangeFilesDirectory(path); }
            catch (Exception ex)
            {
                SettingsTabs.SelectedIndex = 1;
                ChangeFolder.Focus();
                ShowNotice("无法保存到此文件夹。" + ex.Message);
                return false;
            }
        }

        try
        {
            if (name != _node.Name) _node.Rename(name!);
            _sound.SetEnabled(MessageSound.IsChecked == true);
            if (_startup != null && LaunchAtLogin.IsChecked is bool enabled && enabled != _startup.Enabled)
                _startup.SetEnabled(enabled);
            if (_avatarChanged) _node.SetAvatar(_avatarDraft);
            return true;
        }
        catch (Exception ex)
        {
            SettingsTabs.SelectedIndex = 0;
            ShowNotice(ex.Message);
            return false;
        }
    }

    private void RoomDetails(object? sender, RoutedEventArgs e)
    {
        string room = _room;
        bool lobby = room == ChatNode.Lobby;
        var group = CurrentGroup;
        bool friend = group == null && !lobby && _node.GetContact(room).Relation == Relationship.Friend;
        string detail = group != null ? $"本群有 {group.Members.Count} 位成员。点击群聊右上角的成员按钮查看名单。消息仅发送给在线群成员。" : lobby
            ? "大厅消息和文件仅发送给当前在线的设备。后来加入的人看不到之前的消息。"
            : $"昵称  {_node.Online.GetValueOrDefault(room)?.Name ?? _node.GetContact(room).Name}\n发送重要内容前，请核对对方的设备 ID。";
        void Clear() => Dialog("清空聊天记录", "将清空本机的这段聊天记录，并停止提供此会话中的文件下载。已保存的文件会保留。",
            "确认清空", () =>
            {
                _node.ClearHistory(room);
                if (_room == room) ShowLatest();
            });
        void Remove() => Dialog("删除好友", "将解除双方的好友关系，聊天记录会保留。需要对方在线。", "删除好友", () => ChangeFriend(false));
        Dialog(RoomName.Text!, detail, friend ? "删除好友" : "知道了", friend ? Remove : () => { },
            lobby || group != null ? null : room, "清空记录", Clear);
        DetailsHistory.IsVisible = true;
        RoomSettings.IsVisible = true;
        RefreshRoomOptions();
        if (!lobby && group == null)
        {
            _remarkPeer = room;
            DetailsRemark.IsVisible = true;
            CurrentRemark.Text = _node.Remark(room);
        }
    }
}
