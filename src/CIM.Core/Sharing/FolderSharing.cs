using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;

namespace CIM.Core;

public sealed partial class ChatNode
{
    // Only relative paths leave the client. A fresh ID invalidates all previously
    // selected rows when the owner stops sharing or chooses another directory.
    private sealed record ShareQuery(string Id, string Path, int Offset = 0, long Size = 0, DateTimeOffset Modified = default);
    private sealed record Item(string Name, bool IsDirectory, long Size, DateTimeOffset Modified);
    private sealed record Page(Item[] Items, int? NextOffset);
    private const int MaxPage = 128 * 1024;
    private const int SharedBytesPerSecond = 96 * 1024 * 1024;
    private readonly Lock _shareLock = new();
    // Bound open handles separately from actual work. Paused videos should not
    // prevent other devices from listing a folder.
    private readonly SemaphoreSlim _openReaders = new(6);
    private readonly SemaphoreSlim _shareSlots = new(6);
    private ShareDirectory? _share;
    private long _nextRead;

    public string? SharedDirectory => Volatile.Read(ref _share)?.Root;
    public event Action<string>? ShareChanged;

    public void StartSharingFolder(string path)
    {
        if (OperatingSystem.IsAndroid())
            throw new PlatformNotSupportedException("Android 版仅支持浏览其他设备共享的文件夹。");
        var next = new ShareDirectory(path, ProfileDirectory);
        lock (_shareLock)
        {
            if (_closing) { next.Close(); throw new ObjectDisposedException(nameof(ChatNode)); }
            Interlocked.Exchange(ref _share, next)?.Close();
        }
        AnnounceShare();
    }

    public void StopSharingFolder()
    {
        lock (_shareLock)
        {
            var previous = Interlocked.Exchange(ref _share, null);
            if (previous == null) return;
            previous.Close();
        }
        if (!_closing) AnnounceShare();
    }

    private void AnnounceShare()
    {
        ShareChanged?.Invoke(Id);
        // A notification carries no directory or enabled flag. Receivers query
        // the current status over TLS so out-of-order notices are harmless.
        _ = Parallel.ForEachAsync(_online.Values, new ParallelOptions { MaxDegreeOfParallelism = 6 },
            async (peer, _) =>
            {
                if (_closing) return;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await ExchangeAsync(peer, NewPacket("share-changed"), timeout.Token).ConfigureAwait(false); }
                catch (Exception) { /* Older clients do not answer this optional operation. */ }
            });
    }

    private ShareDirectory RequireShare(string id)
    {
        var share = Volatile.Read(ref _share);
        return share != null && share.Folder.Id == id && !share.Token.IsCancellationRequested
            ? share : throw ShareHandle.Denied();
    }

    private async Task ReceiveShareAsync(string sender, Packet request, Stream stream, CancellationToken token)
    {
        if (_closing || request.Lobby || request.GroupId != null || request.Group != null) return;
        Packet Reply(string kind) => NewPacket(kind, request.Id);
        if (request.Kind == "share-changed")
        {
            await Wire.WriteAsync(stream, Reply("ok"), token).ConfigureAwait(false);
            ShareChanged?.Invoke(sender);
            return;
        }
        if (request.Kind == "share-status")
        {
            var folder = Volatile.Read(ref _share)?.Folder;
            await Wire.WriteAsync(stream, Reply("share-status") with { Text = JsonSerializer.Serialize(folder) }, token)
                .ConfigureAwait(false);
            return;
        }
        var slots = request.Kind == "share-open" ? _openReaders : _shareSlots;
        if (request.Kind is not ("share-list" or "share-open") ||
            !await slots.WaitAsync(500, token).ConfigureAwait(false))
        {
            await Wire.WriteAsync(stream, Reply("invalid"), token).ConfigureAwait(false);
            return;
        }
        bool started = false;
        try
        {
            var query = JsonSerializer.Deserialize<ShareQuery>(request.Text) ?? throw ShareHandle.Denied();
            var share = RequireShare(query.Id);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, share.Token);
            stop.CancelAfter(TimeSpan.FromSeconds(15));
            ShareDirectory.ValidatePath(query.Path);
            if (request.Kind == "share-list")
            {
                var page = share.Browse(query.Path, query.Offset, stop.Token);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new Page(page.Entries.Select(e =>
                    new Item(e.Name, e.IsDirectory, e.Size, e.Modified)).ToArray(), page.NextOffset));
                if (bytes.Length > MaxPage) throw ShareHandle.Denied();
                started = true;
                await Wire.WriteAsync(stream, Reply("share-list") with { Size = bytes.Length }, stop.Token).ConfigureAwait(false);
                await stream.WriteAsync(bytes, stop.Token).ConfigureAwait(false);
                return;
            }
            using var file = share.OpenFile(new(Path.GetFileName(query.Path), query.Path, false, query.Size, query.Modified));
            using var transfer = new ActiveFileCopy(this);
            started = true;
            await Wire.WriteAsync(stream, Reply("share-opened") with { Size = file.Length }, stop.Token).ConfigureAwait(false);
            await ServeRangesAsync(file, stream, stop).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or OperationCanceledException or ArgumentException)
        {
            if (!started && !token.IsCancellationRequested)
                await Wire.WriteAsync(stream, Reply("invalid"), token).ConfigureAwait(false);
        }
        finally { slots.Release(); }
    }

    private async Task ServeRangesAsync(ShareHandle file, Stream stream, CancellationTokenSource stop)
    {
        var header = new byte[12];
        byte[]? buffer = null;
        try
        {
            while (true)
            {
                stop.CancelAfter(TimeSpan.FromMinutes(2));
                if (await stream.ReadAtLeastAsync(header, header.Length, false, stop.Token).ConfigureAwait(false) != header.Length)
                    return; // A viewer closing its stream is normal.
                stop.CancelAfter(TimeSpan.FromSeconds(15));
                long offset = BinaryPrimitives.ReadInt64BigEndian(header);
                int count = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8));
                if (count is <= 0 or > SharedReadStream.MaxRange || offset < 0 || offset > file.Length - count) return;
                await _shareSlots.WaitAsync(stop.Token).ConfigureAwait(false);
                try
                {
                    // A paused preview may have read only a few KiB of metadata. Grow the
                    // reply buffer on demand instead of reserving a full range for every open file.
                    if (buffer == null || buffer.Length <= count)
                    {
                        var previous = buffer;
                        buffer = ArrayPool<byte>.Shared.Rent(count + 1);
                        if (previous != null) ArrayPool<byte>.Shared.Return(previous, clearArray: true);
                    }
                    buffer[0] = 1;
                    int wait = ReserveShareBytes(count);
                    if (wait > 0) await Task.Delay(wait, stop.Token).ConfigureAwait(false);
                    await file.ReadAsync(offset, buffer.AsMemory(1, count), stop.Token).ConfigureAwait(false);
                    await stream.WriteAsync(buffer.AsMemory(0, count + 1), stop.Token).ConfigureAwait(false);
                }
                finally { _shareSlots.Release(); }
            }
        }
        finally { if (buffer != null) ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private int ReserveShareBytes(int count)
    {
        // A 1 ms delay can actually take 16 ms on Windows. Account for that
        // elapsed time across ranges, but never accumulate credit while idle.
        lock (_shareLock)
        {
            long now = Stopwatch.GetTimestamp();
            if (now - _nextRead > Stopwatch.Frequency / 32) _nextRead = now;
            long debt = _nextRead - now;
            _nextRead += Math.Max(4096, count) * Stopwatch.Frequency / SharedBytesPerSecond;
            return debt <= 0 ? 0 : (int)Math.Ceiling(debt * 1000d / Stopwatch.Frequency);
        }
    }

    public async Task<SharedFolder?> GetSharedFolderAsync(string peerId, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (peerId == Id) return Volatile.Read(ref _share)?.Folder;
        var request = NewPacket("share-status");
        SharedFolder? folder = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await _transport.ConnectAsync(RequirePeer(peerId), async (stream, ct) =>
            {
                await Wire.WriteAsync(stream, request, ct).ConfigureAwait(false);
                var response = await Wire.ReadAsync(stream, ct).ConfigureAwait(false);
                if (response.Id != request.Id || response.Kind != "share-status") return;
                folder = JsonSerializer.Deserialize<SharedFolder>(response.Text);
                if (folder != null && (!Guid.TryParseExact(folder.Id, "N", out _) || !ShareDirectory.ValidName(folder.Name)))
                    throw ShareHandle.Denied();
            }, timeout.Token).ConfigureAwait(false);
        }
        catch (EndOfStreamException) when (!token.IsCancellationRequested) { return null; } // Legacy peer.
        return folder;
    }

    public async Task<SharePage> BrowseShareAsync(string peerId, SharedFolder folder, string relativePath = "",
        int offset = 0, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ShareDirectory.ValidatePath(relativePath);
        if (offset is < 0 or >= ShareDirectory.MaxEntries) throw ShareHandle.Denied();
        if (peerId == Id)
            return await Task.Run(() => RequireShare(folder.Id).Browse(relativePath, offset, token), token)
                .ConfigureAwait(false);
        var request = NewPacket("share-list") with
        {
            Text = JsonSerializer.Serialize(new ShareQuery(folder.Id, relativePath, offset))
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        SharePage? result = null;
        await _transport.ConnectAsync(RequirePeer(peerId), async (stream, ct) =>
        {
            await Wire.WriteAsync(stream, request, ct).ConfigureAwait(false);
            var reply = await Wire.ReadAsync(stream, ct).ConfigureAwait(false);
            if (reply.Id != request.Id || reply.Kind != "share-list" || reply.Size is <= 0 or > MaxPage)
                throw ShareHandle.Denied();
            var data = new byte[(int)reply.Size];
            await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
            var page = JsonSerializer.Deserialize<Page>(data);
            if (page?.Items is not { Length: <= ShareDirectory.PageSize } ||
                page.NextOffset is { } next && (next <= offset || next >= ShareDirectory.MaxEntries))
                throw ShareHandle.Denied();
            var entries = new List<ShareEntry>();
            foreach (var item in page.Items)
            {
                if (item == null || !ShareDirectory.ValidName(item.Name) || item.Size < 0 ||
                    item.IsDirectory && item.Size != 0) throw ShareHandle.Denied();
                var path = relativePath.Length == 0 ? item.Name : relativePath + "/" + item.Name;
                ShareDirectory.ValidatePath(path);
                entries.Add(new(item.Name, path, item.IsDirectory, item.Size, item.Modified));
            }
            result = new SharePage(entries, page.NextOffset);
        }, timeout.Token).ConfigureAwait(false);
        return result ?? throw ShareHandle.Denied();
    }

    public async Task<Stream> OpenSharedFileAsync(string peerId, SharedFolder folder, ShareEntry entry,
        CancellationToken token = default) =>
        await OpenShareStreamAsync(peerId, folder, entry, false, token).ConfigureAwait(false);

    private async Task<SharedReadStream> OpenShareStreamAsync(string peerId, SharedFolder folder, ShareEntry entry,
        bool download, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ShareDirectory.ValidatePath(entry.RelativePath);
        if (entry.IsDirectory || entry.Size < 0 || !ShareDirectory.ValidName(entry.Name) ||
            entry.Name != Path.GetFileName(entry.RelativePath)) throw ShareHandle.Denied();
        if (peerId == Id)
        {
            var local = RequireShare(folder.Id);
            var file = await Task.Run(() => local.OpenFile(entry), token).ConfigureAwait(false);
            return new SharedReadStream(file.Length, token, file, local.Token, download);
        }
        var request = NewPacket("share-open") with
        {
            Text = JsonSerializer.Serialize(new ShareQuery(folder.Id, entry.RelativePath, 0, entry.Size, entry.Modified))
        };
        var remote = new SharedReadStream(entry.Size, token, download: download);
        try
        {
            await remote.ConnectAsync(_transport, RequirePeer(peerId), request).ConfigureAwait(false);
            return remote;
        }
        catch { await remote.DisposeAsync().ConfigureAwait(false); throw; }
    }

    /// <summary>Write a shared file into a caller-owned destination, e.g. a pending Android download.
    /// The caller is responsible for closing, publishing or discarding the destination.</summary>
    public async Task CopySharedFileToAsync(string peerId, SharedFolder folder, ShareEntry entry,
        Stream destination, IProgress<int>? progress = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!destination.CanWrite) throw new ArgumentException("目标流不可写。", nameof(destination));
        using var transfer = new ActiveFileCopy(this);
        await using var source = await OpenShareStreamAsync(peerId, folder, entry, true, token).ConfigureAwait(false);
        await Wire.CopySharedAsync(source, destination, progress, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (entry.Size == 0) progress?.Report(100);
    }

    public async Task DownloadSharedFileAsync(string peerId, SharedFolder folder, ShareEntry entry,
        string destination, IProgress<int>? progress = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(destination) || !Wire.ValidFileName(Path.GetFileName(destination)))
            throw new IOException("请选择新的本机文件名。");
        var directory = ArchiveLocations.EnsureDirectory(Path.GetDirectoryName(destination)!);
        if (File.Exists(destination)) throw new IOException("不能覆盖已有文件，请选择新的文件名。");
        string temporary = Path.Combine(directory.FullName, $".cim-{Guid.NewGuid():N}.part");
        bool created = false;
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                created = true;
                await CopySharedFileToAsync(peerId, folder, entry, output, progress, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination);
            created = false;
        }
        finally { if (created) File.Delete(temporary); }
    }
}
