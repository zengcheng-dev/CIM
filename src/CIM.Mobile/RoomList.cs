using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Mobile;

public sealed partial class MobileShell
{
    private sealed record Entry(string Key, string Title, string Text, string? Icon = null,
        bool Online = false, string? Time = null, int Unread = 0, bool Selected = false, int? SectionCount = null,
        string? Nickname = null, byte[]? Avatar = null, bool Pinned = false, DeviceKind Device = DeviceKind.Unknown)
    {
        public bool Matches(string query) => Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            Key.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            Nickname?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
    }

    private Entry Person(string id, string nickname, string detail, bool online, string? icon = null,
        string? time = null, int unread = 0, bool selected = false, DeviceKind device = DeviceKind.Unknown) =>
        new(id, _node.DisplayName(id, nickname), detail, icon, online, time, unread, selected,
            Nickname: nickname, Device: device);

    // Never populate the node's avatar cache for every member of a long list.
    private Entry WithAvatar(Entry row) => row.Nickname != null && _node.Avatar(row.Key) is { } portrait
        ? row with { Avatar = portrait } : row;
    private const int RowHeight = 70, HeaderHeight = 38, RowSpacing = 3, Pitch = RowHeight + RowSpacing;
    private Entry[] _entries = [], _shown = [];
    // ChatStore keeps the same Conversation object for every unchanged row.
    // Reuse its formatted preview without retaining superseded messages or avatars.
    private readonly ConditionalWeakTable<Conversation, Entry> _previews = new();
    private DateTime _previewDay;
    private int[] _rowTops = [0];
    private int _firstShown;

    private Contact[] Contacts() => _node.History.Contacts().Select(x => x.Id)
        .Concat(_node.Online.Keys).Distinct().Where(id => id != _node.Id)
        .Select(_node.GetContact).OrderByDescending(x => x.Relation == Relationship.Incoming)
        .ThenByDescending(x => _node.Online.ContainsKey(x.Id)).ThenBy(x => _node.DisplayName(x.Id, x.Name)).ToArray();

    private void AddContactGroups(List<Entry> entries, string query)
    {
        var friends = new List<(Entry Row, int Priority)>();
        var members = new List<(Entry Row, int Priority)>();
        var online = _node.Online.Values.ToDictionary(peer => peer.Id);
        foreach (var saved in _node.History.Contacts())
        {
            // Consume a live peer once, keeping its current nickname and the saved relationship.
            var connected = online.Remove(saved.Id, out var live);
            if (!connected && saved.Relation == Relationship.None && query.Length == 0) continue;
            Add(saved.Id, live?.Name ?? saved.Name, saved.Relation, live);
        }
        foreach (var peer in online.Values) Add(peer.Id, peer.Name, Relationship.None, peer);
        Group(friends, "FriendsHeader", "好友", members.Count == 0 ? "还没有好友" : "可从下方添加好友");
        Group(members, "MembersHeader", "局域网成员", "等待其他设备上线");

        void Add(string id, string name, Relationship relation, Peer? live)
        {
            if (id == _node.Id) return;
            bool connected = live != null;
            var (priority, status) = relation switch
            {
                Relationship.Incoming => (0, "申请添加你为好友"),
                Relationship.Outgoing => (1, "等待对方确认"),
                _ => (2, connected ? "在线" : "离线")
            };
            var row = Person(id, name, status + "  ·  " + id[..8], connected, selected: _wide && id == _room,
                device: live?.Device ?? DeviceKind.Unknown);
            if (!row.Matches(query)) return;
            if (row.Title != name) row = row with { Text = $"{status}  ·  {name}  ·  {id[..8]}" };
            (relation == Relationship.Friend ? friends : members).Add((row, priority));
        }

        void Group(List<(Entry Row, int Priority)> rows, string key, string title, string hint)
        {
            if (query.Length > 0 && rows.Count == 0) return;
            entries.Add(new Entry(key, title, rows.Count == 0 ? hint : "", SectionCount: rows.Count));
            foreach (var item in rows.OrderBy(r => r.Priority).ThenByDescending(r => r.Row.Online)
                         .ThenBy(r => r.Row.Title, StringComparer.CurrentCultureIgnoreCase)
                         .ThenBy(r => r.Row.Key, StringComparer.Ordinal))
                entries.Add(item.Row);
        }
    }

    private void RefreshRows()
    {
        if (_disposed || !_active) return;
        if (_chat.IsVisible && !_chat.BrowsingHistory && !_sheet.IsVisible)
        {
            _node.MarkRead(_room);
            if (_clearedRoom != _room)
            {
                _platform.ClearMessageNotifications(_room);
                _clearedRoom = _room;
            }
        }
        if (!_list.IsVisible) return;
        var chats = _node.History.Conversations();
        _count.Text = $"局域网在线  {_node.Online.Count + 1} 人";
        DrawTabs(chats.Any(c => c.Unread > 0));
        var entries = new List<Entry>(_section == Section.Chats ? chats.Count + 1 : 0);
        var pinned = new List<Entry>();
        var query = _search.Text?.Trim() ?? "";
        var groups = _node.Groups.ToDictionary(g => g.Id);
        var today = DateTime.Today;
        if (_previewDay != today) { _previews.Clear(); _previewDay = today; }
        Entry Describe(string key, Conversation? chat, string fallback)
        {
            bool lobby = key == ChatNode.Lobby;
            bool grouped = groups.TryGetValue(key, out var group);
            var live = lobby || grouped ? null : _node.Online.GetValueOrDefault(key);
            var title = lobby ? "局域网大厅" : group?.Name ?? live?.Name ?? _node.GetContact(key).Name;
            var message = chat?.Last;
            string? time = null;
            string line = fallback;
            if (message != null)
            {
                var date = message.Time.LocalDateTime;
                time = date.ToString(date.Date == today ? "HH:mm" : "M/d");
                line = message.SenderId == _node.Id ? "我  " : lobby || grouped
                    ? _node.DisplayName(message.SenderId, message.SenderName) + "  " : "";
                line += Preview(message);
            }
            var row = lobby || grouped
                ? new Entry(key, title, line, lobby ? "hall" : "group", false, time, chat?.Unread ?? 0)
                : Person(key, title, line, live != null, time: time, unread: chat?.Unread ?? 0,
                    device: live?.Device ?? DeviceKind.Unknown);
            return row with { Pinned = _node.IsPinned(key) };
        }
        void Room(string key, Conversation? chat, string fallback = "")
        {
            if (chat == null || !_previews.TryGetValue(chat, out var row))
            {
                row = Describe(key, chat, fallback);
                if (chat != null) _previews.Add(chat, row);
            }
            if (query.Length > 0 && !row.Matches(query)) return;
            if (_meetingRooms.Contains(key)) row = row with { Text = "会议进行中 · 观看共享" };
            if (_wide && key == _room) row = row with { Selected = true };
            if (_section == Section.Chats && row.Pinned) pinned.Add(row);
            else entries.Add(row);
        }

        switch (_section)
        {
            case Section.Chats:
                var missing = _node.PinnedRooms.Count > 0 || _meetingRooms.Count > 0 ? _node.PinnedRooms.ToHashSet() : null;
                if (missing != null) missing.UnionWith(_meetingRooms);
                missing?.Remove(ChatNode.Lobby);
                Room(ChatNode.Lobby, chats.FirstOrDefault(x => x.Last.Room == ChatNode.Lobby), "和同一网络里的大家聊聊");
                foreach (var chat in chats)
                {
                    if (chat.Last.Room == ChatNode.Lobby) continue;
                    missing?.Remove(chat.Last.Room);
                    Room(chat.Last.Room, chat);
                }
                if (missing != null)
                    foreach (var key in missing) Room(key, null, ChatNode.IsGroup(key) ? "群聊" : "还没有消息");
                if (query.Length > 0)
                {
                    var seen = chats.Select(c => c.Last.Room).ToHashSet();
                    if (missing != null) seen.UnionWith(missing);
                    foreach (var group in groups.Values.Where(g => !seen.Contains(g.Id))) Room(group.Id, null, "群聊");
                    foreach (var peer in Contacts().Where(p => !seen.Contains(p.Id))) Room(peer.Id, null, peer.Id[..8]);
                }
                if (pinned.Count > 0) entries.InsertRange(0, pinned);
                break;
            case Section.Contacts:
                AddContactGroups(entries, query);
                break;
            case Section.Groups:
                foreach (var group in groups.Values.OrderBy(g => g.Name))
                    Room(group.Id, null, group.Members.Count + " 位成员");
                break;
            case Section.Shares:
                QueryShares();
                foreach (var peer in _node.Online.Values.OrderByDescending(x => _shares.GetValueOrDefault(x.Id) != null))
                {
                    var known = _shares.TryGetValue(peer.Id, out var folder);
                    var name = folder?.Name ?? (known ? "未开启共享" : "正在查询…");
                    var row = Person(peer.Id, peer.Name, name, folder != null, "share");
                    if (row.Matches(query) || name.Contains(query, StringComparison.OrdinalIgnoreCase)) entries.Add(row);
                }
                break;
        }
        if (entries.Count > 0) UpdateRows(entries);
        else
        {
            var hint = query.Length > 0 ? "没有匹配的结果" : _section switch
            {
                Section.Groups => "点右上角的 ＋ 创建群聊",
                _ => "同一局域网内的共享目录会显示在这里"
            };
            if (_shown.Length == 0 && _rows.Children.FirstOrDefault() is TextBlock previous && previous.Text == hint) return;
            _entries = [];
            _rowTops = [0];
            _shown = [];
            _rows.Children.Clear();
            _rows.Margin = new(9, 0, 9, 10);
            var empty = Label(hint, 14, Muted);
            empty.Margin = new(14, 40);
            empty.TextWrapping = TextWrapping.Wrap;
            empty.HorizontalAlignment = HorizontalAlignment.Center;
            _rows.Children.Add(empty);
        }
    }

    private void UpdateRows(List<Entry> entries)
    {
        if (entries.SequenceEqual(_entries))
        {
            if (_shown.Any(e => e.Nickname != null && _node.Avatar(e.Key) != e.Avatar))
                ShowRows(_scroll.Offset.Y, true);
            return;
        }
        // A compact contact heading occupies less space than a button. Count its actual
        // height even when virtualized so that scroll anchors survive online reordering.
        var tops = new int[entries.Count + 1];
        for (int i = 0; i < entries.Count; ++i)
            tops[i + 1] = tops[i] + (entries[i].SectionCount.HasValue ? HeaderHeight : RowHeight) + RowSpacing;
        var offset = _scroll.Offset.Y;
        var nextOffset = offset;
        // Follow the first unchanged visible conversation across reordering, even
        // when an item comes from far outside the currently realised controls.
        if (offset > 0 && _entries.Length > 0)
        {
            var last = RowAt(offset + _scroll.Viewport.Height);
            for (int i = RowAt(offset); i <= last; i++)
            {
                var next = entries.IndexOf(_entries[i]);
                if (next < 0) continue;
                nextOffset = Math.Max(0, offset + tops[next] - _rowTops[i]);
                break;
            }
        }
        _rowTops = tops;
        var snapshot = _entries = entries.ToArray();
        ShowRows(nextOffset, true);
        if (nextOffset == offset) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && snapshot == _entries && _scroll.Offset.Y == offset)
                _scroll.Offset = new(0, nextOffset);
        }, DispatcherPriority.Loaded);
    }

    private int RowAt(double offset)
    {
        int index = Array.BinarySearch(_rowTops, (int)Math.Max(0, offset));
        return Math.Min(_entries.Length - 1, index >= 0 ? index : ~index - 1);
    }

    private void ShowRows(double offset, bool refresh = false)
    {
        if (_disposed || _entries.Length == 0) return;
        // Keep a screenful on either side. Margins represent the unbuilt rows,
        // preserving the full scroll range without creating thousands of buttons.
        var visible = Math.Max(8, (int)Math.Ceiling(_scroll.Viewport.Height / Pitch) + 2);
        int top = RowAt(offset);
        int count = Math.Min(visible * 3, _entries.Length);
        if (!refresh && count == _shown.Length && top >= _firstShown && top + visible <= _firstShown + count)
            return;
        var first = Math.Clamp(top - visible, 0, _entries.Length - count);
        if (!refresh && first == _firstShown && count == _shown.Length) return;
        _firstShown = first;
        var wanted = _entries.AsSpan(first, count).ToArray();
        for (int i = 0; i < wanted.Length; i++) wanted[i] = WithAvatar(wanted[i]);
        _rows.Margin = new(9, _rowTops[first], 9, 10 + _rowTops[^1] - _rowTops[first + count]);
        if (wanted.AsSpan().SequenceEqual(_shown)) return;
        var children = _rows.Children;
        if (_shown.Length == 0) children.Clear(); // Remove the empty-state hint.
        var retained = new Dictionary<string, Control>();
        for (int i = _shown.Length - 1; i >= 0; --i)
        {
            var old = _shown[i];
            if (!wanted.Contains(old)) { children.RemoveAt(i); continue; }
            retained.Add(old.Key, children[i]);
        }
        _shown = wanted;
        for (int i = 0; i < _shown.Length; ++i)
        {
            var entry = _shown[i];
            if (retained.TryGetValue(entry.Key, out var existing))
            {
                if (children[i] != existing) children.Move(children.IndexOf(existing), i);
                continue;
            }
            if (entry.SectionCount is { } total)
            {
                children.Insert(i, MakeContactHeader(entry, total));
                continue;
            }
            var row = MakeRow(entry, () =>
            {
                if (_sheet.IsVisible) return;
                if (entry.Icon == "share") OpenShare(entry.Key);
                else OpenRoom(entry.Key);
            });
            if (entry.Icon != "share")
            {
                void Options()
                {
                    if (_section == Section.Contacts) EditRemark(entry.Key);
                    else RoomActions(entry.Key, entry.Title);
                }
                Gestures.SetIsHoldingEnabled(row, true);
                row.Holding += (_, e) =>
                {
                    if (e.HoldingState != HoldingState.Started) return;
                    e.Handled = true;
                    Options();
                };
                row.ContextRequested += (_, e) => { e.Handled = true; Options(); };
            }
            if (entry.Key == ChatNode.Lobby) row.Name = "LobbyButton";
            children.Insert(i, row);
        }
    }

    private static Border MakeContactHeader(Entry entry, int total)
    {
        var hint = Label(entry.Text, 12, Muted);
        hint.HorizontalAlignment = HorizontalAlignment.Right;
        var count = Label(total.ToString(), 13, Muted);
        count.Margin = new(7, 0, 8, 0);
        return new Border
        {
            Name = entry.Key, Height = HeaderHeight, Padding = new(11, 1, 11, 0),
            BorderBrush = Brush.Parse("#E1E7F0"),
            BorderThickness = entry.Key == "MembersHeader" ? new Thickness(0, 1, 0, 0) : default,
            Child = new Grid { ColumnDefinitions = new("Auto,Auto,*"),
                Children = { Label(entry.Title, 14, Ink, true), Place(count, 1), Place(hint, 2) } }
        };
    }

    private static string Preview(ChatMessage message)
    {
        if (message.FileName == null)
        {
            var text = message.Text;
            if (text.Length > 128) text = text[..(char.IsHighSurrogate(text[127]) ? 127 : 128)] + "…";
            return text.ReplaceLineEndings(" ");
        }
        if (MobileBubble.IsImage(message.FileName)) return "[图片]";
        return Path.GetExtension(message.FileName).ToLowerInvariant() switch
        {
            ".mp4" or ".mkv" or ".avi" or ".webm" or ".mov" or ".m4v" => "[视频]",
            _ => "[文件] " + message.FileName
        };
    }

    private Button MakeRow(Entry entry, Action click, TextBlock? detail = null)
    {
        var hall = entry.Icon == "hall";
        var face = Label(StringInfo.GetNextTextElement(entry.Title), 19, "#234874", true);
        face.HorizontalAlignment = HorizontalAlignment.Center;
        var avatar = new Border
        {
            Width = 46, Height = 46, CornerRadius = new(15),
            Background = entry.Icon == null ? MobileBubble.AvatarColor(entry.Key) : Brush.Parse(hall ? "#3178FA" : "#E4EEFF"),
            Child = entry.Icon == null ? face : MobileIcon.Make(entry.Icon, 25, hall ? "White" : Blue)
        };
        if (entry.Avatar != null && AvatarImages.Get(_node, entry.Key) is { } image)
        {
            avatar.Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
            avatar.Child = null;
        }
        var visual = new Grid { Children = { avatar }, VerticalAlignment = VerticalAlignment.Center };
        if (entry.Online) visual.Children.Add(new Border { Width = 13, Height = 13, Background = Brush.Parse("#14C98A"),
            CornerRadius = new(7), BorderThickness = new(2), BorderBrush = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom });
        Control title = Label(entry.Title, 16, Ink, true);
        var device = entry.Device switch
        {
            DeviceKind.AndroidPhone => "phone",
            DeviceKind.AndroidTablet => "tablet",
            DeviceKind.Windows or DeviceKind.Linux or DeviceKind.Mac or DeviceKind.Kylin => "computer",
            _ => null
        };
        if (entry.Pinned || device != null)
        {
            // Reserve space for both badges before trimming the name. A short name
            // keeps the device beside it, without narrowing the last-message line.
            var line = new DockPanel { HorizontalAlignment = HorizontalAlignment.Left };
            void Badge(string icon, string name, string label, int size, string color)
            {
                var glyph = MobileIcon.Make(icon, size, color);
                glyph.Name = name;
                glyph.Margin = new(5, 0, 0, 0);
                glyph.VerticalAlignment = VerticalAlignment.Center;
                AutomationProperties.SetName(glyph, label);
                DockPanel.SetDock(glyph, Dock.Right);
                line.Children.Add(glyph);
            }
            if (entry.Pinned) Badge("pin", "PinnedBadge", "已置顶", 15, Blue);
            if (device != null) Badge(device, "PeerDevice", entry.Device.Label(), 17, "#667D99");
            line.Children.Add(title);
            title = line;
        }
        var text = new StackPanel { Spacing = 4, Margin = new(12, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center,
            Children = { title, detail ?? Label(entry.Text, 13, Muted) } };
        var end = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (entry.Time != null)
        {
            var time = Label(entry.Time, 11, Muted);
            time.HorizontalAlignment = HorizontalAlignment.Right;
            end.Children.Add(time);
        }
        if (entry.Unread > 0) end.Children.Add(new Border { Background = Brush.Parse("#F34F68"), CornerRadius = new(12),
            HorizontalAlignment = HorizontalAlignment.Right, Padding = new(6, 1),
            Child = Label(entry.Unread > 99 ? "99+" : entry.Unread.ToString(), 11, "White", true) });
        var row = new Grid { ColumnDefinitions = new("Auto,*,Auto"), Children = { visual, Place(text, 1), Place(end, 2) } };
        var button = Tap(null, entry.Title, row, click);
        if (device != null) AutomationProperties.SetHelpText(button, entry.Device.Label());
        button.Height = RowHeight;
        button.HorizontalAlignment = button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Padding = new(11, 12);
        if (entry.Selected) button.Background = Brush.Parse("#E9F1FF");
        else if (entry.Pinned) button.Background = Brush.Parse("#F3F7FD");
        return button;
    }
}
