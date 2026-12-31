using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using CIM.Core;

namespace CIM.Tests;

public static class AutoReceiveTests
{
    public static async Task RunAsync(string directory)
    {
        await VerifyCopyAsync();
        int port;
        using (var probe = new UdpClient(0)) port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        var profile = Path.Combine(directory, "receiver");
        var network = new ControlledDownloads(new Transport(profile));
        var store = new ChatStore(profile);
        await using var receiver = new ChatNode(store, network,
            (id, name, tcp) => new Discovery(id, name, tcp, port));
        var host = Path.Combine(directory, "sender");
        var uploads = new Transport(host);
        await using var sender = new ChatNode(new ChatStore(host), uploads,
            (id, name, tcp) => new Discovery(id, name, tcp, port));
        sender.Start("发送者");
        receiver.Start("接收者");
        await ChatTests.WaitForPeersAsync(sender, receiver);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var results = Channel.CreateUnbounded<FileReceiveUpdate>();
        var events = new ConcurrentQueue<FileReceiveUpdate>();
        void Observe(FileReceiveUpdate update)
        {
            events.Enqueue(update);
            if (update.State is FileReceiveState.Saved or FileReceiveState.Cancelled or FileReceiveState.Failed
                or FileReceiveState.Waiting)
                results.Writer.TryWrite(update);
        }
        receiver.FileReceiveChanged += Observe;
        var path = Path.Combine(directory, "共享材料.bin");
        var content = new byte[1024 * 1024 + 15_193]; // Multiple large blocks and a short tail over TLS.
        new Random(73).NextBytes(content);
        await File.WriteAllBytesAsync(path, content);
        async Task<ChatMessage> Offer(string room)
        {
            Check(await sender.SendFileAsync(room, path, timeout.Token) == 1);
            return receiver.History.Messages(room == receiver.Id ? sender.Id : room).Last();
        }
        async Task<FileReceiveUpdate> Result(ChatMessage message, FileReceiveState expected)
        {
            var update = await results.Reader.ReadAsync(timeout.Token);
            Check(update.Message.Id == message.Id && update.State == expected);
            return update;
        }

        // Upgrading or enabling the feature must not fetch pre-existing invitations.
        var old = await Offer(receiver.Id);
        Check(events.IsEmpty && old.LocalPath == null);
        // An upload interrupted by a broken socket must release the upgrade guard.
        using (var stream = new InterruptedUpload(sender))
        {
            await Wire.WriteAsync(stream, new Packet("get", old.Id, receiver.Name, receiver.Port), timeout.Token);
            stream.Position = 0;
            stream.Interrupt = true;
            try
            {
                await uploads.Handler!(receiver.Id, IPAddress.Loopback, stream, timeout.Token);
                throw new InvalidOperationException("Expected an interrupted upload.");
            }
            catch (IOException) { }
            Check(!sender.HasActiveFileTransfers);
        }
        receiver.EnableAutoReceive();
        receiver.EnableAutoReceive();
        // Simulate an impossible space requirement without allocating or writing a large file.
        var oversized = old with { Id = Guid.NewGuid().ToString("N"), Size = long.MaxValue };
        Check(store.Append(oversized, true) && receiver.RetryReceive(oversized));
        var full = await Result(oversized, FileReceiveState.Failed);
        Check(full.Error?.Contains("磁盘空间") == true && network.Count == 0);
        var gate = network.Pause();
        var direct = await Offer(receiver.Id);
        await network.Started.Reader.ReadAsync(timeout.Token);
        Check(receiver.HasActiveReceives && receiver.HasActiveFileTransfers && receiver.IsReceiving(direct));
        Check(!receiver.IsReceiving(old) && !receiver.RetryReceive(direct));
        var joined = receiver.ReceiveFileAsync(direct, token: timeout.Token);

        var lobby = await Offer(ChatNode.Lobby);
        Check(receiver.IsReceiving(lobby) && network.Count == 1);
        Check(receiver.CancelReceive(lobby));
        await Result(lobby, FileReceiveState.Cancelled);
        gate.SetResult();
        var first = await Result(direct, FileReceiveState.Saved);
        var local = await joined;
        Check(first.Message.LocalPath == local && first.Percent == 100);
        Check(File.ReadAllBytes(local).SequenceEqual(content));
        Check(await receiver.ReceiveFileAsync(direct) == local && network.Count == 1);
        Check(!receiver.RetryReceive(direct) && !receiver.HasActiveReceives);
        Check(events.Any(e => e.Message.Id == direct.Id && e.State == FileReceiveState.Receiving &&
            e.Percent is > 0 and < 100 && e.BytesPerSecond > 0));
        Check(events.All(e => e.Message.Id != old.Id));

        network.FailNext = true;
        Check(receiver.RetryReceive(lobby));
        var failure = await Result(lobby, FileReceiveState.Failed);
        Check(!string.IsNullOrEmpty(failure.Error) && !receiver.IsReceiving(lobby));
        Check(receiver.RetryReceive(lobby));
        var second = await Result(lobby, FileReceiveState.Saved);
        Check(second.Message.LocalPath != local && File.ReadAllBytes(second.Message.LocalPath!).SequenceEqual(content));
        Check(network.Count == 3);

        var group = await sender.CreateGroupAsync("文件组", [receiver.Id], timeout.Token);
        var shared = await Offer(group.Id);
        await Result(shared, FileReceiveState.Saved);
        Check(receiver.History.Messages(group.Id).Single().Delivery.State == DeliveryState.Saved);
        Check(receiver.History.Conversations().Single(c => c.Last.Room == group.Id).Unread == 1);

        // Keep the worker busy and fill all 63 waiting slots without making 63 TLS connections.
        network.Pause();
        var interrupted = await Offer(receiver.Id);
        await network.Started.Reader.ReadAsync(timeout.Token);
        var waiting = Enumerable.Range(0, 63)
            .Select(_ => lobby with { Id = Guid.NewGuid().ToString("N"), LocalPath = null }).ToArray();
        foreach (var item in waiting)
            Check(store.Append(item, true) && receiver.RetryReceive(item));
        var overflow = await Offer(ChatNode.Lobby);
        var rejected = await Result(overflow, FileReceiveState.Failed);
        Check(rejected.Error?.Contains("队列已满") == true && !receiver.IsReceiving(overflow));
        Check(receiver.CancelReceive(waiting[0]));
        await Result(waiting[0], FileReceiveState.Cancelled);
        Check(receiver.RetryReceive(overflow));
        receiver.ClearHistory(ChatNode.Lobby);
        foreach (var _ in waiting)
            Check((await results.Reader.ReadAsync(timeout.Token)).State == FileReceiveState.Cancelled);
        Check(!receiver.RetryReceive(overflow));

        // Stop one active download, then exit while another is active and one more waits.
        Check(receiver.CancelReceive(interrupted));
        await Result(interrupted, FileReceiveState.Cancelled);
        var active = await Offer(receiver.Id);
        await network.Started.Reader.ReadAsync(timeout.Token);
        var queued = await Offer(ChatNode.Lobby);
        Check(store.PendingReceives(receiver.Id, 64).Select(x => x.Message.Id).SequenceEqual([active.Id, queued.Id]));
        await receiver.DisposeAsync().AsTask().WaitAsync(timeout.Token);
        Check(!receiver.HasActiveReceives && !receiver.HasActiveFileTransfers);
        Check(!Directory.EnumerateFiles(receiver.FilesDirectory, "*.part", SearchOption.AllDirectories).Any());
        Check(Directory.EnumerateFiles(receiver.FilesDirectory, "*", SearchOption.AllDirectories).Count() == 3);
        while (results.Reader.TryRead(out _)) { }
        File.Delete(local); // The user removed a saved file. Never turn that into a new download.

        // Restart with real TLS, but control discovery so neither timing nor periodic beacons can mask a bug.
        var peer = new Peer(sender.Id, sender.Name, IPAddress.Loopback, sender.Port);
        var other = peer with { Id = new string('A', 64) };
        var discovery = new ControlledDiscovery();
        var restored = new ChatStore(profile);
        var reconnect = new ControlledDownloads(new Transport(profile)) { DisconnectNext = true };
        await using (var node = new ChatNode(restored, reconnect, (_, _, _) => discovery))
        {
            Check(restored.PendingReceives(other.Id, 64).Count == 0);
            Check(restored.PendingReceives(node.Id, 64).Count == 2);
            node.FileReceiveChanged += Observe;
            node.EnableAutoReceive();
            node.EnableAutoReceive();
            node.Start(node.Name);
            Check(node.IsAwaitingReceive(active) && node.IsAwaitingReceive(queued));
            Check(!node.IsAwaitingReceive(old) && !node.IsAwaitingReceive(interrupted));
            Check(!node.IsAwaitingReceive(direct) && !node.RetryReceive(direct));
            discovery.Join(other);
            Check(!node.HasActiveFileTransfers && reconnect.Count == 0);
            discovery.Join(peer);
            await Result(active, FileReceiveState.Waiting);
            var saved = await Result(queued, FileReceiveState.Saved);
            Check(File.ReadAllBytes(saved.Message.LocalPath!).SequenceEqual(content));
            Check(node.IsAwaitingReceive(active) && !node.IsAwaitingReceive(queued));
            Check(restored.PendingReceives(node.Id, 64).Single().Attempts == 1);
            discovery.Join(peer);
            Check(reconnect.Count == 2 && !node.HasActiveReceives);
        }

        // The retry budget survives restarts. An explicit user retry can start a fresh transfer.
        var finalStore = new ChatStore(profile);
        var finalLink = new ControlledDownloads(new Transport(profile)) { DisconnectNext = true };
        var presence = new ControlledDiscovery();
        await using var last = new ChatNode(finalStore, finalLink, (_, _, _) => presence);
        last.FileReceiveChanged += Observe;
        last.Start(last.Name);
        presence.Join(peer);
        Check(!last.HasActiveReceives && finalLink.Count == 0);
        last.EnableAutoReceive();
        await Result(active, FileReceiveState.Failed);
        presence.Rejoin(peer);
        Check(finalLink.Count == 1 && !last.IsAwaitingReceive(active));
        Check(finalStore.PendingReceives(last.Id, 64).Count == 0);
        finalLink.DisconnectNext = true;
        var duplicate = finalLink.Pause();
        Check(last.RetryReceive(active));
        await finalLink.Started.Reader.ReadAsync(timeout.Token);
        presence.Join(peer with { }); // Another authenticated packet, same endpoint.
        presence.Join(peer with { Name = "发送者改名" });
        duplicate.SetResult();
        await Result(active, FileReceiveState.Waiting);
        Check(last.IsAwaitingReceive(active) && finalLink.Count == 2);
        Check(last.CancelReceive(active));
        await Result(active, FileReceiveState.Cancelled);
        presence.Rejoin(peer);
        Check(finalLink.Count == 2 && !last.IsAwaitingReceive(active));
        Check(finalStore.PendingReceives(last.Id, 64).Count == 0);
        finalLink.DisconnectNext = true;
        var genuine = finalLink.Pause();
        Check(last.RetryReceive(active));
        await finalLink.Started.Reader.ReadAsync(timeout.Token);
        presence.Rejoin(peer); // Same Peer instance, but a real disconnect while the old GET is in flight.
        genuine.SetResult();
        await Result(active, FileReceiveState.Waiting);
        var completed = await Result(active, FileReceiveState.Saved);
        Check(File.ReadAllBytes(completed.Message.LocalPath!).SequenceEqual(content));
        Check(finalStore.PendingReceives(last.Id, 64).Count == 0 && finalLink.Count == 4);
        Check(!File.Exists(local) && finalStore.FindMessage(direct.SenderId, direct.Id)?.LocalPath == local);
        finalLink.DisconnectNext = true;
        Check(last.RetryReceive(old)); // Only an explicit request can opt an old invitation into recovery.
        await Result(old, FileReceiveState.Waiting);
        last.ClearHistory(old.Room);
        presence.Rejoin(peer);
        Check(!last.IsAwaitingReceive(old) && !last.HasActiveReceives && finalLink.Count == 5);
        Check(finalStore.PendingReceives(last.Id, 64).Count == 0 && File.Exists(completed.Message.LocalPath));
        Check(!Directory.EnumerateFiles(last.FilesDirectory, "*.part", SearchOption.AllDirectories).Any());
    }

    private static async Task VerifyCopyAsync()
    {
        const int length = 2 * 1024 * 1024 + 17;
        var bytes = new byte[length + 1];
        new Random(19).NextBytes(bytes);
        using var source = new Fragments(bytes);
        using var target = new SlowWrites();
        var digest = await Wire.CopyAsync(source, target, length, null, CancellationToken.None);
        Check(digest.SequenceEqual(SHA256.HashData(bytes.AsSpan(0, length))));
        Check(source.ReadByte() == bytes[^1]); // The next protocol frame must still be readable.
        Check(target.ToArray().AsSpan().SequenceEqual(bytes.AsSpan(0, length)));
        Check(!target.Writing && target.Writes < 20);

        source.Position = 0;
        await ChatTests.ExpectAsync<EndOfStreamException>(() =>
            Wire.CopyAsync(source, target, bytes.Length + 1, null, CancellationToken.None));
        Check(!target.Writing);
        var written = target.Length;
        Check((await Wire.CopyAsync(source, target, 0, null, CancellationToken.None)).SequenceEqual(SHA256.HashData([])));
        Check(written == target.Length);
    }

    // TLS can return less than one record even when the requested buffer is much larger.
    private sealed class Fragments(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 7919)], token);
    }

    private sealed class SlowWrites : MemoryStream
    {
        public int Writes;
        public bool Writing;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            Check(!Writing);
            Writes++;
            Writing = true;
            try
            {
                await Task.Yield();
                await base.WriteAsync(buffer, token);
            }
            finally { Writing = false; }
        }
    }

    private static void Check(bool condition, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition) throw new InvalidOperationException($"Auto-receive assertion failed: {expression}");
    }

    private sealed class InterruptedUpload(ChatNode sender) : MemoryStream
    {
        public bool Interrupt { get; set; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!Interrupt) return base.WriteAsync(buffer, cancellationToken);
            Check(sender.HasActiveFileTransfers);
            throw new IOException("连接中断");
        }
    }

    private sealed class ControlledDiscovery : IPeerDiscovery
    {
        public event Action<Peer>? Seen;
        public event Action<string>? Left;
        public event Action<string>? Warning { add { } remove { } }
        public void Start() { }
        public void Refresh() { }
        public void Rename(string name) { }
        public void ObserveAuthenticated(Peer peer) => Join(peer);
        public void Join(Peer peer) => Seen?.Invoke(peer);
        public void Rejoin(Peer peer)
        {
            Left?.Invoke(peer.Id);
            Join(peer);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // Hold the receiver's outgoing GET requests without affecting discovery, offers or real TLS.
    private sealed class ControlledDownloads(Transport inner) : IPeerTransport
    {
        private TaskCompletionSource? _pause;
        public Channel<bool> Started { get; } = Channel.CreateUnbounded<bool>();
        public bool FailNext { get; set; }
        public bool DisconnectNext { get; set; }
        public int Count;
        public TaskCompletionSource Pause() => _pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Id => inner.Id;
        public int Port => inner.Port;
        public event Action<string>? Warning { add => inner.Warning += value; remove => inner.Warning -= value; }
        public Func<string, IPAddress, Stream, CancellationToken, Task>? Handler
        {
            get => inner.Handler;
            set => inner.Handler = value;
        }
        public void Start() => inner.Start();
        public ValueTask DisposeAsync() => inner.DisposeAsync();
        public async Task ConnectAsync(Peer peer, Func<Stream, CancellationToken, Task> exchange,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Count);
            if (_pause is { Task.IsCompleted: false } pause)
            {
                Started.Writer.TryWrite(true);
                await pause.Task.WaitAsync(cancellationToken);
            }
            if (FailNext)
            {
                FailNext = false;
                throw new IOException("测试连接中断");
            }
            if (DisconnectNext)
            {
                DisconnectNext = false;
                throw new SocketException((int)SocketError.ConnectionReset);
            }
            await inner.ConnectAsync(peer, exchange, cancellationToken);
        }
    }
}
