using System.Buffers.Binary;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using CIM.Core;
using CIM.Infrastructure;

namespace CIM.Tests;

// Two real ChatNodes and private SQLite profiles. A pair of in-memory pipes
// substitutes for TLS. No listener, discovery socket or user files are used.
public static class ShareTests
{
    public static async Task RunAsync(string directory)
    {
        Check(ShareHandle.LinuxMountId(["pos:\t0", "flags:\t0100000", "mnt_id:\t904", "ino:\t73"]) == 904);
        await Reject(() => Task.FromResult(ShareHandle.LinuxMountId(["pos:\t0", "mnt_id:\tinvalid"])));
        await Reject(() => Task.FromResult(ShareHandle.LinuxMountId(["ino:\t904"])));
        var first = new Network('A');
        var second = new Network('B');
        first.Other = second;
        second.Other = first;
        var profile = Path.Combine(directory, "owner");
        await using var owner = new ChatNode(new ChatStore(profile), first, (_, _, _) => first);
        await using var viewer = new ChatNode(new ChatStore(Path.Combine(directory, "viewer")), second, (_, _, _) => second);
        owner.Start("甲");
        viewer.Start("乙");
        first.Refresh();
        second.Refresh();
        var timeout = TimeSpan.FromSeconds(10);
        Check(owner.SharedDirectory == null && await viewer.GetSharedFolderAsync(first.Id) == null);
        var normal = first.Handler;
        first.Handler = async (_, _, stream, token) => { await Wire.ReadAsync(stream, token); };
        Check(await viewer.GetSharedFolderAsync(first.Id) == null); // An older peer simply closes the connection.
        first.Handler = normal;
        var root = Directory.CreateDirectory(Path.Combine(directory, "共享资料")).FullName;
        var sub = Directory.CreateDirectory(Path.Combine(root, "子目录")).FullName;
        string data = Path.Combine(sub, "数据.bin");
        byte[] content = new byte[2_000_001];
        new Random(31).NextBytes(content);
        await File.WriteAllBytesAsync(data, content);
        for (int i = 0; i < 60; i++) File.WriteAllText(Path.Combine(root, $"{i:D2}.txt"), "测试");
        await File.WriteAllBytesAsync(Path.Combine(root, "空文件.txt"), []);
        await File.WriteAllBytesAsync(Path.Combine(root, ".隐藏"), []);
        await File.WriteAllBytesAsync(Path.Combine(root, "identity.pfx"), []);
        string outside = Path.Combine(directory, "外部.bin");
        await File.WriteAllBytesAsync(outside, [1, 2, 3]);
        var hard = Path.Combine(root, "硬链接.bin");
        if (OperatingSystem.IsWindows()) Check(CreateHardLinkW(hard, outside, 0));
        else Check(link(outside, hard) == 0);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(root, "外部目录"), profile);
            File.CreateSymbolicLink(Path.Combine(root, "外部文件"), data);
        }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is UnauthorizedAccessException or IOException)
        {
            // Windows can require special privileges for symlink creation.
        }
        foreach (var unsafeRoot in new[] { Path.GetPathRoot(root)!, directory, profile, owner.ProfileDirectory,
                     Path.Combine(profile, "Files"), Path.Combine(root, "外部目录") })
            await Reject(() => Task.Run(() => owner.StartSharingFolder(unsafeRoot)));
        Check(owner.SharedDirectory == null);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewer.ShareChanged += id => { if (id == first.Id) changed.TrySetResult(); };
        owner.StartSharingFolder(root);
        await changed.Task.WaitAsync(timeout);
        var folder = await viewer.GetSharedFolderAsync(first.Id) ?? throw new Exception("共享状态未更新");
        Check(folder.Name == "共享资料" && folder == await owner.GetSharedFolderAsync(owner.Id));
        var page = await viewer.BrowseShareAsync(first.Id, folder);
        Check(page.NextOffset.HasValue && page.Entries.Count == 48);
        var rest = await viewer.BrowseShareAsync(first.Id, folder, offset: page.NextOffset!.Value);
        var listed = page.Entries.Concat(rest.Entries).ToArray();
        Check(rest.NextOffset == null && listed.Length == 62 && listed.Select(x => x.Name).Distinct().Count() == 62);
        Check(listed[0] is { IsDirectory: true, RelativePath: "子目录" });
        Check(listed.All(x => !x.Name.Contains("链接") && !x.Name.Contains("外部") && !x.Name.StartsWith('.')));
        var nested = await viewer.BrowseShareAsync(first.Id, folder, listed[0].RelativePath);
        var entry = nested.Entries.Single();
        Check(entry.RelativePath == "子目录/数据.bin" && !entry.IsDirectory && entry.Size == content.Length);
        Check((await owner.BrowseShareAsync(owner.Id, folder, "子目录")).Entries.Single() == entry);
        Check(second.Bytes < 100_000); // Listing never copied the two-megabyte file.
        foreach (string path in new[] { "..", "../owner", "子目录/../..", "/etc", @"C:\", @"\\host\share",
                     @"子目录\..", "子目录//x", "a:b", ".隐藏", "外部目录", "x/.", "NUL", "CON.txt", "a/" })
        {
            await Reject(() => viewer.BrowseShareAsync(owner.Id, folder, path));
            var malicious = JsonSerializer.Serialize(new { folder.Id, Path = path });
            var response = await second.RequestAsync("share-list", malicious);
            Check(response.Kind == "invalid" && response.Text == "");
        }
        Check((await second.RequestAsync("share-write", "")).Kind == "invalid");
        await Reject(() => viewer.OpenSharedFileAsync(first.Id, folder,
            new ShareEntry("硬链接.bin", "硬链接.bin", false, 3, File.GetLastWriteTimeUtc(outside))));
        await Reject(() => viewer.OpenSharedFileAsync(first.Id, folder, entry with { Size = 7 }));
        var replaced = listed.First(e => e.Name == "00.txt");
        File.AppendAllText(Path.Combine(root, replaced.Name), "内容变化");
        await Reject(() => viewer.OpenSharedFileAsync(first.Id, folder, replaced));
        await File.WriteAllTextAsync(Path.Combine(sub, "新文件.txt"), "刚刚加入");
        Check((await viewer.BrowseShareAsync(first.Id, folder, "子目录")).Entries.Count == 2);

        // A filtered hard link after a full page must not produce an empty last page.
        var last = Directory.CreateDirectory(Path.Combine(root, "末页")).FullName;
        for (int i = 0; i < 48; i++) File.WriteAllText(Path.Combine(last, $"{i:D2}.txt"), "");
        var lastLink = Path.Combine(last, "跳过.bin");
        if (OperatingSystem.IsWindows()) Check(CreateHardLinkW(lastLink, outside, 0));
        else Check(link(outside, lastLink) == 0);
        var lastPage = await viewer.BrowseShareAsync(first.Id, folder, "末页");
        Check(lastPage.Entries.Count == 48 && lastPage.NextOffset == null);

        await CheckConcurrentReadersAsync(owner, viewer, folder, entry, content);
        await CheckLargeFileAsync(first, viewer, folder, entry);

        await using var reader = await viewer.OpenSharedFileAsync(first.Id, folder, entry);
        Check(owner.HasActiveFileTransfers);
        Check(reader.CanSeek && reader.CanRead && !reader.CanWrite && reader.Length == content.Length);
        int before = second.Bytes;
        byte[] small = new byte[8];
        for (int i = 0; i < 12; i++)
        {
            Check(reader.Read(small, 0, small.Length) == 8);
            Check(small.AsSpan().SequenceEqual(content.AsSpan(i * 8, 8)));
        }
        Check(second.Bytes - before == 4097); // One small shared buffer and one marker.
        Check(reader.Seek(-8, SeekOrigin.End) == content.Length - 8);
        await reader.ReadExactlyAsync(small);
        Check(small.SequenceEqual(content[^8..]) && reader.ReadByte() == -1);
        Check(reader.Seek(-8, SeekOrigin.Current) == content.Length - 8);
        await Reject(() => Task.Run(() => reader.Seek(-1, SeekOrigin.Begin)));
        await Reject(() => Task.Run(() => reader.WriteByte(0)));
        await using var local = await owner.OpenSharedFileAsync(owner.Id, folder, entry);
        local.Position = 10_000;
        await local.ReadExactlyAsync(small);
        Check(small.SequenceEqual(content[10_000..10_008]));
        string target = Path.Combine(directory, "另存.bin");
        second.RangeBatches.Clear();
        await viewer.DownloadSharedFileAsync(first.Id, folder, entry, target);
        Check(!viewer.HasActiveFileTransfers && (await File.ReadAllBytesAsync(target)).SequenceEqual(content));
        Check(second.RangeBatches.Sum() == 8 && second.RangeBatches.Count < 8 &&
            second.RangeBatches.All(count => count is >= 1 and <= 4));
        await using (var sink = new MemoryStream())
        {
            await viewer.CopySharedFileToAsync(first.Id, folder, entry, sink);
            Check(sink.CanWrite && sink.ToArray().SequenceEqual(content) && !viewer.HasActiveFileTransfers);
            using var cancelledStream = new CancellationTokenSource();
            sink.SetLength(0);
            await Reject(() => viewer.CopySharedFileToAsync(first.Id, folder, entry, sink,
                new AfterData(viewer, cancelledStream.Cancel), cancelledStream.Token));
            Check(sink.CanWrite && cancelledStream.IsCancellationRequested && !viewer.HasActiveFileTransfers);
        }
        await CheckPartialRangesAsync(first, viewer, folder, entry, directory, content);
        await Reject(() => viewer.DownloadSharedFileAsync(first.Id, folder, entry, target));
        await using (var empty = await viewer.OpenSharedFileAsync(first.Id, folder, listed.Single(e => e.Size == 0 && !e.IsDirectory)))
            Check(empty.Length == 0 && empty.ReadByte() == -1);
        using var cancel = new CancellationTokenSource();
        var cancelled = Path.Combine(directory, "取消.bin");
        await Reject(() => viewer.DownloadSharedFileAsync(first.Id, folder, entry, cancelled,
            new AfterData(viewer, cancel.Cancel), cancel.Token));
        Check(cancel.IsCancellationRequested && !viewer.HasActiveFileTransfers &&
            !File.Exists(cancelled) && !Directory.EnumerateFiles(directory, "*.part").Any());
        using var playback = new CancellationTokenSource();
        await using (var preview = await viewer.OpenSharedFileAsync(first.Id, folder, entry, playback.Token))
        {
            await preview.ReadExactlyAsync(small);
            playback.Cancel();
            Check(!preview.CanRead);
            await Reject(() => preview.ReadAsync(small).AsTask());
        }
        // A remote stop during a pipelined save must invalidate the previews and discard the partial copy.
        await Reject(() => viewer.DownloadSharedFileAsync(first.Id, folder, entry, cancelled,
            new AfterData(viewer, owner.StopSharingFolder)));
        Check(!viewer.HasActiveFileTransfers && !File.Exists(cancelled) && !Directory.EnumerateFiles(directory, "*.part").Any());
        await UntilAsync(() => !reader.CanRead && !owner.HasActiveFileTransfers).WaitAsync(timeout);
        Check(!local.CanRead && await viewer.GetSharedFolderAsync(first.Id) == null);
        await Reject(() => reader.ReadAsync(small).AsTask());
        await Reject(() => local.ReadAsync(small).AsTask());
        owner.StartSharingFolder(root);
        var restarted = await viewer.GetSharedFolderAsync(first.Id);
        Check(restarted != null && folder != restarted);
        await Reject(() => viewer.BrowseShareAsync(first.Id, folder));
        await Reject(() => viewer.OpenSharedFileAsync(first.Id, folder, entry));
        // Directory replacement must not silently publish a new tree under an old ID.
        var replacement = Path.Combine(root, "替换");
        Directory.CreateDirectory(replacement);
        owner.StartSharingFolder(replacement);
        var previous = await viewer.GetSharedFolderAsync(first.Id);
        Directory.Move(replacement, Path.Combine(root, "替换前"));
        Directory.CreateDirectory(replacement);
        await Reject(() => viewer.BrowseShareAsync(first.Id, previous!));
        owner.StopSharingFolder();
        Check(viewer.History.Messages(owner.Id).Count == 0 && owner.History.Messages(viewer.Id).Count == 0);
        Console.WriteLine("通过  只读目录、分页、链接和越界限制、按需范围读取、另存、取消及关闭失效");
    }

    private static async Task CheckPartialRangesAsync(Network host, ChatNode viewer, SharedFolder folder,
        ShareEntry entry, string directory, byte[] content)
    {
        // A sub-MiB copy uses smaller buffers than a range. A legacy sender reads one
        // 12-byte request at a time and may fragment the marker and payload arbitrarily.
        const int block = SharedReadStream.MaxRange, length = block + 17;
        var original = host.Handler;
        try
        {
            foreach (var mode in new[] { "正常", "标记错误", "中途断开" })
            {
                var received = new List<(long Offset, int Size)>();
                host.Handler = async (_, _, stream, token) =>
                {
                    var open = await Wire.ReadAsync(stream, token);
                    await Wire.WriteAsync(stream, open with { Kind = "share-opened", Size = length }, token);
                    var header = new byte[12];
                    for (int i = 0; i < 2; i++)
                    {
                        await stream.ReadExactlyAsync(header, token);
                        received.Add((BinaryPrimitives.ReadInt64BigEndian(header),
                            BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8))));
                        await stream.WriteAsync(new byte[] { i == 1 && mode == "标记错误" ? (byte)0 : (byte)1 }, token);
                        int size = i == 0 ? block : mode == "中途断开" ? 16 : 17;
                        await stream.WriteAsync(content.AsMemory(i * block, 9), token);
                        await stream.WriteAsync(content.AsMemory(i * block + 9, size - 9), token);
                    }
                };
                var path = Path.Combine(directory, mode + ".bin");
                Task Save() => viewer.DownloadSharedFileAsync(host.Id, folder, entry with { Size = length }, path);
                if (mode == "正常")
                {
                    await Save();
                    Check(File.ReadAllBytes(path).AsSpan().SequenceEqual(content.AsSpan(0, length)));
                }
                else
                {
                    await Reject(Save);
                    Check(!File.Exists(path) && !Directory.EnumerateFiles(directory, "*.part").Any());
                }
                Check(!viewer.HasActiveFileTransfers && received.SequenceEqual([(0L, block), ((long)block, 17)]));
            }
        }
        finally { host.Handler = original; }
    }

    private static async Task CheckConcurrentReadersAsync(ChatNode owner, ChatNode viewer, SharedFolder folder,
        ShareEntry entry, byte[] expected)
    {
        Check(!owner.HasActiveFileTransfers);
        var readers = await Task.WhenAll(Enumerable.Range(0, 6)
            .Select(_ => viewer.OpenSharedFileAsync(owner.Id, folder, entry)));
        try
        {
            Check(owner.HasActiveFileTransfers);
            await Task.WhenAll(readers.Select(async (reader, i) =>
            {
                int offset = i * 250_000;
                reader.Position = offset;
                var bytes = new byte[64 * 1024];
                await reader.ReadExactlyAsync(bytes);
                Check(bytes.AsSpan().SequenceEqual(expected.AsSpan(offset, bytes.Length)));
            }));
            // Even six paused previews leave the directory accessible.
            Check((await viewer.BrowseShareAsync(owner.Id, folder, "子目录")).Entries.Contains(entry));
            await Reject(() => viewer.OpenSharedFileAsync(owner.Id, folder, entry));
            for (int i = 0; i < readers.Length - 1; i++) await readers[i].DisposeAsync();
            Check(owner.HasActiveFileTransfers);
        }
        finally { foreach (var reader in readers) await reader.DisposeAsync(); }
        Check(!owner.HasActiveFileTransfers);
        await Reject(() => viewer.OpenSharedFileAsync(owner.Id, folder, entry with { Size = 0 }));
        Check(!owner.HasActiveFileTransfers);
    }

    private static async Task CheckLargeFileAsync(Network host, ChatNode viewer, SharedFolder folder, ShareEntry entry)
    {
        // Exercise a 64-bit range offset without reserving multiple GiB on disk.
        const long length = 5L * 1024 * 1024 * 1024 + 97;
        var handler = host.Handler;
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int ranges = 0;
        host.Handler = async (_, _, stream, token) =>
        {
            var open = await Wire.ReadAsync(stream, token);
            await Wire.WriteAsync(stream, open with { Kind = "share-opened", Size = length }, token);
            var header = new byte[12];
            await stream.ReadExactlyAsync(header, token);
            Interlocked.Increment(ref ranges);
            Check(BinaryPrimitives.ReadInt64BigEndian(header) == length - 8);
            Check(BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8)) == 8);
            await stream.WriteAsync(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }, token);
            await stream.ReadExactlyAsync(header, token);
            blocked.TrySetResult();
            Check(await stream.ReadAsync(header, token) == 0); // Withhold the second reply until cancelled.
        };
        try
        {
            await using var source = await viewer.OpenSharedFileAsync(host.Id, folder, entry with { Size = length });
            Check(ranges == 0 && source.Seek(-8, SeekOrigin.End) == length - 8);
            byte[] data = new byte[8];
            await source.ReadExactlyAsync(data);
            Check(ranges == 1 && data[0] == 2 && data[7] == 9);
            source.Position = 0;
            using var cancel = new CancellationTokenSource();
            var pending = source.ReadAsync(data, cancel.Token).AsTask();
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            await Reject(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
            Check(!source.CanRead);
        }
        finally { host.Handler = handler; }
    }

    private static async Task UntilAsync(Func<bool> ready)
    {
        while (!ready()) await Task.Delay(10);
    }

    private sealed class AfterData(ChatNode viewer, Action action) : IProgress<int>
    {
        public void Report(int value)
        {
            Check(viewer.HasActiveFileTransfers);
            if (value > 0) action();
        }
    }

    private static async Task Reject(Func<Task> operation, [CallerArgumentExpression(nameof(operation))] string? detail = null)
    {
        try { await operation(); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or NotSupportedException) { return; }
        throw new InvalidOperationException(detail);
    }

    private static void Check(bool value, [CallerArgumentExpression(nameof(value))] string? detail = null)
    {
        if (!value) throw new InvalidOperationException(detail);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateHardLinkW(string linkName, string fileName, nint reserved);
    [DllImport("libc")] private static extern int link(string path, string newPath);

    private sealed class Network(char id) : IPeerTransport, IPeerDiscovery
    {
        public Network Other { get; set; } = null!;
        public int Bytes;
        public readonly List<int> RangeBatches = [];
        public string Id { get; } = new(id, 64);
        public int Port => 2345;
        private Peer Peer => new(Id, "模拟设备", IPAddress.Loopback, Port);
        public Func<string, IPAddress, Stream, CancellationToken, Task>? Handler { get; set; }
        public event Action<Peer>? Seen;
        public event Action<string>? Left { add { } remove { } }
        public event Action<string>? Warning { add { } remove { } }
        public void Start() { }
        public void Rename(string name) { }
        public void Refresh() => Seen?.Invoke(Other.Peer);
        public void ObserveAuthenticated(Peer peer) { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public async Task<Packet> RequestAsync(string kind, string text)
        {
            Packet? reply = null;
            await ConnectAsync(Other.Peer, async (stream, token) =>
            {
                await Wire.WriteAsync(stream, new Packet(kind, Guid.NewGuid().ToString("N"), Peer.Name, Port, Text: text), token);
                reply = await Wire.ReadAsync(stream, token);
            });
            return reply!;
        }

        public async Task ConnectAsync(Peer peer, Func<Stream, CancellationToken, Task> exchange,
            CancellationToken cancellationToken = default)
        {
            Check(peer.Id == Other.Id);
            var a = Channel.CreateUnbounded<byte[]>();
            var b = Channel.CreateUnbounded<byte[]>();
            var client = new Pipe(a.Reader, b.Writer, requests: this);
            var server = new Pipe(b.Reader, a.Writer, this);
            async Task Serve()
            {
                try { await Other.Handler!(Id, IPAddress.Loopback, server, default); }
                finally { a.Writer.TryComplete(); }
            }
            var serving = Serve();
            try { await exchange(client, cancellationToken); }
            finally { b.Writer.TryComplete(); await serving; }
        }
    }

    private sealed class Pipe(ChannelReader<byte[]> incoming, ChannelWriter<byte[]> outgoing,
        Network? owner = null, Network? requests = null) : Stream
    {
        private Memory<byte> _pending;
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            if (owner != null) Interlocked.Add(ref owner.Bytes, buffer.Length);
            if (requests != null && buffer.Length is >= 12 and <= 48 && buffer.Length % 12 == 0)
                lock (requests.RangeBatches) requests.RangeBatches.Add(buffer.Length / 12);
            return outgoing.WriteAsync(buffer.ToArray(), token);
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (_pending.IsEmpty)
            {
                if (!await incoming.WaitToReadAsync(token).ConfigureAwait(false)) return 0;
                _pending = await incoming.ReadAsync(token).ConfigureAwait(false);
            }
            int n = Math.Min(_pending.Length, buffer.Length);
            _pending[..n].CopyTo(buffer);
            _pending = _pending[n..];
            return n;
        }
    }
}
