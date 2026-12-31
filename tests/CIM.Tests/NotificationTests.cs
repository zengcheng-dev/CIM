using System.Buffers.Binary;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CIM.Core;
using Microsoft.Data.Sqlite;

namespace CIM.Tests;

public static class NotificationTests
{
    public static async Task RunAsync(string directory)
    {
        var network = new TestNetwork();
        var peer = new string('B', 64);
        var room = $"group:{peer}:{Guid.NewGuid():N}";
        // 1.2.0 could store both flags independently. Only pins survive an upgrade.
        Directory.CreateDirectory(directory);
        var connection = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "chat.db"), Pooling = false
        }.ToString();
        using (var legacy = new SqliteConnection(connection))
        {
            legacy.Open();
            using var seed = legacy.CreateCommand();
            seed.CommandText = """
                CREATE TABLE room_settings(room TEXT PRIMARY KEY, pinned INTEGER NOT NULL, muted INTEGER NOT NULL);
                INSERT INTO room_settings VALUES ($room, 1, 1), ($peer, 0, 1), ($lobby, 0, 1);
                """;
            seed.Parameters.AddWithValue("$room", room);
            seed.Parameters.AddWithValue("$peer", peer);
            seed.Parameters.AddWithValue("$lobby", ChatNode.Lobby);
            seed.ExecuteNonQuery();
        }
        var store = new ChatStore(directory);
        store.SaveGroup(new ChatGroup(room, "设计组", peer,
            [new(peer, "林 小雨", Relationship.None), new(network.Id, "林", Relationship.None)]));
        var previous = new ChatMessage(Guid.NewGuid().ToString("N"), peer, peer, "林 小雨", DateTimeOffset.Now, "旧消息");
        store.Append(previous, true);

        await using var node = new ChatNode(store, network, (_, _, _) => network);
        Check(node.PinnedRooms.Single() == room && node.IsPinned(room));
        var received = new List<ChatMessage>();
        node.MessageReceived += message =>
        {
            Check(node.History.Messages(message.Room).Last() == message);
            received.Add(message);
        };
        node.Start("林");
        Check(node.History.Messages(peer).Single() == previous && received.Count == 0);
        await network.DeliverAsync(peer, new { Kind = "text", previous.Id, Text = previous.Text });
        await network.DeliverAsync(node.Id, new { Kind = "text", Id = NewId(), Text = "本人" });
        await network.DeliverAsync(peer, new { Kind = "request", Id = NewId() });
        Check(received.Count == 0);

        var direct = new { Kind = "text", Id = NewId(), Text = "在吗？" };
        await network.DeliverAsync(peer, direct);
        await network.DeliverAsync(peer, direct);
        Check(received.Count == 1 && node.ShouldNotify(received[0]));
        await network.DeliverAsync(peer, new { Kind = "offer", Id = NewId(), FileName = "图纸.pdf", Size = 10 });
        Check(received.Count == 2 && node.ShouldNotify(received[1]));
        await network.DeliverAsync(peer, new { Kind = "text", Id = NewId(), Text = "普通消息", Lobby = true });
        await network.DeliverAsync(peer, new { Kind = "group-text", Id = NewId(), Text = "普通群消息", GroupId = room });
        await network.DeliverAsync(peer, new { Kind = "group-offer", Id = NewId(), FileName = "@林.txt", GroupId = room });
        Check(received.Count == 5 && !received.Skip(2).Any(node.ShouldNotify));
        Check(node.History.Conversations().Single(c => c.Last.Room == room).Unread == 2);
        await network.DeliverAsync(peer, new { Kind = "group-text", Id = NewId(), Text = "请@林，看看", GroupId = room });
        Check(received.Count == 6 && node.ShouldNotify(received[^1]));
        Check(!node.ShouldNotify(received[^1] with { SenderId = node.Id }));

        bool Mention(string text, string? channel = null) =>
            node.ShouldNotify(previous with { Room = channel ?? ChatNode.Lobby, Text = text });
        Check(Mention("@林") && !Mention("@林林") && !Mention("@林 小雨", room));
        Check(Mention("@全体成员，开会") && Mention("提醒 ＠所有人！", room) && Mention("@全员 早上好"));
        Check(!Mention("@全体成员甲") && !Mention("@所有人#BBBBBBBB"));
        network.ObserveAuthenticated(new Peer(new string('C', 64), "全员 小王", IPAddress.Loopback, 5678));
        Check(!Mention("@全员 小王#CCCCCCCC") && Mention("@全员 请注意"));
        Check(Mention("@d34b56c7") && Mention("@" + node.Id, room));
        Check(!Mention("@D34B56C") && !Mention("@D34B56C70") && !Mention("@BBBBBBBB"));
        node.Rename("阿 林");
        Check(Mention("＠阿 林。") && Mention("@其他人\n@阿 林#D34B56C7 好", room));
        Check(!Mention("@阿 林#BBBBBBBB") && !Mention("@阿 林#D34B56C70"));
        Check(!Mention("@阿 林子") && !Mention("@林") && !Mention("@阿"));
        node.Rename("Ada");
        Check(Mention("(@Ada)") && !Mention("@Adam") && !Mention("@Ada_Test") && !Mention("hi@ada.com"));
        node.Rename("全员 小王");
        Check(!Mention("@全员 小王#CCCCCCCC") && Mention("@全员 小王#D34B56C7"));

        int updates = 0;
        node.Changed += target => { if (target == null) updates++; };
        node.SetPinned(room, false);
        node.SetPinned(room, true);
        node.SetPinned(room, true);
        Check(updates == 2 && node.IsPinned(room) && Mention("@全体成员", room));
        Check(Mention("@全体成员") && Mention("@D34B56C7"));
        node.SetPinned(peer, true);
        var previousUnread = node.History.Conversations().Single(c => c.Last.Room == peer).Unread;
        await network.DeliverAsync(peer, new { Kind = "text", Id = NewId(), Text = "置顶后接收" });
        Check(node.ShouldNotify(received[^1]) && received[^1].Text == "置顶后接收");
        Check(node.History.Conversations().Single(c => c.Last.Room == peer).Unread == previousUnread + 1);
        node.ClearHistory(peer);
        Check(node.IsPinned(peer) && node.PinnedRooms.Count == 2);
        node.SetPinned(peer, false);
        Check(!node.IsPinned(peer) && node.PinnedRooms.Single() == room);
        var fresh = new string('E', 64);
        network.ObserveAuthenticated(new Peer(fresh, "测试同事", IPAddress.Loopback, 6754));
        node.SetPinned(fresh, true);
        Check(node.GetContact(fresh).Relation == Relationship.None);
        await node.DisposeAsync();
        using (var db = new SqliteConnection(connection))
        {
            db.Open();
            using var query = db.CreateCommand();
            query.CommandText = "SELECT COUNT(*) FROM room_settings WHERE room = $peer OR (pinned = 1 AND muted != 0)";
            query.Parameters.AddWithValue("$peer", peer);
            Check((long)query.ExecuteScalar()! == 0);
        }
        await using var restarted = new ChatNode(new ChatStore(directory), network, (_, _, _) => network);
        Check(restarted.IsPinned(room) && restarted.ShouldNotify(previous with { Room = ChatNode.Lobby, Text = "@全员" }));
        Check(restarted.IsPinned(fresh) && restarted.GetContact(fresh).Name == "测试同事");
        Check(!restarted.IsPinned(peer) && restarted.ShouldNotify(previous));
        Check(restarted.PinnedRooms.Count == 2);
        Console.WriteLine("通过  会话置顶、旧版提醒恢复、保留未读、清空和重启恢复");
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    private static void Check(bool condition, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition) throw new InvalidOperationException($"Notification assertion failed: {expression}");
    }

    // Drive the normal framed receive path with SQLite, without launching the UI or opening sockets.
    private sealed class TestNetwork : IPeerTransport, IPeerDiscovery
    {
        public string Id { get; } = "D34B56C7" + new string('A', 56);
        public int Port => 2345;
        public Func<string, IPAddress, Stream, CancellationToken, Task>? Handler { get; set; }
        public event Action<Peer>? Seen;
        public event Action<string>? Left { add { } remove { } }
        public event Action<string>? Warning { add { } remove { } }
        public void Start() { }
        public void Rename(string name) { }
        public void Refresh() { }
        public void ObserveAuthenticated(Peer peer) => Seen?.Invoke(peer);
        public Task ConnectAsync(Peer peer, Func<Stream, CancellationToken, Task> exchange,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public async Task DeliverAsync(string sender, object packet)
        {
            var fields = JsonSerializer.SerializeToNode(packet)!.AsObject();
            fields["Name"] = "林 小雨";
            fields["Port"] = 1234;
            var payload = JsonSerializer.SerializeToUtf8Bytes(fields);
            using var stream = new MemoryStream();
            var header = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
            stream.Write(header);
            stream.Write(payload);
            stream.Position = 0;
            await Handler!(sender, IPAddress.Loopback, stream, CancellationToken.None);
        }
    }
}
