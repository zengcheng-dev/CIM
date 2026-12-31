using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using CIM.Core;
using Microsoft.Data.Sqlite;

namespace CIM.Tests;

public static class GroupTests
{
    public static async Task RunAsync(string directory)
    {
        int port;
        using (var probe = new UdpClient(0)) port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        var ownerDir = Path.Combine(directory, "owner");
        var memberDir = Path.Combine(directory, "member");
        await using var member = LanClient.Create(memberDir, port);
        await using var offline = LanClient.Create(Path.Combine(directory, "offline"), port);
        var outsiderDir = Path.Combine(directory, "outsider");
        await using var outsider = LanClient.Create(outsiderDir, port);
        SeedEarlierDatabase(ownerDir, offline.Id);
        await using var owner = LanClient.Create(ownerDir, port);
        Check(owner.History.Messages(ChatNode.Lobby).Single().Text == "原有记录");
        owner.Start("群主");
        member.Start("同事");
        outsider.Start("其他设备");
        await ChatTests.WaitForPeersAsync(owner, member, outsider);
        var group = await owner.CreateGroupAsync("设计评审", [member.Id, offline.Id, owner.Id, member.Id]);
        Check(ChatNode.IsGroup(group.Id) && group.Members.Count == 3 && group.OwnerId == owner.Id);
        Check(member.Groups.Single().Members.SequenceEqual(group.Members));
        Check(outsider.Groups.Count == 0);
        await ChatTests.ExpectAsync<InvalidOperationException>(() => outsider.SendTextAsync(group.Id, "不应送达"));
        Check(await member.SendTextAsync(group.Id, "先看首页") == 1);
        Check(owner.History.Messages(group.Id).Single().Text == "先看首页");
        Check(owner.History.Messages(member.Id).Count == 0);

        offline.Start("新上线");
        await ChatTests.WaitForPeersAsync(owner, member, offline, outsider);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (offline.Groups.Count == 0) await Task.Delay(25, timeout.Token);
        Check(offline.Groups.Single().Id == group.Id);
        Check(await offline.SendTextAsync(group.Id, "已加入") == 2);
        Check(member.History.Messages(group.Id).Last().SenderId == offline.Id);
        Check(outsider.History.Conversations().Count == 0);

        var source = Path.Combine(directory, "评审记录.txt");
        await File.WriteAllTextAsync(source, "更新配色");
        Check(await owner.SendFileAsync(group.Id, source) == 2);
        File.Delete(source);
        var invitation = member.History.Messages(group.Id).Last();
        Check(invitation.LocalPath == null && !Directory.Exists(member.FilesDirectory));
        Check(outsider.History.Conversations().Count == 0);
        var originalId = owner.Id;
        await owner.DisposeAsync();
        Check(await member.SendTextAsync(group.Id, "群主离线也能聊天") == 1);
        Check(offline.History.Messages(group.Id).Last().Text == "群主离线也能聊天");
        await using var restarted = LanClient.Create(ownerDir, port);
        Check(restarted.Id == originalId && restarted.Groups.Single().OwnerId == originalId);
        Check(restarted.History.Messages(group.Id).Last().Id == invitation.Id);
        restarted.Start(restarted.Name);
        await ChatTests.WaitForPeersAsync(restarted, member, offline, outsider);
        await ChatTests.ExpectAsync<InvalidOperationException>(() => outsider.ReceiveFileAsync(invitation));
        var received = await member.ReceiveFileAsync(invitation);
        Check(File.ReadAllText(received) == "更新配色");
        restarted.ClearHistory(group.Id);
        await ChatTests.ExpectAsync<InvalidOperationException>(() => offline.ReceiveFileAsync(invitation));
        Check(restarted.Groups.Count == 1);
        // Even if a peer locally adds itself to a roster, the recipients check their own membership list.
        await outsider.DisposeAsync();
        using (var altered = new ChatStore(outsiderDir))
            altered.SaveGroup(group with { Members = [.. group.Members, new(outsider.Id, "其他设备", Relationship.None)] });
        await using var uninvited = LanClient.Create(outsiderDir, port);
        uninvited.Start("其他设备");
        await ChatTests.WaitForPeersAsync(restarted, member, offline, uninvited);
        Check(await uninvited.SendTextAsync(group.Id, "不应送达") == 0);
        Check(restarted.History.Messages(group.Id).Count == 0);
        Check(restarted.History.Messages(uninvited.Id).Count == 0);
        await restarted.DisposeAsync();
        await member.DisposeAsync();

        await using var local = LanClient.Create(memberDir, port);
        Check(local.Groups.Single().Id == group.Id);
        var stored = local.History.Messages(group.Id).Single(m => m.Id == invitation.Id);
        Check(stored.LocalPath == received && stored.Delivery.State == DeliveryState.Saved);
        var export = Path.Combine(directory, "离线另存.txt");
        await local.DownloadAsync(stored, export);
        Check(File.ReadAllText(export) == "更新配色");
    }

    // Existing profiles have no chat_groups or file_offers. Retain the old message and known contact.
    private static void SeedEarlierDatabase(string directory, string contact)
    {
        Directory.CreateDirectory(directory);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "chat.db"), Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE contacts(id TEXT PRIMARY KEY, name TEXT NOT NULL, relation INTEGER NOT NULL);
            INSERT INTO contacts VALUES ($contact, '离线成员', 3);
            CREATE TABLE messages(
                seq INTEGER PRIMARY KEY, id TEXT, room TEXT, sender_id TEXT, sender_name TEXT,
                sent_at TEXT, body TEXT, file_name TEXT, size INTEGER, local_path TEXT,
                status INTEGER, reached INTEGER, total INTEGER, UNIQUE(sender_id, id)
            );
            INSERT INTO messages VALUES (1, 'old', 'lobby', $contact, '同事', $sent,
                '原有记录', NULL, 0, NULL, 0, 0, 0);
            CREATE TABLE rooms(room TEXT PRIMARY KEY, latest INTEGER NOT NULL, unread INTEGER NOT NULL);
            INSERT INTO rooms VALUES ('lobby', 1, 0);
            """;
        command.Parameters.AddWithValue("$contact", contact);
        command.Parameters.AddWithValue("$sent", DateTimeOffset.UtcNow);
        command.ExecuteNonQuery();
    }

    private static void Check(bool condition, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition) throw new InvalidOperationException($"Group assertion failed: {expression}");
    }
}
