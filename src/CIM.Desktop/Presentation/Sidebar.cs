using CIM.Core;

namespace CIM.Desktop;

public enum SidebarTab { Chats, Friends, Members, Groups }

public sealed record Sidebar(IReadOnlyList<PersonRow> Rows, string Hint, bool ShowRequests, bool ShowUnread,
    bool Searching, bool ShowFindPeople)
{
    public static Sidebar Build(SidebarTab tab, string? search, string room, string selfId,
        IEnumerable<Peer> peers, IEnumerable<Contact> people, IReadOnlyList<Conversation> recent,
        Func<DateTimeOffset, string> formatTime, IReadOnlyList<ChatGroup>? groups = null, IReadOnlySet<string>? meetings = null,
        ChatNode? node = null)
    {
        var online = peers.ToDictionary(p => p.Id);
        var contacts = people.ToDictionary(p => p.Id);
        var groupMap = (groups ?? []).ToDictionary(g => g.Id);
        var rooms = recent.ToDictionary(c => c.Last.Room);
        var query = search?.Trim() ?? "";
        var result = new List<PersonRow>();
        string Nickname(string id) => online.GetValueOrDefault(id)?.Name ?? contacts.GetValueOrDefault(id)?.Name ?? id[..8];
        string NameOf(string id) => id == ChatNode.Lobby ? "局域网大厅" : groupMap.GetValueOrDefault(id)?.Name ??
            node?.DisplayName(id, Nickname(id)) ?? Nickname(id);
        void Add(string id, bool preview)
        {
            var conversation = rooms.GetValueOrDefault(id);
            var last = conversation?.Last;
            var relation = contacts.GetValueOrDefault(id)?.Relation;
            string status;
            string time = "";
            bool live = meetings?.Contains(id) ?? false;
            if (preview && last != null)
            {
                status = live ? "会议进行中" : Display.Summary(last);
                if (!live && (id == ChatNode.Lobby || ChatNode.IsGroup(id)))
                {
                    var sender = last.SenderId == selfId ? "我" : node?.DisplayName(last.SenderId, last.SenderName) ?? last.SenderName;
                    status = sender + "：" + status;
                }
                time = formatTime(last.Time);
            }
            else status = live ? "会议进行中" : id == ChatNode.Lobby ? $"全员聊天  ·  {online.Count + 1} 人在线" :
                groupMap.TryGetValue(id, out var group) ? $"{group.Members.Count} 人群聊" : relation switch
                {
                    Relationship.Incoming => "申请加你为好友",
                    Relationship.Outgoing => "等待对方验证",
                    _ => (online.ContainsKey(id) ? "在线" : "离线") + "  ·  " + id[..8]
                };
            result.Add(new PersonRow("", id, NameOf(id), status, time, online.ContainsKey(id),
                id == room, conversation?.Unread ?? 0, live, node != null && id != ChatNode.Lobby && !ChatNode.IsGroup(id)
                    ? AvatarImages.Get(node, id) : null, node?.IsPinned(id) == true,
                online.GetValueOrDefault(id)?.Device ?? DeviceKind.Unknown));
        }

        void Group(string title, IEnumerable<string> ids)
        {
            var group = ids.OrderByDescending(online.ContainsKey).ThenBy(NameOf).ToList();
            if (group.Count == 0) return;
            result.Add(new PersonRow($"{title}   {group.Count}"));
            foreach (string id in group) Add(id, false);
        }

        string hint;
        if (query.Length > 0)
        {
            foreach (var id in online.Keys.Union(contacts.Keys).Union(groupMap.Keys).Append(ChatNode.Lobby).Where(id =>
                NameOf(id).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (id != ChatNode.Lobby && !ChatNode.IsGroup(id) && Nickname(id).Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                id.Contains(query, StringComparison.OrdinalIgnoreCase))) Add(id, false);
            hint = "没有找到匹配的人或会话。";
        }
        else if (tab == SidebarTab.Chats)
        {
            Add(ChatNode.Lobby, true);
            var ids = recent.Select(c => c.Last.Room).Append(room).Union(groupMap.Keys)
                .Union(node?.PinnedRooms.Where(id => !ChatNode.IsGroup(id)) ?? Enumerable.Empty<string>())
                .Union(meetings ?? Enumerable.Empty<string>()).Where(id => id != ChatNode.Lobby)
                .OrderByDescending(id => meetings?.Contains(id) == true).ToArray();
            foreach (var id in ids) Add(id, true);
            hint = "";
        }
        else if (tab == SidebarTab.Groups)
        {
            foreach (var id in groupMap.Keys.OrderByDescending(id => meetings?.Contains(id) == true).ThenBy(NameOf))
                Add(id, true);
            hint = "还没有群聊。点击上方的加号，邀请伙伴一起聊天或开会。";
        }
        else if (tab == SidebarTab.Friends)
        {
            IEnumerable<string> By(Relationship r) => contacts.Values.Where(c => c.Relation == r).Select(c => c.Id);
            Group("好友申请", By(Relationship.Incoming));
            Group("我的好友", By(Relationship.Friend));
            Group("已发送申请", By(Relationship.Outgoing));
            Group("局域网成员", online.Keys.Where(id => !contacts.TryGetValue(id, out var c) || c.Relation == Relationship.None));
            hint = "还没有好友。局域网成员上线后，选中对方即可发送好友申请。";
        }
        else
        {
            Group("在线成员", online.Keys);
            hint = "暂时没发现其他设备。请确认大家已打开 CIM，并连接到同一局域网。";
        }

        // Stable partition preserves activity/meeting order within both parts, including the lobby.
        if (tab == SidebarTab.Chats && node?.PinnedRooms.Count > 0)
            result = result.OrderByDescending(row => row.Pinned).ToList();

        return new Sidebar(result, hint,
            tab != SidebarTab.Friends && contacts.Values.Any(c => c.Relation == Relationship.Incoming),
            tab != SidebarTab.Chats && recent.Any(c => c.Unread > 0),
            query.Length > 0, query.Length == 0 && tab == SidebarTab.Friends);
    }
}
