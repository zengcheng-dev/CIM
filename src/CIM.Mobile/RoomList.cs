using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Mobile;

public sealed partial class MobileShell
{
    private sealed record Entry(string Key, string Title, string Text, string? Icon = null,
        bool Online = false, string? Time = null, int Unread = 0, bool Selected = false);
    private const int RowHeight = 70, RowSpacing = 3, Pitch = RowHeight + RowSpacing;
    private Entry[] _entries = [], _shown = [];
    private int _firstShown;

    private Contact[] Contacts() => _node.History.Contacts().Select(x => x.Id)
        .Concat(_node.Online.Keys).Distinct().Where(id => id != _node.Id)
        .Select(_node.GetContact).OrderByDescending(x => x.Relation == Relationship.Incoming)
        .ThenByDescending(x => _node.Online.ContainsKey(x.Id)).ThenBy(x => x.Name).ToArray();

    private void RefreshRows()
    {
        if (_disposed || !_active) return;
        var chats = _node.History.Conversations();
        if (_chat.IsVisible && !_chat.BrowsingHistory && !_sheet.IsVisible && chats.Any(c => c.Last.Room == _room && c.Unread > 0))
        {
            _node.MarkRead(_room);
            chats = _node.History.Conversations();
        }
        if (!_list.IsVisible) return;
        _count.Text = $"局域网在线  {_node.Online.Count + 1} 人";
        DrawTabs(chats.Any(c => c.Unread > 0));
        var entries = new List<Entry>();
        var query = _search.Text?.Trim() ?? "";
        var groups = _node.Groups.ToDictionary(g => g.Id);
        bool Match(string name, string id) => name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || id.Contains(query, StringComparison.OrdinalIgnoreCase);

        void Room(string key, Conversation? chat, string fallback = "")
        {
            bool lobby = key == ChatNode.Lobby;
            bool grouped = groups.TryGetValue(key, out var group);
            var title = lobby ? "局域网大厅" : group?.Name ?? _node.GetContact(key).Name;
            if (!Match(title, key)) return;
            var message = chat?.Last;
            string? time = null;
            string line = fallback;
            if (message != null)
            {
                var date = message.Time.LocalDateTime;
                time = date.ToString(date.Date == DateTime.Today ? "HH:mm" : "M/d");
                line = message.SenderId == _node.Id ? "我  " : lobby || grouped ? message.SenderName + "  " : "";
                line += Preview(message);
            }
            entries.Add(new Entry(key, title, line, lobby ? "hall" : grouped ? "group" : null,
                _node.Online.ContainsKey(key), time, chat?.Unread ?? 0, _wide && key == _room));
        }

        switch (_section)
        {
            case Section.Chats:
                Room(ChatNode.Lobby, chats.FirstOrDefault(x => x.Last.Room == ChatNode.Lobby), "和同一网络里的大家聊聊");
                foreach (var chat in chats.Where(c => c.Last.Room != ChatNode.Lobby)) Room(chat.Last.Room, chat);
                if (query.Length > 0)
                {
                    var seen = chats.Select(c => c.Last.Room).ToHashSet();
                    foreach (var group in groups.Values.Where(g => !seen.Contains(g.Id))) Room(group.Id, null, "群聊");
                    foreach (var peer in Contacts().Where(p => !seen.Contains(p.Id))) Room(peer.Id, null, peer.Id[..8]);
                }
                break;
            case Section.Contacts:
                foreach (var peer in Contacts().Where(p => Match(p.Name, p.Id)))
                {
                    var state = peer.Relation switch
                    {
                        Relationship.Friend => "好友", Relationship.Incoming => "申请添加你为好友",
                        Relationship.Outgoing => "等待对方确认", _ => "局域网成员"
                    };
                    Room(peer.Id, null, state + "  ·  " + peer.Id[..8]);
                }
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
                    if (Match(peer.Name, peer.Id) || Match(name, peer.Id))
                        entries.Add(new Entry(peer.Id, peer.Name, name, "share", folder != null));
                }
                break;
        }
        if (entries.Count > 0) UpdateRows(entries);
        else
        {
            var hint = query.Length > 0 ? "没有匹配的结果" : _section switch
            {
                Section.Contacts => "请让对方连接同一局域网并打开 CIM",
                Section.Groups => "点右上角的 ＋ 创建群聊",
                _ => "同一局域网内的共享目录会显示在这里"
            };
            if (_shown.Length == 0 && _rows.Children.FirstOrDefault() is TextBlock previous && previous.Text == hint) return;
            _entries = [];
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
        if (entries.SequenceEqual(_entries)) return;
        var offset = _scroll.Offset.Y;
        var nextOffset = offset;
        // Follow the first unchanged visible conversation across reordering, even
        // when an item comes from far outside the currently realised controls.
        if (offset > 0)
        {
            var end = Math.Min(_entries.Length, (int)Math.Ceiling((offset + _scroll.Viewport.Height) / Pitch));
            for (int i = (int)(offset / Pitch); i < end; i++)
            {
                var next = entries.IndexOf(_entries[i]);
                if (next < 0) continue;
                nextOffset = Math.Max(0, offset + (next - i) * Pitch);
                break;
            }
        }
        var snapshot = _entries = entries.ToArray();
        ShowRows(nextOffset, true);
        if (nextOffset == offset) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && snapshot == _entries && _scroll.Offset.Y == offset)
                _scroll.Offset = new(0, nextOffset);
        }, DispatcherPriority.Loaded);
    }

    private void ShowRows(double offset, bool refresh = false)
    {
        if (_disposed || _entries.Length == 0) return;
        // Keep a screenful on either side. Margins represent the unbuilt rows,
        // preserving the full scroll range without creating thousands of buttons.
        var visible = Math.Max(8, (int)Math.Ceiling(_scroll.Viewport.Height / Pitch) + 1);
        int top = (int)(offset / Pitch);
        int count = Math.Min(visible * 3, _entries.Length);
        if (!refresh && count == _shown.Length && top >= _firstShown && top + visible <= _firstShown + count)
            return;
        var first = Math.Clamp(top - visible, 0, _entries.Length - count);
        if (!refresh && first == _firstShown && count == _shown.Length) return;
        _firstShown = first;
        var entries = _entries.AsSpan(first, count);
        _rows.Margin = new(9, first * Pitch, 9, 10 + (_entries.Length - first - count) * Pitch);
        if (entries.SequenceEqual(_shown)) return;
        var children = _rows.Children;
        if (_shown.Length == 0) children.Clear(); // Remove the empty-state hint.
        var wanted = entries.ToArray();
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
            var row = MakeRow(entry, () =>
            {
                if (entry.Icon == "share") OpenShare(entry.Key);
                else OpenRoom(entry.Key);
            });
            if (entry.Key == ChatNode.Lobby) row.Name = "LobbyButton";
            children.Insert(i, row);
        }
    }

    private static string Preview(ChatMessage message)
    {
        if (message.FileName == null) return message.Text.ReplaceLineEndings(" ");
        if (MobileBubble.IsImage(message.FileName)) return "[图片]";
        return Path.GetExtension(message.FileName).ToLowerInvariant() switch
        {
            ".mp4" or ".mkv" or ".avi" or ".webm" or ".mov" or ".m4v" => "[视频]",
            _ => "[文件] " + message.FileName
        };
    }

    private static Button MakeRow(Entry entry, Action click)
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
        var visual = new Grid { Children = { avatar }, VerticalAlignment = VerticalAlignment.Center };
        if (entry.Online) visual.Children.Add(new Border { Width = 13, Height = 13, Background = Brush.Parse("#14C98A"),
            CornerRadius = new(7), BorderThickness = new(2), BorderBrush = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom });
        var text = new StackPanel { Spacing = 4, Margin = new(12, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center,
            Children = { Label(entry.Title, 16, Ink, true), Label(entry.Text, 13, Muted) } };
        var end = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (entry.Time != null) end.Children.Add(Label(entry.Time, 11, Muted));
        if (entry.Unread > 0) end.Children.Add(new Border { Background = Brush.Parse("#F34F68"), CornerRadius = new(12),
            HorizontalAlignment = HorizontalAlignment.Right, Padding = new(6, 1),
            Child = Label(entry.Unread > 99 ? "99+" : entry.Unread.ToString(), 11, "White", true) });
        var row = new Grid { ColumnDefinitions = new("Auto,*,Auto"), Children = { visual, Place(text, 1), Place(end, 2) } };
        var button = Tap(null, entry.Title, row, click);
        button.Height = RowHeight;
        button.HorizontalAlignment = button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Padding = new(11, 12);
        if (entry.Selected) button.Background = Brush.Parse("#E9F1FF");
        return button;
    }
}
