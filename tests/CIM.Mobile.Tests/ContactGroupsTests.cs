using System.Net;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CIM.Core;
using CIM.Infrastructure;

namespace CIM.Mobile.Tests;

internal static partial class Program
{
    private static void TestContactGroups(string directory)
    {
        CheckContactList(Path.Combine(directory, "no-friends"), false);
        CheckContactList(Path.Combine(directory, "with-friends"), true);
        Console.WriteLine("通过  手机和平板好友分组、分割线、申请、上下线、搜索与长列表滚动");
    }

    private static void CheckContactList(string directory, bool populated)
    {
        static string Id(int index) => $"{index:X8}" + new string('A', 56);
        var network = new ContactNetwork();
        var store = new ChatStore(directory);
        if (populated)
        {
            store.SaveContact(new Contact(Id(1), "曾用名", Relationship.Friend));
            store.SaveContact(new Contact(Id(2), "陈越", Relationship.Friend));
            store.SaveContact(new Contact(Id(3), "小孟", Relationship.Incoming));
            store.SaveContact(new Contact(Id(4), "小徐", Relationship.Outgoing));
            store.SaveContact(new Contact(Id(5), "周然", Relationship.None));
            store.SaveContact(new Contact(Id(0xAB), "旧联系人", Relationship.None));
        }
        var node = new ChatNode(store, network, (_, _, _) => network);
        try
        {
            node.Start("小夏");
            void Online(int index, string name) => network.ObserveAuthenticated(new Peer(Id(index), name, IPAddress.Loopback, 1235));
            if (populated)
            {
                Online(1, "林晓");
                Online(3, "小孟");
                Online(5, "周然");
                Online(5, "周然");
            }
            using var shell = new MobileShell(node, new Platform());
            var window = new Window { Width = 390, Height = 812, Content = shell };
            T Get<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>()
                .Single(c => c.Name == name && c.IsEffectivelyVisible);
            void Render(string? image = null)
            {
                Dispatcher.UIThread.RunJobs();
                using var frame = window.CaptureRenderedFrame() ?? throw new Exception("好友列表没有绘制");
                var path = Environment.GetEnvironmentVariable("CIM_PREVIEW_DIR");
                if (image == null || string.IsNullOrWhiteSpace(path)) return;
                Directory.CreateDirectory(path);
                frame.Save(Path.Combine(path, $"mobile-{image}.png"));
            }
            try
            {
                window.Show();
                Render();
                Get<Button>("TabContacts").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Render(populated ? "contacts" : null);
                var list = Get<Border>("FriendsHeader").GetVisualAncestors().OfType<ScrollViewer>().First();
                var rows = (StackPanel)list.Content!;
                var search = Get<TextBox>("Search");
                IEnumerable<TextBlock> Labels() => rows.GetVisualDescendants().OfType<TextBlock>();
                void Expect(params string[] titles)
                {
                    var actual = rows.Children.Select(c => c is Button b ? AutomationProperties.GetName(b) : c.Name).ToArray();
                    if (!actual.SequenceEqual(titles)) throw new Exception($"好友顺序错误 {string.Join(", ", actual)}");
                }
                if (Get<Border>("MembersHeader").BorderThickness.Top < 1) throw new Exception("两组之间没有分割线");
                if (!populated)
                {
                    Expect("FriendsHeader", "MembersHeader");
                    Online(5, "周然");
                    Render("contacts-empty");
                    Expect("FriendsHeader", "MembersHeader", "周然");
                    if (!Labels().Any(t => t.Text == "可从下方添加好友")) throw new Exception("无好友时缺少添加提示");
                    return;
                }
                Expect("FriendsHeader", "林晓", "陈越", "MembersHeader", "小孟", "小徐", "周然");
                foreach (var status in new[] { "在线  ·  00000001", "离线  ·  00000002", "申请添加你为好友  ·  00000003", "等待对方确认  ·  00000004" })
                    if (!Labels().Any(t => t.Text == status)) throw new Exception($"缺少联系人状态 {status}");
                ((Button)rows.Children[4]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Render();
                if (Get<Button>("FriendAction").Content as string != "同意" || !shell.GoBack())
                    throw new Exception("好友申请没有进入对应私聊");

                window.Width = 1080;
                window.Height = 720;
                Render("contacts-tablet");
                Expect("FriendsHeader", "林晓", "陈越", "MembersHeader", "小孟", "小徐", "周然");
                search.Text = "林晓";
                Render();
                Expect("FriendsHeader", "林晓");
                search.Text = "000000ab";
                Render();
                Expect("MembersHeader", "旧联系人");
                search.Text = "找不到";
                Render();
                if (!Labels().Any(t => t.Text == "没有匹配的结果")) throw new Exception("筛选无结果时仍有分组");
                search.Text = "";
                network.Leave(Id(5));
                Render();
                Expect("FriendsHeader", "林晓", "陈越", "MembersHeader", "小孟", "小徐");

                for (int i = 0; i < 320; ++i) Online(i + 1000, $"访客 {i:D3}");
                Render();
                if (rows.Children.Count > 40) throw new Exception("未按需加载长联系人列表");
                list.Offset = new Vector(0, list.Extent.Height / 2);
                Render();
                var anchor = Labels().First(t => t.Text!.StartsWith("访客 ") &&
                    t.TranslatePoint(default, list)!.Value.Y is > 20 and < 180);
                var y = anchor.TranslatePoint(default, list)!.Value.Y;
                network.Leave(Id(1000));
                Render();
                if (Math.Abs(anchor.TranslatePoint(default, list)!.Value.Y - y) > 1)
                    throw new Exception("成员离线后列表滚动位置漂移");
                list.ScrollToEnd();
                Render();
                if (!Labels().Any(t => t.Text == "访客 319")) throw new Exception("未能滑动到局域网成员末尾");
            }
            finally { window.Close(); }
        }
        finally { node.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    private sealed class ContactNetwork : IPeerTransport, IPeerDiscovery
    {
        public string Id { get; } = new('D', 64);
        public int Port => 1234;
        public Func<string, IPAddress, Stream, CancellationToken, Task>? Handler { get; set; }
        public event Action<Peer>? Seen;
        public event Action<string>? Left;
        public event Action<string>? Warning { add { } remove { } }
        public void Start() { }
        public void Rename(string name) { }
        public void Refresh() { }
        public void ObserveAuthenticated(Peer peer) => Seen?.Invoke(peer);
        public void Leave(string id) => Left?.Invoke(id);
        public Task ConnectAsync(Peer peer, Func<Stream, CancellationToken, Task> exchange,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
