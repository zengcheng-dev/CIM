using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CIM.Core;
using CIM.Desktop;

namespace CIM.Tests;

public static partial class DesktopTests
{
    private static void TestRoomOptions(string directory)
    {
        var lin = new Contact(new string('B', 64), "林晓", Relationship.Friend);
        var chen = new Contact(new string('C', 64), "陈越", Relationship.Friend);
        var xu = new Contact(new string('E', 64), "许知远", Relationship.None);
        var network = new Preview.PreviewNetwork([lin, chen, xu]) { Id = new string('A', 64), Devices = [DeviceKind.Kylin, DeviceKind.AndroidPhone] };
        var me = new Contact(network.Id, "小夏", Relationship.None);
        var group = $"group:{lin.Id}:{Guid.NewGuid():N}";
        var store = new ChatStore(directory) { Name = me.Name };
        store.SaveContact(lin);
        store.SaveContact(chen);
        store.SaveGroup(new(group, "项目讨论", lin.Id, [lin, chen, me]));
        void Append(string room, Contact sender, string text) => store.Append(new ChatMessage(
            Guid.NewGuid().ToString("N"), room, sender.Id, sender.Name, DateTimeOffset.Now, text), room != ChatNode.Lobby);
        Append(lin.Id, lin, "小夏，下午三点方便吗？");
        Append(group, chen, "资料已经整理好了。");
        Append(chen.Id, chen, "有空一起过一下新版首页吧。");
        Append(ChatNode.Lobby, lin, "大家下午好。");
        Append(ChatNode.Lobby, me, "下午好，三点见！");
        var node = new ChatNode(store, network, (_, _, _) => network);
        var window = new MainWindow(node);
        var previews = Environment.GetEnvironmentVariable("CIM_PREVIEW_DIR");
        T Get<T>(string name) where T : Control => window.FindControl<T>(name)!;
        var people = Get<ItemsControl>("People");
        PersonRow[] Rows() => people.Items.OfType<PersonRow>().ToArray();
        void Render(string? image = null)
        {
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame() ?? throw new Exception("会话设置渲染失败");
            if (image == null || string.IsNullOrWhiteSpace(previews)) return;
            Directory.CreateDirectory(previews);
            frame.Save(Path.Combine(previews, image + ".png"));
        }
        void Menu(string id, string title)
        {
            var option = window.RoomMenu(id).Items.OfType<MenuItem>().Single(x => x.Header as string == title);
            option.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Render();
        }
        void Toggle(string name)
        {
            var button = Get<ToggleSwitch>(name);
            var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Render();
        }
        try
        {
            window.Show();
            Render();
            if (!Rows()[0].IsLobby) throw new Exception("没有置顶时大厅应排第一");
            Menu(lin.Id, "置顶会话");
            Menu(group, "置顶会话");
            if (!Rows().Select(r => r.Id).SequenceEqual([group, lin.Id, ChatNode.Lobby, chen.Id]) ||
                Rows()[0] is not { Pinned: true, Count: 1 } || !Rows()[2].Current)
                throw new Exception("多会话置顶后原有顺序、未读或当前会话异常");
            Render("pinned-chats");
            Menu(xu.Id, "置顶会话");
            if (!Rows().Any(r => r.Id == xu.Id && r.Pinned)) throw new Exception("未聊天的置顶成员丢失");
            Menu(xu.Id, "取消置顶");
            Click(Get<Button>("DetailsButton"));
            Render();
            Toggle("PinRoom");
            if (!node.IsPinned(ChatNode.Lobby) || !Rows()[0].IsLobby)
                throw new Exception("详情开关未同步大厅设置");
            Render("room-options");
            node.SetPinned(ChatNode.Lobby, false);
            Render();
            if (Get<ToggleSwitch>("PinRoom").IsChecked == true)
                throw new Exception("设置变化后未即时刷新详情");
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Render();
            Menu(lin.Id, "取消置顶");
            Menu(group, "取消置顶");
            if (!Rows()[0].IsLobby || Rows().Any(r => r.Pinned)) throw new Exception("取消置顶失败");
            if (Rows().Single(r => r.Id == lin.Id) is not { DeviceIcon: Glyph.Computer, DeviceLabel: "银河麒麟电脑" } ||
                Rows().Single(r => r.Id == chen.Id) is not { DeviceIcon: Glyph.Phone, HasDevice: true } ||
                Rows().Any(r => (r.IsGroup || r.IsLobby) && r.HasDevice))
                throw new Exception("会话列表的设备信息错误");
            Click(people.GetVisualDescendants().OfType<Button>().Single(b => b.Tag as string == lin.Id));
            Render("device-chat");
            if (Get<TextBlock>("RoomDescription").Text?.Contains("银河麒麟电脑") != true)
                throw new Exception("私聊标题缺少在线设备系统");
            Console.WriteLine("通过  私聊、群聊与大厅置顶顺序、右键菜单与详情开关");
        }
        finally
        {
            window.Close();
            node.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
