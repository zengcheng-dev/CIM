using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using CIM.Core;

namespace CIM.Tests;

// Synthetic NAL headers for protocol tests only. No encoder, decoder or real devices.
public static class HevcTransportTests
{
    private static readonly string A = new('A', 64), B = new('B', 64);
    private static readonly byte[] Jpeg = Convert.FromBase64String(MeetingTests.BlackPixel);
    private static readonly byte[] Key = [
        0, 0, 0, 1, 64, 1, 12, 3, 0, 0, 1, 66, 1, 7, 0, 0, 0, 1, 68, 1, 2,
        0, 0, 1, 38, 1, 0x80, 1, 0, 0, 1, 38, 1, 0x40, 2];
    private static readonly byte[] Delta = [0, 0, 1, 2, 1, 0x80, 123];

    private static byte[] Frame(uint seq, bool key = false, int width = 1920) =>
        ScreenHevc.Pack(key ? Key : Delta, width, 1080, seq, key);

    public static async Task RunAsync(string directory)
    {
        CheckPackets();
        CheckQueue();
        await CheckPacingAsync();
        await CheckReceiveAsync();
        await CheckLossAsync();
        await CheckNegotiationAsync(directory);
        Console.WriteLine("通过  HEVC 双端协商、关键帧、顺序与依赖、UDP 丢包恢复及 JPEG 回落");
    }

    private static async Task CheckPacingAsync()
    {
        var link = new MeetingLink(A, B, false);
        link.EnableHevc();
        var payload = new byte[ScreenProfile.MaxFrameBytes - ScreenHevc.HeaderSize];
        Key.CopyTo(payload, 0);
        payload.AsSpan(Key.Length).Fill(42);
        var large = ScreenHevc.Pack(payload, 3840, 2160, 10, true);
        link.Enqueue(new(MeetingOp.Screen, A, large));
        Check(link.TryDequeue(out _)); // Spend the initial byte credit.
        link.Enqueue(new(MeetingOp.Screen, A, large));
        var next = ScreenHevc.Pack(Delta, 3840, 2160, 11, false);
        link.Enqueue(new(MeetingOp.Screen, A, next));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        foreach (var expected in new[] { large, next })
        {
            MeetingFrame queued;
            while (!link.TryDequeue(out queued)) await Task.Delay(4, stop.Token);
            Check(ReferenceEquals(queued.Data, expected));
        }
    }

    private static void CheckPackets()
    {
        var packed = Frame(0, true);
        Check(ScreenHevc.TryRead(packed, out int width, out int height, out uint seq, out bool key) &&
              key && seq == 0 && width == 1920 && height == 1080 &&
              packed.AsSpan(ScreenHevc.HeaderSize).SequenceEqual(Key));
        bool Valid(byte[] bytes) => ScreenHevc.TryRead(bytes, out _, out _, out _, out _);
        Check(!Valid([]) && !Valid(Jpeg) && !Valid(packed[..^1]));
        foreach (int index in new[] { 0, 4, 6, 12, 15, ScreenHevc.HeaderSize })
        {
            var bad = packed.ToArray();
            bad[index] ^= 128;
            Check(!Valid(bad));
        }
        var huge = new byte[ScreenProfile.MaxFrameBytes - ScreenHevc.HeaderSize];
        Key.CopyTo(huge, 0);
        huge.AsSpan(Key.Length).Fill(55);
        Check(Valid(ScreenHevc.Pack(huge, 3840, 2160, uint.MaxValue, true)));
        Reject(() => ScreenHevc.Pack([.. huge, 1], 3840, 2160, 0, true));
        Reject(() => ScreenHevc.Pack(Key, 4096, 4096, 0, true));
        Reject(() => ScreenHevc.Pack(Key, 0, 1080, 0, true));
        Reject(() => ScreenHevc.Pack(Key, 1920, 1080, 0, false));
        foreach (var invalid in new byte[][] { [], Key[8..], Key[..21], Delta, [.. Key, .. Key],
            [.. Key, 0, 0, 1], [.. Key, 0, 0, 1, 70, 0, 0x80] })
            Reject(() => ScreenHevc.Pack(invalid, 1920, 1080, 0, true));
        static void Reject(Action action)
        {
            try { action(); throw new Exception("不应接受无效的 HEVC 数据。"); }
            catch (InvalidDataException) { }
        }
    }

    private static void CheckQueue()
    {
        var link = new MeetingLink(A, B, false);
        void Send(byte[] data) => link.Enqueue(new(MeetingOp.Screen, A, data));
        void Expect(byte[] data) => Check(link.TryDequeue(out var f) && f.Data.SequenceEqual(data));
        Send(Frame(0, true));
        Check(!link.TryDequeue(out _) && !link.ScreenTarget.AllowHevc);
        link.EnableHevc();
        link.EnableScreenStrips();
        int initial = link.ScreenTarget.HevcRefresh;
        Check(link.ScreenTarget.AllowHevc && ReferenceEquals(link.ScreenTarget, link.ScreenTarget));
        Send(Frame(1, true));
        for (uint i = 2; i < 100; i++) Send(Frame(i));
        Expect(Frame(1, true));
        for (uint i = 2; i <= 5; i++) Expect(Frame(i));
        Check(!link.TryDequeue(out _) && link.ScreenTarget.HevcRefresh == initial + 1);
        Send(Frame(uint.MaxValue, true));
        Send(Frame(0));
        Expect(Frame(uint.MaxValue, true));
        Expect(Frame(0));
        Send(Frame(1, width: 1280));
        Check(!link.TryDequeue(out _) && link.ScreenTarget.HevcRefresh == initial + 2);
        Send(Frame(80, true));
        Send(Jpeg);
        Expect(Frame(80, true));
        Expect(Jpeg);
        Send(Frame(81));
        Check(!link.TryDequeue(out _) && link.ScreenTarget.HevcRefresh == initial + 3);
        Send(Frame(90, true));
        Send(Frame(91));
        link.ResetScreen();
        Send(Frame(92));
        Check(!link.TryDequeue(out _));
        link.RejectHevc(false);
        Send(Frame(0, true));
        Send(Jpeg);
        Expect(Jpeg);
        Check(!link.ScreenTarget.AllowHevc);
    }

    private static async Task CheckReceiveAsync()
    {
        // Feed the reader directly to bypass the normal sender's continuity checks.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var token = timeout.Token;
        using var sockets = await ConnectAsync(token);
        var reader = new MeetingLink(B, A, true);
        reader.EnableHevc();
        reader.EnableScreenStrips();
        var seen = new ConcurrentQueue<byte[]>();
        var running = reader.RunAsync(sockets.Reader.GetStream(), f => seen.Enqueue(f.Data), token, token, true);
        try
        {
            var stream = sockets.Writer.GetStream();
            long ticket = 0;
            async Task Feed(byte[] data, int flags, bool reject = false)
            {
                await new MeetingFrame(MeetingOp.Screen, A, data).WriteAsync(stream, new byte[37], token);
                var frame = await MeetingFrame.ReadAsync(stream, new byte[37], B, false, token);
                if (reject)
                {
                    Check(frame.Op == MeetingOp.HevcOff);
                    frame = await MeetingFrame.ReadAsync(stream, new byte[37], B, false, token);
                }
                Check(frame.Op == MeetingOp.ScreenAck && BinaryPrimitives.ReadInt64BigEndian(frame.Data) == ++ticket &&
                    frame.Data[8] == flags);
            }
            await Feed(Frame(5, true), 0);
            await Feed(Frame(7), 64);
            await Feed(Frame(6), 0);
            await Feed(Frame(8), 0);
            Check(seen.Count == 1);
            await Feed(Frame(9, true), 0);
            await Feed(Frame(10), 0);
            await Feed(Jpeg, 0);
            await Feed(Frame(11), 64);
            Check(seen.Count == 4);
            await Feed(Frame(12, true)[..^1], 0, reject: true);
            await Feed(Frame(13, true), 0);
            await Feed(Jpeg, 0);
            Check(seen.Count == 5 && !reader.ScreenTarget.AllowHevc);
        }
        finally { await StopAsync(timeout, running); }
    }

    private static async Task CheckLossAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        using var sockets = await ConnectAsync(token);
        using var tx = ScreenChannel.Open(IPAddress.Loopback)!;
        using var rx = ScreenChannel.Open(IPAddress.Loopback)!;
        using var relay = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)relay.Client.LocalEndPoint!).Port;
        Check(tx.Connect(port, rx.ReceiveKey) && rx.Connect(port, tx.ReceiveKey));
        var writer = new MeetingLink(A, B, false);
        var reader = new MeetingLink(B, A, true);
        writer.EnableHevc();
        reader.EnableHevc();
        var seen = new ConcurrentQueue<byte[]>();
        bool lose = true;
        int dropped = 0;
        var running = Task.WhenAll(RelayAsync(),
            writer.RunAsync(sockets.Writer.GetStream(), _ => { }, token, token, true, channel: tx),
            reader.RunAsync(sockets.Reader.GetStream(), f => seen.Enqueue(f.Data), token, token, true, channel: rx));
        void Send(byte[] data) => writer.Enqueue(new(MeetingOp.Screen, A, data));
        try
        {
            await Until(() => tx.Ready && rx.Ready, token);
            Send(Frame(0, true));
            await Until(() => seen.Count == 1, token);
            Check(reader.Route == "TCP");
            Send(Frame(1));
            await Until(() => writer.ScreenTarget.HevcRefresh > 0, token);
            Check(Volatile.Read(ref dropped) > 0 && seen.Count == 1);
            Volatile.Write(ref lose, false);
            Send(Frame(2));
            Send(Frame(3, true));
            Send(Frame(4));
            await Until(() => seen.Count >= 3, token);
            Check(seen.Count == 3 && reader.Route == "UDP" && seen.Last().SequenceEqual(Frame(4)));
        }
        finally { await StopAsync(timeout, running); }

        async Task RelayAsync()
        {
            while (true)
            {
                var packet = await relay.ReceiveAsync(token);
                if (packet.Buffer.Length != 32 && Volatile.Read(ref lose)) Interlocked.Increment(ref dropped);
                else await relay.SendAsync(packet.Buffer, new IPEndPoint(IPAddress.Loopback,
                    packet.RemoteEndPoint.Port == tx.Port ? rx.Port : tx.Port), token);
            }
        }
    }

    private static async Task CheckNegotiationAsync(string directory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(24));
        var token = timeout.Token;
        var a = new LocalPeers();
        var b = new LocalPeers();
        ChatNode Create(string name, LocalPeers peers)
        {
            var path = Path.Combine(directory, name);
            return new(new ChatStore(path), new Transport(path), (_, _, _) => peers);
        }
        await using var alice = Create("viewer", a);
        await using var bob = Create("presenter", b);
        Check(!alice.EnableHevc && !bob.EnableHevc);
        alice.Start("甲");
        bob.Start("乙");
        a.Add(bob);
        b.Add(alice);
        await alice.ChangeFriendshipAsync(bob.Id, true, token);
        await bob.ChangeFriendshipAsync(alice.Id, true, token);
        var group = await alice.CreateGroupAsync("组", [bob.Id], token);
        foreach (var (host, guest, room) in new[] { (false, true, bob.Id), (true, false, bob.Id),
            (true, true, group.Id), (true, true, bob.Id) })
        {
            alice.EnableHevc = host;
            bob.EnableHevc = guest;
            await Call(await alice.StartMeetingAsync(room), host && guest && room == bob.Id);
        }
        if (OperatingSystem.IsWindows()) await Call(await alice.StartAssistanceAsync(bob.Id), true);

        async Task Call(MeetingSession viewer, bool negotiated)
        {
            await Until(() => bob.Meetings.Any(i => i.Id == viewer.Id), token);
            var presenter = await bob.JoinMeetingAsync(bob.Meetings.Single(i => i.Id == viewer.Id), token);
            var seen = new ConcurrentQueue<byte[]>();
            viewer.ScreenReceived += (_, frame) => seen.Enqueue(frame);
            presenter.StartSharing();
            await Until(() => presenter.PresenterId == bob.Id, token);
            Check(presenter.ScreenTarget.AllowHevc == negotiated);
            presenter.SendScreen(Frame(0, true));
            if (negotiated)
            {
                presenter.SendCapturedScreen(Frame(1));
                presenter.SendScreen(Frame(2));
                await Until(() => seen.Count == 3, token);
                Check(seen.Last().SequenceEqual(Frame(2)) && viewer.ControlId == null);
                int refresh = presenter.ScreenTarget.HevcRefresh;
                for (int i = 0; i < 20; ++i) viewer.RequestHevcRefresh();
                await Until(() => presenter.ScreenTarget.HevcRefresh == refresh + 1, token);
                presenter.SendCapturedScreen(Frame(3));
                presenter.SendCapturedScreen(Frame(4, true));
                await Until(() => seen.Count >= 4, token);
                Check(seen.Count == 4 && seen.Last().SequenceEqual(Frame(4, true)));
                // A second resume after the key is a new decoder discontinuity,
                // even if it falls inside the first request's flood-control window.
                for (int i = 0; i < 20; ++i) viewer.RequestHevcRefresh();
                presenter.SendCapturedScreen(Frame(5));
                await Until(() => presenter.ScreenTarget.HevcRefresh == refresh + 2, token);
                presenter.SendCapturedScreen(Frame(6, true));
                presenter.SendCapturedScreen(Frame(7));
                await Until(() => seen.Count >= 6, token);
                Check(seen.Count == 6 && seen.Last().SequenceEqual(Frame(7)) &&
                    presenter.ScreenTarget.HevcRefresh == refresh + 2);
                if (!viewer.IsAssistance)
                {
                    // The ordered board event is a barrier. An independent
                    // picture sent after the request satisfies a deferred retry.
                    viewer.RequestHevcRefresh();
                    viewer.Draw(new BoardStroke("#123456", 2, [new(.2, .4)]));
                    await Until(() => presenter.Strokes.Count == 1, token);
                    presenter.SendCapturedScreen(Frame(8, true));
                    await Until(() => seen.Count == 7, token);
                    int afterKey = presenter.ScreenTarget.HevcRefresh;
                    await Task.Delay(300, token);
                    Check(presenter.ScreenTarget.HevcRefresh == afterKey);
                }
                viewer.RejectHevc();
                await Until(() => !presenter.ScreenTarget.AllowHevc, token);
                presenter.SendScreen(Frame(3, true));
            }
            await Task.Delay(80, token);
            presenter.SendScreen(Jpeg);
            await Until(() => seen.Any(x => x.SequenceEqual(Jpeg)), token);
            int expected = !negotiated ? 1 : viewer.IsAssistance ? 7 : 8;
            Check(seen.Count == expected && !viewer.IsClosed && !presenter.IsClosed);
            viewer.Leave();
            await Until(() => presenter.IsClosed && bob.Meetings.Count == 0, token);
        }
    }

    private sealed class Sockets(TcpClient writer, TcpClient reader) : IDisposable
    {
        internal TcpClient Writer => writer;
        internal TcpClient Reader => reader;
        public void Dispose() { reader.Dispose(); writer.Dispose(); }
    }

    private static async Task<Sockets> ConnectAsync(CancellationToken token)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync((IPEndPoint)server.LocalEndpoint, token);
        var connected = await server.AcceptTcpClientAsync(token);
        connected.NoDelay = true;
        return new Sockets(client, connected);
    }

    private static async Task StopAsync(CancellationTokenSource stop, Task running)
    {
        await stop.CancelAsync();
        try { await running; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private static async Task Until(Func<bool> done, CancellationToken token,
        [CallerArgumentExpression(nameof(done))] string? text = null)
    {
        while (!done())
        {
            if (token.IsCancellationRequested) throw new TimeoutException(text);
            await Task.Delay(10);
        }
    }

    private sealed class LocalPeers : IPeerDiscovery
    {
        public event Action<Peer>? Seen;
        public event Action<string>? Left { add { } remove { } }
        public event Action<string>? Warning { add { } remove { } }
        public void Add(ChatNode node) => ObserveAuthenticated(new(node.Id, node.Name, IPAddress.Loopback, node.Port));
        public void ObserveAuthenticated(Peer peer) => Seen?.Invoke(peer);
        public void Start() { }
        public void Rename(string name) { }
        public void Refresh() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static void Check(bool result, [CallerArgumentExpression(nameof(result))] string? text = null)
    {
        if (!result) throw new InvalidOperationException(text);
    }
}
