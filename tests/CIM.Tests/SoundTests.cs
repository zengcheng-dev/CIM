using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CIM.Core;
using CIM.Desktop;

namespace CIM.Tests;

public static class SoundTests
{
    // Run after DesktopTests on its Headless dispatcher. No OS sound, real tray or network.
    public static void Run(string directory)
    {
        var clock = new Clock();
        var peer = new string('B', 64);
        var group = $"group:{peer}:{Guid.NewGuid():N}";
        Visit(first: true);
        Visit(first: false);
        Check(new NotificationSound(directory, null, clock).Enabled);

        void Visit(bool first)
        {
            var network = new Network();
            var store = new ChatStore(directory);
            if (first)
            {
                store.Name = "小夏";
                store.SaveGroup(new ChatGroup(group, "设计组", peer,
                    [new(peer, "小林", Relationship.None), new(network.Id, store.Name, Relationship.None)]));
            }
            var node = new ChatNode(store, network, (_, _, _) => network);
            var window = new MainWindow(node);
            var plays = 0;
            window.ConfigureSound(() => plays++, clock);
            var sound = window.FindControl<ToggleSwitch>("MessageSound")!;
            var save = window.FindControl<Button>("ConfirmButton")!;
            void Click(string name)
            {
                window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
            }
            void Deliver(Packet message, string? sender = null)
            {
                network.Deliver(sender ?? peer, message);
                Dispatcher.UIThread.RunJobs();
            }
            static Packet Text() => new("text", Guid.NewGuid().ToString("N"), "小林", 1234, Text: "你好");
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Check(plays == 0); // Opening history must not replay a sound.
                if (!first)
                {
                    window.Width = window.MinWidth;
                    window.Height = window.MinHeight;
                }
                Click("SettingsButton");
                using (window.CaptureRenderedFrame())
                {
                    Check(sound.IsEffectivelyVisible && sound.IsChecked == first);
                    var bottom = save.TranslatePoint(new Point(0, save.Bounds.Height), window);
                    Check(save.IsEffectivelyVisible && save.Bounds.Height > 0 && bottom?.Y <= window.Height);
                }
                sound.IsChecked = !first;
                Click("AltButton");
                var lobby = Text() with { Lobby = true };
                Deliver(lobby);
                Check(plays == (first ? 1 : 0)); // Current room, cancelled change.
                if (first)
                {
                    for (int i = 0; i < 5; i++) Deliver(Text() with { Lobby = true });
                    clock.Advance();
                    Deliver(lobby); // Previously committed message.
                    Deliver(Text(), node.Id);
                    Task.Run(() => node.SendTextAsync(peer, "本机发出")).GetAwaiter().GetResult();
                    Dispatcher.UIThread.RunJobs();
                    Check(plays == 1);
                    window.Hide();
                    node.SetMuted(group, true);
                    node.SetMuted(peer, true);
                    node.SetMuted(ChatNode.Lobby, true);
                    Deliver(Text() with { Kind = "group-text", GroupId = group, Text = "@小夏 看一下" });
                    Deliver(Text() with { Kind = "group-text", GroupId = group });
                    Deliver(Text() with { Lobby = true, Text = "@全员 开会" });
                    Deliver(Text());
                    Check(plays == 1 && !window.IsVisible && window.Alert?.IsVisible != true);
                    Check(node.History.Conversations().Single(c => c.Last.Room == group).Unread == 2);
                    Check(node.History.Conversations().Single(c => c.Last.Room == peer).Unread > 0);
                    Check(node.History.Conversations().Single(c => c.Last.Room == ChatNode.Lobby).Unread > 0);
                    node.SetMuted(group, false);
                    node.SetMuted(peer, false);
                    node.SetMuted(ChatNode.Lobby, false);
                    Deliver(Text() with { Kind = "group-text", GroupId = group });
                    Check(plays == 2 && !window.IsVisible);
                    node.SetMuted(group, true);
                    Dispatcher.UIThread.RunJobs();
                    Check(window.Alert?.IsVisible != true);
                    node.SetMuted(group, false);
                    clock.Advance();
                    Deliver(Text());
                    Check(plays == 3 && window.IsVisible);

                    var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    node.FileReceiveChanged += update =>
                    {
                        if (update.State == FileReceiveState.Saved) saved.TrySetResult();
                    };
                    clock.Advance();
                    Deliver(Text() with { Kind = "offer", FileName = "附件.txt", Size = 1 });
                    Check(plays == 4);
                    clock.Advance();
                    network.Finish.TrySetResult();
                    Check(saved.Task.Wait(TimeSpan.FromSeconds(5)));
                    Dispatcher.UIThread.RunJobs();
                    Check(plays == 4);
                }
                Click("SettingsButton");
                Check(sound.IsChecked == first);
                sound.IsChecked = !first;
                Click("ConfirmButton");
                clock.Advance();
                Deliver(Text());
                Check(plays == (first ? 4 : 1));
            }
            finally
            {
                network.Finish.TrySetResult();
                window.Close();
                Task.Run(async () => await node.DisposeAsync()).GetAwaiter().GetResult();
            }
        }
    }

    private static void Check(bool condition, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition) throw new InvalidOperationException($"消息提示音测试失败 {expression}");
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long GetTimestamp() => _ticks;
        public void Advance() => _ticks += TimestampFrequency;
    }

    private sealed class Network : IPeerTransport, IPeerDiscovery
    {
        public string Id { get; } = new('A', 64);
        public int Port => 2345;
        public Func<string, IPAddress, Stream, CancellationToken, Task>? Handler { get; set; }
        public event Action<Peer>? Seen;
        public event Action<string>? Left { add { } remove { } }
        public event Action<string>? Warning { add { } remove { } }
        public void Start() { }
        public void Rename(string name) { }
        public void Refresh() { }
        public void ObserveAuthenticated(Peer peer) => Seen?.Invoke(peer);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Packet? _offer;
        public async Task ConnectAsync(Peer peer, Func<Stream, CancellationToken, Task> exchange,
            CancellationToken cancellationToken = default)
        {
            if (_offer == null) throw new IOException("模拟离线");
            await Finish.Task.WaitAsync(cancellationToken);
            using var response = new MemoryStream();
            await Wire.WriteAsync(response, _offer with { Kind = "file" }, cancellationToken);
            response.WriteByte(42);
            var digest = Convert.ToHexString(SHA256.HashData([42]));
            await Wire.WriteAsync(response, _offer with { Kind = "end", Text = digest }, cancellationToken);
            using var stream = new Reply(response.ToArray());
            await exchange(stream, cancellationToken);
        }

        private sealed class Reply(byte[] data) : MemoryStream(data)
        {
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
                => ValueTask.CompletedTask; // Ignore the file request, replay the peer's reply.
        }

        public void Deliver(string sender, Packet packet)
        {
            _offer = packet.Kind == "offer" ? packet : null;
            using var stream = new MemoryStream();
            Wire.WriteAsync(stream, packet, CancellationToken.None).GetAwaiter().GetResult();
            stream.Position = 0;
            Handler!(sender, IPAddress.Loopback, stream, CancellationToken.None).GetAwaiter().GetResult();
        }
    }
}
