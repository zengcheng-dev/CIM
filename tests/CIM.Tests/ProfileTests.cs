using System.Runtime.CompilerServices;
using CIM.Core;
using Microsoft.Data.Sqlite;
using SkiaSharp;

namespace CIM.Tests;

internal static class ProfileTests
{
    public static async Task RunAsync(string path)
    {
        Directory.CreateDirectory(path);
        var peer = new string('A', 64);
        var other = new string('B', 64);
        const string room = ChatNode.Lobby;
        var message = new ChatMessage("1", room, peer, "小林", DateTimeOffset.Now, "周五见");
        // Open an existing profile with no avatar or local remark tables.
        using (var old = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(path, "chat.db"), Pooling = false }.ToString()))
        {
            old.Open();
            using var setup = old.CreateCommand();
            setup.CommandText = "CREATE TABLE contacts(id TEXT PRIMARY KEY, name TEXT NOT NULL, relation INTEGER NOT NULL)";
            setup.ExecuteNonQuery();
        }
        using (var db = new ChatStore(path))
        {
            db.SaveContact(new Contact(peer, "小林", Relationship.Friend));
            db.Append(message, true);
            db.Append(message with { SenderId = other }, true);
        }
        var jpeg = await MakeAvatarAsync(path);
        await using (var node = LanClient.Create(path))
        {
            var changes = 0;
            node.Changed += _ => changes++;
            Check(node.Remark(peer) == "" && node.DisplayName(peer) == "小林");
            Check((await Search(node, "项目")).Count == 0);
            node.SetRemark(peer, " 项目_A%组 ");
            node.SetRemark(peer, "项目_A%组");
            Check(changes == 1 && node.DisplayName(peer, "小林") == "项目_A%组");
            Check(node.DisplayName(other, "小林") == "小林");
            Check(node.GetContact(peer).Name == "小林" && node.History.Messages(room)[0].SenderName == "小林");
            Check((await Search(node, "项目")).Single().SenderId == peer);
            Check((await Search(node, "_a%")).Single().SenderId == peer);
            Check((await Search(node, "项目Xa%")).Count == 0);
            Check((await Search(node, "小林")).Count == 2);
            var group = await node.CreateGroupAsync("测试组", [peer]);
            Check(group.Members.Single(m => m.Id == peer).Name == "小林");
            foreach (var invalid in new[] { new string('字', 33), "前\n后", "左\u202e右" })
                Reject(() => node.SetRemark(peer, invalid));
            Reject(() => node.SetRemark(node.Id, "我"));
            Reject(() => node.SetRemark(room, "大厅"));
            Reject(() => node.SetRemark(group.Id, "群聊"));
            node.SetAvatar(jpeg);
            Check(node.Avatar(node.Id)!.SequenceEqual(jpeg));
        }
        using (var db = new ChatStore(path))
        {
            db.SaveContact(new Contact(peer, "改名后", Relationship.Friend));
            Check(db.LoadRemarks().Count == 1);
        }
        await using (var node = LanClient.Create(path))
        {
            Check(node.Avatar(node.Id)!.SequenceEqual(jpeg));
            Check(node.DisplayName(peer) == "项目_A%组");
            Check(node.GetContact(peer).Name == "改名后");
            node.SetRemark(peer, "  ");
            Check(node.DisplayName(peer) == "改名后" && (await Search(node, "项目")).Count == 0);
            node.SetAvatar(null);
        }
        await using var again = LanClient.Create(path);
        Check(again.Remark(peer) == "" && again.Avatar(again.Id) == null);
        Check(again.History.Messages(room).Count == 2);

        static async Task<IReadOnlyList<ChatMessage>> Search(ChatNode node, string query) =>
            (await node.History.SearchAsync(room, query, HistoryKind.All, null, null, 10, default)).Items;
    }

    private static async Task<byte[]> MakeAvatarAsync(string path)
    {
        var picture = Path.Combine(path, "横向合成测试图.png");
        using (var source = new SKBitmap(480, 160))
        {
            using var canvas = new SKCanvas(source);
            canvas.Clear(SKColors.Red);
            using var paint = new SKPaint { Color = SKColors.Blue };
            canvas.DrawRect(160, 0, 160, 160, paint);
            using var encoded = source.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(picture, encoded.ToArray());
        }
        var bytes = await AvatarImages.PrepareAsync(picture);
        Check(bytes.Length is > 0 and <= 24576);
        using var decoded = SKBitmap.Decode(bytes);
        Check(decoded.Width == 128 && decoded.Height == 128);
        Check(decoded.GetPixel(1, 1).Blue > 240 && decoded.GetPixel(126, 126).Blue > 240);
        File.WriteAllBytes(picture, [1, 2, 3]);
        await ChatTests.ExpectAsync<InvalidOperationException>(() => AvatarImages.PrepareAsync(picture));
        using (var large = File.Create(picture)) large.SetLength(32 * 1024 * 1024 + 1);
        await ChatTests.ExpectAsync<InvalidOperationException>(() => AvatarImages.PrepareAsync(picture));
        return bytes;
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("应拒绝无效的备注或成员。");
    }

    private static void Check(bool result, [CallerArgumentExpression(nameof(result))] string? test = null)
    {
        if (!result) throw new InvalidOperationException($"个人资料断言失败 {test}");
    }
}
