using System.Net;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CIM.Core;
using CIM.Desktop;
using CIM.Infrastructure;
using SkiaSharp;

namespace CIM.Tests;

public static partial class DesktopTests
{
    private static void TestContactProfiles(string directory)
    {
        var peer = new Contact(new string('B', 64), "林晓", Relationship.Friend);
        var network = new Preview.PreviewNetwork([peer]) { Id = new string('C', 64) };
        var store = new ChatStore(directory) { Name = "小夏" };
        string Picture(string file, SKColor sky, SKColor hills)
        {
            using var pixels = new SKBitmap(240, 160);
            using var canvas = new SKCanvas(pixels);
            using var brush = new SKPaint { IsAntialias = true, Color = SKColors.LightYellow };
            canvas.Clear(sky);
            canvas.DrawCircle(145, 52, 25, brush);
            brush.Color = hills;
            canvas.DrawCircle(54, 180, 105, brush);
            brush.Color = new SKColor(43, 98, 131);
            canvas.DrawCircle(190, 196, 104, brush);
            var path = Path.Combine(directory, file);
            using var png = pixels.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(path, png.ToArray());
            return path;
        }
        var photo = Picture("朝阳.png", new SKColor(255, 192, 145), new SKColor(224, 115, 89));
        var remote = Picture("青山.png", new SKColor(120, 204, 252), new SKColor(69, 184, 153));
        store.SaveContact(peer);
        store.SaveAvatar(peer.Id, AvatarImages.PrepareAsync(remote).GetAwaiter().GetResult());
        var message = new ChatMessage(Guid.NewGuid().ToString("N"), peer.Id, peer.Id, peer.Name,
            DateTimeOffset.Now, "新的图标已经整理好了。");
        store.Append(message, false);
        store.Append(message with { Id = Guid.NewGuid().ToString("N"), Room = ChatNode.Lobby, Text = "下午一起看新方案吧。" }, false);
        store.Append(message with { Id = Guid.NewGuid().ToString("N"), Room = ChatNode.Lobby,
            SenderId = network.Id, SenderName = store.Name!, Text = "好，三点见。" }, false);
        var node = new ChatNode(store, network, (_, _, _) => network);
        var window = new MainWindow(node);
        var previews = Environment.GetEnvironmentVariable("CIM_PREVIEW_DIR");
        T Get<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Render(string? image = null)
        {
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame() ?? throw new Exception("个人资料预览绘制失败");
            if (image == null || string.IsNullOrWhiteSpace(previews)) return;
            Directory.CreateDirectory(previews);
            frame.Save(Path.Combine(previews, image + ".png"));
        }
        void Press(string name) { Click(Get<Button>(name)); Dispatcher.UIThread.RunJobs(); }
        void LoadPhoto()
        {
            var loading = window.PreviewAvatarAsync(photo);
            WaitUntil(() => loading.IsCompleted);
            loading.GetAwaiter().GetResult();
        }
        IEnumerable<Bubble> Bubbles() => Get<ItemsControl>("Messages").Items.OfType<Bubble>();
        PersonRow ContactRow() => Get<ItemsControl>("People").Items.OfType<PersonRow>().Single(r => r.Id == peer.Id);
        try
        {
            window.Show();
            Render();
            var own = Bubbles().Single(b => b.Mine);
            Press("SettingsButton");
            LoadPhoto();
            Render("avatar-preview");
            if (Get<Border>("AvatarPreview").Background is not ImageBrush || node.Avatar(node.Id) != null)
                throw new Exception("未保存的头像应仅在个人设置预览");
            Press("AltButton");
            if (own.Avatar is ImageBrush || node.Avatar(node.Id) != null) throw new Exception("取消头像编辑仍然保存");
            Press("SettingsButton");
            LoadPhoto();
            Press("ConfirmButton");
            if (Get<Border>("MyAvatar").Background is not ImageBrush || own.Avatar is not ImageBrush ||
                !Bubbles().Contains(own) || own.Initial.Length != 0) throw new Exception("保存后导航与旧气泡未原地显示头像");
            Press("SettingsButton");
            Press("RemoveAvatar");
            Press("AltButton");
            if (node.Avatar(node.Id) == null) throw new Exception("取消移除头像后仍应保留头像");

            Press("Friends");
            Render();
            Click(Get<ItemsControl>("People").GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, peer.Id)));
            Render();
            var received = Bubbles().Single();
            Press("DetailsButton");
            Press("DetailsRemark");
            const string remark = "小林 · 设计组";
            var editor = Get<TextBox>("EditRemark");
            editor.Text = remark;
            Render("remark-edit");
            Press("AltButton");
            if (node.Remark(peer.Id) != "") throw new Exception("取消后备注不应保存");
            Press("DetailsButton");
            Press("DetailsRemark");
            editor.Text = remark;
            Press("ConfirmButton");
            network.ObserveAuthenticated(new Peer(peer.Id, "林晓悦", IPAddress.Loopback, network.Port));
            Render("contact-remark");
            if (received.Caption != remark || received.Avatar is not ImageBrush || !Bubbles().Contains(received) ||
                ContactRow().Name != remark || ContactRow().Avatar is not ImageBrush || Get<TextBlock>("RoomName").Text != remark ||
                received.Message.SenderName != peer.Name || node.GetContact(peer.Id).Name != peer.Name)
                throw new Exception("备注或头像没有即时更新，或改写了原始昵称");
            var search = Get<TextBox>("Search");
            foreach (var query in new[] { "设计组", "林晓悦", peer.Id[..8] })
            {
                search.Text = query;
                Dispatcher.UIThread.RunJobs();
                if (ContactRow().Name != remark) throw new Exception("按昵称、备注或 ID 搜索失败");
            }
            search.Text = "";
            var mention = MentionChoice.Build(node.Id, node.Name, node.Online.Values, null, node).Single(m => m.Id == peer.Id);
            if (!mention.Matches(remark) || !mention.Matches("林晓悦") || mention.Token != "@林晓悦 ")
                throw new Exception("选择成员应能搜索备注，但发送必须用公开昵称");
            Press("FindHistory");
            var panel = (HistoryPanel)Get<Border>("HistoryOverlay").Child!;
            var hits = panel.FindControl<ItemsControl>("Hits")!;
            panel.FindControl<TextBox>("Query")!.Text = "设计组";
            WaitUntil(() => hits.IsEnabled && hits.Items.OfType<HistoryResult>().SingleOrDefault()?.Sender.Caption == remark);
            var hit = hits.Items.OfType<HistoryResult>().Single();
            if (hit.Sender.Avatar is not ImageBrush || hit.Message.SenderName != peer.Name)
                throw new Exception("搜索命中缺少头像或覆盖了历史昵称");
            node.SetRemark(peer.Id, "设计组同事");
            WaitUntil(() => hit.Sender.Caption == "设计组同事");
            Click(panel.FindControl<Button>("CloseHistory")!);
            Press("DetailsButton");
            Press("DetailsRemark");
            Press("ClearRemark");
            Press("ConfirmButton");
            if (node.Remark(peer.Id) != "" || Get<TextBlock>("RoomName").Text != "林晓悦" || received.Caption != peer.Name)
                throw new Exception("清除备注后应恢复设备当前昵称和消息原有昵称");
            Press("SettingsButton");
            Press("RemoveAvatar");
            Press("ConfirmButton");
            if (Get<Border>("MyAvatar").Background is ImageBrush || node.Avatar(node.Id) != null ||
                Get<TextBlock>("MyInitial").Text != "小") throw new Exception("移除头像后未回退首字");
            Console.WriteLine("通过  桌面头像预览、保存与取消，备注搜索、改名、清除、历史与提及隐私");
        }
        finally
        {
            window.Close();
            node.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
