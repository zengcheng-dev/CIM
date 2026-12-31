using System.Net;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CIM.Core;
using CIM.Desktop;

namespace CIM.Tests;

// Optional visual review fixture. The preview network never opens a socket.
internal static class Preview
{
    public static void Capture(string directory, string output)
    {
        var lin = new Contact("E481C215", "林晓", Relationship.Friend);
        var chen = new Contact("A2FE380D", "陈越", Relationship.Friend);
        var xu = new Contact("9B653E1C", "许知远", Relationship.Friend);
        var meng = new Contact("D06A92BF", "孟夏", Relationship.Incoming);
        var network = new PreviewNetwork([lin, chen, xu, meng]) { Devices = [DeviceKind.AndroidPhone, DeviceKind.Windows, DeviceKind.Kylin, DeviceKind.AndroidTablet] };
        var me = new Contact(network.Id, "小夏", Relationship.None);
        var store = new ChatStore(directory) { Name = me.Name };
        foreach (var contact in network.People) store.SaveContact(contact);

        var start = new DateTimeOffset(DateTime.Today.AddHours(14));
        void Message(Contact sender, int minutes, string text, string room = ChatNode.Lobby,
            string? file = null, bool unread = false)
        {
            var delivery = sender == me ? new Delivery(DeliveryState.Delivered, 4, 4) :
                file != null ? new Delivery(DeliveryState.Saved) : default;
            store.Append(new ChatMessage(Guid.NewGuid().ToString("N"), room, sender.Id, sender.Name,
                start.AddMinutes(minutes), text, file, file == null ? 0 : 2_726_298,
                file == null ? null : Path.Combine(directory, file), delivery), unread);
        }

        Message(xu, -35, "明天上午一起过一下动效吧", xu.Id);
        Message(chen, 4, "图标已经更新好了", chen.Id);
        Message(lin, 8, "会议室订好了", lin.Id, unread: true);
        Message(lin, 12, "下午三点在小会议室看新版首页，大家方便吗？");
        Message(me, 13, "可以。陈越，能把最新的设计稿发一下吗？");
        Message(chen, 15, "", file: "首页交互设计稿 v3.pdf");
        Message(me, 16, "收到了，下午我来投屏。");

        var node = new ChatNode(store, network, (_, _, _) => network);
        var window = new MainWindow(node);
        void Save(string image)
        {
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame() ?? throw new Exception("预览绘制失败");
            frame.Save(Path.Combine(output, image));
        }

        try
        {
            window.Show();
            Save("chat.png");
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            Dispatcher.UIThread.RunJobs();
            window.FindControl<ScrollViewer>("Transcript")!.ScrollToEnd();
            Save("small.png");
            window.Width = 1060;
            window.Height = 708;
            window.FindControl<Button>("Friends")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Save("friends.png");
            window.GetVisualDescendants().OfType<Button>().First(b => b.Tag as string == meng.Id)
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Save("request.png");
        }
        finally
        {
            window.Close();
            node.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    internal sealed class PreviewNetwork(Contact[] people) : IPeerDiscovery, IPeerTransport
    {
        public Contact[] People => people;
        public DeviceKind[] Devices { get; init; } = [];
        public string Id { get; init; } = "C12BA518";
        public int Port => 1;
        public event Action<Peer>? Seen;
        public event Action<string>? Left { add { } remove { } }
        public event Action<string>? Warning { add { } remove { } }
        public Func<string, IPAddress, Stream, CancellationToken, Task>? Handler { get; set; }
        void IPeerTransport.Start() { }
        void IPeerDiscovery.Start()
        {
            for (int i = 0; i < people.Length; i++)
                Seen?.Invoke(new Peer(people[i].Id, people[i].Name, IPAddress.Loopback, Port, Devices.ElementAtOrDefault(i)));
        }
        public void Rename(string name) { }
        public void Refresh() { }
        public void ObserveAuthenticated(Peer peer) => Seen?.Invoke(peer);
        public Task ConnectAsync(Peer peer, Func<Stream, CancellationToken, Task> exchange,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
