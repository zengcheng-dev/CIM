using System.Net;
using System.Runtime.CompilerServices;
using CIM.Core;
using CIM.Desktop;

namespace CIM.Tests;

public static class SidebarTests
{
    public static void Run()
    {
        const string bob = "BBBBBBBB", amy = "AAAAAAAA", eve = "EEEEEEEE", dan = "DDDDDDDD";
        Peer[] online = [new(bob, "Bob", IPAddress.Loopback, 1), new(eve, "Eve", IPAddress.Loopback, 2)];
        Contact[] contacts =
        [
            new(amy, "Amy", Relationship.Friend), new(bob, "Old Bob", Relationship.Friend),
            new(eve, "Eve", Relationship.Incoming), new(dan, "Dan", Relationship.Outgoing)
        ];
        var time = DateTimeOffset.UnixEpoch;
        Conversation[] recent =
        [
            new(new ChatMessage("1", bob, bob, "Bob", time, "第一行\r\n第二行"), 100),
            new(new ChatMessage("2", ChatNode.Lobby, "self", "小林", time, "", "合影.png"), 0)
        ];
        Sidebar Build(SidebarTab tab, string? query = null) =>
            Sidebar.Build(tab, query, bob, "self", online, contacts, recent, _ => "10:30");

        var chats = Build(SidebarTab.Chats, "  ");
        Check(chats.ShowRequests && !chats.ShowUnread && !chats.Searching);
        Check(chats.Rows[0].IsLobby && chats.Rows[0].Summary == "我：[图片]");
        Check(chats.Rows[1] is { Current: true, Online: true, Name: "Bob", Summary: "第一行 第二行",
            Unread: "99+", Time: "10:30" });
        Check(chats.Rows.Count == 2);

        var friends = Build(SidebarTab.Friends);
        Check(!friends.ShowRequests && friends.ShowUnread && friends.ShowFindPeople);
        Check(friends.Rows.Where(row => !row.Heading).Select(row => row.Id).SequenceEqual([eve, bob, amy, dan]));
        Check(friends.Rows[1].Summary == "申请加你为好友" && friends.Rows[^1].Summary == "等待对方验证");
        var members = Build(SidebarTab.Members);
        Check(members.Rows.Count == 3 && members.Rows.Skip(1).All(row => row.Online));
        Check(members.ShowRequests && members.ShowUnread);
        var people = Sidebar.Build(SidebarTab.Friends, null, ChatNode.Lobby, "self", online, [], [], _ => "");
        Check(people.Rows.Count == 3 && people.Rows[0].Section.Contains("局域网成员"));

        var search = Build(SidebarTab.Friends, "  bOb ");
        Check(search.Searching && !search.ShowFindPeople && search.Rows.Single().Id == bob);
        Check(Build(SidebarTab.Members, "aaaa").Rows.Single().Id == amy);
        Check(Build(SidebarTab.Chats, "大厅").Rows.Single().IsLobby);
        Check(Build(SidebarTab.Chats, "未知") is { Rows.Count: 0, Hint.Length: > 0 });
        var empty = Sidebar.Build(SidebarTab.Friends, null, ChatNode.Lobby, "self", [], [], [], _ => "");
        Check(empty.Rows.Count == 0 && empty.ShowFindPeople && !empty.ShowRequests && !empty.ShowUnread);
    }

    private static void Check(bool condition, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition) throw new InvalidOperationException($"Sidebar assertion failed: {expression}");
    }
}
