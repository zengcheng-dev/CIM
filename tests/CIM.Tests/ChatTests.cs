using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using CIM.Core;

namespace CIM.Tests;

public static class ChatTests
{
    internal static void AndroidAttachmentNames()
    {
        const string title = "会议笔记 (•̀ᴗ•́)و 👩🏽‍💻.pdf";
        Check(AttachmentFiles.AndroidName(title) == title);
        Check(AttachmentFiles.AndroidName("CON.txt") == "_CON.txt");
        Check(AttachmentFiles.AndroidName("..") == "附件");
        Check(AttachmentFiles.AndroidName("报告\u202Egnp.pdf") == "报告_gnp.pdf");
        var longName = new string('中', 82) + "👩🏽‍💻.jpg";
        Check(AttachmentFiles.AndroidName(longName) == new string('中', 82) + ".jpg");
        foreach (var input in new[] { null, " ", "...", "余款/收据.pdf", @"..\目录\图片.jpg", "CON.exe",
                     new string('a', 240) + ".txt", new string('长', 150) + ".zip", "文档.apk." + new string('长', 100) })
        {
            var result = AttachmentFiles.AndroidName(input);
            Check(Wire.ValidFileName(result) && Path.GetFileName(result) == result &&
                System.Text.Encoding.UTF8.GetByteCount(result) <= 255);
        }
    }

    public static async Task RunAsync(string directory)
    {
        AndroidAttachmentNames();
        int port;
        do
        {
            using var probe = new UdpClient(0);
            port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        } while (port == 45873);

        var aliceDir = Path.Combine(directory, "alice");
        await using var alice = LanClient.Create(aliceDir, port);
        await using var bob = LanClient.Create(Path.Combine(directory, "bob"), port);
        await using var carol = LanClient.Create(Path.Combine(directory, "carol"), port);
        alice.Start("小林");
        bob.Start("小吴");
        carol.Start("小雪");
        await WaitForPeersAsync(alice, bob, carol);

        const string lobby = ChatNode.Lobby;
        Check(await alice.SendTextAsync(lobby, "大家好 👋") == 2);
        Check(bob.History.Messages(lobby).Single().Text == "大家好 👋");
        Check(carol.History.Messages(lobby).Single().SenderId == alice.Id);
        Check(await alice.SendTextAsync(bob.Id, "私聊") == 1);
        Check(bob.History.Messages(alice.Id).Single().Text == "私聊");
        Check(carol.History.Conversations().Single().Last.Room == lobby);

        await alice.ChangeFriendshipAsync(bob.Id, true);
        Check(alice.GetContact(bob.Id).Relation == Relationship.Outgoing);
        Check(bob.GetContact(alice.Id).Relation == Relationship.Incoming);
        await bob.ChangeFriendshipAsync(alice.Id, false);
        Check(alice.GetContact(bob.Id).Relation == Relationship.None);
        Check(bob.GetContact(alice.Id).Relation == Relationship.None);
        await bob.ChangeFriendshipAsync(alice.Id, true);
        await alice.ChangeFriendshipAsync(bob.Id, true);
        Check(alice.GetContact(bob.Id).Relation == Relationship.Friend);
        Check(bob.GetContact(alice.Id).Relation == Relationship.Friend);

        var source = Path.Combine(directory, "合影.bin");
        var content = new byte[256 * 1024 + 13];
        new Random(42).NextBytes(content);
        await File.WriteAllBytesAsync(source, content);
        Check(await alice.SendFileAsync(bob.Id, source) == 1);
        var invitation = bob.History.Messages(alice.Id).Last();
        Check(invitation.FileName == "合影.bin" && invitation.Size == content.Length && invitation.LocalPath == null);
        Check(carol.History.Messages(alice.Id).Count == 0);
        var destination = Path.Combine(directory, "保存.bin");
        // Even with the exact private invitation, Carol is not an intended recipient.
        await ExpectAsync<InvalidOperationException>(() => carol.DownloadAsync(invitation, destination));
        Check(!File.Exists(destination));
        await bob.DownloadAsync(invitation, destination);
        Check(File.ReadAllBytes(destination).SequenceEqual(content));
        var kept = bob.History.Messages(alice.Id).Last().LocalPath!;
        Check(kept.StartsWith(bob.FilesDirectory) && File.ReadAllBytes(kept).SequenceEqual(content));
        await File.WriteAllTextAsync(destination, "保留已有文件");
        await ExpectAsync<IOException>(() => bob.DownloadAsync(invitation, destination));
        Check(File.ReadAllText(destination) == "保留已有文件");
        Check(File.ReadAllBytes(kept).SequenceEqual(content));

        var firstArchive = Path.Combine(directory, "CIM", "Files", alice.Id[..12]);
        alice.ConfigureArchiveDefault(firstArchive);
        Check(alice.FilesDirectory == firstArchive && Directory.Exists(firstArchive));
        var selected = Path.Combine(directory, "自定义目录");
        var original = bob.FilesDirectory;
        bob.ChangeFilesDirectory(selected);
        Check(await bob.ReceiveFileAsync(bob.History.Messages(alice.Id).Last()) == kept);
        Check(bob.FilesDirectory == selected && bob.ProfileDirectory == Path.GetDirectoryName(original));
        bob.ChangeFilesDirectory(original);
        Check(bob.FilesDirectory == original);
        try { alice.ChangeFilesDirectory(source); throw new Exception("普通文件不能作为存储目录"); }
        catch (IOException) { }
        Check(alice.FilesDirectory == firstArchive);
        var changing = Path.Combine(directory, "草稿.txt");
        var refused = Path.Combine(directory, "未接收.txt");
        await File.WriteAllTextAsync(changing, "初稿");
        Check(await alice.SendFileAsync(bob.Id, changing) == 1);
        var old = bob.History.Messages(alice.Id).Last();
        Check(alice.History.Messages(bob.Id).Last().LocalPath!.StartsWith(firstArchive));
        alice.ChangeFilesDirectory(selected);
        await File.AppendAllTextAsync(changing, "修订");
        Check(File.ReadAllText(await bob.ReceiveFileAsync(old)) == "初稿");
        Check(await alice.SendFileAsync(bob.Id, changing) == 1);
        var deleted = bob.History.Messages(alice.Id).Last();
        File.Delete(changing);
        Check(File.ReadAllText(await bob.ReceiveFileAsync(deleted)) == "初稿修订");

        // A damaged archive cannot silently substitute different bytes for this invitation.
        var archived = alice.History.Messages(bob.Id).Last().LocalPath!;
        var stamp = File.GetLastWriteTimeUtc(archived);
        await File.WriteAllTextAsync(archived, "同等长度");
        File.SetLastWriteTimeUtc(archived, stamp);
        await ExpectAsync<InvalidDataException>(() => bob.DownloadAsync(deleted, refused));
        Check(!File.Exists(refused));

        Check(await alice.SendFileAsync(lobby, source) == 2);
        var shared = carol.History.Messages(lobby).Last();
        Check(shared.Id == bob.History.Messages(lobby).Last().Id);
        var copy = Path.Combine(directory, "大厅.bin");
        using var cancel = new CancellationTokenSource();
        await ExpectAsync<OperationCanceledException>(() =>
            carol.DownloadAsync(shared, copy, new CancelOnProgress(carol, cancel), cancel.Token));
        Check(!carol.HasActiveFileTransfers && !File.Exists(copy) && carol.History.Messages(lobby).Last().LocalPath == null);
        await carol.DownloadAsync(shared, copy);
        Check(File.ReadAllBytes(copy).SequenceEqual(content));
        alice.ClearHistory(lobby);
        await ExpectAsync<InvalidOperationException>(() => bob.DownloadAsync(shared, refused));

        var originalId = alice.Id;
        await alice.DisposeAsync();
        await using var restarted = LanClient.Create(aliceDir, port);
        restarted.ConfigureArchiveDefault(firstArchive);
        Check(restarted.FilesDirectory == selected && restarted.DefaultFilesDirectory == firstArchive);
        Check(restarted.Id == originalId && restarted.Name == "小林");
        Check(restarted.GetContact(bob.Id).Relation == Relationship.Friend);
        Check(restarted.History.Messages(bob.Id).First().Text == "私聊");
        Check(restarted.History.Messages(lobby).Count == 0);
        restarted.Start(restarted.Name);
        await WaitForPeersAsync(restarted, bob, carol);
        Check(await bob.SendTextAsync(restarted.Id, "重连") == 1);
        Check(restarted.History.Messages(bob.Id).Last().Text == "重连");
        Check(File.ReadAllBytes(await bob.ReceiveFileAsync(invitation)).SequenceEqual(content));
        Check(File.ReadAllText(await bob.ReceiveFileAsync(old)) == "初稿");
        await ExpectAsync<InvalidOperationException>(() => carol.DownloadAsync(invitation, refused));
        Check(!File.Exists(refused) && !Directory.EnumerateFiles(directory, "*.part", SearchOption.AllDirectories).Any());
    }

    private sealed class CancelOnProgress(ChatNode node, CancellationTokenSource cancel) : IProgress<int>
    {
        public void Report(int value)
        {
            Check(node.HasActiveFileTransfers);
            cancel.Cancel();
        }
    }

    internal static async Task WaitForPeersAsync(params ChatNode[] nodes)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var attempts = 0;
        while (!nodes.All(a => nodes.All(b => a == b ||
            a.Online.TryGetValue(b.Id, out var peer) && peer.Port == b.Port)))
        {
            if (attempts++ % 10 == 0)
                foreach (var node in nodes) node.Refresh();
            await Task.Delay(100, timeout.Token);
        }
    }

    internal static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}");
    }

    private static void Check(bool condition, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition)
            throw new InvalidOperationException($"ChatNode assertion failed: {expression}");
    }
}
