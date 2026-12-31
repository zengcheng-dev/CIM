using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Mobile;

public sealed partial class ChatView
{
    private readonly Dictionary<(string Sender, string Id), FileReceiveUpdate> _transfers = [];
    private readonly Dictionary<(string Sender, string Id), FileReceiveUpdate> _pending = [];
    private static readonly IBrush OnlineDot = Brush.Parse("#12BD89");
    private static readonly IBrush OfflineDot = Brush.Parse("#B0BDCB");
    private static readonly IBrush FriendBackground = Brush.Parse("#EAF2FF");
    private Flyout? _prompt;
    private bool _changingFriend;

    private void RefreshHeader()
    {
        string title, detail;
        bool online;
        bool direct = _room != ChatNode.Lobby && !ChatNode.IsGroup(_room);
        _contact.IsHitTestVisible = _pen.IsVisible = direct;
        if (!direct) _decline.IsVisible = false;
        _friend.IsVisible = direct;
        _options.IsVisible = true;
        if (_room == ChatNode.Lobby)
        {
            title = "局域网大厅";
            detail = $"{_node.Online.Count + 1} 人在线  ·  同一局域网内可见";
            online = true;
        }
        else if (ChatNode.IsGroup(_room))
        {
            var group = _node.Groups.FirstOrDefault(g => g.Id == _room);
            title = group?.Name ?? "群聊";
            var count = group?.Members.Count(c => c.Id == _node.Id || _node.Online.ContainsKey(c.Id)) ?? 0;
            detail = $"{group?.Members.Count ?? 0} 名成员  ·  {count} 人在线";
            online = count > 0;
        }
        else
        {
            var contact = _node.GetContact(_room);
            online = _node.Online.TryGetValue(_room, out var peer);
            title = _node.DisplayName(_room, peer?.Name ?? contact.Name);
            detail = (online ? "在线" : "离线") + (contact.Relation switch
            {
                Relationship.Incoming => "  ·  好友申请",
                Relationship.Outgoing => "  ·  等待对方同意",
                Relationship.Friend => "  ·  好友",
                _ => "  ·  局域网联系人"
            });
            if (peer is { Device: not DeviceKind.Unknown }) detail = peer.Device.Label() + "  ·  " + detail;
            var label = contact.Relation switch
            {
                Relationship.Incoming => "同意",
                Relationship.Outgoing => "已申请",
                _ => "加好友"
            };
            _friend.IsVisible = contact.Relation != Relationship.Friend;
            _options.IsVisible = contact.Relation != Relationship.Incoming;
            _friend.Content = label;
            _friend.Background = FriendBackground;
            AutomationProperties.SetName(_friend, label);
            _decline.IsVisible = contact.Relation == Relationship.Incoming;
            _friend.IsEnabled = _decline.IsEnabled = !_changingFriend;
        }
        _title.Text = title;
        _status.Text = detail;
        _dot.Background = online ? OnlineDot : OfflineDot;
    }

    private void ShowRoomOptions()
    {
        if (_disposed) return;
        _tray.IsVisible = false;
        _prompt?.Hide();
        var room = _room;
        bool friend = room != ChatNode.Lobby && !ChatNode.IsGroup(room) &&
            _node.GetContact(room).Relation == Relationship.Friend;
        RoomActionsRequested?.Invoke(room, _title.Text ?? "", friend ? () =>
        {
            if (!_disposed && room == _room && _node.GetContact(room).Relation == Relationship.Friend)
                Confirm(_options, "解除好友关系", () => ChangeFriendship(false));
        } : null);
    }

    private void FriendAction()
    {
        var state = _node.GetContact(_room).Relation;
        if (state is Relationship.Friend or Relationship.Outgoing)
            Confirm(_friend, state == Relationship.Friend ? "解除好友关系" : "撤回好友申请", () => ChangeFriendship(false));
        else ChangeFriendship(true);
    }

    private void Confirm(Button anchor, string label, Action action)
    {
        _prompt?.Hide();
        var confirm = ActionButton("ConfirmAction", label);
        confirm.Foreground = Brush.Parse("#C43549");
        var popup = new Flyout { Placement = PlacementMode.Bottom };
        _prompt = popup;
        var room = _room;
        var relation = _node.GetContact(room).Relation;
        if (anchor == _friend)
        {
            var remark = ActionButton("RemarkAction", "设置备注");
            remark.Click += (_, _) =>
            {
                popup.Hide();
                if (!_disposed && _room == room) RemarkRequested?.Invoke(room);
            };
            popup.Content = new StackPanel { Children = { remark, confirm } };
        }
        else popup.Content = confirm;
        confirm.Click += (_, _) =>
        {
            popup.Hide();
            if (!_disposed && _room == room && _node.GetContact(room).Relation == relation) action();
        };
        popup.Closed += (_, _) => { if (_prompt == popup) _prompt = null; };
        popup.ShowAt(anchor);
    }

    private async void ChangeFriendship(bool add)
    {
        if (_disposed || _changingFriend) return;
        var room = _room;
        _changingFriend = true;
        RefreshHeader();
        try
        {
            await _node.ChangeFriendshipAsync(room, add, _lifetime.Token);
            if (!_disposed && room == _room && add)
                _notify(_node.GetContact(room).Relation == Relationship.Friend ? "已成为好友" : "好友申请已发送");
        }
        catch (Exception ex) { Report(ex, "好友操作未完成，请确认对方在线。"); }
        finally
        {
            _changingFriend = false;
            if (!_disposed) RefreshHeader();
        }
    }

    private async void SendText()
    {
        if (_disposed) return;
        var text = _draft.Text;
        if (string.IsNullOrWhiteSpace(text)) { _draft.Focus(); return; }
        var room = _room;
        try
        {
            // Availability checks and the history append precede the asynchronous fan-out.
            var sending = _node.SendTextAsync(room, text, _lifetime.Token);
            if (!sending.IsFaulted && !sending.IsCanceled)
            {
                _draft.Text = "";
                ScrollToLatest();
            }
            if (await sending == 0 && !_disposed && room == _room) _notify("消息未送达，请确认对方在线。");
        }
        catch (Exception ex) { Report(ex, "消息发送失败，请稍后重试。"); }
    }

    private async void PickFiles(bool? camera)
    {
        if (_disposed || !_attach.IsEnabled) return;
        var room = _room;
        _attach.IsEnabled = _tray.IsVisible = false;
        IReadOnlyList<string> files = [];
        try
        {
            if (camera.HasValue) files = await _platform.PickMediaAsync(camera.Value);
            else if (await _platform.PickAttachmentAsync() is { } path) files = [path];
            if (_disposed || files.Count == 0) return;
            if (room != _room || !IsEffectivelyVisible || BrowsingHistory || FilesPicked == null)
            {
                _notify("会话已切换，未发送文件。");
                return;
            }
            FilesPicked(room, files);
            files = []; // Ownership passed to the confirmation sheet.
        }
        catch (Exception ex) { Report(ex, "无法读取所选内容，请检查文件和本机空间。"); }
        finally
        {
            MobileShell.DeleteTemporaryFiles(files);
            if (!_disposed) _attach.IsEnabled = true;
        }
    }

    internal event Action<ChatMessage>? ApkRequested;

    private async void OpenFile(ChatMessage message, Button source)
    {
        if (_disposed || !source.IsEnabled || message.Room != _room) return;
        try
        {
            if (message.LocalPath is { } path)
            {
                if (!File.Exists(path)) { _notify("找不到本机文件，可能已被移动或删除。"); return; }
                if (MobileShell.IsApk(path) || MobileShell.IsApk(message.FileName))
                {
                    ApkRequested?.Invoke(message);
                    return;
                }
                source.IsEnabled = false;
                try { await _platform.OpenAttachmentAsync(path); }
                finally { if (!_disposed) source.IsEnabled = true; }
            }
            else if (_node.IsReceiving(message) || _node.IsAwaitingReceive(message))
                Confirm(source, "取消下载", () => _node.CancelReceive(message));
            else if (!_node.RetryReceive(message)) _notify("暂时无法接收，请稍后重试。");
        }
        catch (Exception ex) { Report(ex, "无法打开该文件，请检查是否有支持此格式的应用。"); }
    }

    private void Report(Exception error, string fallback)
    {
        if (_disposed || error is OperationCanceledException) return;
        _notify(error is InvalidOperationException or ArgumentException ? error.Message : fallback);
    }

    private MobileBubble MakeBubble(ChatMessage message)
    {
        FileReceiveUpdate? state = null;
        bool mine = message.SenderId == _node.Id;
        if (!mine && message.FileName != null && message.LocalPath == null)
        {
            state = _transfers.GetValueOrDefault((message.SenderId, message.Id));
            if (state == null && _node.IsReceiving(message)) state = new(message, FileReceiveState.Queued, 0);
            if (state == null && _node.IsAwaitingReceive(message)) state = new(message, FileReceiveState.Waiting, 0);
        }
        return new MobileBubble(_node, message, mine, state, OpenFile, ShareRequested, OpenLinkRequested);
    }

    internal void SetActive(bool active)
    {
        lock (_pending)
        {
            if (_active == active) return;
            _active = active;
            if (_active && _pending.Count > 0) Dispatcher.UIThread.Post(ApplyTransfers, DispatcherPriority.Background);
        }
        // Hiding a pane alone leaves its visual tree attached. Detaching frees
        // thumbnails and cancels pending decodes without discarding the draft.
        if (!active) CancelPage();
        Content = active ? (Control?)_history ?? _layout : null;
        if (active) { RefreshPeople(); RefreshEmptyHistory(); }
    }

    private void FileReceiveChanged(FileReceiveUpdate update)
    {
        lock (_pending)
        {
            if (_disposed) return;
            var schedule = _pending.Count == 0;
            _pending[(update.Message.SenderId, update.Message.Id)] = update;
            if (!_active && _pending.Count > 256) _pending.Remove(_pending.Keys.First());
            if (_active && schedule) Dispatcher.UIThread.Post(ApplyTransfers, DispatcherPriority.Background);
        }
    }

    private void ApplyTransfers()
    {
        if (_disposed || !_active) return;
        FileReceiveUpdate[] updates;
        lock (_pending)
        {
            updates = _pending.Values.ToArray();
            _pending.Clear();
        }
        foreach (var update in updates)
        {
            var message = update.Message;
            var key = (message.SenderId, message.Id);
            if (update.State == FileReceiveState.Saved) _transfers.Remove(key);
            else
            {
                _transfers[key] = update;
                if (_transfers.Count > 256) _transfers.Remove(_transfers.Keys.First());
            }
            if (message.Room != _room) continue;
            ApplyTransfer(_lines.Children, update);
            if (_history != null) ApplyTransfer(_history.ContextRows, update);
        }
    }

    private void ApplyTransfer(Controls rows, FileReceiveUpdate update)
    {
        for (int i = rows.Count - 1; i >= 0; --i)
        {
            var anchor = rows[i] as Border;
            if ((anchor?.Child ?? rows[i]) is not MobileBubble row || !SameMessage(row.Message, update.Message)) continue;
            if (row.Message.LocalPath != null) return;
            if (update.State != FileReceiveState.Saved) row.UpdateTransfer(update);
            else if (anchor != null) anchor.Child = MakeBubble(update.Message);
            else rows[i] = MakeBubble(update.Message);
            return;
        }
    }
}
